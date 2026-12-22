using Opti.Core.Drivers;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class DriverAgeEvidenceTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(1968)]
    [InlineData(2006)]
    [InlineData(2030)]
    public void UnknownPlaceholderOrFutureDate_DoesNotEstablishAge(int? year)
    {
        var p = TestProfiles.Load("old-gaming-pc");
        p.Gpus[0].DriverDate = year is { } y ? new DateTime(y, 6, 21) : null;
        var findings = TestProfiles.Findings(p);
        Assert.DoesNotContain(findings, f => f.Id == "DRIVER_OLD");
        Assert.Contains(findings, f => f.Id == "GPU_LEGACY");
    }

    [Theory]
    [InlineData("Microsoft Basic Display Adapter")]
    [InlineData("NVIDIA GeForce RTX 4060 Laptop GPU")]
    public void BasicDriverWithKnownPciVendor_IsMissingNotOld(string name)
    {
        var p = new SystemProfile
        {
            Gpus = { new GpuInfo
            {
                Name = name, Vendor = GpuVendor.Nvidia, UsingBasicDriver = true,
                PnpDeviceId = @"PCI\VEN_10DE&DEV_28A0", DriverDate = new DateTime(2021, 10, 1),
            } },
        };
        var findings = TestProfiles.Findings(p);
        var missing = Assert.Single(findings, f => f.Id == "GPU_DRIVER_MISSING");
        Assert.Contains(Sources.NvidiaDrivers, missing.Links);
        Assert.DoesNotContain(findings, f => f.Id == "DRIVER_OLD");
    }

    [Theory]
    [InlineData("Microsoft Basic Display Adapter", GpuVendor.Intel)]
    [InlineData("Базовый видеоадаптер Майкрософт", GpuVendor.Amd)]
    [InlineData("Microsoft Remote Display Adapter", GpuVendor.Microsoft)]
    public void GenericNameWithoutExplicitFlag_IsNotAProvenVendorDriver(string name, GpuVendor vendor)
    {
        var p = new SystemProfile
        {
            Gpus = { new GpuInfo { Name = name, Vendor = vendor, DriverDate = new DateTime(2020, 1, 1) } },
        };
        Assert.DoesNotContain(TestProfiles.Findings(p), f => f.Id == "DRIVER_OLD");
    }

    [Theory]
    [InlineData("AMD Radeon RX 6600", GpuVendor.Amd, Sources.AmdDrivers)]
    [InlineData("NVIDIA GeForce RTX 3070", GpuVendor.Nvidia, Sources.NvidiaDrivers)]
    [InlineData("Display adapter", GpuVendor.Unknown, Sources.WindowsOptionalUpdates)]
    public void OldPackage_OffersOnlyTheRelevantSupportSource(string name, GpuVendor vendor, string source)
    {
        var p = new SystemProfile
        {
            Gpus = { new GpuInfo { Name = name, Vendor = vendor, DriverDate = new DateTime(2023, 1, 1), DriverVersion = "31.0" } },
        };
        var old = Assert.Single(TestProfiles.Findings(p), f => f.Id == "DRIVER_OLD");
        Assert.Equal(source, Assert.Single(old.Links));
        Assert.Contains("31.0", Assert.Single(old.Evidence));
        Assert.Empty(old.FixIds);
    }

    [Fact]
    public void HybridLaptop_ReportsOnlyTheOldVendorPackageAndOffersOemFirst()
    {
        var p = TestProfiles.Load("laptop-optimus");
        p.Gpus[0].DriverVersion = " ";
        p.Gpus[1].DriverDate = new DateTime(2006, 6, 21);
        var old = Assert.Single(TestProfiles.Findings(p), f => f.Id == "DRIVER_OLD");
        var evidence = Assert.Single(old.Evidence);
        Assert.Contains(p.Gpus[0].Name, evidence);
        Assert.Contains("версия неизвестна", evidence);
        Assert.Contains("2023-05-10", evidence);
        Assert.Equal(DriverAdvisor.OemSupport(p.Device)!.Url, old.Links[0]);
        Assert.Contains(Sources.IntelDsa, old.Links);
        Assert.DoesNotContain(Sources.NvidiaDrivers, old.Links);
        Assert.Empty(old.FixIds);
    }
}
