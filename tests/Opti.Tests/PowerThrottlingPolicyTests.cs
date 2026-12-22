using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class PowerThrottlingPolicyTests
{
    private static readonly string Target = Targets.Reg(PowerThrottlingOffFix.Key, "PowerThrottlingOff");
    private static readonly StateValue Off = StateValue.DWord(1);

    private sealed class Fixture : IStateBackend
    {
        public readonly SystemProfile Profile = TestProfiles.Load("laptop-optimus");
        public readonly PowerThrottlingOffFix Fix = new();
        public readonly InMemoryBackend Registry = new(ChangeType.Registry);
        public readonly InMemoryChangeJournal Journal = new();
        public readonly BackendRegistry Backends;
        public bool Unreadable;
        public bool Unverified;
        public StateValue? AfterRead;

        public Fixture() => Backends = new BackendRegistry([this]);
        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target)
        {
            if (Unreadable) throw new UnauthorizedAccessException();
            var current = Registry.Read(target);
            if (AfterRead is { } next)
            {
                AfterRead = null;
                Registry.Seed(target, next);
            }
            return current;
        }
        public void Write(string target, StateValue value) => Registry.Write(target, value);
        public bool IsCurrent(string target, StateValue value) => !Unverified && Registry.Read(target) == value;

        public ApplyReport Apply() => new ApplyService(Backends, Journal, null).Apply(Profile, [Fix], UserGoal.MaxFps);
        public void NoWrite(FixOutcome expected)
        {
            var report = Apply();
            Assert.Empty(Registry.Writes);
            Assert.Empty(Journal.GetAll());
            Assert.False(report.RebootRequired);
            Assert.Equal(expected, Assert.Single(report.Results).Outcome);
        }
    }

    [Fact]
    public void GlobalPolicy_IsOptionalAndWarnsAboutBatteryInFindingsAndConfirmationTitle()
    {
        var f = new Fixture();
        var findings = TestProfiles.Findings(f.Profile);
        var finding = Assert.Single(findings, x => x.Id == "POWER_BATTERY_PLAN");
        Assert.Contains("Power Throttling", finding.Explanation);
        Assert.Contains("батаре", finding.Explanation);
        Assert.DoesNotContain("режим батареи не трогается", finding.Explanation);
        var plan = new StrategyEngine(FixCatalog.All()).Build(f.Profile, findings, UserGoal.MaxFps);
        var item = Assert.Single(plan.Fixes, x => x.Fix.Id == f.Fix.Id);
        Assert.Contains("батаре", item.Fix.Title);
        Assert.Equal(RiskLevel.Moderate, item.Fix.Risk);
        Assert.True(AutoFixPolicy.IsCandidate(item));
        item.Selected = true;
        Assert.False(AutoFixPolicy.IsUnattended(item));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public void UnknownOrBatterySupply_RejectsStalePlanAndDirectCall(bool? ac)
    {
        var f = new Fixture();
        var findings = TestProfiles.Findings(f.Profile);
        f.Profile.Power.OnAcPower = ac;
        Assert.False(f.Fix.IsApplicable(f.Profile));
        var plan = new StrategyEngine(FixCatalog.All()).Build(f.Profile, findings, UserGoal.MaxFps);
        Assert.DoesNotContain(plan.Fixes, x => x.Fix.Id == f.Fix.Id);
        f.NoWrite(FixOutcome.Failed);
    }

    [Fact]
    public void ExplicitOrUnexpectedPolicy_IsNeverReplaced()
    {
        foreach (var state in new[] { StateValue.DWord(0), StateValue.DWord(2), StateValue.Str("0"),
                     StateValue.Str("1"), new StateValue(false, "DWord", "0") })
        {
            var f = new Fixture();
            f.Profile.Power.PowerThrottlingDisabledGlobally = false;
            f.Registry.Seed(Target, state);
            f.NoWrite(FixOutcome.Failed);
            Assert.Equal(state, f.Registry.Read(Target));
        }
    }

    [Fact]
    public void UnreadableIsNotAbsence() => new Fixture { Unreadable = true }.NoWrite(FixOutcome.Failed);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void NewPreferenceAtJournalRead_IsPreservedAndNotClaimed(int value)
    {
        var external = StateValue.DWord((uint)value);
        var f = new Fixture { AfterRead = external };
        f.NoWrite(FixOutcome.Failed);
        Assert.Equal(external, f.Registry.Read(Target));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AlreadyOffAtAnalysisOrApply_IsNeutral(bool atAnalysis)
    {
        var f = new Fixture();
        if (atAnalysis) f.Profile.Power.PowerThrottlingDisabledGlobally = true;
        else f.Registry.Seed(Target, Off);
        f.NoWrite(FixOutcome.NothingToChange);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConfirmedAbsence_IsRestoredUnlessUserChangedItLater(bool drift)
    {
        var f = new Fixture();
        var report = f.Apply();
        Assert.True(report.RebootRequired);
        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        Assert.Equal(Target, Assert.Single(f.Registry.Writes).Target);
        var receipt = Assert.Single(f.Journal.GetAll());
        Assert.Equal(StateValue.Missing, receipt.Before);
        Assert.Equal(StateValue.Missing, receipt.Previous);
        Assert.Equal(Off, receipt.After);

        if (drift) f.Registry.Seed(Target, StateValue.DWord(0));
        var rollback = new RollbackService(f.Backends, f.Journal).RollbackSession(report.SessionId);
        Assert.Empty(rollback.Errors);
        Assert.Equal(drift ? 0 : 1, rollback.Restored.Count);
        Assert.Equal(drift ? 1 : 0, rollback.SkippedChangedExternally.Count);
        Assert.Equal(drift ? StateValue.DWord(0) : StateValue.Missing, f.Registry.Read(Target));
    }

    [Fact]
    public void UnverifiedWrite_IsNotCountedAsApplied()
    {
        var f = new Fixture { Unverified = true };
        var result = Assert.Single(f.Apply().Results);
        Assert.Equal(FixOutcome.Unverified, result.Outcome);
        Assert.Equal(Target, Assert.Single(result.Unverified).Target);
    }
}
