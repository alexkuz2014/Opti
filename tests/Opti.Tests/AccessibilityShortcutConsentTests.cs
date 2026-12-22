using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class AccessibilityShortcutConsentTests
{
    private static readonly string Sticky = Targets.Reg(AccessibilityHotkeysOffFix.StickyKey, "Flags");
    private static readonly string Filter = Targets.Reg(AccessibilityHotkeysOffFix.FilterKey, "Flags");
    private static readonly AccessibilityHotkeysOffFix Fix = new();

    [Fact]
    public void OnlyCanonicalStringEvidenceCanOfferShortcuts()
    {
#pragma warning disable CA1416 // Чистый разбор подставных значений. Реестр Windows не читается.
        foreach (var raw in new object?[] { null, 510, 510L, new byte[] { 1 }, new[] { "510" },
            "+510", "-2", "0510", "510 ", " 510", "510\0", "", "2147483648" })
        {
            var p = new SystemProfile();
            p.Input.StickyKeysFlags = ExtrasCollector.ShortcutFlags(raw);
            Assert.Null(p.Input.StickyKeysFlags);
            Assert.False(Fix.IsApplicable(p));
            Assert.False(Fix.IsAlreadyApplied(p));
            Assert.DoesNotContain(SystemAnalyzer.FromProfile(p).Findings, f => f.FixIds.Contains(Fix.Id));
        }
        Assert.Equal(510, ExtrasCollector.ShortcutFlags("510"));
        Assert.Equal(126, ExtrasCollector.ShortcutFlags("126"));
        Assert.Equal(0, ExtrasCollector.ShortcutFlags("0"));
#pragma warning restore CA1416
    }

    private sealed class Fixture(int? sticky = 510, int? filter = 126) : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        public readonly SystemProfile Profile = new() { Input = { StickyKeysFlags = sticky, FilterKeysFlags = filter } };
        public readonly InMemoryChangeJournal Journal = new();
        public readonly InMemoryBackend Live = new(ChangeType.Registry);
        public readonly List<string> Reads = new();
        public string? Unreadable, ActivateAtCommit, IgnoreWrite;

        public StateValue Read(string target)
        {
            Reads.Add(target);
            if (target == Unreadable) throw new UnauthorizedAccessException();
            if (target == ActivateAtCommit && Reads.Count(x => x == target) == 2)
                Live.Seed(target, StateValue.Str(target == Sticky ? "511" : "127"));
            return Live.Read(target);
        }

        public void Write(string target, StateValue value)
        {
            if (target != IgnoreWrite) Live.Write(target, value);
        }

        public FixApplyResult Run() => Assert.Single(new ApplyService(new BackendRegistry([this]), Journal, null)
            .Apply(Profile, [Fix], UserGoal.LowLatency).Results);
    }

    [Fact]
    public async Task OnlyTheManualCheckboxAndConfirmationCanAuthorizeAnObservedShortcut()
    {
        var dir = Directory.CreateTempSubdirectory("opti-accessibility-");
        try
        {
            var svc = new ViewModelTests.FakeServices(dir.FullName, "fresh-install", _ => 8);
            // Второе значение есть в эмуляторе, но проверка его не подтвердила.
            svc.Profile.Input.FilterKeysFlags = null;
            var main = new MainViewModel(svc);
            await main.Home.AnalyzeCommand.ExecuteAsync(null);
            var session = main.Session!;
            var plan = Assert.Single(svc.Workflow.BuildPlan(session).Fixes, f => f.Fix.Id == Fix.Id);
            Assert.False(plan.Selected);
            Assert.True(plan.Fix.NeedsUserChoice);
            Assert.False(AutoFixPolicy.IsCandidate(plan));
            Assert.DoesNotContain(main.RecommendedFixes(session), f => f.Id == Fix.Id);
            Assert.DoesNotContain(AutoSetupViewModel.Candidates(main, session), f => f.Id == Fix.Id);
            main.NavigateToCommand.Execute(main.Nav[2]);
            var page = Assert.IsType<StrategyViewModel>(main.CurrentPage);
            var item = Assert.Single(page.OptionalFixes, f => f.Id == Fix.Id);
            Assert.False(item.IsSelected);
            foreach (var f in page.Fixes) f.IsSelected = false;
            Assert.False(page.ApplyCommand.CanExecute(null));

            item.IsSelected = true;
            Assert.True(page.ApplyCommand.CanExecute(null));
            Assert.False(page.ShowStartupChoices);
            var prompts = new List<string>();
            svc.Confirm = (_, body) => { prompts.Add(body); return Task.FromResult(prompts.Count == 2); };
            await page.ApplyCommand.ExecuteAsync(null);
            Assert.Contains(item.Title, Assert.Single(prompts));
            Assert.Empty(svc.Journal.GetAll());
            await page.ApplyCommand.ExecuteAsync(null);
            Assert.Equal(2, prompts.Count);
            Assert.IsType<ApplyViewModel>(main.CurrentPage);
            var row = Assert.Single(svc.Journal.GetAll());
            Assert.Equal(Sticky, row.Target);
            Assert.Equal(StateValue.Str("510"), row.Previous);
            Assert.Equal(StateValue.Str("506"), row.After);
            Assert.Equal(StateValue.Str("126"), svc.Map[ChangeType.Registry].Read(Filter));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(127)]
    [InlineData(122)]
    [InlineData(-2)]
    public void UnobservedActiveOrAlreadyOffSiblingIsNotRead(int? filter)
    {
        var f = new Fixture(filter: filter) { Unreadable = Filter };
        f.Live.Seed(Sticky, StateValue.Str("510"));
        var result = f.Run();
        Assert.DoesNotContain(Filter, f.Reads);
        Assert.Equal(FixOutcome.Applied, result.Outcome);
        Assert.Equal(Sticky, Assert.Single(f.Live.Writes).Target);
        Assert.Equal(StateValue.Str("506"), f.Live.Read(Sticky));
    }

    [Fact]
    public void NewlyReadableShortcutCannotJoinTheReviewedOne()
    {
        var f = new Fixture(sticky: null);
        f.Live.Seed(Sticky, StateValue.Str("510"));
        f.Live.Seed(Filter, StateValue.Str("126"));
        Assert.Equal(FixOutcome.Applied, f.Run().Outcome);
        Assert.DoesNotContain(Sticky, f.Reads);
        Assert.Equal(Filter, Assert.Single(f.Live.Writes).Target);
        Assert.Equal(StateValue.Str("122"), f.Live.Read(Filter));
        Assert.Equal(StateValue.Str("510"), f.Live.Read(Sticky));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ActivationAtJournalReadCannotBeOverwrittenAndEarlierRowIsCompensated(bool second)
    {
        var f = new Fixture { ActivateAtCommit = second ? Filter : Sticky };
        f.Live.Seed(Sticky, StateValue.Str("510"));
        f.Live.Seed(Filter, StateValue.Str("126"));
        var result = f.Run();
        Assert.Equal(FixOutcome.Failed, result.Outcome);
        Assert.False(result.CompensationIncomplete);
        Assert.Empty(result.Changes);
        Assert.Equal(StateValue.Str(second ? "510" : "511"), f.Live.Read(Sticky));
        Assert.Equal(StateValue.Str(second ? "127" : "126"), f.Live.Read(Filter));
        Assert.DoesNotContain(f.Live.Writes, w => w.Target == f.ActivateAtCommit);
        if (second) Assert.True(Assert.Single(f.Journal.GetAll()).RolledBack);
        else Assert.Empty(f.Journal.GetAll());
    }

    [Fact]
    public void ChangedValueOrTypeIsNotReformattedOrReplaced()
    {
        foreach (var current in new[] { StateValue.Str("502"), StateValue.Str("511"), StateValue.DWord(510),
            StateValue.Str("0510"), StateValue.Str("510 "), new StateValue(true, "ExpandString", "510"), StateValue.Missing })
        {
            var f = new Fixture(filter: null);
            f.Live.Seed(Sticky, current);
            Assert.Equal(FixOutcome.Failed, f.Run().Outcome);
            Assert.Empty(f.Live.Writes);
            Assert.Empty(f.Journal.GetAll());
            Assert.Equal(current, f.Live.Read(Sticky));
        }
    }

    [Fact]
    public void MissingProfileEvidenceCannotAuthorizeDirectWritesOrProveOff()
    {
        var f = new Fixture(null, null);
        f.Live.Seed(Sticky, StateValue.Str("510"));
        Assert.False(Fix.IsApplicable(f.Profile));
        Assert.False(Fix.IsAlreadyApplied(f.Profile));
        Assert.Equal(FixOutcome.Failed, f.Run().Outcome);
        Assert.Empty(f.Reads);
        Assert.Empty(f.Live.Writes);
    }

    [Fact]
    public void UnconfirmedFirstWriteStopsBeforeSecondWrite()
    {
        var f = new Fixture { IgnoreWrite = Sticky };
        f.Live.Seed(Sticky, StateValue.Str("510"));
        f.Live.Seed(Filter, StateValue.Str("126"));
        Assert.Equal(FixOutcome.Unverified, f.Run().Outcome);
        Assert.Equal(Sticky, Assert.Single(f.Journal.GetAll()).Target);
        Assert.Equal(StateValue.Str("126"), f.Live.Read(Filter));
    }

    [Fact]
    public void AChangedSecondSettingStopsBeforeAnyWriteWhileAnAlreadyOffOneStaysUnowned()
    {
        var f = new Fixture();
        f.Live.Seed(Sticky, StateValue.Str("510"));
        f.Live.Seed(Filter, StateValue.Str("127"));
        Assert.Equal(FixOutcome.Failed, f.Run().Outcome);
        Assert.Empty(f.Live.Writes);
        Assert.Empty(f.Journal.GetAll());

        f.Live.Seed(Filter, StateValue.Str("122"));
        Assert.Equal(FixOutcome.Applied, f.Run().Outcome);
        Assert.Equal(Sticky, Assert.Single(f.Journal.GetAll()).Target);
        Assert.Equal(FixOutcome.NothingToChange, f.Run().Outcome);
        Assert.Single(f.Live.Writes);
    }
}
