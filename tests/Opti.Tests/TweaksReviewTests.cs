using Opti.Analysis;
using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Cleanup;
using Opti.Workflow.Measuring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class TweaksReviewTests : IDisposable
{
    // Одна и та же имитация реестра для показа, записи и отката. Системные действия недоступны.
    private sealed class Services : IAppServices, IStateBackend
    {
        public string DataDir { get; } = Directory.CreateTempSubdirectory("opti-tweaks-review-").FullName;
        public InMemoryBackend Registry { get; } = new(ChangeType.Registry);
        public string? Unreadable { get; set; }
        public bool JournalLocked { get; set; }
        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target) => target == Unreadable ? throw new UnauthorizedAccessException() : Registry.Read(target);
        public void Write(string target, StateValue value) => Registry.Write(target, value);
        public int OsBuild { get; set; } = 26100;
        public List<string> Questions { get; } = [];
        public List<string> Links { get; } = [];
        public Func<Task<bool>> Decision { get; set; } = () => Task.FromResult(true);
        public Task<bool> ConfirmAsync(string title, string message) { Questions.Add(message); return Decision(); }
        public void OpenPath(string pathOrUrl) => Links.Add(pathOrUrl);
        public OptiSettings Settings { get; } = new() { CheckForUpdates = false };
        private readonly InMemoryChangeJournal _journal = new();
        public IChangeJournal Journal => JournalLocked ? throw new IOException() : _journal;
        public TuneWorkflow Workflow { get; }
        public TweakService Tweaks { get; }
        public Services()
        {
            var backends = new BackendRegistry([this]);
            Workflow = new TuneWorkflow(Settings, new SessionStore(Path.Combine(DataDir, "sessions")), backends, _journal);
            Tweaks = new TweakService(backends, _journal);
        }
        public string AppVersion => "test";
        public string ReportsDir => DataDir;
        public string? StartupNotice => null;
        public string ResumeExePath => throw new NotSupportedException();
        public void RestartComputer() => throw new NotSupportedException();
        public Task<AnalysisResult> AnalyzeAsync(IProgress<string> progress, CancellationToken ct) => throw new NotSupportedException();
        public bool IsModeAvailable(MeasureMode mode) => false;
        public IMeasureRunner CreateRunner(MeasureMode mode) => throw new NotSupportedException();
        public Task<UpdateInfo?> CheckForUpdatesAsync() => throw new NotSupportedException();
        public IReadOnlyList<ICleanupTarget> CleanupTargets() => [];
    }

    private readonly Services _services = new();
    private InMemoryBackend Registry => _services.Registry;
    public void Dispose() => Directory.Delete(_services.DataDir, true);
    private TweaksViewModel Page()
    {
        var main = new MainViewModel(_services);
        main.Navigate(main.Tweaks);
        main.Tweaks.ConfigPath = Path.Combine(_services.DataDir, "opti-tweaks.json");
        return main.Tweaks;
    }

    private static Tweak T(string id) => TweakCatalog.Find(id)!;
    private static string Key(string id, int index = 0)
    {
        var v = T(id).Values[index];
        return Targets.Reg(v.Key, v.Name);
    }
    private static TweakItem Item(TweaksViewModel page, string id) =>
        page.Groups.SelectMany(g => g.Items).Single(i => i.Tweak.Id == id);

    [Fact]
    public async Task UnreadableIsNotOff_CannotEnableOrReplaceSavedFile_RefreshRecovers()
    {
        _services.Unreadable = Key("NO_AD_ID");
        Registry.Seed(_services.Unreadable, StateValue.DWord(0));
        var page = Page();
        page.Search = T("NO_AD_ID").Title;
        var item = Item(page, "NO_AD_ID");
        Assert.False(item.IsAvailable);
        Assert.False(item.CanToggle);
        Assert.Contains("прочитать", item.ApplyText);
        Assert.Contains("недоступно: 1", page.Summary);
        Assert.False(page.EnableRecommendedCommand.CanExecute(null));
        Assert.False(page.DisableAllCommand.CanExecute(null));
        item.IsOn = true;
        const string saved = """["NO_AD_ID"]""";
        File.WriteAllText(page.ConfigPath, saved);
        await page.EnableRecommendedCommand.ExecuteAsync(null);
        await page.ImportConfigCommand.ExecuteAsync(null);
        page.ExportConfigCommand.Execute(null);
        Assert.Equal(saved, File.ReadAllText(page.ConfigPath));
        Assert.Contains("не сохранён", page.Main.Toast);
        Assert.Empty(_services.Questions);
        Assert.Empty(_services.Journal.GetSessions());
        Assert.Empty(Registry.Writes);

        _services.Unreadable = null;
        page.RefreshCommand.Execute(null);
        Assert.True(Item(page, "NO_AD_ID").IsExternal);
        Assert.Contains("без записи Opti: 1", page.Summary);
    }

    [Theory]
    [InlineData(0, "неизвестна")]
    [InlineData(19045, "19045")]
    public void BuildGatedOrWrongValueKind_CannotBeForced(int build, string explanation)
    {
        _services.OsBuild = build;
        Registry.Seed(Key("NO_AD_ID"), StateValue.Str("0")); // не DWORD
        var page = Page();
        var gated = Item(page, "CLASSIC_CONTEXT_MENU");
        var wrong = Item(page, "NO_AD_ID");
        Assert.Contains(explanation, gated.ApplyText);
        Assert.Contains("22000", gated.ApplyText);
        Assert.Contains("формат", wrong.ApplyText);
        Assert.False(gated.CanToggle);
        Assert.False(wrong.CanToggle);
        Assert.False(wrong.IsExternal);
        gated.IsOn = wrong.IsOn = true;
        Assert.Empty(Registry.Writes);
        Assert.Empty(_services.Journal.GetSessions());
    }

    [Fact]
    public async Task JournalFailure_BlocksBothDirectionsRatherThanAssumingOwnership()
    {
        _services.Tweaks.Enable(T("FAST_MENUS"));
        Registry.Writes.Clear();
        _services.JournalLocked = true;
        var page = Page();
        var row = Item(page, "FAST_MENUS");
        Assert.Contains("Журнал", row.ApplyText);
        Assert.False(row.IsExternal);
        Assert.False(row.CanToggle);
        Item(page, "NO_AD_ID").IsOn = true;
        await page.DisableAllCommand.ExecuteAsync(null);
        await page.EnableRecommendedCommand.ExecuteAsync(null);
        Assert.Empty(_services.Questions);
        Assert.Empty(Registry.Writes);
        _services.JournalLocked = false;
        page.RefreshCommand.Execute(null);
        Assert.True(Item(page, "FAST_MENUS").CanToggle);
    }

    [Fact]
    public void PartialUserSetting_ShowsOnlyMissingPartWillChange_UndoDoesNotResetExistingValue()
    {
        Registry.Seed(Key("EDGE_NO_BACKGROUND"), StateValue.DWord(0));
        var page = Page();
        var item = Item(page, "EDGE_NO_BACKGROUND");
        Assert.Contains("1 из 2", item.ApplyText);
        Assert.Contains("Весь ПК", item.ImpactText);
        Assert.Contains("перезагрузки", item.ImpactText);
        item.IsOn = true;
        Assert.True(item.IsOn);
        Assert.Contains("всех сеансов", item.ApplyText);
        item.IsOn = false;
        Assert.Null(item.Error);
        Assert.Equal(2, Registry.Writes.Count);
        Assert.All(Registry.Writes, w => Assert.Equal(Key("EDGE_NO_BACKGROUND", 1), w.Target));
        Assert.Equal(StateValue.DWord(0), Registry.Read(Key("EDGE_NO_BACKGROUND")));
    }

    [Fact]
    public void DetachedHiddenAndExternallyChangedRows_CannotWrite()
    {
        var page = Page();
        var old = Item(page, "NO_AD_ID");
        page.RefreshCommand.Execute(null);
        old.IsOn = true;
        var hidden = Item(page, "NO_AD_ID");
        page.Search = T("FAST_MENUS").Title;
        hidden.IsOn = true;
        var shown = Item(page, "FAST_MENUS");
        Registry.Seed(Key("FAST_MENUS"), StateValue.Str("280")); // флаг по-прежнему выключен
        shown.IsOn = true;
        Assert.False(shown.IsOn);
        Assert.Contains("изменилось", shown.Error);
        Assert.Equal(StateValue.Str("280"), Registry.Read(Key("FAST_MENUS")));
        Assert.Empty(Registry.Writes);
        Assert.Empty(_services.Journal.GetAll());
        Assert.Null(page.PendingText);
    }

    [Fact]
    public async Task Recommended_OnlyVisibleReviewedRows_AndManualFollowUpsAccumulate()
    {
        var page = Page();
        page.Search = T("FAST_MENUS").Title;
        Assert.Equal("Посмотреть рекомендации (1)…", page.RecommendedLabel);
        await page.EnableRecommendedCommand.ExecuteAsync(null);
        var question = Assert.Single(_services.Questions);
        Assert.Contains(T("FAST_MENUS").Title, question);
        Assert.Contains("Текущий пользователь", question);
        Assert.Contains("после повторного входа", question);
        Assert.DoesNotContain(T("NO_AD_ID").Title, question);
        Assert.Equal(Key("FAST_MENUS"), Assert.Single(Registry.Writes).Target);
        Assert.False(page.EnableRecommendedCommand.CanExecute(null));
        Assert.True(page.DisableAllCommand.CanExecute(null));
        page.Search = null;
        Item(page, "SHOW_EXTENSIONS").IsOn = true;
        Item(page, "EDGE_NO_BACKGROUND").IsOn = true;
        page.RefreshCommand.Execute(null);
        Assert.Contains("Проводник вручную", page.PendingText);
        Assert.Contains("выхода", page.PendingText);
        Assert.Contains("перезагрузки", page.PendingText);
    }

    [Fact]
    public async Task Recommended_PreviewLabelAndFilteredCount_MakeNoChangesBeforeConsentOrOnDecline()
    {
        var page = Page();
        page.Search = "not-a-real-tweak-query";
        Assert.Equal("Посмотреть рекомендации (0)…", page.RecommendedLabel);
        Assert.False(page.EnableRecommendedCommand.CanExecute(null));
        page.Search = T("FAST_MENUS").Title;
        Assert.Equal("Посмотреть рекомендации (1)…", page.RecommendedLabel);
        Assert.True(page.EnableRecommendedCommand.CanExecute(null));
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _services.Decision = () => decision.Task;
        var review = page.EnableRecommendedCommand.ExecuteAsync(null);
        try
        {
            Assert.False(review.IsCompleted);
            Assert.True(page.IsBusy);
            var question = Assert.Single(_services.Questions);
            Assert.Contains(T("FAST_MENUS").Title, question);
            Assert.DoesNotContain(T("NO_AD_ID").Title, question);
            Assert.Empty(Registry.Writes);
            Assert.Empty(_services.Journal.GetAll());
            Assert.Null(page.PendingText);
        }
        finally { decision.TrySetResult(false); await review; }
        Assert.False(page.IsBusy);
        Assert.Equal("Посмотреть рекомендации (1)…", page.RecommendedLabel);
        Assert.True(page.EnableRecommendedCommand.CanExecute(null));
        Assert.Empty(Registry.Writes);
        Assert.Empty(_services.Journal.GetAll());
        Assert.Null(page.PendingText);
    }

    [Fact]
    public async Task Recommended_DecliningSecondPageWritesNothing()
    {
        var page = Page();
        _services.Decision = () => Task.FromResult(_services.Questions.Count == 1);
        await page.EnableRecommendedCommand.ExecuteAsync(null);
        Assert.Equal(2, _services.Questions.Count);
        Assert.Empty(_services.Journal.GetSessions());
        Assert.Empty(Registry.Writes);
        Assert.Null(page.PendingText);
        Assert.False(page.IsBusy);
    }

    [Theory]
    [InlineData("filter")]
    [InlineData("reload")]
    [InlineData("page")]
    [InlineData("session")]
    public async Task Confirmation_BlocksReentryAndDirectClicks_ThenAbortsOnContextChange(string change)
    {
        var page = Page();
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _services.Decision = () => decision.Task;
        File.WriteAllText(page.ConfigPath, """["FAST_MENUS"]""");
        var import = page.ImportConfigCommand.ExecuteAsync(null);
        Assert.True(page.IsBusy);
        Item(page, "NO_AD_ID").IsOn = true;
        await page.EnableRecommendedCommand.ExecuteAsync(null);
        Assert.Single(_services.Questions);
        Assert.Empty(Registry.Writes);
        switch (change)
        {
            case "filter": page.Search = "поиск"; page.Search = null; break;
            case "reload": page.Load(); break;
            case "page": page.Main.Navigate(page.Main.Home); break;
            case "session": page.Main.Session = new TuneSession(); break;
        }
        decision.SetResult(true);
        await import;
        Assert.False(page.IsBusy);
        Assert.Empty(Registry.Writes);
        Assert.Empty(_services.Journal.GetSessions());
        Assert.Null(page.PendingText);
    }

    [Theory]
    [InlineData("different-off")]
    [InlineData("unreadable")]
    [InlineData("journal")]
    public async Task Import_PreflightsEvenLastItemBeforeFirstWrite(string change)
    {
        var page = Page();
        File.WriteAllText(page.ConfigPath, """["FAST_MENUS","NO_AD_ID"]""");
        _services.Decision = () =>
        {
            if (change == "different-off") Registry.Seed(Key("NO_AD_ID"), StateValue.DWord(1));
            if (change == "unreadable") _services.Unreadable = Key("NO_AD_ID");
            if (change == "journal") _services.JournalLocked = true;
            return Task.FromResult(true);
        };
        await page.ImportConfigCommand.ExecuteAsync(null);
        _services.JournalLocked = false;
        Assert.Single(_services.Questions);
        Assert.Contains("Ничего не изменено", page.Main.Toast);
        Assert.Empty(Registry.Writes);
        Assert.Empty(_services.Journal.GetSessions());
        Assert.Null(page.PendingText);
    }

    [Fact]
    public async Task Undo_ReviewsHiddenRowsAcrossSessions_RejectsReplacedLayerEvenAtIdenticalValue()
    {
        _services.Tweaks.Enable(T("FAST_MENUS"), "before");
        _services.Tweaks.Enable(T("NO_AD_ID"), "later");
        var page = Page();
        page.Search = T("FAST_MENUS").Title;
        Assert.Contains("(2)", page.UndoLabel);
        _services.Decision = () =>
        {
            _services.Tweaks.Disable(T("NO_AD_ID"));
            _services.Tweaks.Enable(T("NO_AD_ID"), "replacement");
            Registry.Writes.Clear();
            return Task.FromResult(true);
        };

        await page.DisableAllCommand.ExecuteAsync(null);

        var question = Assert.Single(_services.Questions);
        Assert.Contains("всех сеансах", question);
        Assert.Contains(T("FAST_MENUS").Title, question);
        Assert.Contains(T("NO_AD_ID").Title, question);
        Assert.Contains("Ничего не изменено", page.Main.Toast);
        Assert.Empty(Registry.Writes);
        Assert.True(_services.Tweaks.IsOn(T("FAST_MENUS")));
        Assert.True(_services.Tweaks.IsOn(T("NO_AD_ID")));
        Assert.Null(page.PendingText);
    }

    [Fact]
    public async Task Undo_WhenNextLayerIsReplacedDuringFirstWrite_StopsWithoutUndoingReplacement()
    {
        _services.Tweaks.Enable(T("FAST_MENUS"));
        _services.Tweaks.Enable(T("NO_AD_ID"));
        Registry.Writes.Clear();
        var page = Page();
        var journal = _services.Journal;
        Registry.FailWriteWhen = target =>
        {
            if (target == Key("FAST_MENUS"))
            {
                var prior = journal.GetActiveLatest(ChangeType.Registry, Key("NO_AD_ID"))!;
                journal.MarkRolledBack(prior.Id, DateTimeOffset.Now);
                journal.Append(new ChangeRecord
                {
                    Type = prior.Type, Target = prior.Target, FixId = prior.FixId, SessionId = "replacement",
                    Before = StateValue.DWord(1), After = prior.After,
                });
            }
            return false;
        };

        await page.DisableAllCommand.ExecuteAsync(null);

        Assert.Equal(Key("FAST_MENUS"), Assert.Single(Registry.Writes).Target);
        Assert.Equal("replacement", journal.GetActiveLatest(ChangeType.Registry, Key("NO_AD_ID"))?.SessionId);
        Assert.True(_services.Tweaks.IsOn(T("NO_AD_ID")));
        Assert.Contains("Выключено твиков: 1", page.Main.Toast);
        Assert.Contains("Не подтверждено: 1", page.Main.Toast);
        Assert.Contains("изменилось", Item(page, "NO_AD_ID").Error);
    }

    [Fact]
    public async Task FailedWrite_DoesNotCountAsSuccessOrReportNeedToRestart()
    {
        var page = Page();
        page.Search = T("FAST_MENUS").Title;
        Registry.FailWriteWhen = _ => true;
        await page.EnableRecommendedCommand.ExecuteAsync(null);
        Assert.NotNull(Item(page, "FAST_MENUS").Error);
        Assert.False(Item(page, "FAST_MENUS").IsOn);
        Assert.Contains("Включено рекомендаций: 0", page.Main.Toast);
        Assert.Contains("Не подтверждено: 1", page.Main.Toast);
        Assert.Null(page.PendingText);
    }

    [Fact]
    public void OnlyVisibleCatalogSourceCanBeOpened()
    {
        var page = Page();
        var url = T("EDGE_NO_BACKGROUND").Link!;
        page.OpenLinkCommand.Execute("file:///C:/test.exe");
        page.OpenLinkCommand.Execute(url + "/other");
        page.OpenLinkCommand.Execute(url);
        page.Search = T("NO_AD_ID").Title;
        page.OpenLinkCommand.Execute(url);
        Assert.Equal(url, Assert.Single(_services.Links));
    }
}
