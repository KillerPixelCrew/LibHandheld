using LibHandheld.Contracts;
using LibHandheld.Families.Acer;

namespace LibHandheld.Tests.Acer;

public sealed class AcerFirmwareCatalogTests
{
    // Acer's F900_TMR manifest as served on 2026-12-18.
    private const string ControllerManifest = """
        {
          "version": "1.05",
          "releaseDate": "2026-11-06",
          "url": "https://global-download.acer.com/supportfiles/files/firmware/update/F900TMR_V105_Key.ufw",
          "checksum": "f703d34ec75f57289f9c0c998a17912f6c0b31d65fb0c4754bb31df891c66d2e",
          "size": 1182816
        }
        """;

    // The shape of the PA08-I51 support page's preloaded data on 2026-12-18, reduced to two BIOS files.
    private const string SupportPage = """
        <html><script type="application/json" id="ssr-preloaded-data">{"globalDownload":{"bypass_search":false,"hits":[{"_source":{"title":"Predator PA08-I51","global_download_details":"{\"driver\":{\"count\":0,\"files\":[]},\"bios\":{\"count\":2,\"files\":[{\"category\":\"BIOS\",\"date\":\"2026/11/24\",\"description\":\"Updates EC version\",\"fileName\":\"BIOS_Acer_1.05_Windows.zip\",\"link\":\"GDFiles/BIOS/BIOS/BIOS_Acer_1.05_A_A.zip?acerid=639310832136434225&Step1=&Step2=&Step3=PREDATOR PA08-I51&OS=ALL&LC=en&BC=ACER&SC=PA_6\",\"size\":\"13597612\",\"vendor\":\"Acer\",\"version\":\"1.05\",\"oss\":\"\"},{\"category\":\"BIOS\",\"date\":\"2026/10/30\",\"description\":\"Updates Insyde patches\",\"fileName\":\"BIOS_Acer_1.04_Windows.zip\",\"link\":\"GDFiles/BIOS/BIOS/BIOS_Acer_1.04_A_A.zip?acerid=639289386308361047\",\"size\":\"13598016\",\"vendor\":\"Acer\",\"version\":\"1.04\",\"oss\":\"\"}]}}"}}],"aggregations":{}}}</script></html>
        """;

    [Fact]
    public void ControllerManifestKeepsVendorChecksumAndSize()
    {
        var package = AcerFirmwareCatalog.ParseControllerManifest(ControllerManifest, "F900_TMR");

        Assert.NotNull(package);
        Assert.Equal(FirmwareComponent.Controller, package.Component);
        Assert.Equal("1.05", package.Version);
        Assert.Equal(new DateOnly(2026, 11, 6), package.ReleaseDate);
        Assert.Equal(1182816, package.Size);
        Assert.Equal("F703D34EC75F57289F9C0C998A17912F6C0B31D65FB0C4754BB31DF891C66D2E", package.Sha256);
        Assert.Equal("acer_F900_TMR_1.05.ufw", package.FileName);
    }

    [Fact]
    public void ControllerManifestOutsideAcersDownloadHostIsRefused()
    {
        var json = ControllerManifest.Replace("global-download.acer.com", "example.com", StringComparison.Ordinal);

        Assert.Null(AcerFirmwareCatalog.ParseControllerManifest(json, "F900_TMR"));
    }

    [Fact]
    public void SupportPageYieldsNewestBios()
    {
        var package = AcerFirmwareCatalog.ParseNewestBios(SupportPage);

        Assert.NotNull(package);
        Assert.Equal(FirmwareComponent.SystemBios, package.Component);
        Assert.Equal("1.05", package.Version);
        Assert.Equal(new DateOnly(2026, 11, 24), package.ReleaseDate);
        Assert.Equal(13597612, package.Size);
        Assert.Null(package.Sha256);
        Assert.Equal("BIOS_Acer_1.05_Windows.zip", package.FileName);
        Assert.Equal("Updates EC version", package.Description);
        Assert.Equal("global-download.acer.com", package.Url.Host);
        Assert.StartsWith("/GDFiles/BIOS/BIOS/BIOS_Acer_1.05_A_A.zip", package.Url.AbsolutePath, StringComparison.Ordinal);
    }

    [Fact]
    public void PageWithoutPreloadedDataIsAFeedChange()
    {
        Assert.Throws<InvalidDataException>(() => AcerFirmwareCatalog.ParseNewestBios("<html></html>"));
    }

    [Theory]
    [InlineData(0x0105, "1.05")]
    [InlineData(0x0100, "1.00")]
    [InlineData(0x0210, "2.10")]
    public void ControllerReleaseReadsAsManifestVersion(int release, string version)
    {
        Assert.Equal(version, AcerFirmwareCatalog.ControllerVersion((ushort)release));
    }

    [Theory]
    [InlineData("V1.05", "1.05")]
    [InlineData("V1.04 ", "1.04")]
    [InlineData("ACRSYS - 2", null)]
    public void BiosVersionComesFromSmbiosText(string smbios, string? version)
    {
        Assert.Equal(version, AcerFirmwareCatalog.BiosVersion(smbios));
    }

    [Fact]
    public void ModelsFollowPredatorSense()
    {
        Assert.Equal("F900_TMR", AcerFirmwareCatalog.ManifestModel(0xF901));
        Assert.Equal("DG_3315T", AcerFirmwareCatalog.ImageProduct(0xF901));
        Assert.Equal("G310", AcerFirmwareCatalog.ManifestModel(0xF310));
        Assert.Null(AcerFirmwareCatalog.ManifestModel(0xF90A));
        Assert.Equal("https://www.acer.com/us-en/support/product-support/Predator_PA08-I51/downloads",
            AcerFirmwareCatalog.SupportPage("Predator PA08-I51").AbsoluteUri);
    }
}
