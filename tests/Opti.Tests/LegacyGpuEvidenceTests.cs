using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class LegacyGpuEvidenceTests
{
    [Theory]
    [InlineData(GpuVendor.Nvidia, "NVIDIA GeForce GTX 1080", Sources.NvidiaDrivers)]
    [InlineData(GpuVendor.Amd, "AMD Radeon RX 580", Sources.AmdDrivers)]
    [InlineData(GpuVendor.Intel, "Intel(R) UHD Graphics 630", Sources.IntelDsa)]
    public void MissingMetadata_IsNotEvidenceOfTheLatestOrAnOutdatedDriver(GpuVendor vendor, string model, string url)
    {
        var p = new SystemProfile
        {
            Gpus = { new GpuInfo { Vendor = vendor, Name = model, IsIntegrated = vendor == GpuVendor.Intel } },
        };
        var findings = TestProfiles.Findings(p);
        var legacy = Assert.Single(findings, f => f.Id == "GPU_LEGACY");
        Assert.Equal(Severity.Advice, legacy.Severity);
        Assert.Empty(legacy.FixIds);
        Assert.Equal(url, Assert.Single(legacy.Links));
        Assert.Contains("версия неизвестна", Assert.Single(legacy.Evidence));
        Assert.Contains("дата не подтверждена", legacy.Evidence[0]);
        Assert.DoesNotContain("обновлять его больше не нужно", legacy.Explanation);
        Assert.DoesNotContain(findings, f => f.Id == "DRIVER_OLD");
    }

    [Fact]
    public void FeatureDriverCutoff_DoesNotCertifyCurrentSecurityFixes()
    {
        var p = TestProfiles.Load("old-gaming-pc");
        var legacy = Assert.Single(TestProfiles.Findings(p), f => f.Id == "GPU_LEGACY");
        var evidence = Assert.Single(legacy.Evidence);
        Assert.Contains("32.0.15.8157", evidence);
        Assert.Contains("10.10.2025", evidence);
        Assert.Contains("нельзя подтвердить", legacy.Explanation);
        Assert.Equal(Sources.NvidiaDrivers, Assert.Single(legacy.Links));
    }

    [Fact]
    public void BasicDisplay_ReportsMissingManufacturerDriverInsteadOfAssessingItsVersion()
    {
        var p = TestProfiles.Load("old-gaming-pc");
        p.Gpus[0].UsingBasicDriver = true;
        var findings = TestProfiles.Findings(p);
        Assert.Contains(findings, f => f.Id == "GPU_DRIVER_MISSING");
        Assert.DoesNotContain(findings, f => f.Id == "GPU_LEGACY");
    }
}
