using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class GameDvrHistorySafetyTests
{
    private const string Dvr = @"HKCU\System\GameConfigStore|GameDVR_Enabled";
    private const string Capture = @"HKCU\Software\Microsoft\Windows\CurrentVersion\GameDVR|AppCaptureEnabled";
    private const string History = @"HKCU\Software\Microsoft\Windows\CurrentVersion\GameDVR|HistoricalCaptureEnabled";
    private static readonly StateValue On = StateValue.DWord(1);
    private static readonly StateValue Off = StateValue.DWord(0);

    private sealed class Fixture : IStateBackend
    {
        public readonly GameDvrOffFix Fix = new();
        public readonly SystemProfile Profile = new() { Graphics = { GameDvrEnabled = true } };
        public readonly InMemoryChangeJournal Journal = new();
        public readonly InMemoryBackend Registry = new(ChangeType.Registry);
        public readonly BackendRegistry Backends;
        public bool Verify = true;
        public StateValue? ChangeAfterHistoryRead;

        public Fixture()
        {
            Backends = new BackendRegistry([this]);
            foreach (var target in new[] { Dvr, Capture, History }) Registry.Seed(target, On);
        }

        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target)
        {
            var value = Registry.Read(target);
            if (target == History && ChangeAfterHistoryRead is { } changed)
            {
                Registry.Seed(target, changed);
                ChangeAfterHistoryRead = null;
            }
            return value;
        }

        public void Write(string target, StateValue value) => Registry.Write(target, value);
        public bool IsCurrent(string target, StateValue value) => Verify && Registry.Read(target) == value;
        public ApplyReport Apply() => new ApplyService(Backends, Journal, null).Apply(Profile, [Fix], UserGoal.MaxFps);
        public void NoWrite(FixOutcome outcome)
        {
            var result = Assert.Single(Apply().Results);
            Assert.Empty(Registry.Writes);
            Assert.Empty(Journal.GetAll());
            Assert.Empty(result.Changes);
            Assert.Equal(outcome, result.Outcome);
        }
    }

    [Theory]
    [InlineData(UserGoal.Smoothness)]
    [InlineData(UserGoal.MaxFps)]
    [InlineData(UserGoal.Streaming)]
    public void RecordingIsOptional_EvenWithAnOldSelectedPlan(UserGoal goal)
    {
        var p = TestProfiles.Load("laptop-optimus");
        var plan = new StrategyEngine(FixCatalog.All()).Build(p, TestProfiles.Findings(p), goal);
        var choice = Assert.Single(plan.Fixes, item => item.Fix.Id == FixIds.GameDvrOff);
        Assert.True(AutoFixPolicy.IsCandidate(choice));
        Assert.False(AutoFixPolicy.IsUnattended(choice));
        choice.Selected = true;
        Assert.False(AutoFixPolicy.IsUnattended(choice));
    }

    [Theory]
    [InlineData(false, FixOutcome.NothingToChange)]
    [InlineData(null, FixOutcome.Failed)]
    public void OnlyAnalyzedEnabledCaptureIsEligible(bool? enabled, FixOutcome outcome)
    {
        var f = new Fixture();
        f.Profile.Graphics.GameDvrEnabled = enabled;
        f.NoWrite(outcome);
        Assert.False(f.Fix.IsApplicable(f.Profile));
        Assert.Equal(enabled == false, f.Fix.IsAlreadyApplied(f.Profile));
    }

    [Theory]
    [InlineData(Dvr)]
    [InlineData(Capture)]
    [InlineData(History)]
    public void DisabledOrUnknownLiveGate_NeverDisablesSiblingSettings(string target)
    {
        foreach (var state in new[] { Off, StateValue.Missing, StateValue.Str("1"), StateValue.DWord(2) })
        {
            var f = new Fixture();
            f.Registry.Seed(target, state);
            f.NoWrite(state == Off ? FixOutcome.NothingToChange : FixOutcome.Failed);
            Assert.Equal(state, f.Registry.Read(target));
        }
    }

    [Fact]
    public void PreferenceChangedAtJournalRead_DoesNotCreateOrReplaceHistory()
    {
        foreach (var state in new[] { StateValue.Missing, StateValue.Str("1"), StateValue.DWord(9), Off })
        {
            var f = new Fixture { ChangeAfterHistoryRead = state };
            f.NoWrite(FixOutcome.Failed);
            Assert.Equal(state, f.Registry.Read(History));
        }
    }

    [Fact]
    public void ExplicitApplyAndUndo_OnlyOwnTheHistorySwitch()
    {
        var f = new Fixture();

        var report = f.Apply();

        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        var change = Assert.Single(f.Journal.GetAll());
        Assert.Equal(History, change.Target);
        Assert.Equal(On, change.Before);
        Assert.Equal(On, change.Previous);
        Assert.Equal(Off, f.Registry.Read(History));
        Assert.Equal(On, f.Registry.Read(Dvr));
        Assert.Equal(On, f.Registry.Read(Capture));
        Assert.Equal(FixOutcome.NothingToChange, Assert.Single(f.Apply().Results).Outcome);
        Assert.Single(f.Registry.Writes);

        f.Registry.Seed(Capture, Off); // Более позднее решение пользователя не входит в откат.
        var restored = new RollbackService(f.Backends, f.Journal).RollbackSession(report.SessionId);
        Assert.Empty(restored.Errors);
        Assert.Equal(History, Assert.Single(restored.Restored).Target);
        Assert.Equal(On, f.Registry.Read(History));
        Assert.Equal(Off, f.Registry.Read(Capture));
        Assert.Equal(On, f.Registry.Read(Dvr));
        Assert.All(f.Registry.Writes, w => Assert.Equal(History, w.Target));
    }

    [Fact]
    public void UnverifiedHistory_IsNotReportedAsApplied()
    {
        var f = new Fixture { Verify = false };
        var result = Assert.Single(f.Apply().Results);
        Assert.Equal(FixOutcome.Unverified, result.Outcome);
        Assert.Equal(History, Assert.Single(result.Unverified).Target);
        Assert.Equal(History, Assert.Single(f.Registry.Writes).Target);
        Assert.Single(f.Journal.GetAll());
    }
}
