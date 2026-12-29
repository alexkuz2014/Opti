using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class DisplayRefreshSafetyTests
{
    private static DisplayInfo Screen(string device = @"\\.\DISPLAY1", int current = 60, int max = 144) => new()
    {
        DeviceName = device, Width = 1920, Height = 1080, CurrentHz = current, MaxHzAtCurrentResolution = max,
    };

    private sealed class Fixture
    {
        public readonly SystemProfile Profile = new();
        public readonly DisplayMaxHzFix Fix = new();
        public readonly InMemoryChangeJournal Journal = new();
        public readonly BackendRegistry Backends;
        public readonly InMemoryBackend Displays;
        public string Target => Targets.DisplayRefresh(Profile.Displays[0].DeviceName);

        public Fixture(params DisplayInfo[] screens)
        {
            Profile.Displays.AddRange(screens);
            TestProfiles.CaptureSyntheticCurrentDisplays(Profile);
            Backends = ProfileSeeder.CreateEmulation(Profile, out var map);
            Displays = map[ChangeType.Display];
        }

        public ApplyReport Apply() => new ApplyService(Backends, Journal, null).Apply(Profile, [Fix], UserGoal.Smoothness);

        public void ExpectNoWrite(FixOutcome outcome)
        {
            var report = Apply();
            Assert.Empty(Displays.Writes);
            Assert.Empty(Journal.GetAll());
            Assert.False(report.RebootRequired);
            Assert.Equal(outcome, Assert.Single(report.Results).Outcome);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("unknown")]
    [InlineData("75")]
    [InlineData("120")]
    [InlineData("165")]
    public void MissingDefaultOrChangedLiveMode_CannotBeOverwrittenByOldAnalysis(string? live)
    {
        var f = new Fixture(Screen());
        var before = live is null ? StateValue.Missing : StateValue.Str(live);
        f.Displays.Seed(f.Target, before);

        f.ExpectNoWrite(FixOutcome.Failed);
        Assert.Equal(before, f.Displays.Read(f.Target));
    }

    [Theory]
    [InlineData("144")]
    [InlineData("143")]
    public void LiveModeAlreadyAtOrWithinRoundingOfTarget_IsNeutral(string hz)
    {
        var f = new Fixture(Screen());
        f.Displays.Seed(f.Target, StateValue.Str(hz));
        f.ExpectNoWrite(FixOutcome.NothingToChange);
    }

    [Theory]
    [InlineData(0, 1920, 1080)]
    [InlineData(1, 1920, 1080)]
    [InlineData(60, 0, 1080)]
    [InlineData(60, 1920, 0)]
    public void IncompleteAnalysis_CannotBeReplayedDirectly(int hz, int width, int height)
    {
        var screen = Screen(current: hz);
        (screen.Width, screen.Height) = (width, height);
        var f = new Fixture(screen);
        f.ExpectNoWrite(FixOutcome.Failed);
        Assert.False(f.Fix.IsApplicable(f.Profile));
        Assert.False(f.Fix.IsAlreadyApplied(f.Profile));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("DISPLAY1|refresh")]
    [InlineData("DISPLAY1 ")]
    public void DisplayTargetNeedsAnUnambiguousName(string name)
    {
        var f = new Fixture(Screen(device: name));
        f.ExpectNoWrite(FixOutcome.Failed);
        Assert.False(f.Fix.IsApplicable(f.Profile));
    }

    [Theory]
    [InlineData(60, 2560)]
    [InlineData(1, 2560)]
    [InlineData(60, 0)]
    public void SecondPotentialTarget_RefusesWholeOperationBeforeAnyWrite(int hz, int width)
    {
        var secondary = Screen(@"\\.\DISPLAY2", hz, 165);
        secondary.Width = width;
        var f = new Fixture(Screen(), secondary);

        f.ExpectNoWrite(FixOutcome.Failed);
        Assert.False(f.Fix.IsApplicable(f.Profile));
    }

    [Fact]
    public void DuplicateDisplayName_EvenWithOneScreenAtMaximum_RefusesDirectApply()
    {
        var f = new Fixture(Screen(), Screen(@"\\.\display1", 165, 165));
        f.Displays.Seed(f.Target, StateValue.Str("60"));
        f.ExpectNoWrite(FixOutcome.Failed);
        Assert.False(f.Fix.IsApplicable(f.Profile));
    }

    private sealed class ChangingRefresh : IStateBackend
    {
        public ChangeType Type => ChangeType.Display;
        public int Reads { get; private set; }
        public int Writes { get; private set; }
        public StateValue Read(string target) => StateValue.Str(++Reads == 1 ? "60" : "75");
        public void Write(string target, StateValue value) => Writes++;
    }

    [Fact]
    public void ChangedSecondReadIsNotJournaledOrOverwritten()
    {
        var f = new Fixture(Screen());
        var changed = new ChangingRefresh();
        var report = new ApplyService(new BackendRegistry([changed]), f.Journal, null)
            .Apply(f.Profile, [f.Fix], UserGoal.Smoothness);
        Assert.Equal(FixOutcome.Failed, Assert.Single(report.Results).Outcome);
        Assert.Equal(2, changed.Reads);
        Assert.Equal(0, changed.Writes);
        Assert.Empty(f.Journal.GetAll());
    }

    [Fact]
    public void SingleEligibleDisplay_ChangesAndRestoresOnlyThatOne()
    {
        var f = new Fixture(Screen(), Screen(@"\\.\DISPLAY2", 165, 165));
        var before = f.Displays.Snapshot().OrderBy(p => p.Key).ToArray();
        Assert.True(f.Fix.IsApplicable(f.Profile));

        var report = f.Apply();

        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        Assert.Equal(f.Target, Assert.Single(f.Displays.Writes).Target);
        Assert.Equal(StateValue.Str("144"), f.Displays.Read(f.Target));
        Assert.Equal(StateValue.Str("60"), Assert.Single(f.Journal.GetAll()).Previous);

        var rollback = new RollbackService(f.Backends, f.Journal).RollbackSession(report.SessionId);
        Assert.Empty(rollback.Errors);
        Assert.Single(rollback.Restored);
        Assert.Equal(before, f.Displays.Snapshot().OrderBy(p => p.Key));
    }
}
