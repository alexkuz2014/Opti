using Opti.Analysis.Detectors;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;
using Opti.Native;

namespace Opti.Tests;

public sealed class ThermalEvidenceTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public void HotAcpiZone_IsNotCpuThrottlingEvenWithLowCpuClock(bool? observed)
    {
        var p = TestProfiles.Load("laptop-optimus");
        p.Thermals = new ThermalInfo
        {
            Source = "ACPI thermal zone (приблизительно), nvidia-smi",
            CpuTempC = ThermalInfo.AcpiReviewC, GpuTempC = 66, ThrottleObserved = observed,
        };
        p.Cpu.PerformancePercent = 32;
        var findings = TestProfiles.Findings(p);
        Assert.DoesNotContain(findings, f => f.Id == "THERMAL_THROTTLE");
        var hot = Assert.Single(findings, f => f.Id == "THERMAL_HIGH_READING");
        Assert.Equal(Severity.Advice, hot.Severity);
        Assert.False(hot.IsHardwareLimitation);
        Assert.Contains(hot.Evidence, e => e.Contains("ACPI") && e.Contains("95"));
        Assert.DoesNotContain(hot.Evidence, e => e.Contains("CPU") || e.Contains("32 %"));
        Assert.Contains(hot.ManualSteps, s => s.Contains("ноутбук", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(hot.FixIds);
        var plan = new StrategyEngine(FixCatalog.All()).Build(p, findings, UserGoal.MaxFps);
        Assert.Contains(hot, plan.AdviceOnly);
        Assert.DoesNotContain(plan.Fixes, f => f.TriggeredBy.Contains(hot.Id));
    }

    [Theory]
    [InlineData("Not Active, Not Active", false)]
    [InlineData("Not Active, Active", true)]
    [InlineData("Active, Not Active", true)]
    public void LegacyFirstGpuTemperatureAndFlagHaveNoMatchingAdapterIdentity(string flags, bool observed)
    {
        Assert.Equal(observed,ToolParsers.ParseNvidiaThrottleActive(flags));
        var p = new SystemProfile
        {
            Thermals = { GpuTempC = 99, Source = "nvidia-smi", ThrottleObserved = observed },
        };
        Assert.DoesNotContain(TestProfiles.Findings(p), f => f.Id.StartsWith("THERMAL_"));
    }

    [Fact]
    public void AcpiConversionPreservesDistinctZoneAndUnknownComponentReadings()
    {
        var t = ThermalInfo.FromAcpiDeciKelvin([null,0,2900,3682,10000]);
        Assert.Equal(95.05,t.WarmestAcpiZoneC!.Value,precision:2);
        Assert.Equal(t.WarmestAcpiZoneC,t.ReportedAcpiZoneC());
        Assert.Null(t.CpuTempC);Assert.Null(t.GpuTempC);Assert.Null(t.ThrottleObserved);
        var p = new SystemProfile { Thermals = t };
        var f = Assert.Single(TestProfiles.Findings(p), f => f.Id == "THERMAL_HIGH_READING");
        Assert.Equal(Severity.Advice,f.Severity);Assert.False(f.IsHardwareLimitation);
        Assert.Null(ThermalInfo.FromAcpiDeciKelvin(Enumerable.Repeat<long?>(3682,65)).ReportedAcpiZoneC());
        Assert.Null(ThermalInfo.FromAcpiDeciKelvin([null,0,10000]).ReportedAcpiZoneC());
    }

    [Fact]
    public void LegacyZoneMigrationRequiresExactSourceAndRejectsConflictingNewValue()
    {
        var t = new ThermalInfo { Source = "ACPI thermal zone (приблизительно), nvidia-smi", CpuTempC = 97 };
        Assert.Equal(97,t.ReportedAcpiZoneC());
        t.WarmestAcpiZoneC = 80;Assert.Null(t.ReportedAcpiZoneC());
        t.WarmestAcpiZoneC = double.NaN;Assert.Null(t.ReportedAcpiZoneC());
        t.WarmestAcpiZoneC = null;t.Source = "unverified ACPI thermal zone";Assert.Null(t.ReportedAcpiZoneC());
    }

    [Fact]
    public void LiveThermalCollectorCannotLaunchLegacyVendorHelperOrTreatZoneAsCpu()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName,"Directory.Build.props"))) root=root.Parent;
        Assert.NotNull(root);
        var source=File.ReadAllText(Path.Combine(root.FullName,"src/Opti.Analysis/Collectors/SystemCollectors.cs"));
        var collector=source.Split("public sealed class ThermalCollector",StringSplitOptions.None)[1]
            .Split("public sealed partial class PowerCollector",StringSplitOptions.None)[0];
        Assert.Contains("MSAcpi_ThermalZoneTemperature",collector);
        Assert.Contains("FromAcpiDeciKelvin",collector);
        Assert.DoesNotContain("ProcessRunner",collector);
        Assert.DoesNotContain("CpuTempC =",collector);
        Assert.DoesNotContain("GpuTempC =",collector);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(94.9, 86.9)]
    [InlineData(double.NaN, double.PositiveInfinity)]
    [InlineData(0d, 255d)]
    public void MissingInvalidOrBelowThresholdReadings_AreNotEvidence(double? cpu, double? gpu)
    {
        var p = new SystemProfile { Thermals = { CpuTempC = cpu, GpuTempC = gpu }, Cpu = { PerformancePercent = 20 } };
        Assert.DoesNotContain(TestProfiles.Findings(p), f => f.Id.StartsWith("THERMAL_"));
        Assert.Empty(p.CollectorErrors);
    }

    [Fact]
    public void LegacyFlagWithoutVerifiedComponentIsNotThermalEventProof()
    {
        var p = new SystemProfile { Thermals = { ThrottleObserved = true, CpuTempC = double.NaN, GpuTempC = -1 } };
        Assert.DoesNotContain(TestProfiles.Findings(p), f => f.Id.StartsWith("THERMAL_"));
    }
}
