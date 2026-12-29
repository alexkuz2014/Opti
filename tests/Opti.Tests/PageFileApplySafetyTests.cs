using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class PageFileApplySafetyTests
{
    private static readonly string Target = Targets.Reg(PageFileAutoFix.Key, "PagingFiles");
    private static readonly StateValue Disabled = new(true, "MultiString", "");
    private static readonly StateValue Automatic = new(true, "MultiString", @"?:\pagefile.sys");
    private static readonly StateValue Manual = new(true, "MultiString", @"D:\pagefile.sys 2048 8192");

    private sealed class Fixture : IStateBackend
    {
        public readonly SystemProfile Profile = new() { Memory = { PageFileDisabled = true } };
        public readonly PageFileAutoFix Fix = new();
        public readonly InMemoryBackend Registry = new(ChangeType.Registry);
        public readonly InMemoryChangeJournal Journal = new();
        public readonly BackendRegistry Backends;
        public StateValue? AfterFirstRead;
        public bool Verified = true;

        public Fixture()
        {
            Registry.Seed(Target, Disabled);
            Backends = new BackendRegistry([this]);
        }

        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target)
        {
            var current = Registry.Read(target);
            if (AfterFirstRead is { } changed)
            {
                AfterFirstRead = null;
                Registry.Seed(target, changed);
            }
            return current;
        }

        public void Write(string target, StateValue value) => Registry.Write(target, value);
        public bool IsCurrent(string target, StateValue value) => Verified && Registry.Read(target) == value;
        public ApplyReport Apply() => new ApplyService(Backends, Journal, null).Apply(Profile, [Fix], UserGoal.Smoothness);
        public RollbackReport Rollback(ApplyReport report) => new RollbackService(Backends, Journal).RollbackSession(report.SessionId);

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
    public void ConfirmedDisabled_RemainsAvailableForReviewButNeverRunsUnattended()
    {
        var p = new Fixture().Profile;
        var plan = new StrategyEngine(FixCatalog.All()).Build(p, TestProfiles.Findings(p), UserGoal.Smoothness);
        var item = Assert.Single(plan.Fixes, f => f.Fix.Id == FixIds.PageFileAuto);
        Assert.False(item.Selected);
        Assert.False(AutoFixPolicy.IsCandidate(item));
        Assert.True(item.Fix.NeedsUserChoice);
        Assert.True(item.Fix.RequiresReboot);
        item.Selected = true;
        Assert.False(AutoFixPolicy.IsUnattended(item));
    }

    [Theory]
    [InlineData(null, FixOutcome.Failed)]
    [InlineData(false, FixOutcome.NothingToChange)]
    public void DirectInvocationRequiresPositiveAnalysis(bool? disabled, FixOutcome outcome)
    {
        var f = new Fixture();
        f.Profile.Memory.PageFileDisabled = disabled;
        f.NoWrite(outcome);
        Assert.False(f.Fix.IsApplicable(f.Profile));
        if (disabled is null) Assert.False(f.Fix.IsAlreadyApplied(f.Profile));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("String", "")]
    [InlineData("DWord", "0")]
    [InlineData("MultiString", null)]
    [InlineData("MultiString", " ")]
    [InlineData("MultiString", "\0")]
    [InlineData("MultiString", @"D:\pagefile.sys 0 0")]
    [InlineData("MultiString", @"D:\pagefile.sys 1024 2048")]
    [InlineData("MultiString", "C:\\pagefile.sys 0 0\0E:\\pagefile.sys 512 2048")]
    public void MissingMalformedOrExplicitVolume_IsNotAnEmptyConfiguration(string? kind, string? value)
    {
        var f = new Fixture();
        var state = kind is null ? StateValue.Missing : new StateValue(true, kind, value);
        f.Registry.Seed(Target, state);
        f.NoWrite(FixOutcome.Failed);
        Assert.Equal(state, f.Registry.Read(Target));
    }

    [Fact]
    public void ExternalAutomaticSetting_DoesNotBelongToOpti()
    {
        var f = new Fixture();
        f.Registry.Seed(Target, Automatic);
        f.NoWrite(FixOutcome.NothingToChange);
    }

    [Fact]
    public void UserChangesVolumeAtJournalRead_AbortWithoutClaimingOrReplacingIt()
    {
        var f = new Fixture { AfterFirstRead = Manual };
        f.NoWrite(FixOutcome.Failed);
        Assert.Equal(Manual, f.Registry.Read(Target));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyConfirmedEmptyListCanBeReplaced_UndoPreservesLaterUserChanges(bool changed)
    {
        var f = new Fixture();
        var report = f.Apply();
        Assert.True(report.RebootRequired);
        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        Assert.Equal(Automatic, f.Registry.Read(Target));
        var record = Assert.Single(f.Journal.GetAll());
        Assert.Equal(Disabled, record.Previous);
        Assert.Equal(Disabled, record.Before);

        if (changed) f.Registry.Seed(Target, Manual);
        var rollback = f.Rollback(report);
        Assert.Empty(rollback.Errors);
        Assert.Equal(changed ? 1 : 0, rollback.SkippedChangedExternally.Count);
        Assert.Equal(changed ? 0 : 1, rollback.Restored.Count);
        Assert.Equal(changed ? Manual : Disabled, f.Registry.Read(Target));
        Assert.Equal(changed ? 1 : 2, f.Registry.Writes.Count);
        Assert.All(f.Registry.Writes, write => Assert.Equal(Target, write.Target));
    }

    [Fact]
    public void UnverifiedWrite_DoesNotAssertThatPagingIsActive()
    {
        var f = new Fixture { Verified = false };
        var result = Assert.Single(f.Apply().Results);
        Assert.Equal(FixOutcome.Unverified, result.Outcome);
        Assert.Equal(Target, Assert.Single(result.Unverified).Target);
        Assert.Single(f.Registry.Writes);
    }
}
