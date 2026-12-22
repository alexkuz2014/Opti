using Opti.Analysis;
using Opti.Core.Drivers;
using Opti.Core.Findings;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;

namespace Opti.Tests;

public sealed class RamSpeedEvidenceTests
{
    [Theory]
    [InlineData(3200, 2666)]
    [InlineData(2666, 3200)]
    public void MixedRatingsAtTheSlowerSpeed_AreNotASecondProblem(int first, int second)
    {
        var p = Desktop(first, second, 2666);
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.Contains(findings, f => f.Id == "RAM_MIXED_MODULES");
        Assert.DoesNotContain(findings, f => f.Id == "RAM_BELOW_RATED");
        Assert.Empty(p.CollectorErrors);
    }

    [Theory]
    [InlineData(0, 4800)]
    [InlineData(65535, 4800)]
    [InlineData(6000, 0)]
    [InlineData(6000, 65535)]
    [InlineData(6000, 4400)]
    [InlineData(6000, -1)]
    public void MissingExtendedOrInconsistentSecondReading_DoesNotCondemnFirst(int rated, int configured)
    {
        var p = Desktop(6000, rated, 4800);
        p.Memory.Modules[1].ConfiguredSpeed = configured;
        AssertNoSpeedAdvice(p);
    }

    [Theory]
    [InlineData(6000, 6000)]
    [InlineData(6000, 5700)]
    [InlineData(3200, 1600)]
    [InlineData(3200, 1596)]
    [InlineData(65535, 4800)]
    [InlineData(6000, 0)]
    public void MatchingUnknownOrHalfRateClock_DoesNotTrigger(int rated, int configured) =>
        AssertNoSpeedAdvice(Desktop(rated, rated, configured));

    [Fact]
    public void MissingPhysicalMemoryRecord_IsNotACompleteSet()
    {
        var p = Desktop(6000, 6000, 4800);
        p.Memory.Modules.RemoveAt(1);
        AssertNoSpeedAdvice(p);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void LaptopOrVirtualMachine_SkipsDesktopAdvice(bool laptop, bool vm)
    {
        var p = Desktop(6000, 6000, 4800);
        p.Device.IsLaptop = laptop;
        p.Device.IsVirtualMachine = vm;
        AssertNoSpeedAdvice(p);
    }

    [Fact]
    public void CompleteDesktopReadings_SuggestVerificationNotFirmwareChanges()
    {
        var p = TestProfiles.Load("desktop-rtx");
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        var f = Assert.Single(findings, item => item.Id == "RAM_BELOW_RATED");
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Equal(2, f.Evidence.Count);
        Assert.Contains(f.Evidence, line => line.Contains("DIMM_A2") && line.Contains("ConfiguredClockSpeed = 4800"));
        Assert.Contains(f.Evidence, line => line.Contains("DIMM_B2") && line.Contains("Speed = 6000"));
        Assert.Contains("Производительность → Память", f.ManualSteps[0]);
        Assert.Equal(DriverAdvisor.OemSupport(p.Device)!.Url, Assert.Single(f.Links));
        var text = string.Join(" ", f.ManualSteps.Prepend(f.Explanation));
        foreach (var claim in new[] { "XMP", "EXPO", "BIOS", "CMOS", "FPS" }) Assert.DoesNotContain(claim, text);
        var plan = new StrategyEngine(FixCatalog.All()).Build(p, findings, UserGoal.MaxFps);
        Assert.Contains(f, plan.AdviceOnly);
        Assert.DoesNotContain(plan.Fixes, fix => fix.TriggeredBy.Contains(f.Id));
    }

    private static void AssertNoSpeedAdvice(SystemProfile p)
    {
        Assert.DoesNotContain(SystemAnalyzer.FromProfile(p).Findings, f => f.Id == "RAM_BELOW_RATED");
        Assert.Empty(p.CollectorErrors);
    }

    private static SystemProfile Desktop(int first, int second, int configured) => new()
    {
        Memory =
        {
            TotalMb = 16000, AvailableMb = 10000,
            Modules =
            {
                new MemoryModule { CapacityMb = 8192, RatedSpeed = first, ConfiguredSpeed = configured, Slot = "DIMM_A2" },
                new MemoryModule { CapacityMb = 8192, RatedSpeed = second, ConfiguredSpeed = configured, Slot = "DIMM_B2" },
            },
        },
    };
}
