using Opti.Analysis;
using Opti.Analysis.Detectors;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;

namespace Opti.Tests;

public sealed class PowerPlanSettingEvidenceTests
{
    private const string Id = "POWER_BATTERY_PLAN";

    private static SystemProfile Desktop(int? max = 100, int? parking = 100) => new()
    {
        Power = new PowerInfo
        {
            OnAcPower = true, ActiveSchemeGuid = PowerSchemes.Balanced,
            AvailableSchemeGuids = [PowerSchemes.Balanced, PowerSchemes.HighPerformance],
            AcMaxProcessorState = max, AcCoreParkingMinCores = parking,
        },
    };

    private static Finding? Check(SystemProfile p)
    {
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains(Id));
        return findings.SingleOrDefault(f => f.Id == Id);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(99)]
    public void ParkingMinimumIsOnlyASetting_EvenWhenPerformanceSchemesAreAvailable(int parking)
    {
        var p = Desktop(parking: parking);
        var f = Assert.IsType<Finding>(Check(p));
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Empty(f.FixIds);
        var line = Assert.Single(f.Evidence);
        Assert.Contains("заданный минимум", line);
        Assert.Contains($"{parking} %", line);
        Assert.Contains("нельзя определить", f.Explanation);
        Assert.DoesNotContain("провалы кадров", f.Explanation);
        var plan = new StrategyEngine(FixCatalog.All()).Build(p, [f], UserGoal.MaxFps);
        Assert.Contains(f, plan.AdviceOnly);
        Assert.Empty(plan.Fixes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(100)]
    [InlineData(101)]
    [InlineData(int.MaxValue)]
    public void MissingPlaceholderOrUnrestrictedMaximumCannotAuthorizeChanges(int? max)
    {
        Assert.Null(Check(Desktop(max)));
        Assert.Empty(Assert.IsType<Finding>(Check(Desktop(max, parking: 10))).FixIds);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(101)]
    public void MissingOrInvalidParkingMinimumIsNotAnObservation(int? parking) =>
        Assert.Null(Check(Desktop(parking: parking)));

    [Theory]
    [InlineData(1)]
    [InlineData(70)]
    [InlineData(99)]
    public void ConfiguredMaximumIsReportedAsAPercentage_NotActualClockSpeed(int max)
    {
        var f = Assert.IsType<Finding>(Check(Desktop(max)));
        Assert.Contains($"состояние процессора от сети: {max} %", Assert.Single(f.Evidence));
        Assert.Contains("нельзя определить текущую частоту", f.Explanation);
        Assert.Equal(new[] { FixIds.PowerSchemePerf, FixIds.PowerAcTuning }, f.FixIds);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public void WithoutConfirmedAcEvenExplicitPowerSaverIsNotAnAcFinding(bool? ac)
    {
        var p = Desktop(70, 10);
        p.Power.ActiveSchemeGuid = PowerSchemes.PowerSaver;
        p.Power.PowerModeOverlay = "BetterBattery";
        p.Power.OnAcPower = ac;
        Assert.Null(Check(p));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("unknown")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void WithoutAnActiveSchemeAnOverlayCanBeObservedButCannotTriggerChanges(string? guid)
    {
        var p = Desktop(70, 10);
        p.Power.ActiveSchemeGuid = guid;
        p.Device.IsLaptop = true;
        Assert.Null(Check(p));
        p.Power.PowerModeOverlay = "BetterBattery";
        var f = Assert.IsType<Finding>(Check(p));
        Assert.Single(f.Evidence);
        Assert.Empty(f.FixIds);
    }

    [Fact]
    public void ExplicitSaverAndLaptopOverlayRetainTheirSeparateScope()
    {
        var desktop = Desktop();
        desktop.Power.ActiveSchemeGuid = PowerSchemes.PowerSaver;
        var saver = Assert.IsType<Finding>(Check(desktop));
        Assert.Contains("Активная схема", Assert.Single(saver.Evidence));
        Assert.Contains(FixIds.PowerSchemePerf, saver.FixIds);
        var laptop = TestProfiles.Load("laptop-optimus");
        var f = Assert.IsType<Finding>(Check(laptop));
        Assert.Contains("Режим питания Windows", Assert.Single(f.Evidence));
        Assert.Contains("Power Throttling", f.Explanation);
        Assert.Contains("батаре", f.Explanation);
        Assert.Contains(FixIds.PowerThrottlingOff, f.FixIds);
        laptop.Power.PowerModeOverlay = "Balanced";
        Assert.Null(Check(laptop));
    }
}
