using Opti.Analysis;
using Opti.Core.Drivers;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;

namespace Opti.Tests;

public sealed class LaptopSupplyEvidenceTests
{
    [Theory]
    [InlineData(true, true, false, null)]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, true, false)]
    public void ChargeLevelOrPowerMode_DoesNotProveBatteryOperation(bool laptop, bool battery, bool vm, bool? onAc)
    {
        var p = new SystemProfile
        {
            Device = { IsLaptop = laptop, HasBattery = battery, IsVirtualMachine = vm },
            Power = { BatteryPercent = 80, PowerModeOverlay = "BetterBattery", OnAcPower = onAc },
        };
        Assert.DoesNotContain(SystemAnalyzer.FromProfile(p).Findings, f => f.Id == "POWER_ON_BATTERY");
        Assert.Empty(p.CollectorErrors);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(101)]
    [InlineData(255)]
    public void UnknownCharge_DoesNotOverrideKnownSourceOrInventAPercentage(int? charge)
    {
        var p = TestProfiles.Load("laptop-igpu");
        p.Power.BatteryPercent = charge;
        var advice = Assert.Single(SystemAnalyzer.FromProfile(p).Findings, f => f.Id == "POWER_ON_BATTERY");
        var reading = Assert.Single(advice.Evidence);
        Assert.Contains("Windows", reading);
        Assert.DoesNotContain("%", reading);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(64)]
    [InlineData(100)]
    public void ConfirmedBatterySupply_OffersDirectPowerCheckWithoutDiagnosingThrottling(int charge)
    {
        var p = TestProfiles.Load("laptop-optimus");
        p.Power.OnAcPower = false;
        p.Power.BatteryPercent = charge;
        p.Device.Manufacturer = "Acer";
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        var f = Assert.Single(findings, item => item.Id == "POWER_ON_BATTERY");
        Assert.Contains($"Заряд батареи: {charge} %", f.Evidence);
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Contains("нельзя определить", f.Explanation);
        Assert.Contains("хаб", f.ManualSteps[0]);
        Assert.Contains("повторите анализ", f.ManualSteps[1]);
        Assert.Equal(DriverAdvisor.OemSupport(p.Device)!.Url, Assert.Single(f.Links));
        Assert.Empty(f.FixIds);
        var plan = new StrategyEngine(FixCatalog.All()).Build(p, findings, UserGoal.MaxFps);
        Assert.Contains(f, plan.AdviceOnly);
        Assert.DoesNotContain(plan.Fixes, fix => fix.Fix.Id is FixIds.PowerAcTuning
            or FixIds.PowerSchemePerf or FixIds.PowerThrottlingOff);
    }
}
