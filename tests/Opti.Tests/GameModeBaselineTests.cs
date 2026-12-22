using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class GameModeBaselineTests
{
    private const string Target = @"HKCU\Software\Microsoft\GameBar|AutoGameModeEnabled";
    private static readonly StateValue Off = StateValue.DWord(0);
    private static readonly StateValue On = StateValue.DWord(1);

    private sealed class Fixture : IStateBackend
    {
        public readonly SystemProfile Profile = new() { Graphics = { GameModeEnabled = false } };
        public readonly GameModeOnFix Fix = new();
        public readonly InMemoryBackend Registry = new(ChangeType.Registry);
        public readonly InMemoryChangeJournal Journal = new();
        public readonly BackendRegistry Backends;
        public StateValue? ChangeAfterRead;
        public int FailRead, Reads;

        public Fixture()
        {
            Backends = new BackendRegistry([this]);
            Registry.Seed(Target, Off);
        }

        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target)
        {
            if (++Reads == FailRead) throw new UnauthorizedAccessException();
            var value = Registry.Read(target);
            if (ChangeAfterRead is { } external)
            {
                Registry.Seed(target, external);
                ChangeAfterRead = null;
            }
            return value;
        }

        public void Write(string target, StateValue value) => Registry.Write(target, value);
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
    [InlineData(null, FixOutcome.Failed)]
    [InlineData(true, FixOutcome.NothingToChange)]
    public void OnlyAnalyzedOffCanChangeALivePreference(bool? enabled, FixOutcome outcome)
    {
        var f = new Fixture();
        f.Profile.Graphics.GameModeEnabled = enabled;
        f.NoWrite(outcome);
        Assert.False(f.Fix.IsApplicable(f.Profile));
        Assert.Equal(enabled == true, f.Fix.IsAlreadyApplied(f.Profile));
        Assert.Equal(Off, f.Registry.Read(Target));
    }

    [Fact]
    public void MissingOrOpaqueValueIsNotAConfirmedOffSwitch()
    {
        foreach (var live in new[] { StateValue.Missing, StateValue.DWord(2), StateValue.Str("0"), StateValue.Str("1"),
                     new StateValue(true, "QWord", "0"), new StateValue(true, "DWord", null) })
        {
            var f = new Fixture();
            f.Registry.Seed(Target, live);
            f.NoWrite(FixOutcome.Failed);
            Assert.Equal(live, f.Registry.Read(Target));
        }
    }

    [Fact]
    public void AlreadyEnabledByUserDoesNotCreateOwnership()
    {
        var f = new Fixture();
        f.Registry.Seed(Target, On);
        f.NoWrite(FixOutcome.NothingToChange);
        Assert.Equal(On, f.Registry.Read(Target));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void UnreadableAtPreflightOrJournalReadStopsBeforeWriting(int failingRead) =>
        new Fixture { FailRead = failingRead }.NoWrite(FixOutcome.Failed);

    [Fact]
    public void PreferenceChangedAfterPreflightStaysUntouched()
    {
        foreach (var choice in new[] { StateValue.Missing, On, StateValue.Str("0"), StateValue.DWord(2) })
        {
            var f = new Fixture { ChangeAfterRead = choice };
            f.NoWrite(FixOutcome.Failed);
            Assert.Equal(choice, f.Registry.Read(Target));
        }
    }

    [Fact]
    public void ConfirmedDisabled_OnlyOneVerifiedChangeAndExactUndo()
    {
        var f = new Fixture();
        Assert.True(f.Fix.IsApplicable(f.Profile));
        Assert.False(f.Fix.IsAlreadyApplied(f.Profile));
        var report = f.Apply();
        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        Assert.Equal(FixOutcome.NothingToChange, Assert.Single(f.Apply().Results).Outcome);
        Assert.Equal((Target, On), Assert.Single(f.Registry.Writes));
        var change = Assert.Single(f.Journal.GetAll());
        Assert.Equal(Off, change.Before);
        Assert.Equal(Off, change.Previous);
        var rollback = new RollbackService(f.Backends, f.Journal).RollbackSession(report.SessionId);
        Assert.Empty(rollback.Errors);
        Assert.Equal(Target, Assert.Single(rollback.Restored).Target);
        Assert.Equal(Off, f.Registry.Read(Target));
    }

    [Fact]
    public void FailedPostWriteReadDoesNotClaimSuccess()
    {
        var f = new Fixture { FailRead = 3 };
        var result = Assert.Single(f.Apply().Results);
        Assert.Equal(FixOutcome.Unverified, result.Outcome);
        Assert.Equal(Target, Assert.Single(result.Unverified).Target);
        Assert.Single(f.Registry.Writes);
        Assert.Single(f.Journal.GetAll());
    }
}
