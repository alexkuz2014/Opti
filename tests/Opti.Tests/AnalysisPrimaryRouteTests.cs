using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Fixes.Journal;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class AnalysisPrimaryRouteTests
{
    private sealed class Fixture : IDisposable
    {
        public string Dir { get; } = Directory.CreateTempSubdirectory("opti-analysis-primary-").FullName;
        public ViewModelTests.FakeServices Host { get; }
        public MainViewModel Main { get; }
        public Fixture(params string[] allowed) : this(null, allowed) { }
        public Fixture(IChangeJournal? journal, params string[] allowed)
        {
            Host = new(Dir, "desktop-rtx", _ => throw new InvalidOperationException("Review/report must not run a benchmark."), journal: journal);
            Host.Settings.ExcludedFixIds = Host.Workflow.Catalog.Select(f => f.Id).Where(id => !allowed.Contains(id)).ToList();
            Host.Confirm = (_, _) => throw new InvalidOperationException("Review/report must not request apply consent.");
            Main = new(Host);
        }
        public async Task<TuneSession> Analyze()
        {
            await Main.Home.AnalyzeCommand.ExecuteAsync(null);
            Assert.Same(Main.Analysis, Main.CurrentPage);
            return Assert.IsType<TuneSession>(Main.Session);
        }
        public void NoActions(TuneSession owner)
        {
            Assert.Same(owner, Main.Session);
            Assert.Empty(Host.Journal.GetAll());
            Assert.All(Host.Map.Values, b => Assert.Empty(b.Writes));
            Assert.Empty(owner.AppliedFixIds); Assert.Empty(owner.SelectedFixIds);
            Assert.Empty(owner.Before); Assert.Empty(owner.After);
            Assert.Empty(Host.Opened); Assert.False(Host.Restarted);
            Assert.Equal(0, Host.GameDvrSettingsRequests);
        }
        public string[] Reports() => Directory.Exists(Host.ReportsDir) ? Directory.GetFiles(Host.ReportsDir, "*.html", SearchOption.AllDirectories) : [];
        public void Dispose() { Main.QuickMonitor.Shutdown(); Main.Game.Shutdown(); Directory.Delete(Dir, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactEmptyPlanSavesOnlyExplicitRedactedLocalReportWithoutNewAnalysis(bool partial)
    {
        using var f = new Fixture();
        f.Host.Profile.CollectorErrors.Clear();
        if (partial) f.Host.Profile.CollectorErrors.Add("Тестовое неполное наблюдение");
        var owner = await f.Analyze();
        Assert.Empty(f.Host.Workflow.BuildPlan(owner).Fixes);
        Assert.NotEmpty(owner.Findings);
        var source = f.Host.Workflow.Store.PathOf(owner.Id);
        var original = File.ReadAllBytes(source);
        var page = f.Main.Analysis;
        var card = Assert.IsType<AnalysisViewModel.AnalysisPrimaryActionCard>(page.AnalysisPrimaryAction);
        Assert.False(card.IsReview); Assert.Equal("Сохранить HTML-отчёт", card.Title);
        Assert.False(page.ShowOptionalAnalysisRoutes);
        Assert.Contains("ничего не отправится", card.Hint); Assert.Empty(f.Reports());
        Assert.False(page.SkipToStrategyCommand.CanExecute(null));
        page.SkipToStrategyCommand.Execute(null); // old direct action cannot open empty Strategy
        Assert.Same(page, f.Main.CurrentPage); Assert.Empty(f.Reports());
        Assert.True(page.ExecuteAnalysisPrimaryCommand.CanExecute(card));
        page.ExecuteAnalysisPrimaryCommand.Execute(card);
        Assert.Same(page, f.Main.CurrentPage);
        var report = Assert.Single(f.Reports());
        Assert.Equal(Path.Combine(f.Host.ReportsDir, "share"), Path.GetDirectoryName(report));
        Assert.Equal("Opti-summary.html", Path.GetFileName(report));
        string html = File.ReadAllText(report);
        Assert.DoesNotContain(owner.Id, html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"C:\Riot Games", html, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(page.RevealShareCopyText);
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Single(f.Host.Workflow.Store.All());
        if (partial) Assert.Contains("Проверка неполная", page.Summary);
        #if DEV
        Assert.Equal(1, f.Host.DevStandaloneAnalyses);
        #endif
        f.NoActions(owner);
    }

    [Fact]
    public async Task AdvisoryOnlyRestoredSnapshotRetainsReportAndManualAdviceWithoutFalseFix()
    {
        using var f = new Fixture();
        var owner = new TuneSession { Profile = f.Host.Profile, Findings = [new Finding
        {
            Id = "FIXTURE_ADVICE", Title = "Синтетический совет", Explanation = "Проверить настройки вручную", Severity = Severity.Advice,
            ManualSteps = { "Локальная проверка пользователем" }
        }] };
        f.Host.Workflow.Store.Save(owner);
        await f.Main.InitializeAsync();
        f.Main.NavigateToCommand.Execute(f.Main.Nav[1]);
        var current = Assert.IsType<TuneSession>(f.Main.Session);
        var page = f.Main.Analysis;
        Assert.Single(current.Findings); Assert.Empty(f.Host.Workflow.BuildPlan(current).Fixes);
        Assert.Single(page.Findings); Assert.NotEmpty(page.Findings[0].Finding.ManualSteps);
        var card = Assert.IsType<AnalysisViewModel.AnalysisPrimaryActionCard>(page.AnalysisPrimaryAction);
        Assert.False(card.IsReview); Assert.Empty(f.Reports()); Assert.True(page.ReanalyzeCommand.CanExecute(null));
        f.NoActions(current);
    }

    [Theory]
    [InlineData(FixIds.GameModeOn, false)]
    [InlineData(FixIds.HagsAb, true)]
    [InlineData(FixIds.StartupDisable, false)]
    public async Task ActualReviewRowsIncludeManualAndAbOnlyWithoutUnattendedCount(string id, bool separateAb)
    {
        using var f = new Fixture(id);
        if (id == FixIds.StartupDisable)
            for (int i = 0; i < 3; i++) f.Host.Profile.Background.StartupItems.Add(new StartupItem
            {
                Name = $"FixtureApp{i}", Enabled = true, Impact = StartupImpact.High,
                ApprovedKey = $@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run|FixtureApp{i}"
            });
        var owner = await f.Analyze();
        Assert.Equal(id, Assert.Single(f.Host.Workflow.BuildPlan(owner).Fixes).Fix.Id);
        var page = f.Main.Analysis;
        if (id != FixIds.GameModeOn) Assert.Equal(0, page.RecommendedCount);
        var card = Assert.IsType<AnalysisViewModel.AnalysisPrimaryActionCard>(page.AnalysisPrimaryAction);
        Assert.True(card.IsReview); Assert.Equal("Посмотреть исправления", card.Title);
        Assert.True(page.ShowOptionalAnalysisRoutes);
        Assert.True(page.ExecuteAnalysisPrimaryCommand.CanExecute(card));
        page.ExecuteAnalysisPrimaryCommand.Execute(card);
        Assert.Same(f.Main.Strategy, f.Main.CurrentPage);
        Assert.False(page.ShowOptionalAnalysisRoutes);
        Assert.Equal(id, Assert.Single(separateAb ? f.Main.Strategy.AbFixes : f.Main.Strategy.Fixes).Id);
        if (id == FixIds.StartupDisable) Assert.Equal(3, f.Main.Strategy.StartupChoices.Count);
        Assert.Empty(f.Reports()); f.NoActions(owner);
    }

    [Fact]
    public async Task RawPlanWithNoSelectableStartupRowsUsesActualEmptyPresentation()
    {
        using var f = new Fixture(FixIds.StartupDisable);
        // A saved finding may retain the ID even though all currently recorded
        // startup choices are ambiguous; raw plan count is not actual visible rows.
        f.Host.Profile.Background.StartupItems.AddRange(Enumerable.Range(0, 2).Select(_ => new StartupItem
        { Name = "Duplicate", Enabled = true, ApprovedKey = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run|Duplicate" }));
        var saved = new TuneSession { Profile = f.Host.Profile, Findings = [new Finding
        { Id = "FIXTURE_STARTUP", Title = "Сохранённое наблюдение", Explanation = "Выбор требует уникальной записи", Severity = Severity.Advice, FixIds = { FixIds.StartupDisable } }] };
        f.Host.Workflow.Store.Save(saved);
        await f.Main.InitializeAsync(); f.Main.NavigateToCommand.Execute(f.Main.Nav[1]);
        var current = Assert.IsType<TuneSession>(f.Main.Session);
        Assert.Equal(FixIds.StartupDisable, Assert.Single(f.Host.Workflow.BuildPlan(current).Fixes).Fix.Id);
        var card = Assert.IsType<AnalysisViewModel.AnalysisPrimaryActionCard>(f.Main.Analysis.AnalysisPrimaryAction);
        Assert.False(card.IsReview); Assert.False(f.Main.Analysis.SkipToStrategyCommand.CanExecute(null));
        Assert.Empty(f.Reports()); f.NoActions(current);
    }

    [Theory]
    [InlineData("policy")]
    [InlineData("profile")]
    [InlineData("owner-roundtrip")]
    [InlineData("page-roundtrip")]
    [InlineData("reboot")]
    [InlineData("rollback")]
    [InlineData("pending")]
    public async Task EmptyDisplayedCardCannotExportAfterExactContextDrift(string drift)
    {
        using var f = new Fixture();
        var owner = await f.Analyze();
        var page = f.Main.Analysis;
        var old = Assert.IsType<AnalysisViewModel.AnalysisPrimaryActionCard>(page.AnalysisPrimaryAction);
        Assert.False(old.IsReview);
        switch (drift)
        {
            case "policy": f.Host.Settings.ExcludedFixIds.Remove(FixIds.GameModeOn); break;
            case "profile": owner.Profile!.Graphics.GameModeEnabled = !owner.Profile.Graphics.GameModeEnabled; break;
            case "owner-roundtrip": f.Main.Session = null; f.Main.Session = owner; break;
            case "page-roundtrip": f.Main.Navigate(f.Main.Home); f.Main.Navigate(page); break;
            case "reboot": owner.Stage = SessionStage.AwaitingReboot; break;
            case "rollback": owner.Outcome = SessionOutcome.RolledBack; break;
            case "pending": owner.AutomaticApplyPending = true; break;
        }
        if (drift == "profile")
        {
            // No expensive serialization on binding queries; the deliberate
            // command must still reject an in-place mutation of the same object.
            Assert.Same(old, page.AnalysisPrimaryAction);
        }
        else Assert.False(page.ExecuteAnalysisPrimaryCommand.CanExecute(old));
        var replacement = drift == "page-roundtrip" ? page.AnalysisPrimaryAction : null;
        page.ExecuteAnalysisPrimaryCommand.Execute(old);
        Assert.Same(page, f.Main.CurrentPage); Assert.Empty(f.Reports());
        if (replacement is not null) Assert.Same(replacement, page.AnalysisPrimaryAction);
        else Assert.Null(page.AnalysisPrimaryAction);
        Assert.False(page.ShowOptionalAnalysisRoutes);
        Assert.False(page.SkipToStrategyCommand.CanExecute(null)); f.NoActions(owner);
    }

    private sealed class UnreadableDriftJournal : IChangeJournal
    {
        private readonly InMemoryChangeJournal _inner = new();
        public bool FailReads { get; set; }
        public StateValue? GetActiveOriginal(ChangeType type, string target) => _inner.GetActiveOriginal(type, target);
        public long Append(ChangeRecord record) => throw new InvalidOperationException("Primary must not write journal.");
        public void Remove(long recordId) => throw new InvalidOperationException("Primary must not remove journal.");
        public void MarkRolledBack(long recordId, DateTimeOffset at) => throw new InvalidOperationException("Primary must not rollback.");
        public IReadOnlyList<ChangeRecord> GetAll() => FailReads ? throw new IOException("Synthetic unreadable journal") : _inner.GetAll();
        public void SaveSession(SessionInfo session) => _inner.SaveSession(session);
        public IReadOnlyList<SessionInfo> GetSessions() => _inner.GetSessions();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncompleteDriftReviewWithoutConfirmedDifferencesBlocksBothPrimaryBranches(bool review)
    {
        var journal = new UnreadableDriftJournal();
        using var f = new Fixture(journal, review ? [FixIds.GameModeOn] : []);
        var owner = await f.Analyze(); var page = f.Main.Analysis;
        var old = Assert.IsType<AnalysisViewModel.AnalysisPrimaryActionCard>(page.AnalysisPrimaryAction);
        Assert.Equal(review, old.IsReview);
        journal.FailReads = true;
        f.Main.Home.CheckDrift(); // existing explicit read-only recovery routine
        Assert.False(f.Main.Home.HasDriftChanges);
        Assert.Contains("Не удалось прочитать журнал", f.Main.Home.DriftText);
        Assert.Null(page.AnalysisPrimaryAction);
        Assert.False(page.ShowOptionalAnalysisRoutes);
        Assert.False(page.ExecuteAnalysisPrimaryCommand.CanExecute(old));
        page.ExecuteAnalysisPrimaryCommand.Execute(old);
        Assert.Same(page, f.Main.CurrentPage); Assert.Empty(f.Reports());
        journal.FailReads = false;
        f.NoActions(owner);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectExistingPlanCannotApplyAfterAttentionButHistoryRemainsReachable(bool fromStrategy)
    {
        var journal = new UnreadableDriftJournal();
        using var f = new Fixture(journal, FixIds.GameModeOn);
        var owner = await f.Analyze();
        var analysis = f.Main.Analysis;
        var old = Assert.IsType<AnalysisViewModel.AnalysisPrimaryActionCard>(analysis.AnalysisPrimaryAction);
        Assert.True(old.IsReview);
        var source = f.Host.Workflow.Store.PathOf(owner.Id);
        var bytes = File.ReadAllBytes(source);
        if (fromStrategy)
        {
            analysis.ExecuteAnalysisPrimaryCommand.Execute(old);
            Assert.Same(f.Main.Strategy, f.Main.CurrentPage);
            Assert.True(f.Main.Strategy.ApplyCommand.CanExecute(null));
        }
        journal.FailReads = true;
        f.Main.Home.CheckDrift();
        Assert.False(f.Main.Home.OptimizeCommand.CanExecute(null));
        if (!fromStrategy)
        {
            Assert.False(analysis.MeasureBeforeCommand.CanExecute(null));
            Assert.False(analysis.AutoFixCommand.CanExecute(null));
            analysis.MeasureBeforeCommand.Execute(null);
            await analysis.AutoFixCommand.ExecuteAsync(null);
            await f.Main.StartAutoFlowAsync();
            Assert.Same(analysis, f.Main.CurrentPage);
            f.Main.Navigate(f.Main.Strategy);
        }
        var strategy = f.Main.Strategy;
        Assert.False(strategy.ApplyCommand.CanExecute(null));
        Assert.False(strategy.CanEdit);
        await strategy.ApplyCommand.ExecuteAsync(null);
        Assert.Same(strategy, f.Main.CurrentPage);
        Assert.Same(owner, f.Main.Session);
        Assert.Equal(bytes, File.ReadAllBytes(source));
        Assert.Single(f.Host.Workflow.Store.All());
        // Existing History page remains explicit, even when its journal read is blocked.
        journal.FailReads = false;
        f.Main.Navigate(f.Main.History);
        Assert.Same(f.Main.History, f.Main.CurrentPage);
        f.NoActions(owner);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KnownPendingWindowsSetupBlockerKeepsOrdinaryReportToolsWithoutEitherPrimary(bool review)
    {
        using var f = new Fixture(review ? [FixIds.GameModeOn] : []);
        f.Host.Profile.Os.PendingReboot = true;
        var owner = await f.Analyze(); var page = f.Main.Analysis;
        Assert.Null(page.AnalysisPrimaryAction);
        Assert.False(page.SkipToStrategyCommand.CanExecute(null));
        Assert.True(page.ExportShareHtmlCommand.CanExecute(null));
        Assert.True(page.ExportReportCommand.CanExecute(null));
        Assert.Contains("перезагруз", page.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(f.Reports()); f.NoActions(owner);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameOwnerReloadRetiresPrimaryBeforeAnyReentrantCompactNotification(bool review)
    {
        using var f = new Fixture(review ? [FixIds.GameModeOn] : []);
        var owner = await f.Analyze(); var page = f.Main.Analysis;
        var old = Assert.IsType<AnalysisViewModel.AnalysisPrimaryActionCard>(page.AnalysisPrimaryAction);
        Assert.Equal(review, old.IsReview);
        bool retired = false, compact = false;
        System.ComponentModel.PropertyChangedEventHandler callback = (_, e) =>
        {
            // Call a real page entry from the first retirement notification.
            // Its synchronous refresh must not republish a card mid-load.
            if (e.PropertyName == nameof(AnalysisViewModel.AnalysisPrimaryAction) && !retired)
            {
                retired = true;
                Assert.Null(page.AnalysisPrimaryAction);
                page.OnShown();
                Assert.Null(page.AnalysisPrimaryAction);
                Assert.False(page.ExecuteAnalysisPrimaryCommand.CanExecute(old));
            }
            else if (e.PropertyName == nameof(AnalysisViewModel.CompactAnalysisSummary) && !compact)
            {
                compact = true;
                Assert.Null(page.AnalysisPrimaryAction);
                Assert.False(page.ExecuteAnalysisPrimaryCommand.CanExecute(old));
                // Direct stale invocation must also fail, regardless of UI CanExecute.
                page.ExecuteAnalysisPrimaryCommand.Execute(old);
                Assert.Same(page, f.Main.CurrentPage);
                Assert.Empty(f.Reports());
            }
        };
        page.PropertyChanged += callback;
        try { page.Load(owner, page.Errors.ToList()); }
        finally { page.PropertyChanged -= callback; }
        Assert.True(retired); Assert.True(compact);
        var fresh = Assert.IsType<AnalysisViewModel.AnalysisPrimaryActionCard>(page.AnalysisPrimaryAction);
        Assert.Equal(review, fresh.IsReview);
        Assert.NotSame(old, fresh);
        Assert.True(page.ExecuteAnalysisPrimaryCommand.CanExecute(fresh));
        Assert.False(page.ExecuteAnalysisPrimaryCommand.CanExecute(old));
        Assert.Same(page, f.Main.CurrentPage); Assert.Empty(f.Reports());
        f.NoActions(owner);
    }

    [Fact]
    public async Task PositiveCardDoesNotSilentlySwitchToReportWhenPolicyRemovesLastRow()
    {
        using var f = new Fixture(FixIds.GameModeOn);
        var owner = await f.Analyze(); var page = f.Main.Analysis;
        var old = Assert.IsType<AnalysisViewModel.AnalysisPrimaryActionCard>(page.AnalysisPrimaryAction);
        Assert.True(old.IsReview);
        Assert.True(page.ShowOptionalAnalysisRoutes);
        var optionalNotifications = new List<bool>();
        page.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(AnalysisViewModel.ShowOptionalAnalysisRoutes)) optionalNotifications.Add(page.ShowOptionalAnalysisRoutes); };
        f.Host.Settings.ExcludedFixIds.Add(FixIds.GameModeOn);
        Assert.False(page.ShowOptionalAnalysisRoutes);
        Assert.False(page.ExecuteAnalysisPrimaryCommand.CanExecute(old));
        page.ExecuteAnalysisPrimaryCommand.Execute(old);
        Assert.Same(page, f.Main.CurrentPage); Assert.Empty(f.Reports());
        f.Main.Navigate(f.Main.Home); f.Main.Navigate(page);
        var fresh = Assert.IsType<AnalysisViewModel.AnalysisPrimaryActionCard>(page.AnalysisPrimaryAction);
        Assert.False(fresh.IsReview); Assert.NotSame(old, fresh);
        Assert.False(page.ShowOptionalAnalysisRoutes);
        Assert.NotEmpty(optionalNotifications); Assert.All(optionalNotifications, value => Assert.False(value));
        Assert.Empty(f.Reports()); f.NoActions(owner);
    }
}
