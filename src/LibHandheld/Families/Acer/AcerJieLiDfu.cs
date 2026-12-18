using System.Runtime.InteropServices;
using System.Text;
using LibHandheld.Internal.Windows;

namespace LibHandheld.Families.Acer;

/// <summary>JieLi's upgrade library, driven over the Atlas controller's vendor HID lane as Predator Sense drives it.</summary>
/// <remarks>
///     <para>
///         <c>JL_upgradeUtility_x64.dll</c> is JieLi's closed upgrade engine (unsigned, 160,768 bytes, SHA-256
///         85ADBB00BC4B7E46C8640741A19CFF410F96768ACB08419D848AE18D32F40101 in Predator Sense 1.0.1563.0). The
///         consumer ships it beside its executable; the library only loads it for a flash. The engine owns the DFU
///         protocol and calls back for device I/O, which runs here on the measured command collection.
///     </para>
///     <para>
///         The sequence, SDK/tool identities and report framing are Predator Sense 1.0.1563.0's
///         <c>HidDfu.Upgrade</c>: register the four I/O callbacks, set SDK 55AA55AA and tool 5A5A, load the image,
///         read the image's product, open the device, query it, upgrade, reset on success and close. Each engine
///         write becomes one 64-byte output report <c>0F 00 00 3C F0 00 00 00</c> with the engine's bytes aligned to
///         the end; a read returns the last bytes of one 64-byte input report. The engine is process-global state,
///         so one flash runs at a time.
///     </para>
/// </remarks>
internal static class AcerJieLiDfu
{
    internal const string LibraryName = "JL_upgradeUtility_x64.dll";
    private const int ReportLength = 64;
    private const int KeyMismatch = -3;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(3);
    private static readonly SemaphoreSlim Gate = new(initialCount: 1, maxCount: 1);
    private static readonly OpenCallback OpenDelegate = OpenDevice;
    private static readonly CloseCallback CloseDelegate = CloseDevice;
    private static readonly TransferCallback WriteDelegate = WriteDevice;
    private static readonly TransferCallback ReadDelegate = ReadDevice;
    private static readonly Dictionary<nint, FileStream> Streams = [];
    private static readonly Lock StreamGate = new();
    private static nint _nextHandle = 1;
    private static ushort? _lastProduct;
    private static bool _registered;
    private static Action<int>? _progress;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint OpenCallback([MarshalAs(UnmanagedType.LPStr)] string path);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CloseCallback(nint handle);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TransferCallback(nint handle, nint data, uint length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ProgressCallback(int result, int progress, nint message);

    private static readonly ProgressCallback ProgressDelegate = OnProgress;

    /// <summary>Whether the consumer shipped the engine where the process can load it.</summary>
    internal static bool IsAvailable() =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, LibraryName))
        && NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, LibraryName), out _);

    /// <summary>Reads the product identity an image is built for, without touching the device.</summary>
    /// <param name="image">The image bytes.</param>
    /// <returns>The image's product, for example <c>DG_3315T</c>, or null when the engine refused the image.</returns>
    internal static async Task<string?> ReadImageProductAsync(byte[] image)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return LoadImage(image);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Flashes an image through one command collection.</summary>
    /// <param name="devicePath">The command collection's interface path.</param>
    /// <param name="product">Its USB product, used to find it again if it re-enumerates during the flash.</param>
    /// <param name="image">The verified image.</param>
    /// <param name="expectedImageProduct">The product the image must declare.</param>
    /// <param name="progress">Receives percentages.</param>
    /// <returns>The engine's result and whether writing could have started.</returns>
    internal static async Task<JieLiFlashResult> FlashAsync(string devicePath, ushort product, byte[] image,
        string expectedImageProduct, Action<int>? progress)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() => FlashUnderGate(devicePath, product, image, expectedImageProduct, progress))
                .ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static JieLiFlashResult FlashUnderGate(string devicePath, ushort product, byte[] image,
        string expectedImageProduct, Action<int>? progress)
    {
        var imageProduct = LoadImage(image);
        if (imageProduct is null)
        {
            return new JieLiFlashResult(Dispatched: false, Result: -1, "The firmware engine refused the image.");
        }

        if (!string.Equals(imageProduct, expectedImageProduct, StringComparison.OrdinalIgnoreCase))
        {
            return new JieLiFlashResult(Dispatched: false, Result: -1,
                $"The image is for {imageProduct}, not this controller ({expectedImageProduct}).");
        }

        _lastProduct = product;
        _progress = progress;
        var path = Encoding.UTF8.GetBytes(devicePath + "\0");
        var handle = JL_openDevice(path);
        if (handle == 0)
        {
            CloseAll();
            return new JieLiFlashResult(Dispatched: false, Result: -1, "The controller's update interface could not be opened.");
        }

        try
        {
            var pid = new byte[16];
            var vid = new byte[4];
            var query = JL_getDevicePidVid(handle, pid, (uint)pid.Length, vid, (uint)vid.Length);
            if (query != 0 && query != KeyMismatch)
            {
                JL_closeDevice(handle);
                return new JieLiFlashResult(Dispatched: false, Result: query,
                    $"The controller did not answer the update query ({query}).");
            }

            // From here the engine may erase and write; every later failure leaves the firmware state unknown.
            var result = JL_upgradeDeviceByHandle(handle, ProgressDelegate);
            if (result >= 0)
            {
                JL_resetDevice(handle);
            }

            JL_closeDevice(handle);
            return result == KeyMismatch
                ? new JieLiFlashResult(Dispatched: false, result,
                    "The controller's firmware key does not match this image; nothing was written.")
                : new JieLiFlashResult(Dispatched: true, result, result == 0 ? "Flash complete." : $"The flash failed ({result}).");
        }
        finally
        {
            _progress = null;
            CloseAll();
        }
    }

    private static string? LoadImage(byte[] image)
    {
        if (!_registered)
        {
            if (JL_registerDeviceOperations(OpenDelegate, CloseDelegate, WriteDelegate, ReadDelegate) != 0)
            {
                return null;
            }

            _registered = true;
        }

        JL_setSdkAndToolId(0x55AA55AA, 0x5A5A);
        if (JL_loadFirmwareData(image, (uint)image.Length) != 0)
        {
            return null;
        }

        var pid = new byte[16];
        var vid = new byte[4];
        return JL_getFirmwarePidVid(pid, (uint)pid.Length, vid, (uint)vid.Length) == 0 ? Text(pid) : null;
    }

    private static string Text(byte[] value) => Encoding.ASCII.GetString(value).Replace("\0", string.Empty, StringComparison.Ordinal);

    private static void OnProgress(int result, int progress, nint message)
    {
        _progress?.Invoke(Math.Clamp(progress, min: 0, max: 100));
    }

    private static nint OpenDevice(string path)
    {
        try
        {
            var all = HidDevices.EnumerateAll();
            var collection = all.FirstOrDefault(item => string.Equals(item.DevicePath, path, StringComparison.OrdinalIgnoreCase))
                             // The engine reopens after a reset; Predator Sense then matches the last product's vendor lane.
                             ?? all.FirstOrDefault(item => item.ProductId == _lastProduct && item.OutputLength == ReportLength
                                                           && item.UsagePage >= 0xFF00);
            if (collection is null)
            {
                return 0;
            }

            var stream = HidDevices.OpenStream(collection);
            lock (StreamGate)
            {
                var handle = _nextHandle++;
                Streams[handle] = stream;
                return handle;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return 0;
        }
    }

    private static int CloseDevice(nint handle)
    {
        lock (StreamGate)
        {
            if (!Streams.Remove(handle, out var stream))
            {
                return -1;
            }

            stream.Dispose();
            return 0;
        }
    }

    private static int WriteDevice(nint handle, nint data, uint length)
    {
        if (length > ReportLength - 8 || !TryStream(handle, out var stream))
        {
            return -1;
        }

        var report = new byte[ReportLength];
        report[0] = 0x0F;
        report[3] = 0x3C;
        report[4] = 0xF0;
        Marshal.Copy(data, report, ReportLength - (int)length, (int)length);
        try
        {
            stream.Write(report, offset: 0, report.Length);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            return -1;
        }
    }

    private static int ReadDevice(nint handle, nint data, uint length)
    {
        if (length > ReportLength || !TryStream(handle, out var stream))
        {
            return -1;
        }

        var report = new byte[ReportLength];
        try
        {
            using var timeout = new CancellationTokenSource(ReadTimeout);
            var read = stream.ReadAsync(report, timeout.Token).AsTask().GetAwaiter().GetResult();
            if (read <= 0)
            {
                return -1;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            return -1;
        }

        Marshal.Copy(report, ReportLength - (int)length, data, (int)length);
        return 0;
    }

    private static bool TryStream(nint handle, out FileStream stream)
    {
        lock (StreamGate)
        {
            return Streams.TryGetValue(handle, out stream!);
        }
    }

    private static void CloseAll()
    {
        lock (StreamGate)
        {
            foreach (var stream in Streams.Values)
            {
                stream.Dispose();
            }

            Streams.Clear();
        }
    }

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int JL_registerDeviceOperations(OpenCallback open, CloseCallback close, TransferCallback write,
        TransferCallback read);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void JL_setSdkAndToolId(uint sdkId, ushort toolId);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int JL_loadFirmwareData(byte[] data, uint length);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int JL_getFirmwarePidVid(byte[] pid, uint pidLength, byte[] vid, uint vidLength);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint JL_openDevice(byte[] path);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int JL_resetDevice(nint handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int JL_closeDevice(nint handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int JL_getDevicePidVid(nint handle, byte[] pid, uint pidLength, byte[] vid, uint vidLength);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int JL_upgradeDeviceByHandle(nint handle, ProgressCallback callback);
}
