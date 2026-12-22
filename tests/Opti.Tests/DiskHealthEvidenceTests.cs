using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;

namespace Opti.Tests;

public sealed class DiskHealthEvidenceTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Unknown")]
    [InlineData(" Healthy ")]
    [InlineData("Unrecognized firmware status")]
    public void MissingOrUnrecognizedHealth_IsNotAFailure(string? status)
    {
        var p = new SystemProfile
        {
            Disks = { new DiskInfo { MediaType = DiskMediaType.Nvme, HealthStatus = status, WearPercent = 3 } },
        };
        Assert.DoesNotContain(SystemAnalyzer.FromProfile(p).Findings, f => f.Id is "DISK_HEALTH" or "DISK_WEAR_HIGH");
        Assert.Empty(p.CollectorErrors);
    }

    [Theory]
    [InlineData(" warning ", Severity.Important)]
    [InlineData("UNHEALTHY", Severity.Critical)]
    public void WindowsHealthWarning_IsIndependentOfWearAndNamesTheRightDisk(string status, Severity severity)
    {
        var p = new SystemProfile
        {
            Disks =
            {
                new DiskInfo { Model = "Same model", DriveLetter = "C:", MediaType = DiskMediaType.Nvme, HealthStatus = "Healthy" },
                new DiskInfo { Model = "Same model", DriveLetters = { "D:", "E:" }, HealthStatus = status,
                    Volumes = { new DiskVolume { Letter = "d:" } } },
            },
        };
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        var health = Assert.Single(findings, f => f.Id == "DISK_HEALTH");
        Assert.Equal(severity, health.Severity);
        Assert.True(health.IsHardwareLimitation);
        var evidence = Assert.Single(health.Evidence);
        Assert.Contains("Same model (D:, E:)", evidence);
        Assert.Contains("HealthStatus", evidence);
        Assert.DoesNotContain("C:", evidence);
        Assert.DoesNotContain("Wear", evidence);
        Assert.Contains("другом физическом", health.ManualSteps[0]);
        Assert.Empty(health.FixIds);
    }

    [Theory]
    [InlineData(DiskMediaType.Hdd, 100)]
    [InlineData(DiskMediaType.Usb, 95)]
    [InlineData(DiskMediaType.Unknown, 100)]
    [InlineData(DiskMediaType.Ssd, -1)]
    [InlineData(DiskMediaType.Nvme, 89)]
    [InlineData(DiskMediaType.Nvme, 256)]
    public void InapplicableOrImplausibleWear_IsNotAnSsdAlert(DiskMediaType media, int percent)
    {
        var p = new SystemProfile
        {
            Disks = { new DiskInfo { MediaType = media, WearPercent = percent, HealthStatus = "Healthy" } },
        };
        Assert.DoesNotContain(TestProfiles.Findings(p), f => f.Id is "DISK_HEALTH" or "DISK_WEAR_HIGH");
    }

    [Theory]
    [InlineData(DiskMediaType.Ssd, "Healthy", 90, Severity.Advice)]
    [InlineData(DiskMediaType.Nvme, null, 100, Severity.Important)]
    [InlineData(DiskMediaType.Nvme, "Unknown", 105, Severity.Important)]
    public void WearAlone_IsAnEstimateNotAFailure(DiskMediaType type, string? state, int percent, Severity severity)
    {
        var p = new SystemProfile
        {
            Disks = { new DiskInfo { MediaType = type, WearPercent = percent, HealthStatus = state, DriveLetter = "F:" } },
        };
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(findings, f => f.Id == "DISK_HEALTH");
        var wear = Assert.Single(findings, f => f.Id == "DISK_WEAR_HIGH");
        Assert.Equal(severity, wear.Severity);
        Assert.Contains($"Wear = {percent} %", Assert.Single(wear.Evidence));
        Assert.Contains("F:", wear.Evidence[0]);
        Assert.False(wear.IsHardwareLimitation);
        var plan = new StrategyEngine(FixCatalog.All()).Build(p, findings, UserGoal.MaxFps);
        Assert.Contains(wear, plan.AdviceOnly);
        Assert.DoesNotContain(plan.Fixes, f => f.TriggeredBy.Contains(wear.Id));
    }

    [Fact]
    public void FailureAndWearOnSeparateDevices_DoNotShareACriticalLabelOrDuplicateEvidence()
    {
        var p = new SystemProfile
        {
            Disks =
            {
                new DiskInfo { Model = "System", MediaType = DiskMediaType.Nvme, HealthStatus = "Unhealthy", WearPercent = 97 },
                new DiskInfo { Model = "Archive", MediaType = DiskMediaType.Ssd, HealthStatus = "Healthy", WearPercent = 92 },
            },
        };
        var findings = TestProfiles.Findings(p);
        var health = Assert.Single(findings, f => f.Id == "DISK_HEALTH");
        var wear = Assert.Single(findings, f => f.Id == "DISK_WEAR_HIGH");
        Assert.Equal(Severity.Critical, health.Severity);
        Assert.Equal(Severity.Advice, wear.Severity);
        Assert.StartsWith("System", Assert.Single(health.Evidence));
        Assert.Contains("97 %", health.Evidence[0]);
        Assert.StartsWith("Archive", Assert.Single(wear.Evidence));
        Assert.Contains("92 %", wear.Evidence[0]);
    }
}
