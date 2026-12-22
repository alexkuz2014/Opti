using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class TrimSettingSafetyTests
{
    private static readonly string Target = Targets.Reg(TrimOnFix.Key, TrimOnFix.ValueName);
    private static readonly StateValue Disabled = StateValue.DWord(1);
    private static readonly StateValue Enabled = StateValue.DWord(0);

    private sealed class Fixture : IStateBackend
    {
        public readonly SystemProfile Profile = TestProfiles.Load("old-gaming-pc");
        public readonly TrimOnFix Fix = new();
        public readonly InMemoryBackend Registry = new(ChangeType.Registry);
        public readonly InMemoryChangeJournal Journal = new();
        public readonly BackendRegistry Backends;
        public bool Verified = true;
        public StateValue? NextState;

        public Fixture()
        {
            Registry.Seed(Target, Disabled);
            Backends = new BackendRegistry([this]);
        }

        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target)
        {
            var current = Registry.Read(target);
            if (NextState is { } changed)
            {
                NextState = null;
                Registry.Seed(target, changed);
            }
            return current;
        }

        public void Write(string target, StateValue value) => Registry.Write(target, value);
        public bool IsCurrent(string target, StateValue value) => Verified && Registry.Read(target) == value;
        public ApplyReport Apply() => new ApplyService(Backends, Journal, null).Apply(Profile, [Fix], UserGoal.Smoothness);
        public void NoWrite(FixOutcome outcome)
        {
            var report = Apply();
            Assert.Empty(Registry.Writes);
            Assert.Empty(Journal.GetAll());
            Assert.False(report.RebootRequired);
            Assert.Equal(outcome, Assert.Single(report.Results).Outcome);
        }
    }

    [Fact]
    public void GlobalSetting_RequiresOptInAndRejectsContradictoryAnalysis()
    {
        var f = new Fixture();
        var engine = new StrategyEngine(FixCatalog.All());
        var findings = TestProfiles.Findings(f.Profile);
        var plan = engine.Build(f.Profile, findings, UserGoal.MaxFps);
        var item = Assert.Single(plan.Fixes, p => p.Fix.Id == FixIds.TrimOn);
        Assert.True(AutoFixPolicy.IsCandidate(item));
        item.Selected = true;
        Assert.False(AutoFixPolicy.IsUnattended(item));

        f.Profile.Disks.Add(new DiskInfo { MediaType = DiskMediaType.Nvme, TrimEnabled = true });
        Assert.DoesNotContain(engine.Build(f.Profile, findings, UserGoal.MaxFps).Fixes, p => p.Fix.Id == FixIds.TrimOn);
    }

    [Theory]
    [InlineData(DiskMediaType.Hdd, false)]
    [InlineData(DiskMediaType.Usb, false)]
    [InlineData(DiskMediaType.Unknown, false)]
    [InlineData(DiskMediaType.Ssd, null)]
    [InlineData(DiskMediaType.Nvme, null)]
    public void UnsupportedOrUnknownProfile_RefusesDirectApply(DiskMediaType type, bool? enabled)
    {
        var f = new Fixture();
        f.Profile.Disks = [new DiskInfo { MediaType = type, TrimEnabled = enabled }];
        f.NoWrite(FixOutcome.Failed);
        Assert.False(f.Fix.IsApplicable(f.Profile));
        Assert.False(f.Fix.IsAlreadyApplied(f.Profile));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void SharedNtfsFlag_CannotBeInferredFromMixedReadings(bool? second)
    {
        var f = new Fixture();
        f.Profile.Disks.Add(new DiskInfo { MediaType = DiskMediaType.Nvme, TrimEnabled = second });
        f.NoWrite(FixOutcome.Failed);
        Assert.False(f.Fix.IsApplicable(f.Profile));
        Assert.False(f.Fix.IsAlreadyApplied(f.Profile));
    }

    [Fact]
    public void MissingOrUnexpectedLiveValue_IsNeverCreatedOrConverted()
    {
        foreach (var state in new[] { StateValue.Missing, StateValue.Str("1"), StateValue.DWord(2), StateValue.DWord(uint.MaxValue) })
        {
            var f = new Fixture();
            f.Registry.Seed(Target, state);
            f.NoWrite(FixOutcome.Failed);
            Assert.Equal(state, f.Registry.Read(Target));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AlreadyEnabledAtAnalysisOrApply_IsNeutral(bool atAnalysis)
    {
        var f = new Fixture();
        if (atAnalysis) f.Profile.Disks[0].TrimEnabled = true;
        else f.Registry.Seed(Target, Enabled);
        f.NoWrite(FixOutcome.NothingToChange);
    }

    [Fact]
    public void DisappearingSettingAtJournalRead_IsNotRecreated()
    {
        var f = new Fixture { NextState = StateValue.Missing };
        f.NoWrite(FixOutcome.Failed);
        Assert.Equal(StateValue.Missing, f.Registry.Read(Target));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoSupportedDrives_OneVerifiedGlobalChangeAndConflictAwareUndo(bool changedLater)
    {
        var f = new Fixture();
        f.Profile.Disks.Add(new DiskInfo { MediaType = DiskMediaType.Nvme, TrimEnabled = false });
        var report = f.Apply();
        Assert.True(report.RebootRequired);
        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        Assert.Equal(Target, Assert.Single(f.Registry.Writes).Target);
        Assert.Equal(Enabled, f.Registry.Read(Target));
        var record = Assert.Single(f.Journal.GetAll());
        Assert.Equal(Disabled, record.Before);
        Assert.Equal(Disabled, record.Previous);

        if (changedLater) f.Registry.Seed(Target, StateValue.DWord(2));
        var rollback = new RollbackService(f.Backends, f.Journal).RollbackSession(report.SessionId);
        Assert.Empty(rollback.Errors);
        Assert.Equal(changedLater ? 0 : 1, rollback.Restored.Count);
        Assert.Equal(changedLater ? 1 : 0, rollback.SkippedChangedExternally.Count);
        Assert.Equal(changedLater ? StateValue.DWord(2) : Disabled, f.Registry.Read(Target));
        Assert.Equal(changedLater ? 1 : 2, f.Registry.Writes.Count);
    }

    [Fact]
    public void UnconfirmedReadback_IsNotReportedAsSuccessful()
    {
        var f = new Fixture { Verified = false };
        var result = Assert.Single(f.Apply().Results);
        Assert.Equal(FixOutcome.Unverified, result.Outcome);
        Assert.Equal(Target, Assert.Single(result.Unverified).Target);
        Assert.Single(f.Registry.Writes);
    }
}
