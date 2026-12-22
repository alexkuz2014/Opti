using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class BatteryRatioEvidenceTests
{
    private const string Id = "BATTERY_WORN";

    private static SystemProfile Laptop(int? ratio) => new()
    {
        Device = { IsLaptop = true, HasBattery = true },
        Power = { BatteryHealthPercent = ratio, BatteryPercent = 0 },
    };

    private static Finding? Check(SystemProfile p)
    {
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains(Id));
        return findings.SingleOrDefault(f => f.Id == Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(int.MinValue)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(60)]
    [InlineData(100)]
    [InlineData(101)]
    [InlineData(255)]
    [InlineData(int.MaxValue)]
    public void EmptyChargeDoesNotTurnMissingInvalidOrHigherCapacityIntoWear(int? ratio)
    {
        var p = Laptop(ratio);
        p.Power.OnAcPower = false;
        Assert.Null(Check(p));
        Assert.Equal(0, p.Power.BatteryPercent);
        Assert.Equal(ratio, p.Power.BatteryHealthPercent);
    }

    [Theory]
    [InlineData(1, Severity.Important)]
    [InlineData(39, Severity.Important)]
    [InlineData(40, Severity.Advice)]
    [InlineData(59, Severity.Advice)]
    public void LowPositiveRatioKeepsExistingBandsAndOnlyReportsFullVersusDesign(int ratio, Severity severity)
    {
        var p = Laptop(ratio);
        var f = Assert.IsType<Finding>(Check(p));
        Assert.Equal(severity, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Empty(f.FixIds);
        Assert.Contains($"около {ratio} % от проектной", Assert.Single(f.Evidence));
        Assert.Contains("не текущий заряд", f.Explanation);
        Assert.Contains("нельзя определить, заряжается ли батарея", f.Explanation);
        Assert.StartsWith("Если", Assert.Single(f.ManualSteps));
        var text = string.Join(" ", f.Evidence.Concat(f.ManualSteps).Append(f.Title).Append(f.Explanation));
        foreach (var word in new[] { "изношена", "взду", "выключаться", "замените", "играйте", "не влияет" })
            Assert.DoesNotContain(word, text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true, 100)]
    [InlineData(false, 3)]
    [InlineData(null, null)]
    [InlineData(true, 255)]
    public void ChargeAndPowerSourceDoNotChangeCapacityEvidence(bool? ac, int? charge)
    {
        var p = Laptop(44);
        var reference = Assert.IsType<Finding>(Check(p));
        p.Power.OnAcPower = ac;
        p.Power.BatteryPercent = charge;
        var actual = Assert.IsType<Finding>(Check(p));
        Assert.Equal(reference.Evidence, actual.Evidence);
        Assert.Equal(reference.Explanation, actual.Explanation);
        Assert.Equal(reference.ManualSteps, actual.ManualSteps);
        Assert.Equal(ac, p.Power.OnAcPower);
        Assert.Equal(charge, p.Power.BatteryPercent);
    }

    [Fact]
    public void DesktopAndVirtualLaptopStayOutOfScope()
    {
        var p = Laptop(35);
        p.Device.IsLaptop = false;
        Assert.Null(Check(p));
        p.Device.IsLaptop = true;
        p.Device.IsVirtualMachine = true;
        Assert.Null(Check(p));
    }
}
