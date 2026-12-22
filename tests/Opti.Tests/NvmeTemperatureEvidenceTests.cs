using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;

namespace Opti.Tests;

public sealed class NvmeTemperatureEvidenceTests
{
    [Theory]
    [InlineData(null, 84)]
    [InlineData(0, 84)]
    [InlineData(-1, 84)]
    [InlineData(255, 84)]
    [InlineData(41, 84)]
    [InlineData(70, 84)]
    [InlineData(83, 84)]
    [InlineData(64, null)]
    public void OperatingLimitIsNotAPastPeak_AndDoesNotReplaceTheMeasurement(int? current, int? limit)
    {
        var p = new SystemProfile { Disks = { Nvme(current, limit) } };
        Assert.DoesNotContain(SystemAnalyzer.FromProfile(p).Findings, f => f.Id == "DISK_NVME_HOT");
        Assert.Empty(p.CollectorErrors);
    }

    [Theory]
    [InlineData(84, 84)]
    [InlineData(86, 84)]
    [InlineData(62, 60)]
    public void AtOrBeyondOperatingLimit_ReportsTheMeasuredDisk_NotThrottling(int current, int limit)
    {
        var p = new SystemProfile { Disks = { Nvme(41, 84, "C:"), Nvme(current, limit, "D:") } };
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        var f = Assert.Single(findings, x => x.Id == "DISK_NVME_HOT");
        var evidence = Assert.Single(f.Evidence);
        Assert.Contains("SSD (D:)", evidence);
        Assert.Contains($"при анализе {current} °C", evidence);
        Assert.Contains($"граница штатной работы по данным Windows — {limit} °C", evidence);
        Assert.DoesNotContain("за всё время", evidence);
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Contains("не подтверждает", f.Explanation);
        Assert.Contains("в простое", f.ManualSteps[0]);
        var plan = new StrategyEngine(FixCatalog.All()).Build(p, findings, UserGoal.MaxFps);
        Assert.Contains(f, plan.AdviceOnly);
        Assert.DoesNotContain(plan.Fixes, fix => fix.TriggeredBy.Contains(f.Id));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(255)]
    public void NoReliableOperatingLimit_LabelsTheFallbackAsAnOptiAdvisory(int? limit)
    {
        var p = new SystemProfile { Disks = { Nvme(65, limit) } };
        var f = Assert.Single(SystemAnalyzer.FromProfile(p).Findings, x => x.Id == "DISK_NVME_HOT");
        var evidence = Assert.Single(f.Evidence);
        Assert.Contains("предел неизвестен", evidence);
        Assert.Contains("ориентир Opti — 65 °C", evidence);
        Assert.DoesNotContain("по данным Windows", evidence);
        Assert.Empty(f.FixIds);
    }

    private static DiskInfo Nvme(int? current, int? limit, string letter = "C:") => new()
    {
        MediaType = DiskMediaType.Nvme,
        Model = "SSD",
        DriveLetters = { letter },
        TemperatureC = current,
        TemperatureMaxC = limit,
    };
}
