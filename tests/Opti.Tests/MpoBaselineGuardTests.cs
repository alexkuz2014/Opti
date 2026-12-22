using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class MpoBaselineGuardTests
{
    private const string Target = @"HKLM\SOFTWARE\Microsoft\Windows\Dwm|OverlayTestMode";
    private static readonly StateValue Override = StateValue.DWord(5);

    private sealed class Fixture : IStateBackend
    {
        public readonly SystemProfile Profile = TestProfiles.Load("desktop-rtx");
        public readonly MpoResetFix Fix = new();
        public readonly InMemoryBackend Registry = new(ChangeType.Registry);
        public readonly InMemoryChangeJournal Journal = new();
        public readonly BackendRegistry Backends;
        public int Reads, FailRead;
        public StateValue? LaterPreference;

        public Fixture()
        {
            Backends = new BackendRegistry([this]);
            Registry.Seed(Target, Override);
        }

        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target)
        {
            if (++Reads == FailRead) throw new UnauthorizedAccessException();
            var value = Registry.Read(target);
            if (LaterPreference is { } changed)
            {
                Registry.Seed(target, changed);
                LaterPreference = null;
            }
            return value;
        }

        public void Write(string target, StateValue value) => Registry.Write(target, value);
        public ApplyReport Apply() => new ApplyService(Backends, Journal, null).Apply(Profile, [Fix], UserGoal.MaxFps);
        public void NoWrite(FixOutcome expected = FixOutcome.Failed)
        {
            var report = Apply();
            Assert.Empty(Registry.Writes);
            Assert.Empty(Journal.GetAll());
            Assert.False(report.RebootRequired);
            Assert.Equal(expected, Assert.Single(report.Results).Outcome);
        }
    }

    [Theory]
    [InlineData(0, 5)]
    [InlineData(26099, 5)]
    [InlineData(26100, null)]
    [InlineData(26100, 0)]
    [InlineData(26100, 7)]
    public void DirectApplyRequiresMatchingBuildAndAnalyzedOverride(int build, int? analyzed)
    {
        var f = new Fixture();
        f.Profile.Os.Build = build;
        f.Profile.Graphics.OverlayTestMode = analyzed;
        f.NoWrite();
        Assert.Equal(0, f.Reads);
        Assert.False(f.Fix.IsApplicable(f.Profile));
    }

    [Fact]
    public void AnotherOverrideIsNotAnAutomaticResetEvenIfTheDetectorFlagsIt()
    {
        var f = new Fixture();
        f.Profile.Graphics.OverlayTestMode = 7;
        f.Registry.Seed(Target, StateValue.DWord(7));
        var findings = TestProfiles.Findings(f.Profile);
        var plan = new StrategyEngine(FixCatalog.All()).Build(f.Profile, findings, UserGoal.MaxFps);
        Assert.DoesNotContain(plan.Fixes, fix => fix.Fix.Id == FixIds.MpoReset);
        f.NoWrite();
    }

    [Fact]
    public void AbsentAtApplyIsNeutralButChangedOrOpaqueIsNotAReset()
    {
        foreach (var live in new[] { StateValue.Missing, StateValue.DWord(0), StateValue.DWord(7),
                     StateValue.Str("5"), new StateValue(true, "QWord", "5"), new StateValue(true, "DWord", null) })
        {
            var f = new Fixture();
            f.Registry.Seed(Target, live);
            f.NoWrite(live == StateValue.Missing ? FixOutcome.NothingToChange : FixOutcome.Failed);
            Assert.Equal(live, f.Registry.Read(Target));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void UnreadableAtEitherCheckCannotDelete(int read) => new Fixture { FailRead = read }.NoWrite();

    [Fact]
    public void PreferenceChangedAtJournalReadIsPreserved()
    {
        foreach (var live in new[] { StateValue.DWord(7), StateValue.Str("5"), StateValue.Missing })
        {
            var f = new Fixture { LaterPreference = live };
            f.NoWrite();
            Assert.Equal(live, f.Registry.Read(Target));
        }
    }

    [Fact]
    public void ConfirmedResetOwnsJustTheMachineValueAndRestoresItsExactType()
    {
        var f = new Fixture();
        var report = f.Apply();
        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        Assert.True(report.RebootRequired);
        Assert.Equal((Target, StateValue.Missing), Assert.Single(f.Registry.Writes));
        var change = Assert.Single(f.Journal.GetAll());
        Assert.Equal(Override, change.Before);
        Assert.Equal(Override, change.Previous);

        var repeat = f.Apply();
        Assert.Equal(FixOutcome.NothingToChange, Assert.Single(repeat.Results).Outcome);
        Assert.False(repeat.RebootRequired);
        Assert.Single(f.Journal.GetAll());
        var rollback = new RollbackService(f.Backends, f.Journal).RollbackSession(report.SessionId);
        Assert.Empty(rollback.Errors);
        Assert.Equal(Target, Assert.Single(rollback.Restored).Target);
        Assert.Equal(Override, f.Registry.Read(Target));
    }

    [Fact]
    public void LaterManualOverrideCannotBeUndoneAsPartOfOurReset()
    {
        var f = new Fixture();
        var report = f.Apply();
        var manual = StateValue.DWord(7);
        f.Registry.Seed(Target, manual);
        var rollback = new RollbackService(f.Backends, f.Journal).RollbackSession(report.SessionId);
        Assert.Equal(Target, Assert.Single(rollback.SkippedChangedExternally).Target);
        Assert.Empty(rollback.Restored);
        Assert.Single(f.Registry.Writes);
        Assert.Equal(manual, f.Registry.Read(Target));
    }
}
