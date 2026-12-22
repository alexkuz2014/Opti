using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class ActiveSchemeGuardTests
{
    private const string Balanced = "381b4222-f694-41f0-9685-ff5bb260df2e";

    private sealed class Fixture : IStateBackend
    {
        public readonly SystemProfile Profile;
        public readonly PowerSchemePerfFix Fix = new();
        public readonly InMemoryBackend Power;
        public readonly InMemoryChangeJournal Journal = new();
        public readonly BackendRegistry Backends;
        public StateValue? SelectedAfterCheck;
        public int ActiveReads;

        public Fixture(string profile = "desktop-rtx")
        {
            Profile = TestProfiles.Load(profile);
            ProfileSeeder.CreateEmulation(Profile, out var map);
            Power = map[ChangeType.PowerSetting];
            Backends = new BackendRegistry([this]);
        }

        public ChangeType Type => ChangeType.PowerSetting;
        public StateValue Read(string target)
        {
            var value = Power.Read(target);
            if (target == Targets.ActiveScheme && ++ActiveReads == 1 && SelectedAfterCheck is { } choice)
                Power.Seed(target, choice);
            return value;
        }

        public void Write(string target, StateValue value) => Power.Write(target, value);
        public ApplyReport Apply(bool tune = false) => new ApplyService(Backends, Journal, null)
            .Apply(Profile, tune ? [Fix, new PowerAcTuningFix()] : [Fix], UserGoal.MaxFps);

        public void Refused(bool tune = false)
        {
            var report = Apply(tune);
            Assert.Empty(Power.Writes);
            Assert.Empty(Journal.GetAll());
            Assert.Equal(tune ? 2 : 1, report.Results.Count);
            Assert.All(report.Results, result => Assert.Equal(FixOutcome.Failed, result.Outcome));
        }
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("unavailable")]
    [InlineData("different-source")]
    [InlineData("duplicate")]
    [InlineData("invalid")]
    [InlineData("zero")]
    public void ContradictoryInventoryNeverAuthorizesSwitchOrCreation(string reason)
    {
        var f = new Fixture();
        var power = f.Profile.Power;
        switch (reason)
        {
            case "empty": power.AvailableSchemeGuids.Clear(); break;
            case "unavailable": power.AvailableSchemeGuids = null!; break;
            case "different-source": power.AvailableSchemeGuids.Remove(power.ActiveSchemeGuid!); break;
            case "duplicate": power.AvailableSchemeGuids.Add(PowerGuids.HighPerformance.ToUpperInvariant()); break;
            case "invalid": power.AvailableSchemeGuids.Add("unknown"); break;
            case "zero": power.AvailableSchemeGuids.Add(Guid.Empty.ToString()); break;
        }

        f.Refused();
        Assert.False(f.Fix.IsApplicable(f.Profile));
        var plan = new StrategyEngine(FixCatalog.All()).Build(f.Profile, TestProfiles.Findings(f.Profile), UserGoal.MaxFps);
        Assert.DoesNotContain(plan.Fixes, item => item.Fix.Id == FixIds.PowerSchemePerf);
    }

    [Fact]
    public void ChangedSourceAtJournalReadCannotBecomeOurSwitchOrAuthorizeTuning()
    {
        foreach (var choice in new[] { StateValue.Str(Balanced), StateValue.Str(PowerGuids.HighPerformance),
                     StateValue.Missing, StateValue.DWord(0) })
        {
            var f = new Fixture { SelectedAfterCheck = choice };
            var limit = Targets.PowerAc(PowerGuids.HighPerformance, PowerGuids.SubProcessor, PowerGuids.ProcThrottleMax);
            f.Power.Seed(limit, StateValue.Str("75"));

            f.Refused(tune: true);

            Assert.Equal(choice, f.Power.Read(Targets.ActiveScheme));
            Assert.Equal(StateValue.Str("75"), f.Power.Read(limit));
        }
    }

    [Fact]
    public void BalancedOnlyFallbackDoesNotOverrideANewerSelection()
    {
        var manual = StateValue.Str(PowerGuids.HighPerformance);
        var f = new Fixture("gta-majestic-pc") { SelectedAfterCheck = manual };
        f.Refused();
        Assert.Equal(manual, f.Power.Read(Targets.ActiveScheme));
    }

    [Theory]
    [InlineData("desktop-rtx", PowerGuids.HighPerformance)]
    [InlineData("gta-majestic-pc", PowerGuids.UltimatePerformance)]
    public void CoherentInventoryRetainsExactLiveBaselineForRollback(string profile, string destination)
    {
        var f = new Fixture(profile);
        var before = StateValue.Str(f.Profile.Power.ActiveSchemeGuid!.ToUpperInvariant());
        f.Power.Seed(Targets.ActiveScheme, before);
        Assert.True(f.Fix.IsApplicable(f.Profile));

        var report = f.Apply();

        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        Assert.Equal((Targets.ActiveScheme, StateValue.Str(destination)), Assert.Single(f.Power.Writes));
        var entry = Assert.Single(f.Journal.GetAll());
        Assert.Equal(before, entry.Before);
        Assert.Equal(before, entry.Previous);
        var rollback = new RollbackService(f.Backends, f.Journal).RollbackSession(report.SessionId);
        Assert.Empty(rollback.Errors);
        Assert.Equal(Targets.ActiveScheme, Assert.Single(rollback.Restored).Target);
        Assert.Equal(before, f.Power.Read(Targets.ActiveScheme));
    }
}
