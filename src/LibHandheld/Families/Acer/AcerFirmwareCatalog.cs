using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using LibHandheld.Contracts;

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
