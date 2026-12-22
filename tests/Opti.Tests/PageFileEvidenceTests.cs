using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;

namespace Opti.Tests;

public sealed class PageFileEvidenceTests
{
    [Fact]
    public void MissingInvalidOrNonUniqueManagementFlag_IsUnknownNotDisabled()
    {
        object?[][] responses = [[], [null], [0], ["False"], [false, false], [false, true]];
        foreach (var flags in responses)
        {
            var p = new SystemProfile { Memory = { PageFileDisabled = true } };
            int reads = 0;
            PageFileEvidence.Collect(p, () => flags, () => ++reads > 0, () => ++reads > 0);
            Assert.Equal(0, reads);
            Assert.Null(p.Memory.PageFileDisabled);
            Assert.Contains("Файл подкачки", Assert.Single(p.CollectorErrors));
            AssertNotPlanned(p);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void IncompleteQueries_ClearStaleDisabledState_AndDoNotLeakDetails(int failed)
    {
        var p = TestProfiles.Load("laptop-optimus");
        p.Memory.PageFileDisabled = true;
        PageFileEvidence.Collect(p,
            () => failed == 0 ? throw new UnauthorizedAccessException("private") : [false],
            () => failed == 1 ? throw new TimeoutException("private") : false,
            () => failed == 2 ? throw new InvalidOperationException("private") : false);
        Assert.Null(p.Memory.PageFileDisabled);
        Assert.DoesNotContain("private", Assert.Single(p.CollectorErrors));
        AssertNotPlanned(p);
    }

    [Theory]
    [InlineData(true, false, false, 0)]
    [InlineData(false, true, false, 1)]
    [InlineData(false, false, true, 2)]
    public void AutomaticOrConfiguredOrInUse_IsNotDisabled(bool auto, bool configured, bool active, int expectedReads)
    {
        var p = new SystemProfile();
        int reads = 0;
        PageFileEvidence.Collect(p, () => [auto],
            () => { reads++; return configured; },
            () => { reads++; return active; });
        Assert.Equal(expectedReads, reads);
        Assert.False(p.Memory.PageFileDisabled);
        Assert.Empty(p.CollectorErrors);
        AssertNotPlanned(p);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 32768)]
    public void OnlyConfirmedAbsenceOffersExistingFix_WithoutClaimingPeakUsage(bool laptop, long totalMb)
    {
        var p = new SystemProfile
        {
            Device = { IsLaptop = laptop },
            Memory = { TotalMb = totalMb, AvailableMb = totalMb / 2 },
        };
        PageFileEvidence.Collect(p, () => [false], () => false, () => false);
        Assert.True(p.Memory.PageFileDisabled);
        Assert.Empty(p.CollectorErrors);
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        var f = Assert.Single(findings, f => f.Id == "PAGEFILE_DISABLED");
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.Equal(FixIds.PageFileAuto, Assert.Single(f.FixIds));
        Assert.Contains("не измеряет", f.Explanation);
        Assert.Contains("Выделено", f.ManualSteps[0]);
        var plan = new StrategyEngine(FixCatalog.All()).Build(p, findings, UserGoal.MaxFps);
        Assert.True(Assert.Single(plan.Fixes, fix => fix.Fix.Id == FixIds.PageFileAuto).Fix.RequiresReboot);
    }

    private static void AssertNotPlanned(SystemProfile p)
    {
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(findings, f => f.Id == "PAGEFILE_DISABLED");
        var plan = new StrategyEngine(FixCatalog.All()).Build(p, findings, UserGoal.MaxFps);
        Assert.DoesNotContain(plan.Fixes, fix => fix.Fix.Id == FixIds.PageFileAuto);
    }
}
