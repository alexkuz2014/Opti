using Opti.Core.Drivers;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class DriverSupportRoutingTests
{
    private static DriverInfo Network(string name, string? id, string? manufacturer = null) => new()
    {
        DeviceName = name, HardwareId = id, Manufacturer = manufacturer, Category = DriverCategory.Network,
        Provider = "Vendor", Date = TestProfiles.Now.AddYears(-4).Date,
    };

    private static Finding Audit(DriverInfo driver, DeviceInfo device) =>
        Assert.Single(TestProfiles.Findings(new SystemProfile { Device = device, Drivers = { driver } }),
            finding => finding.Id == "DRIVERS_UPDATE");

    [Theory]
    [InlineData("Qualcomm Atheros Wireless", null)]
    [InlineData("Atheros Wireless", @"PCI\VEN_168C&DEV_0001")]
    [InlineData("Wi-Fi", @"PCI\VEN_17CB&DEV_1234")]
    [InlineData("Killer E2200", @"PCI\VEN_1969&DEV_0001")]
    [InlineData("Wireless", @"usb\vid_0cf3&pid_1234")]
    public void QualcommAndAtherosUseTheExactOemOrWindows_NeverIntel(string name, string? id)
    {
        var driver = Network(name, id);
        driver.Provider = "Microsoft";
        Assert.Equal(DriverAdvisor.ChipVendor.Qualcomm, DriverAdvisor.VendorOf(driver));
        Assert.Equal(DriverStatus.Generic, DriverAdvisor.Evaluate(driver, TestProfiles.Now));

        var laptop = new DeviceInfo { IsLaptop = true, Manufacturer = "Lenovo", BoardManufacturer = "ASUS" };
        Assert.Equal("https://pcsupport.lenovo.com/", DriverAdvisor.LinkFor(driver, laptop).Url);
        Assert.Equal([Sources.WindowsOptionalUpdates, "https://pcsupport.lenovo.com/"], Audit(driver, laptop).Links);

        var desktop = new DeviceInfo { BoardManufacturer = "Micro-Star International Co., Ltd." };
        Assert.Equal(DriverAdvisor.OemSupport(desktop), DriverAdvisor.LinkFor(driver, desktop));
        Assert.Equal("https://www.msi.com/support/download", DriverAdvisor.LinkFor(driver, desktop).Url);

        var unknown = new DeviceInfo();
        Assert.Equal(Sources.WindowsOptionalUpdates, DriverAdvisor.LinkFor(driver, unknown).Url);
        Assert.Equal(Sources.WindowsOptionalUpdates, Assert.Single(Audit(driver, unknown).Links));
    }

    [Theory]
    [InlineData("Killer Wireless", null, null)]
    [InlineData("Intelligent Network Adapter", null, null)]
    [InlineData("Unknown device", null, null)]
    [InlineData("Intel adapter", @"PCI\VEN_8086F&DEV_0042", null)]
    [InlineData("Intel adapter", @"PCI\VEN_ABCD&DEV_0001", null)]
    [InlineData("Wireless", @"PCI\VEN_8086&VEN_168C", null)]
    [InlineData("Wireless", @"PCI\INVALIDVEN_8086&DEV_0042", null)]
    [InlineData("Qualcomm adapter", @"PCI\VEN_8086&DEV_0042", null)]
    [InlineData("Intel adapter", @"PCI\VEN_168C&DEV_0001", null)]
    [InlineData("Intel adapter", null, "Qualcomm Atheros")]
    public void AmbiguousOrMissingIdentityCannotGenerateAChipDownloadRecommendation(string name, string? id, string? manufacturer)
    {
        var driver = Network(name, id, manufacturer);
        Assert.Equal(DriverAdvisor.ChipVendor.Unknown, DriverAdvisor.VendorOf(driver));
        var unknown = new DeviceInfo();
        Assert.Equal(Sources.WindowsOptionalUpdates, DriverAdvisor.LinkFor(driver, unknown).Url);
        Assert.Equal(Sources.WindowsOptionalUpdates, Assert.Single(Audit(driver, unknown).Links));
        var laptop = new DeviceInfo { IsLaptop = true, Manufacturer = "ASUS" };
        Assert.Equal(DriverAdvisor.OemSupport(laptop), DriverAdvisor.LinkFor(driver, laptop));
        Assert.Equal([Sources.WindowsOptionalUpdates, "https://www.asus.com/support/download-center/"], Audit(driver, laptop).Links);
    }

    [Theory]
    [InlineData("Intel(R) Wi-Fi 6 AX201", null, null)]
    [InlineData("Killer Wireless", @"PCI\VEN_8086&DEV_2725", null)]
    [InlineData("Wireless", @"usb\vid_8087&pid_0123", null)]
    [InlineData("Killer(TM) Wi-Fi", null, "Intel Corporation")]
    [InlineData("Intel(R) Killer(TM) Ethernet", @"PCI\VEN_8086&DEV_1234", "Intel")]
    public void PositiveIntelEvidenceStillUsesIntelSupportEvenOnAKnownLaptop(string name, string? id, string? manufacturer)
    {
        var driver = Network(name, id, manufacturer);
        var device = new DeviceInfo { IsLaptop = true, Manufacturer = "ASUS" };
        Assert.Equal(DriverAdvisor.ChipVendor.Intel, DriverAdvisor.VendorOf(driver));
        Assert.Equal(Sources.IntelDsa, DriverAdvisor.LinkFor(driver, device).Url);
        Assert.Equal([Sources.WindowsOptionalUpdates, Sources.IntelDsa], Audit(driver, device).Links);
    }
}
