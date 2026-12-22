using Opti.Core.Drivers;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class BasicDisplaySourceTests
{
    private static GpuInfo Basic(GpuVendor vendor, string? pnp = null) => new()
    {
        Name = "Microsoft Basic Display Adapter", UsingBasicDriver = true, Vendor = vendor, PnpDeviceId = pnp,
    };

    private static Finding Missing(SystemProfile p) =>
        Assert.Single(TestProfiles.Findings(p), f => f.Id == "GPU_DRIVER_MISSING");

    [Theory]
    [InlineData(GpuVendor.Unknown, null)]
    [InlineData(GpuVendor.Other, @"PCI\VEN_ABCD&DEV_0001")]
    [InlineData(GpuVendor.Microsoft, @"PCI\VEN_1414&DEV_008E")]
    [InlineData(GpuVendor.Unknown, @"PCI\VEN_8086F&DEV_0001")]
    [InlineData(GpuVendor.Intel, @"PCI\VEN_10DE&DEV_28A0")]
    public void UnresolvedOrConflictingHardware_OffersOnlyWindowsWhenNoOem(GpuVendor vendor, string? pnp)
    {
        var f = Missing(new SystemProfile { Gpus = { Basic(vendor, pnp) } });
        Assert.Equal(Sources.WindowsOptionalUpdates, Assert.Single(f.Links));
        Assert.Contains("не определён", Assert.Single(f.Evidence));
        Assert.DoesNotContain("Intel", f.Explanation);
        Assert.Empty(f.FixIds);
    }

    [Theory]
    [InlineData(GpuVendor.Intel, null, Sources.IntelDsa)]
    [InlineData(GpuVendor.Amd, null, Sources.AmdDrivers)]
    [InlineData(GpuVendor.Nvidia, null, Sources.NvidiaDrivers)]
    [InlineData(GpuVendor.Unknown, @"PCI\VEN_8086&DEV_46A6", Sources.IntelDsa)]
    [InlineData(GpuVendor.Unknown, @"pci\ven_1002&dev_73df", Sources.AmdDrivers)]
    [InlineData(GpuVendor.Unknown, @"PCI\VEN_10DE&DEV_28A0", Sources.NvidiaDrivers)]
    public void KnownVendorOrValidPciId_OffersCorrectOfficialSource(GpuVendor vendor, string? pnp, string source)
    {
        var f = Missing(new SystemProfile { Gpus = { Basic(vendor, pnp) } });
        Assert.Equal(source, Assert.Single(f.Links));
        Assert.DoesNotContain("не определён", Assert.Single(f.Evidence));
        Assert.Empty(f.FixIds);
    }

    [Fact]
    public void UnknownLaptopGpu_DoesNotInheritVendorFromTheOtherAdapter()
    {
        var p = TestProfiles.Load("laptop-optimus");
        p.Gpus[1] = Basic(GpuVendor.Unknown);
        var f = Missing(p);
        Assert.Equal([DriverAdvisor.OemSupport(p.Device)!.Url, Sources.WindowsOptionalUpdates], f.Links);
        Assert.Single(f.Evidence);
    }

    [Fact]
    public void MixedAdapters_KeepSeparateEvidenceButDoNotRepeatSources()
    {
        var p = new SystemProfile
        {
            Gpus = { Basic(GpuVendor.Nvidia), Basic(GpuVendor.Other), Basic(GpuVendor.Unknown) },
        };
        var f = Missing(p);
        Assert.Equal(3, f.Evidence.Count);
        Assert.Equal(2, f.Links.Count);
        Assert.Contains(Sources.NvidiaDrivers, f.Links);
        Assert.Contains(Sources.WindowsOptionalUpdates, f.Links);
    }
}
