using System.Numerics;
using LibHandheld.Families.Generic;

namespace LibHandheld.Tests.Generic;

public sealed class GenericModelsTests
{
    [Theory]
    [InlineData("Loki MiniPro", "AMD Ryzen 3 7320U", "ayn-loki-mini-pro")]
    [InlineData("Loki Zero", "AMD Athlon Silver 3050U", "ayn-loki-zero")]
    [InlineData("Loki Max", "AMD Ryzen 5 6600U with Radeon Graphics", "ayn-loki-max-6600u")]
    [InlineData("Loki Max", "AMD Ryzen 7 6800U with Radeon Graphics", "ayn-loki-max-6800u")]
    public void ExactLokiBoardAndCpuSelectorsKeepTheirOwnFanBounds(string product, string cpu, string expected)
    {
        var profile = GenericModels.Match(new DeviceIdentitySnapshot
            { BaseboardManufacturer = "AYN", BaseboardProduct = product, ProcessorName = cpu });
        Assert.NotNull(profile);
        Assert.Equal(expected, profile.Definition.Id);
        Assert.Single(profile.ServiceFactories);
        Assert.Equal(new Vector3(3, -1, -2), profile.Motion!.Gyro.Apply(new Vector3(1, 2, 3)));
    }

    [Fact]
    public void UnknownCpuMachineRemainsPassive()
    {
        var profile = GenericModels.Match(new DeviceIdentitySnapshot
            { SystemManufacturer = "Unknown", SystemProduct = "Unknown", ProcessorName = "AMD Ryzen 7 7840U" });
        Assert.Null(profile);
        Assert.Null(GenericModels.Match(new DeviceIdentitySnapshot { ProcessorName = "Unknown processor" }));
    }

    [Fact]
    public void HhdProductIdentityIsNotMistakenForAnHcBoardName()
    {
        var profile = GenericModels.Match(new DeviceIdentitySnapshot
        {
            SystemManufacturer = "TecToy", SystemProduct = "Zeenix Pro", BaseboardProduct = "Unrelated",
            ProcessorName = "AMD Ryzen 7 6800U"
        });
        Assert.Equal("tectoy-zeenix-pro", profile?.Definition.Id);
        Assert.True(profile!.Definition.HasController);
        Assert.Null(GenericModels.Match(new DeviceIdentitySnapshot
        {
            SystemManufacturer = "Other", SystemProduct = "Desktop", BaseboardProduct = "Unrelated",
            ProcessorName = "AMD Ryzen 7 6800U"
        }));
    }

    [Theory]
    [InlineData("G1638-01", "gpd-g1638-01", 20, 80)]
    [InlineData(" konkr fit ", "ayaneo-konkr-fit", 8, 25)]
    public void HhdPowerOnlyProductsKeepTheirDptcRangeAndNoController(string product, string expected, int minimum,
        int maximum)
    {
        var profile = GenericModels.Match(new DeviceIdentitySnapshot
            { SystemManufacturer = "Any", SystemProduct = product, ProcessorName = "AMD Ryzen" });

        Assert.Equal(expected, profile?.Definition.Id);
        Assert.Equal((minimum, maximum), (profile!.MinimumWatts, profile.MaximumWatts));
        Assert.False(profile.Definition.HasController);
        Assert.False(profile.Definition.HardwareVerified);
        Assert.Null(profile.Controller);
        Assert.Null(GenericModels.Match(new DeviceIdentitySnapshot { SystemProduct = product.Trim() + "-L" }));
    }

    [Fact]
    public void TecnoUsesMsbNumberedHhdBitsAndLokiDutyUsesIts128StepScale()
    {
        byte[] report = [0x74, 0, 0, 0, 0, 3, 0, 32];
        var source = TecnoButtonSource.Create();
        Assert.True(source.TryDecode(report, out var state));
        Assert.Equal(7u, state);
        report[0] = 0x75;
        Assert.False(source.TryDecode(report, out state));
        Assert.Equal(0u, state);
        Assert.Equal((byte)128, AynNativeService.EncodeDuty(100));
        Assert.Equal((byte)64, AynNativeService.EncodeDuty(50));
    }
}
