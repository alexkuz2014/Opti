using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;

namespace Opti.Tests;

public sealed class MixedRamMetadataEvidenceTests
{
    private const string Id = "RAM_MIXED_MODULES";

    private static SystemProfile Pair() => new()
    {
        Memory =
        {
            TotalMb = 16000, AvailableMb = 10000,
            Modules =
            [
                new() { CapacityMb = 8192, RatedSpeed = 6000, ConfiguredSpeed = 4800, PartNumber = "ABC-42" },
                new() { CapacityMb = 8192, RatedSpeed = 6000, ConfiguredSpeed = 4800, PartNumber = "abc-42 " },
            ],
        },
    };

    private static Finding? Check(SystemProfile p)
    {
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains(Id));
        var finding = findings.SingleOrDefault(f => f.Id == Id);
        if (finding == null) return null;
        Assert.Equal(Severity.Advice, finding.Severity);
        Assert.False(finding.IsHardwareLimitation);
        Assert.Empty(finding.FixIds);
        Assert.Empty(finding.Links);
        Assert.Contains("Производительность → Память", Assert.Single(finding.ManualSteps));
        Assert.Contains("нельзя определить", finding.Explanation);
        string text = string.Join(" ", finding.Evidence.Concat(finding.ManualSteps).Append(finding.Title).Append(finding.Explanation));
        foreach (string term in new[] { "65535", "МГц", "XMP", "EXPO", "BIOS", "тайминг", "канал", "FPS", "комплект", "покупк" })
            Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
        var plan = new StrategyEngine(FixCatalog.All()).Build(p, findings, UserGoal.MaxFps);
        Assert.Contains(finding, plan.AdviceOnly);
        Assert.DoesNotContain(plan.Fixes, fix => fix.TriggeredBy.Contains(Id));
        return finding;
    }

    [Theory]
    [InlineData(65535, 4800)]
    [InlineData(0, 4800)]
    [InlineData(-1, 4800)]
    [InlineData(65536, 4800)]
    [InlineData(6000, 3200)]
    public void UnknownNominalOrOnlyConfiguredDifferenceIsNotAMixedSet(int rated, int configured)
    {
        var p = Pair();
        p.Memory.Modules[1].RatedSpeed = rated;
        p.Memory.Modules[1].ConfiguredSpeed = configured;
        Assert.Null(Check(p));
        p.Memory.Modules.Reverse();
        Assert.Null(Check(p));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData(" Unknown ")]
    [InlineData("Default String")]
    [InlineData("To Be Filled By O.E.M.")]
    [InlineData("N/A")]
    [InlineData("00000000")]
    [InlineData("???")]
    [InlineData("ABC\n99")]
    [InlineData(" abc-42 ")]
    public void APlaceholderOrEquivalentLabelIsNotASecondPartNumber(string? value)
    {
        var p = Pair();
        p.Memory.Modules[1].PartNumber = value;
        Assert.Null(Check(p));
    }

    [Fact]
    public void ValidDifferencesSurviveIncompleteRowsWithoutExposingRawLabels()
    {
        var p = Pair();
        p.Device.IsLaptop = true;
        var second = p.Memory.Modules[1];
        second.CapacityMb = 16384;
        second.RatedSpeed = 65535;
        Assert.Contains("8192, 16384", Assert.Single(Assert.IsType<Finding>(Check(p)).Evidence));
        second.CapacityMb = 8192;
        second.PartNumber = "Private-Part";
        var evidence = Assert.Single(Assert.IsType<Finding>(Check(p)).Evidence);
        Assert.Contains("PartNumber: 2", evidence);
        Assert.DoesNotContain("Private", evidence);
        second.CapacityMb = 0;
        Assert.Null(Check(p));
    }

    [Fact]
    public void TwoNominalValuesDoNotDetermineTheConfiguredSpeed()
    {
        var p = Pair();
        p.Memory.Modules[1].RatedSpeed = 5600;
        p.Memory.Modules.Add(new() { CapacityMb = 8192, RatedSpeed = 65535, ConfiguredSpeed = 65535 });
        var f = Assert.IsType<Finding>(Check(p));
        Assert.Collection(f.Evidence,
            e => Assert.Contains("Speed: 5600, 6000", e),
            e => Assert.Contains("ConfiguredClockSpeed: 4800", e));
        foreach (var module in p.Memory.Modules) module.ConfiguredSpeed = 0;
        Assert.Contains("Speed: 5600, 6000", Assert.Single(Assert.IsType<Finding>(Check(p)).Evidence));
    }
}
