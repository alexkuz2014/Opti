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

public sealed class TaskbarSearchConsentTests : IDisposable
{
    private sealed class Services : IAppServices, IStateBackend
    {
        public Services(string folder)
        {
            DataDir = folder;
            var backends = new BackendRegistry([this]);
            Workflow = new TuneWorkflow(Settings, new SessionStore(Path.Combine(folder, "sessions")), backends, Journal);
            Tweaks = new TweakService(backends, Journal);
        }

        public readonly InMemoryBackend Registry = new(ChangeType.Registry);
        public readonly List<string> Reads = [], Questions = [];
        public int OsBuild { get; set; } = 26100;
        public bool Approve = true, Unreadable;
        public Action? DuringConfirmation;
        public StateValue? Newer;
        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target)
        {
            Reads.Add(target);
            if (target == Target && Unreadable) throw new IOException();
            var result = Registry.Read(target);
            if (target == Target && Newer is { } next)
            {
                Registry.Seed(target, next);
                Newer = null;
            }
            return result;
        }
        public void Write(string target, StateValue value) => Registry.Write(target, value);
        public Task<bool> ConfirmAsync(string title, string message)
        {
            Questions.Add(message);
            DuringConfirmation?.Invoke();
            return Task.FromResult(Approve);
        }
        public OptiSettings Settings { get; } = new() { CheckForUpdates = false };
        public IChangeJournal Journal { get; } = new InMemoryChangeJournal();
        public TuneWorkflow Workflow { get; }
        public TweakService Tweaks { get; }
        public string DataDir { get; }
        public string ReportsDir => DataDir;
        public string? StartupNotice => null;
        public string AppVersion => "test";
        public string ResumeExePath => throw new NotSupportedException();
        public void RestartComputer() => throw new NotSupportedException();
        public void OpenPath(string pathOrUrl) => throw new NotSupportedException();
        public Task<AnalysisResult> AnalyzeAsync(IProgress<string> progress, CancellationToken ct) => throw new NotSupportedException();
        public bool IsModeAvailable(MeasureMode mode) => false;
        public IMeasureRunner CreateRunner(MeasureMode mode) => throw new NotSupportedException();
        public Task<UpdateInfo?> CheckForUpdatesAsync() => throw new NotSupportedException();
        public IReadOnlyList<ICleanupTarget> CleanupTargets() => [];
    }

    private const string Target = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Search|SearchboxTaskbarMode";
    private const string Companion = @"HKCU\Control Panel\Desktop|MenuShowDelay";
    private static readonly Tweak Choice = TweakCatalog.Find("NO_SEARCH_BOX")!;
    private static readonly StateValue Hidden = StateValue.DWord(0), Icon = StateValue.DWord(1), Box = StateValue.DWord(2);
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-taskbar-search-");
    private readonly Services _target;
    private InMemoryBackend Registry => _target.Registry;

    public TaskbarSearchConsentTests() => _target = new Services(_dir.FullName);
    public void Dispose() => _dir.Delete(true);

    private TweaksViewModel Page(Services services)
    {
        var main = new MainViewModel(services);
        main.Navigate(main.Tweaks);
        main.Tweaks.ConfigPath = Path.Combine(_dir.FullName, "preset.json");
        return main.Tweaks;
    }

    private void Export()
    {
        var source = new Services(_dir.FullName);
        source.Registry.Seed(Target, Hidden);
        source.Registry.Seed(Companion, StateValue.Str("100"));
        var page = Page(source);
        page.ExportConfigCommand.Execute(null);
        Assert.Contains(Choice.Id, File.ReadAllText(page.ConfigPath));
        Assert.Empty(source.Registry.Writes);
        Registry.Seed(Companion, StateValue.Str("100"));
    }

    private static TweakItem Row(TweaksViewModel page) =>
        page.Groups.SelectMany(g => g.Items).Single(i => i.Tweak.Id == Choice.Id);

    private void Unchanged(StateValue expected)
    {
        Assert.Empty(Registry.Writes);
        Assert.Empty(_target.Journal.GetAll());
        Assert.Equal(expected, Registry.Read(Target));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(19044)]
    [InlineData(22000)]
    [InlineData(22621)]
    [InlineData(26120)]
    [InlineData(29000)]
    public async Task UnknownOrAmbiguousBuildSkipsThisPreferenceBeforeAnyRead(int build)
    {
        Export();
        _target.OsBuild = build;
        Registry.Seed(Target, Hidden);
        var page = Page(_target);
        Assert.False(Row(page).CanToggle);
        Assert.False(_target.Tweaks.IsAvailable(Choice, build));
        Assert.Contains("сборк", Row(page).ApplyText);
        await page.ImportConfigCommand.ExecuteAsync(null);
        Assert.Empty(_target.Questions);
        page.ExportConfigCommand.Execute(null);
        var saved = File.ReadAllText(page.ConfigPath);
        Assert.DoesNotContain(Choice.Id, saved);
        Assert.Contains("FAST_MENUS", saved);
        Assert.DoesNotContain(Target, _target.Reads);
        Unchanged(Hidden);
    }

    [Theory]
    [InlineData(19045, 1, "значок поиска")]
    [InlineData(19045, 2, "поле поиска")]
    [InlineData(22631, 3, "значок поиска с подписью")]
    [InlineData(26100, 1, "значок поиска")]
    [InlineData(26100, 2, "поле поиска")]
    [InlineData(26200, 3, "значок поиска с подписью")]
    [InlineData(28000, 3, "значок поиска с подписью")]
    [InlineData(26100, null, "режим не задан явно")]
    public async Task PreviewUsesTheReviewedModeAndUndoRestoresExactlyThatMode(int build, int? mode, string term)
    {
        Export();
        _target.OsBuild = build;
        var original = mode is { } n ? StateValue.DWord((uint)n) : StateValue.Missing;
        Registry.Seed(Target, original);
        var page = Page(_target);
        Assert.True(Row(page).CanToggle);
        Assert.False(Row(page).Recommended);
        Assert.DoesNotContain(Choice.Id, TweakCatalog.MaxOptimizeIds);
        if (mode is null) Assert.Contains("не задан явно", Row(page).ApplyText);
        await page.ImportConfigCommand.ExecuteAsync(null);
        var preview = Assert.Single(_target.Questions);
        Assert.Contains(term, preview);
        Assert.Contains("Текущий пользователь", preview);
        Assert.DoesNotContain(TweakCatalog.Find("FAST_MENUS")!.Title, preview);
        Assert.Equal((Target, Hidden), Assert.Single(Registry.Writes));
        Assert.Equal(original, Assert.Single(_target.Journal.GetAll()).Previous);
        Assert.True(Row(page).IsOn);
        Assert.Null(Row(page).Error);
        _target.Questions.Clear();
        await page.DisableAllCommand.ExecuteAsync(null);
        Assert.Contains("Вернуть прежнюю настройку поиска", Assert.Single(_target.Questions));
        Assert.Equal(original, Registry.Read(Target));
        Assert.Equal(new[] { (Target, Hidden), (Target, original) }, Registry.Writes);
        Assert.Equal(StateValue.Str("100"), Registry.Read(Companion));
        Assert.Null(Row(page).Error);
        Assert.Null(_target.Tweaks.DisableOwned(Choice));
    }

    [Theory]
    [InlineData(19045, 3)]
    [InlineData(19045, 4)]
    [InlineData(26100, 4)]
    [InlineData(26100, 0)]
    public async Task AlreadyHiddenAndUnknownModesAreNotClaimedOrOffered(int build, int mode)
    {
        Export();
        _target.OsBuild = build;
        var original = StateValue.DWord((uint)mode);
        Registry.Seed(Target, original);
        var page = Page(_target);
        Assert.False(Row(page).CanToggle);
        Assert.Equal(mode == 0, Row(page).IsExternal);
        await page.ImportConfigCommand.ExecuteAsync(null);
        Assert.Empty(_target.Questions);
        Assert.Empty(_target.Journal.GetSessions());
        Unchanged(original);
    }

    [Theory]
    [InlineData("choice")]
    [InlineData("known-build")]
    [InlineData("unknown-build")]
    [InlineData("decline")]
    public async Task ApprovalForOneModeOrBuildDoesNotAuthorizeAnother(string edit)
    {
        Export();
        Registry.Seed(Target, Icon);
        _target.Approve = edit != "decline";
        _target.DuringConfirmation = () =>
        {
            if (edit == "choice") Registry.Seed(Target, Box);
            if (edit == "known-build") _target.OsBuild = 19045;
            if (edit == "unknown-build") { _target.OsBuild = 0; _target.Reads.Clear(); }
        };
        var page = Page(_target);
        await page.ImportConfigCommand.ExecuteAsync(null);
        Assert.Single(_target.Questions);
        if (edit == "unknown-build") Assert.DoesNotContain(Target, _target.Reads);
        Assert.Empty(_target.Journal.GetSessions());
        Unchanged(edit == "choice" ? Box : Icon);
    }

    [Fact]
    public void UnsupportedReviewCannotEvenReadOrAcquireASession()
    {
        foreach (var (build, state) in new[] { (0, Icon), (22621, Box), (19045, StateValue.DWord(3)),
                     (26100, StateValue.DWord(4)), (26100, StateValue.Str("1")) })
            Assert.Throws<ChangeAbortedException>(() => _target.Tweaks.EnableReviewedTaskbarSearch(state, build));
        Assert.Empty(_target.Reads);
        Assert.Empty(_target.Journal.GetSessions());
        Unchanged(StateValue.Missing);
    }

    [Fact]
    public void ApprovalIsForTheExactModeAndAbsenceIsNotAVisibleMode()
    {
        Registry.Seed(Target, Box);
        Assert.Throws<ChangeAbortedException>(() => _target.Tweaks.EnableReviewedTaskbarSearch(Icon, 26100));
        Assert.Throws<ChangeAbortedException>(() => _target.Tweaks.EnableReviewedTaskbarSearch(StateValue.Missing, 26100));
        Unchanged(Box);
        Registry.Seed(Target, Hidden);
        Assert.False(_target.Tweaks.EnableReviewedTaskbarSearch(Hidden, 26100));
        Assert.Empty(_target.Journal.GetSessions());
        Unchanged(Hidden);
    }

    [Fact]
    public void LaterChangeBetweenPreflightAndJournalReadIsNotReplaced()
    {
        Registry.Seed(Target, Icon);
        _target.Newer = Box;
        Assert.Throws<ChangeAbortedException>(() => _target.Tweaks.EnableReviewedTaskbarSearch(Icon, 19045));
        Unchanged(Box);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UndoLeavesLaterAndUnreadableValuesUntouched(bool unreadable)
    {
        Registry.Seed(Target, Icon);
        Assert.True(_target.Tweaks.EnableReviewedTaskbarSearch(Icon, 19045));
        if (unreadable) _target.Unreadable = true;
        else Registry.Seed(Target, Box);
        Assert.True(_target.Tweaks.DisableOwned(Choice)!.RequiresReview);
        Assert.Single(Registry.Writes);
        Assert.False(Assert.Single(_target.Journal.GetAll()).RolledBack);
        Assert.Equal(unreadable ? Hidden : Box, Registry.Read(Target));
    }

    [Fact]
    public void UnreviewedCallHasNoAuthorityAndWrongTypesAreNeverOn()
    {
        Registry.Seed(Target, Icon);
        Assert.Throws<ChangeAbortedException>(() => _target.Tweaks.Enable(Choice));
        Assert.Empty(_target.Reads);
        Unchanged(Icon);
        Registry.Seed(Target, StateValue.Str("0"));
        Assert.False(_target.Tweaks.IsOn(Choice));
        Assert.False(Row(Page(_target)).CanToggle);
        Unchanged(StateValue.Str("0"));
    }
}
