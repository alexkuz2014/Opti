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
            CpuTempC = ThermalThrottleDetector.CpuHotC, GpuTempC = 66, ThrottleObserved = observed,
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
    public void SameGpuTemperature_OnlyExplicitThermalEventConfirmsThrottling(string flags, bool observed)
    {
        var p = new SystemProfile
        {
            Thermals =
            {
                GpuTempC = ThermalThrottleDetector.GpuHotC, Source = "nvidia-smi",
                ThrottleObserved = ToolParsers.ParseNvidiaThrottleActive(flags) ? true : null,
            },
        };
        var f = Assert.Single(TestProfiles.Findings(p), f => f.Id.StartsWith("THERMAL_"));
        Assert.Equal(observed ? "THERMAL_THROTTLE" : "THERMAL_HIGH_READING", f.Id);
        Assert.Equal(observed ? Severity.Critical : Severity.Advice, f.Severity);
        Assert.Equal(observed, f.IsHardwareLimitation);
        Assert.Contains(f.Evidence, e => e.Contains("GPU") && e.Contains("87"));
        if (observed) Assert.Contains(f.Evidence, e => e.Contains("nvidia-smi"));
        Assert.DoesNotContain(f.ManualSteps, s => s.Contains("ноутбук", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(f.FixIds);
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
    public void ExplicitEventWithoutReliableTemperature_StaysActionableWithoutGuessingTheComponent()
    {
        var p = new SystemProfile { Thermals = { ThrottleObserved = true, CpuTempC = double.NaN, GpuTempC = -1 } };
        var f = Assert.Single(TestProfiles.Findings(p), f => f.Id == "THERMAL_THROTTLE");
        Assert.Equal(Severity.Critical, f.Severity);
        var evidence = Assert.Single(f.Evidence);
        Assert.DoesNotContain("CPU", evidence);
        Assert.DoesNotContain("GPU", evidence);
        Assert.DoesNotContain("°C", evidence);
        Assert.NotEmpty(f.ManualSteps);
    }
}
