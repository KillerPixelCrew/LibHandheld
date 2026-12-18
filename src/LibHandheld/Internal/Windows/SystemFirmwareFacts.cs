using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace LibHandheld.Internal.Windows;

/// <summary>Read-only facts about installed and offered system firmware: the ESRT and Windows Update's firmware offers.</summary>
internal static partial class SystemFirmwareFacts
{
    private const string EsrtKey = @"HARDWARE\UEFI\ESRT";

    /// <summary>Reads the ESRT's system firmware entry (type 1).</summary>
    /// <returns>The entry, or null when the ESRT is absent or lists no system firmware.</returns>
    internal static EsrtSystemFirmware? ReadSystemFirmware()
    {
        using var esrt = Registry.LocalMachine.OpenSubKey(EsrtKey);
        if (esrt is null)
        {
            return null;
        }

        foreach (var name in esrt.GetSubKeyNames())
        {
            using var entry = esrt.OpenSubKey(name);
            if (entry?.GetValue("Type") is int type && type == 1 && Guid.TryParse(name, out var id)
                && entry.GetValue("Version") is int version)
            {
                return new EsrtSystemFirmware(id, unchecked((uint)version),
                    entry.GetValue("LastAttemptVersion") is int attempt ? unchecked((uint)attempt) : 0,
                    entry.GetValue("LastAttemptStatus") is int status ? unchecked((uint)status) : 0);
            }
        }

        return null;
    }

    /// <summary>The firmware version Windows Update offers for one ESRT resource and has not installed.</summary>
    /// <param name="resourceId">The ESRT resource.</param>
    /// <param name="cancellationToken">Abandons the wait; the Windows Update search itself cannot be interrupted.</param>
    /// <returns>The offered version from the update's title, for example <c>1.0.5.0</c>, or null when none is offered.</returns>
    /// <remarks>
    ///     Searches uninstalled driver updates through the Windows Update Agent, as Settings' optional updates do,
    ///     and matches <c>DriverClass</c> Firmware with hardware ID <c>uefi\res_{guid}</c>. A search takes about 20 s
    ///     online. Windows Update also offers a package whose version equals the running firmware when its driver
    ///     package was never installed, so the caller compares the version.
    /// </remarks>
    internal static async Task<string?> WindowsUpdateOfferAsync(Guid resourceId, CancellationToken cancellationToken)
    {
        var hardwareId = "uefi\\res_{" + resourceId.ToString("D") + "}";
        var search = Task.Run(() => SearchFirmware(hardwareId), CancellationToken.None);
        return await search.WaitAsync(TimeSpan.FromSeconds(90), cancellationToken).ConfigureAwait(false);
    }

    private static string? SearchFirmware(string hardwareId)
    {
        var type = Type.GetTypeFromProgID("Microsoft.Update.Session")
                   ?? throw new InvalidOperationException("The Windows Update Agent is not available.");
        dynamic session = Activator.CreateInstance(type)!;
        session.ClientApplicationID = "LibHandheld firmware check";
        dynamic searcher = session.CreateUpdateSearcher();
        dynamic result = searcher.Search("IsInstalled=0 and Type='Driver'");
        dynamic updates = result.Updates;
        int count = updates.Count;
        for (var i = 0; i < count; i++)
        {
            dynamic update = updates.Item(i);
            string driverClass = update.DriverClass ?? string.Empty;
            string updateHardwareId = update.DriverHardwareID ?? string.Empty;
            if (string.Equals(driverClass, "Firmware", StringComparison.OrdinalIgnoreCase)
                && string.Equals(updateHardwareId, hardwareId, StringComparison.OrdinalIgnoreCase))
            {
                var version = TitleVersion().Match((string)update.Title);
                return version.Success ? version.Groups[1].Value : null;
            }
        }

        return null;
    }

    /// <summary>A four-part version such as 1.0.5.0 from the ESRT's packed 32-bit value 0x01000500.</summary>
    internal static string Dotted(uint version) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{version >> 24}.{(version >> 16) & 0xFF}.{(version >> 8) & 0xFF}.{version & 0xFF}");

    [GeneratedRegex(@"\((\d+(?:\.\d+){1,3})\)\s*$")]
    private static partial Regex TitleVersion();
}
