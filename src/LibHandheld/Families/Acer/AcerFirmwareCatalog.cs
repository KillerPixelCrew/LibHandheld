using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using LibHandheld.Contracts;
using LibHandheld.Internal.Windows;

namespace LibHandheld.Families.Acer;

/// <summary>Acer's public firmware feeds for the Atlas models, and the exact identities they are keyed by.</summary>
/// <remarks>
///     <para>
///         Controller firmware: Predator Sense 1.0.1563.0 (<c>UpdatePage.CheckFirmwareUpdateAsync</c>) reads
///         <c>https://global-download.acer.com/supportfiles/files/firmware/update/{model}_ufw.json</c>, a JSON object
///         with version, releaseDate, url, checksum (SHA-256) and size. The model comes from the controller's USB product
///         (<c>ControlModeHelper.GetDeviceModelName</c>): F900 "F900", F901 "F900_TMR", F310 "G310", F311 "G310_TMR". The
///         image's own product (<c>DeviceListener</c> UfwPid) is DG_3315 for F900, DG_3315T for F901, DG_3313 for F310
///         and DG_3313T for F311. Only XInput topologies are named; the DInput F90A has no model, so it is not flashed.
///     </para>
///     <para>
///         BIOS: Acer's support page <c>https://www.acer.com/us-en/support/product-support/{Product}/downloads</c> embeds
///         its download list as <c>&lt;script id="ssr-preloaded-data"&gt;</c>: <c>globalDownload.hits[0]._source</c>
///         carries <c>global_download_details</c>, itself JSON, whose <c>bios.files</c> entries hold version, date,
///         description, fileName, size and a <c>GDFiles/...</c> link on global-download.acer.com. The site drops clients
///         that do not send browser navigation headers. Only us-en lists the Atlas. The Live Update backend
///         (<c>getDriverList2</c>) returns no BIOS for the PA08-I51, so it is not used. See PROVENANCE.md,
///         "Firmware updates, 2026-12-18".
///     </para>
/// </remarks>
internal static partial class AcerFirmwareCatalog
{
    internal const string ManifestRoot = "https://global-download.acer.com/supportfiles/files/firmware/update/";
    internal const string DownloadRoot = "https://global-download.acer.com/";
    internal const string SupportRoot = "https://www.acer.com/us-en/support/product-support/";

    /// <summary>The controller model a USB product publishes its manifest under, or null.</summary>
    internal static string? ManifestModel(ushort product) => product switch
    {
        0xF900 => "F900",
        0xF901 => "F900_TMR",
        0xF310 => "G310",
        0xF311 => "G310_TMR",
        _ => null
    };

    /// <summary>The product an image for this USB product declares, or null.</summary>
    internal static string? ImageProduct(ushort product) => product switch
    {
        0xF900 => "DG_3315",
        0xF901 => "DG_3315T",
        0xF310 => "DG_3313",
        0xF311 => "DG_3313T",
        _ => null
    };

    /// <summary>The support page of an SMBIOS product name such as "Predator PA08-I51".</summary>
    internal static Uri SupportPage(string systemProduct) =>
        new(SupportRoot + Uri.EscapeDataString(systemProduct.Trim().Replace(' ', '_')) + "/downloads");

    /// <summary>The version a controller's USB release reports, for example 0105 as "1.05".</summary>
    internal static string ControllerVersion(ushort release) =>
        string.Create(CultureInfo.InvariantCulture, $"{release >> 8:X}.{release & 0xFF:X2}");

    /// <summary>The version in SMBIOS BIOS text such as "V1.05", or null.</summary>
    internal static string? BiosVersion(string? smbios)
    {
        if (smbios is null)
        {
            return null;
        }

        var match = VersionPattern().Match(smbios);
        return match.Success ? match.Value : null;
    }

    /// <summary>The Atlas BIOS notation of a four-part firmware version: 1.0.5.0 is BIOS "1.05".</summary>
    /// <param name="dotted">The ESRT or Windows Update version.</param>
    /// <returns>The BIOS version, or null for a version outside that measured pattern.</returns>
    /// <remarks>Measured once: BIOS V1.05 runs as ESRT 0x01000500 and Windows Update's Insyde 1.0.5.0.</remarks>
    internal static string? BiosFromFirmwareVersion(string? dotted)
    {
        var parts = dotted?.Split('.');
        return parts is { Length: 4 } && parts.All(part => part.Length > 0 && part.All(char.IsAsciiDigit))
                                      && parts[1].Length == 1 && parts[2].Length == 1 && parts[3] == "0"
            ? $"{parts[0]}.{parts[1]}{parts[2]}"
            : null;
    }

    /// <summary>Decides the BIOS status from every source; pure, so each case is testable.</summary>
    /// <param name="smbiosVersion">The SMBIOS BIOS text, for example <c>V1.05</c>.</param>
    /// <param name="esrt">The ESRT system firmware, or null when unreadable.</param>
    /// <param name="site">The newest BIOS on Acer's support page, or null when it lists none or could not be read.</param>
    /// <param name="siteError">Why the page could not be read, or null.</param>
    /// <param name="windowsUpdateOffer">The firmware version Windows Update offers, or null.</param>
    /// <param name="ec">The EC version, or null.</param>
    /// <returns>The status.</returns>
    /// <remarks>
    ///     When SMBIOS and the ESRT disagree the installed version is unknown and nothing is offered: an update that
    ///     the BIOS applied but the firmware does not run (or the reverse) must not be reported as installed. A
    ///     Windows Update offer newer than every standalone package is reported as a handoff without a package.
    /// </remarks>
    internal static FirmwareStatus BiosStatus(string? smbiosVersion, EsrtSystemFirmware? esrt, FirmwarePackage? site,
        string? siteError, string? windowsUpdateOffer, string? ec)
    {
        const string name = "BIOS and EC";
        var installed = BiosVersion(smbiosVersion);
        List<string> notes = [];
        if (ec is { Length: > 0 })
        {
            notes.Add($"Installed EC {ec}.");
        }

        if (esrt is { LastAttemptStatus: not 0 })
        {
            notes.Add($"Windows' last firmware update attempt ({BiosFromFirmwareVersion(Dotted(esrt.LastAttemptVersion))
                                                                ?? Dotted(esrt.LastAttemptVersion)}) failed with status {esrt.LastAttemptStatus}.");
        }

        var running = esrt is null ? null : BiosFromFirmwareVersion(Dotted(esrt.Version));
        if (installed is not null && running is not null && Compare(installed, running) != 0)
        {
            notes.Insert(0, $"The BIOS reports {installed} but the firmware runs {running}. Restart and check the version in "
                            + "BIOS Setup before updating.");
            return new FirmwareStatus(FirmwareComponent.SystemBios, name, null, site, FirmwareAvailability.Unknown,
                FirmwareInstallMethod.VendorInstaller, string.Join(" ", notes));
        }

        var offered = BiosFromFirmwareVersion(windowsUpdateOffer);
        if (offered is not null && Compare(offered, installed) > 0 && (site is null || Compare(offered, site.Version) > 0))
        {
            notes.Insert(0, $"Version {offered} is offered only through Windows Update: open Settings > Windows Update > "
                            + "Advanced options > Optional updates and install the Insyde firmware update.");
            return new FirmwareStatus(FirmwareComponent.SystemBios, name, installed, null,
                FirmwareAvailability.UpdateAvailable, FirmwareInstallMethod.VendorInstaller, string.Join(" ", notes));
        }

        if (site is null)
        {
            notes.Insert(0, siteError is null ? "Acer's support page lists no BIOS for this model." : "Acer's support site could not be read: " + siteError);
            return new FirmwareStatus(FirmwareComponent.SystemBios, name, installed, null, FirmwareAvailability.Unknown,
                FirmwareInstallMethod.VendorInstaller, string.Join(" ", notes));
        }

        notes.Add("Acer's installer updates the BIOS and EC at the next restart; keep the charger connected.");
        var availability = Compare(site.Version, installed) switch
        {
            > 0 => FirmwareAvailability.UpdateAvailable,
            <= 0 => FirmwareAvailability.UpToDate,
            null => FirmwareAvailability.Unknown
        };
        return new FirmwareStatus(FirmwareComponent.SystemBios, name, installed, site, availability,
            FirmwareInstallMethod.VendorInstaller, string.Join(" ", notes));
    }

    private static string Dotted(uint version) => SystemFirmwareFacts.Dotted(version);

    /// <summary>Compares two dotted versions numerically.</summary>
    /// <returns>Negative, zero or positive; null when either is not a version.</returns>
    internal static int? Compare(string? left, string? right) =>
        Version.TryParse(left, out var a) && Version.TryParse(right, out var b) ? a.CompareTo(b) : null;

    /// <summary>Reads a controller manifest.</summary>
    /// <param name="json">The manifest text.</param>
    /// <param name="model">The manifest model, which names the stored file.</param>
    /// <returns>The package, or null when a required field is missing or the URL is not Acer's HTTPS host.</returns>
    internal static FirmwarePackage? ParseControllerManifest(string json, string model)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var version = Text(root, "version");
        var url = Text(root, "url");
        if (version is null || url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsAcerDownload(uri))
        {
            return null;
        }

        long? size = root.TryGetProperty("size", out var sizeValue) && sizeValue.TryGetInt64(out var bytes) && bytes > 0
            ? bytes
            : null;
        var checksum = Text(root, "checksum");
        return new FirmwarePackage(FirmwareComponent.Controller, version, Date(Text(root, "releaseDate")), uri, size,
            checksum is { Length: 64 } ? checksum.ToUpperInvariant() : null, $"acer_{model}_{version}.ufw", Description: null);
    }

    /// <summary>Reads the newest BIOS package from a support page.</summary>
    /// <param name="html">The page.</param>
    /// <returns>The newest BIOS, or null when the page lists none.</returns>
    /// <exception cref="InvalidDataException">The page no longer carries the preloaded download list.</exception>
    internal static FirmwarePackage? ParseNewestBios(string html)
    {
        var data = PreloadedData().Match(html);
        if (!data.Success)
        {
            throw new InvalidDataException("Acer's support page no longer carries its preloaded download list.");
        }

        using var page = JsonDocument.Parse(data.Groups[1].Value);
        if (!page.RootElement.TryGetProperty("globalDownload", out var download)
            || !download.TryGetProperty("hits", out var hits) || hits.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Acer's support page changed its download list.");
        }

        FirmwarePackage? newest = null;
        foreach (var hit in hits.EnumerateArray())
        {
            if (!hit.TryGetProperty("_source", out var source) || Text(source, "global_download_details") is not { } details)
            {
                continue;
            }

            using var files = JsonDocument.Parse(details);
            if (!files.RootElement.TryGetProperty("bios", out var bios) || !bios.TryGetProperty("files", out var list))
            {
                continue;
            }

            foreach (var file in list.EnumerateArray())
            {
                if (ParseBiosFile(file) is { } package && (newest is null || Compare(package.Version, newest.Version) > 0))
                {
                    newest = package;
                }
            }
        }

        return newest;
    }

    private static FirmwarePackage? ParseBiosFile(JsonElement file)
    {
        var version = Text(file, "version");
        var link = Text(file, "link");
        if (version is null || link is null || !Version.TryParse(version, out _)
            || !Uri.TryCreate(new Uri(DownloadRoot), link.TrimStart('/'), out var uri) || !IsAcerDownload(uri))
        {
            return null;
        }

        long? size = long.TryParse(Text(file, "size"), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) && bytes > 0
            ? bytes
            : null;
        var name = Path.GetFileName(Text(file, "fileName") ?? string.Empty);
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            name = $"BIOS_Acer_{version}.zip";
        }

        return new FirmwarePackage(FirmwareComponent.SystemBios, version, Date(Text(file, "date")), uri, size, Sha256: null,
            name, Text(file, "description"));
    }

    private static bool IsAcerDownload(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && string.Equals(uri.Host, "global-download.acer.com", StringComparison.OrdinalIgnoreCase);

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
                                                  && value.ValueKind == JsonValueKind.String
                                                  && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : null;

    private static DateOnly? Date(string? text) =>
        DateOnly.TryParseExact(text, ["yyyy-MM-dd", "yyyy/MM/dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;

    [GeneratedRegex("""<script type="application/json" id="ssr-preloaded-data">(.*?)</script>""", RegexOptions.Singleline)]
    private static partial Regex PreloadedData();

    [GeneratedRegex(@"\d+(\.\d+)+")]
    private static partial Regex VersionPattern();
}
