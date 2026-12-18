using System.Net;
using System.Runtime.InteropServices;
using LibHandheld.Contracts;
using LibHandheld.Internal.Windows;

namespace LibHandheld.Families.Acer;

/// <summary>Atlas BIOS and controller firmware, read from Acer's public feeds; the controller is flashed directly.</summary>
/// <remarks>
///     The BIOS package is Acer's signed Insyde installer, which the consumer starts after the user confirms; it
///     flashes BIOS and EC at the next restart. The controller is flashed here with JieLi's engine, as Predator Sense
///     does, once the consumer has stopped the handheld runtime. A newer controller firmware than the releases the
///     command lane admits leaves mode, lighting and rear keys passive until that release is measured, so the status
///     says so before the user updates.
/// </remarks>
internal sealed class AcerFirmwareProvider(DeviceIdentitySnapshot identity) : IHandheldFirmwareProvider
{
    private const ushort Vendor = 0x0502;
    private static readonly ushort[] FlashableProducts = [0xF900, 0xF901, 0xF310, 0xF311];
    private static readonly TimeSpan ConfirmDeadline = TimeSpan.FromSeconds(30);

    public async Task<IReadOnlyList<FirmwareStatus>> CheckAsync(CancellationToken cancellationToken)
    {
        using var http = CreateClient();
        var bios = await CheckBiosAsync(http, cancellationToken).ConfigureAwait(false);
        var controller = await CheckControllerAsync(http, cancellationToken).ConfigureAwait(false);
        return [bios, controller];
    }

    public async Task<FirmwareFlashResult> FlashControllerAsync(FirmwarePackage package, string imagePath,
        IProgress<int>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (package.Component != FirmwareComponent.Controller)
        {
            return new FirmwareFlashResult(FirmwareFlashOutcome.NotStarted, "Only controller firmware is flashed directly.");
        }

        if (!AcerJieLiDfu.IsAvailable())
        {
            return new FirmwareFlashResult(FirmwareFlashOutcome.NotStarted,
                "The controller update component is missing. Reinstall WSGM and try again.");
        }

        var lane = FindLane();
        if (lane is null || AcerFirmwareCatalog.ImageProduct(lane.ProductId) is not { } expected)
        {
            return new FirmwareFlashResult(FirmwareFlashOutcome.NotStarted,
                "The controller's update interface was not found. Switch the controller to XInput mode and try again.");
        }

        var image = await File.ReadAllBytesAsync(imagePath, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var flash = await AcerJieLiDfu.FlashAsync(lane.DevicePath, lane.ProductId, image, expected,
            progress is null ? null : progress.Report).ConfigureAwait(false);
        if (!flash.Dispatched)
        {
            return new FirmwareFlashResult(FirmwareFlashOutcome.NotStarted, flash.Detail);
        }

        if (flash.Result != 0)
        {
            return new FirmwareFlashResult(FirmwareFlashOutcome.Failed,
                flash.Detail + " The controller's firmware state is unknown. Restart the device before trying again.");
        }

        var observed = await WaitForVersionAsync(lane.ProductId, package.Version).ConfigureAwait(false);
        return AcerFirmwareCatalog.Compare(observed, package.Version) >= 0
            ? new FirmwareFlashResult(FirmwareFlashOutcome.Confirmed, $"The controller now runs firmware {observed}.", observed)
            : new FirmwareFlashResult(FirmwareFlashOutcome.Unconfirmed,
                $"The flash finished, but the controller reported {observed ?? "no version"} instead of {package.Version}. "
                + "Restart the device to confirm.", observed);
    }

    private async Task<FirmwareStatus> CheckBiosAsync(HttpClient http, CancellationToken cancellationToken)
    {
        EsrtSystemFirmware? esrt = null;
        try
        {
            esrt = SystemFirmwareFacts.ReadSystemFirmware();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // The ESRT is a cross-check only; without it SMBIOS alone is compared.
        }

        var offer = esrt is null ? Task.FromResult<string?>(null) : WindowsUpdateOfferAsync(esrt.ResourceId, cancellationToken);
        FirmwarePackage? site = null;
        string? siteError = null;
        if (string.IsNullOrWhiteSpace(identity.SystemProduct))
        {
            siteError = "the system model could not be read";
        }
        else
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, AcerFirmwareCatalog.SupportPage(identity.SystemProduct));
                AddBrowserHeaders(request);
                using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                site = AcerFirmwareCatalog.ParseNewestBios(html);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or System.Text.Json.JsonException
                                           or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                siteError = ex.Message;
            }
        }

        return AcerFirmwareCatalog.BiosStatus(identity.BiosVersion, esrt, site, siteError,
            await offer.ConfigureAwait(false), identity.EcFirmwareVersion);
    }

    /// <summary>Windows Update's firmware offer; a failed or slow search only drops the cross-check.</summary>
    private static async Task<string?> WindowsUpdateOfferAsync(Guid resourceId, CancellationToken cancellationToken)
    {
        try
        {
            return await SystemFirmwareFacts.WindowsUpdateOfferAsync(resourceId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or COMException
                                       or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return null;
        }
    }

    private static async Task<FirmwareStatus> CheckControllerAsync(HttpClient http, CancellationToken cancellationToken)
    {
        const string name = "Controller firmware";
        var lane = FindLane();
        if (lane is null || AcerFirmwareCatalog.ManifestModel(lane.ProductId) is not { } model)
        {
            return Unknown(FirmwareComponent.Controller, name, null, FirmwareInstallMethod.DirectFlash,
                "The controller's XInput update interface was not found.");
        }

        var installed = AcerFirmwareCatalog.ControllerVersion(lane.ReleaseNumber);
        try
        {
            var json = await http.GetStringAsync(new Uri(AcerFirmwareCatalog.ManifestRoot + model + "_ufw.json"), cancellationToken)
                .ConfigureAwait(false);
            var latest = AcerFirmwareCatalog.ParseControllerManifest(json, model);
            string? note = null;
            if (latest is not null && AcerFirmwareCatalog.Compare(latest.Version, installed) > 0
                                   && !IsAdmitted(lane.ProductId, latest.Version))
            {
                note = $"WSGM has not been verified with controller firmware {latest.Version} yet. Controller modes, lighting "
                       + "and the rear buttons may stay unavailable until a WSGM update supports it.";
            }

            return Status(FirmwareComponent.Controller, name, installed, latest, FirmwareInstallMethod.DirectFlash, note);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException
                                       or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return Unknown(FirmwareComponent.Controller, name, installed, FirmwareInstallMethod.DirectFlash,
                "Acer's firmware feed could not be read: " + ex.Message);
        }
    }

    /// <summary>Whether the command lane admits a release, mirroring <see cref="AcerControllerTransport.IsCommandCollection" />.</summary>
    private static bool IsAdmitted(ushort product, string version) => product switch
    {
        0xF901 => version is "1.00" or "1.05",
        AcerControllerTransport.Atlas7ProductId => version is "1.00",
        _ => false
    };

    private static FirmwareStatus Status(FirmwareComponent component, string name, string? installed, FirmwarePackage? latest,
        FirmwareInstallMethod method, string? note)
    {
        var availability = AcerFirmwareCatalog.Compare(latest?.Version, installed) switch
        {
            > 0 => FirmwareAvailability.UpdateAvailable,
            <= 0 => FirmwareAvailability.UpToDate,
            null => FirmwareAvailability.Unknown
        };
        return new FirmwareStatus(component, name, installed, latest, availability, method, note);
    }

    private static FirmwareStatus Unknown(FirmwareComponent component, string name, string? installed,
        FirmwareInstallMethod method, string note) =>
        new(component, name, installed, Latest: null, FirmwareAvailability.Unknown, method, note);

    /// <summary>The XInput command collection (FFA0:0001, report 0F) the engine flashes through, as Predator Sense selects it.</summary>
    private static HidCollection? FindLane() =>
        HidDevices.Enumerate(Vendor, FlashableProducts)
            .FirstOrDefault(item => item is { InputLength: 64, OutputLength: 64, UsagePage: 0xFFA0, Usage: 1 });

    private static async Task<string?> WaitForVersionAsync(ushort product, string expected)
    {
        var deadline = DateTime.UtcNow + ConfirmDeadline;
        string? observed = null;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None).ConfigureAwait(false);
            try
            {
                var lane = HidDevices.Enumerate(Vendor, [product]).FirstOrDefault(item => item.OutputLength == 64);
                if (lane is not null)
                {
                    observed = AcerFirmwareCatalog.ControllerVersion(lane.ReleaseNumber);
                    if (AcerFirmwareCatalog.Compare(observed, expected) >= 0)
                    {
                        return observed;
                    }
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // The controller is re-enumerating; keep polling until the deadline.
            }
        }

        return observed;
    }

    private static HttpClient CreateClient() =>
        new(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

    /// <summary>Acer's site drops requests without browser navigation headers (measured 2026-12-18).</summary>
    private static void AddBrowserHeaders(HttpRequestMessage request)
    {
        var headers = request.Headers;
        headers.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
        headers.TryAddWithoutValidation("Sec-Fetch-Site", "none");
        headers.TryAddWithoutValidation("Sec-Fetch-Dest", "document");
        headers.TryAddWithoutValidation("Upgrade-Insecure-Requests", "1");
    }
}
