using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.Workflow.Maximum;

namespace Opti.Tests;

public sealed class MaximumSuitabilityTests
{
    private sealed class Registry : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        public readonly InMemoryBackend Data = new(ChangeType.Registry);
        public readonly List<string> Reads = [];
        public bool Unreadable;
        public Action? AfterRead, AfterVerification;

        public StateValue Read(string target)
        {
            Reads.Add(target);
            if (Unreadable) throw new IOException();
            var value = Data.Read(target);
            var callback = AfterRead;
            AfterRead = null;
            callback?.Invoke();
            return value;
        }

        public void Write(string target, StateValue value) => Data.Write(target, value);

        public bool IsCurrent(string target, StateValue value)
        {
            bool verified = Read(target) == value;
            if (verified) AfterVerification?.Invoke();
            return verified;
        }
    }

    private sealed class Status(Action change) : IProgress<string>
    {
        public void Report(string value) => change();
    }

    private readonly Registry _registry = new();
    private readonly InMemoryChangeJournal _journal = new();
    private readonly BackendRegistry _backends;
    private readonly TweakService _tweaks;
    private readonly MaxOptimizer _desktop, _laptop;
    private static readonly Tweak Button = TweakCatalog.Find("NO_GAMEBAR_BUTTON")!;
    private static readonly Tweak Visual = TweakCatalog.Find("NO_TRANSPARENCY")!;

    public MaximumSuitabilityTests()
    {
        _backends = new BackendRegistry([_registry]);
        _tweaks = new TweakService(_backends, _journal);
        _desktop = new MaxOptimizer(_tweaks, 26100, TestProfiles.Load("desktop-rtx"));
        _laptop = new MaxOptimizer(_tweaks, 26100, TestProfiles.Load("laptop-optimus"));
    }

    private static string Key(Tweak t) => Targets.Reg(t.Values.Single().Key, t.Values.Single().Name);
    private void Seed(StateValue value) => _registry.Data.Seed(Key(Button), value);

    private static async Task<MaxStep> Run(MaxOptimizer optimizer, Action? afterSelection = null)
    {
        var result = await optimizer.RunAsync("run", null, afterSelection is null ? null : new Status(afterSelection),
            CancellationToken.None);
        return Assert.Single(result.Steps);
    }

    private void NoChanges()
    {
        Assert.Empty(_registry.Data.Writes);
        Assert.Empty(_journal.GetAll());
    }

    [Fact]
    public void ReadinessIsFreshAndCountsOnlyEligibleSettingsOfThisProfile()
    {
        Seed(StateValue.DWord(0));
        _registry.Data.Seed(Key(Visual), StateValue.Str("0"));
        Assert.Equal(new MaxOptimizer.TweakReadiness(0, 1, 0), _desktop.CheckTweaks());
        Assert.Equal(Key(Button), Assert.Single(_registry.Reads));

        _registry.Reads.Clear();
        Assert.Equal(new MaxOptimizer.TweakReadiness(0, 1, 1), _laptop.CheckTweaks());
        Assert.Equal(new[] { Key(Button), Key(Visual) }, _registry.Reads);
        Seed(StateValue.Missing);
        Assert.Equal(new MaxOptimizer.TweakReadiness(1, 0, 1), _laptop.CheckTweaks());
        _registry.Data.Seed(Key(Visual), StateValue.DWord(1));
        Assert.Equal(new MaxOptimizer.TweakReadiness(2, 0, 0), _laptop.CheckTweaks());
        _registry.Unreadable = true;
        Assert.Equal(new MaxOptimizer.TweakReadiness(0, 0, 2), _laptop.CheckTweaks());
        NoChanges();
    }

    [Fact]
    public void OtherCatalogEntriesAndUnknownBaselinesAreRejectedBeforeAnyReadOrWrite()
    {
        var manual = TweakCatalog.Find("NO_GAMEBAR_TIPS")!;
        Assert.Null(_tweaks.ReadImmediateGaming(manual));
        Assert.Throws<ChangeAbortedException>(() =>
            _tweaks.EnableImmediateGamingIfCurrent(manual, StateValue.Missing, "run"));
        foreach (var invalid in new[] { StateValue.DWord(0), StateValue.DWord(2), StateValue.Str("1") })
            Assert.Throws<ChangeAbortedException>(() =>
                _tweaks.EnableImmediateGamingIfCurrent(Button, invalid, "run"));
        Assert.Empty(_registry.Reads);
        Assert.Empty(_journal.GetSessions());
        NoChanges();
    }

    [Fact]
    public async Task ReadinessCannotAuthorizeASettingNowUnreadable()
    {
        Assert.Equal(new MaxOptimizer.TweakReadiness(1, 0, 0), _desktop.CheckTweaks());
        _registry.Unreadable = true;
        var step = await Run(_desktop);
        Assert.Equal("bad", step.Tone);
        Assert.Contains("исходное значение не подтверждено", Assert.Single(step.Details));
        NoChanges();
    }

    [Fact]
    public async Task CancellationWhileReadingMakesNoRequestForTheNextSetting()
    {
        using var cts = new CancellationTokenSource();
        _registry.AfterRead = cts.Cancel;
        var result = await _laptop.RunAsync("run", null, null, cts.Token);
        Assert.True(result.Canceled);
        Assert.Empty(result.Steps);
        Assert.Equal(Key(Button), Assert.Single(_registry.Reads));
        NoChanges();
    }

    [Fact]
    public async Task EvenAZeroAtTheLastConditionalReadIsNotRetrospectivelyClassifiedAsSuccess()
    {
        Seed(StateValue.DWord(1));
        var step = await Run(_desktop, () => _registry.AfterRead = () => Seed(StateValue.DWord(0)));
        Assert.Equal("bad", step.Tone);
        Assert.Equal(StateValue.DWord(0), _registry.Data.Read(Key(Button)));
        Assert.Equal(3, _registry.Reads.Count);
        NoChanges();
    }

    [Theory]
    [InlineData("text-zero")]
    [InlineData("text-one")]
    [InlineData("other-number")]
    [InlineData("unreadable")]
    public async Task UnsupportedOrUnreadableIsNeitherSatisfiedNorWorthStartingABenchmark(string sample)
    {
        _registry.Unreadable = sample == "unreadable";
        Seed(sample switch
        {
            "text-zero" => StateValue.Str("0"), "text-one" => StateValue.Str("1"),
            "other-number" => StateValue.DWord(2), _ => StateValue.DWord(1),
        });
        Assert.False(_desktop.HasPendingTweaks());
        var step = await Run(_desktop);
        Assert.Equal("bad", step.Tone);
        Assert.Contains("не удалось подтвердить", step.Status);
        Assert.Contains(Button.Title, Assert.Single(step.Details));
        Assert.Empty(_journal.GetSessions());
        NoChanges();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DifferentEligibleBaselineAfterSelectionIsNotPermissionToOverwrite(bool wasAbsent)
    {
        var original = wasAbsent ? StateValue.Missing : StateValue.DWord(1);
        var later = wasAbsent ? StateValue.DWord(1) : StateValue.Missing;
        Seed(original);
        var step = await Run(_desktop, () => Seed(later));
        Assert.Equal("bad", step.Tone);
        Assert.Equal(later, _registry.Data.Read(Key(Button)));
        NoChanges();
    }

    [Fact]
    public async Task AlreadySatisfiedAfterSelectionIsNeutralWithoutAJournalSession()
    {
        Seed(StateValue.DWord(1));
        var step = await Run(_desktop, () => Seed(StateValue.DWord(0)));
        Assert.Equal("neutral", step.Tone);
        Assert.Equal("уже настроено: " + Button.Title, Assert.Single(step.Details));
        Assert.Empty(_journal.GetSessions());
        NoChanges();
    }

    [Fact]
    public async Task ChangedAgainAtJournalReadCannotBeOverwritten()
    {
        Seed(StateValue.DWord(1));
        var step = await Run(_desktop, () => _registry.AfterRead = () => Seed(StateValue.Missing));
        Assert.Equal("bad", step.Tone);
        Assert.Equal(StateValue.Missing, _registry.Data.Read(Key(Button)));
        NoChanges();
    }

    [Fact]
    public async Task MatchingTextOnlyAfterVerifiedWriteIsNotAConfirmedFinalSetting()
    {
        Seed(StateValue.DWord(1));
        _registry.AfterVerification = () => Seed(StateValue.Str("0"));
        var step = await Run(_desktop);
        Assert.Equal("bad", step.Tone);
        Assert.DoesNotContain("включено", step.Status);
        Assert.Equal(StateValue.Str("0"), _registry.Data.Read(Key(Button)));
        Assert.Single(_registry.Data.Writes);
        Assert.False(Assert.Single(_journal.GetAll()).RolledBack);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MixedOutcomeNamesUnverifiedAndOnlyOwnsRestorableSuccess(bool invalidButton)
    {
        var safe = invalidButton ? Visual : Button;
        var blocked = invalidButton ? Button : Visual;
        _registry.Data.Seed(Key(blocked), StateValue.Str("0"));
        _registry.Data.Seed(Key(safe), StateValue.DWord(1));

        var step = await Run(_laptop);
        Assert.Equal("warn", step.Tone);
        Assert.Contains(step.Details, d => d.Contains(blocked.Title) && !d.StartsWith("включено"));
        Assert.Contains("включено: " + safe.Title, step.Details);
        Assert.Equal(Key(safe), Assert.Single(_registry.Data.Writes).Target);
        Assert.Equal(safe.FixId, Assert.Single(_journal.GetAll()).FixId);

        var undo = new RollbackService(_backends, _journal).RollbackSession("run");
        Assert.Single(undo.Restored);
        Assert.Equal(StateValue.DWord(1), _registry.Data.Read(Key(safe)));
        Assert.Equal(StateValue.Str("0"), _registry.Data.Read(Key(blocked)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KnownBaselineCanBeChangedOnceAndRestoredExactly(bool wasAbsent)
    {
        var original = wasAbsent ? StateValue.Missing : StateValue.DWord(1);
        Seed(original);
        Assert.True(_desktop.HasPendingTweaks());
        Assert.Equal("good", (await Run(_desktop)).Tone);
        Assert.Equal(StateValue.DWord(0), _registry.Data.Read(Key(Button)));
        Assert.False(_desktop.HasPendingTweaks());
        Assert.Equal("neutral", (await Run(_desktop)).Tone);
        Assert.Single(_registry.Data.Writes);
        Assert.Equal(original, Assert.Single(_journal.GetAll()).Previous);
        Assert.Single(new RollbackService(_backends, _journal).RollbackSession("run").Restored);
        Assert.Equal(original, _registry.Data.Read(Key(Button)));
    }
}
