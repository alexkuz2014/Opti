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

public sealed class PrintScreenConsentTests : IDisposable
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

    private const string Target = @"HKCU\Control Panel\Keyboard|PrintScreenKeyForSnippingEnabled";
    private const string Companion = @"HKCU\Control Panel\Keyboard|InitialKeyboardIndicators";
    private static readonly Tweak Choice = TweakCatalog.Find("PRINTSCREEN_SNIPPING")!;
    private static readonly StateValue Off = StateValue.DWord(0), On = StateValue.DWord(1);
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-shortcut-pref-");
    private readonly Services _target;
    private InMemoryBackend Registry => _target.Registry;

    public PrintScreenConsentTests() => _target = new Services(_dir.FullName);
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
        source.Registry.Seed(Target, On);
        source.Registry.Seed(Companion, StateValue.Str("2"));
        var page = Page(source);
        page.ExportConfigCommand.Execute(null);
        Assert.True(File.Exists(page.ConfigPath), page.Main.Toast);
        Assert.Empty(source.Registry.Writes);
        Registry.Seed(Companion, StateValue.Str("2"));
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
    [InlineData(17762)]
    public async Task UnknownOrEarlierBuildSkipsEvenTheReadDuringImportAndDirectToggle(int build)
    {
        Export();
        _target.OsBuild = build;
        var page = Page(_target);
        Assert.False(Row(page).CanToggle);
        Row(page).IsOn = true;
        await page.ImportConfigCommand.ExecuteAsync(null);
        Assert.DoesNotContain(Target, _target.Reads);
        Assert.Empty(_target.Questions);
        Assert.Empty(_target.Journal.GetSessions());
        Unchanged(StateValue.Missing);
    }

    [Fact]
    public void ReviewedEntryChecksBuildBeforeReadingAndRequiresTheExactBaseline()
    {
        Registry.Seed(Target, Off);
        foreach (int build in new[] { 0, 17762 })
            Assert.Throws<ChangeAbortedException>(() => _target.Tweaks.EnableReviewedPrintScreen(Off, build));
        Assert.Empty(_target.Reads);
        Assert.Throws<ChangeAbortedException>(() => _target.Tweaks.EnableReviewedPrintScreen(StateValue.Missing, 17763));
        Unchanged(Off);
        Registry.Seed(Target, StateValue.Missing);
        Assert.Throws<ChangeAbortedException>(() => _target.Tweaks.EnableReviewedPrintScreen(Off, 26100));
        Unchanged(StateValue.Missing);
        Assert.Empty(_target.Journal.GetSessions());
    }

    [Fact]
    public void ExistingPreferenceIsNotClaimedAndCreatesNoSession()
    {
        Registry.Seed(Target, On);
        Assert.True(_target.Tweaks.IsOn(Choice));
        Assert.False(_target.Tweaks.EnableIfNeeded(Choice));
        Assert.Null(_target.Tweaks.DisableOwned(Choice));
        Assert.Empty(_target.Journal.GetSessions());
        Unchanged(On);
    }

    [Fact]
    public void UnknownValuesOrReadErrorsDoNotPermitReplacement()
    {
        foreach (var state in new[] { StateValue.Str("1"), StateValue.Str("0"), StateValue.DWord(2) })
        {
            Registry.Seed(Target, state);
            Assert.False(_target.Tweaks.IsOn(Choice));
            Assert.Throws<ChangeAbortedException>(() => _target.Tweaks.Enable(Choice));
            Unchanged(state);
        }
        Registry.Seed(Target, Off);
        _target.Unreadable = true;
        Assert.Throws<ChangeAbortedException>(() => _target.Tweaks.Enable(Choice));
        Assert.Empty(_target.Journal.GetSessions());
        Unchanged(Off);
    }

    [Fact]
    public void NoOtherKeyboardPreferenceTypeOrDirectionCanUseThisChoice()
    {
        var flag = Assert.Single(Choice.Values);
        var other = Assert.Single(TweakCatalog.Find("NUMLOCK_ON")!.Values);
        foreach (var values in new[] { new[] { flag, other }, new[] { flag with { Kind = "String" } },
                     new[] { flag with { On = "0" } } })
        {
            var variant = new Tweak { Id = Choice.Id, Category = Choice.Category, Title = Choice.Title,
                Description = Choice.Description, Values = values, MinBuild = Choice.MinBuild };
            Assert.Throws<ChangeAbortedException>(() => _target.Tweaks.Enable(variant));
            Assert.Throws<ChangeAbortedException>(() => _target.Tweaks.DisableOwned(variant));
        }
        Unchanged(StateValue.Missing);
    }

    [Fact]
    public void ChangedAtJournalReadIsNeverOverwrittenOrClaimed()
    {
        foreach (var next in new[] { Off, On, StateValue.DWord(2) })
        {
            Registry.Seed(Target, StateValue.Missing);
            _target.Newer = next;
            Assert.Throws<ChangeAbortedException>(() => _target.Tweaks.Enable(Choice));
            Unchanged(next);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MinimumBuildMixedPresetOnlyChangesTheReviewedShortcutAndRestoresItsExactBaseline(bool explicitOff)
    {
        Export();
        var original = explicitOff ? Off : StateValue.Missing;
        Registry.Seed(Target, original);
        _target.OsBuild = 17763;
        var page = Page(_target);
        Assert.True(Row(page).CanToggle);
        Assert.False(Row(page).Recommended);
        Assert.DoesNotContain(Choice.Id, TweakCatalog.MaxOptimizeIds);
        await page.ImportConfigCommand.ExecuteAsync(null);
        var review = Assert.Single(_target.Questions);
        Assert.Contains(Choice.Title, review);
        Assert.Contains("Текущий пользователь", review);
        Assert.Contains("после повторного входа", review);
        Assert.DoesNotContain(TweakCatalog.Find("NUMLOCK_ON")!.Title, review);
        Assert.Equal((Target, On), Assert.Single(Registry.Writes));
        Assert.Equal(original, Assert.Single(_target.Journal.GetAll()).Previous);
        Assert.Contains("выхода", page.PendingText);
        Assert.Null(Row(page).Error);
        Row(page).IsOn = false;
        Assert.Null(Row(page).Error);
        Assert.Equal(original, Registry.Read(Target));
        Assert.Equal(StateValue.Str("2"), Registry.Read(Companion));
        Assert.Equal(new[] { (Target, On), (Target, original) }, Registry.Writes);
        Assert.Null(_target.Tweaks.DisableOwned(Choice));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("changed")]
    [InlineData("build")]
    [InlineData("decline")]
    public async Task ImportDoesNotReplaceUnknownOrNewerChoices(string scenario)
    {
        Export();
        if (scenario == "unknown") Registry.Seed(Target, StateValue.DWord(3));
        _target.Approve = scenario != "decline";
        _target.DuringConfirmation = () =>
        {
            if (scenario == "changed") Registry.Seed(Target, Off);
            if (scenario == "build") { _target.OsBuild = 0; _target.Reads.Clear(); }
        };
        var page = Page(_target);
        await page.ImportConfigCommand.ExecuteAsync(null);
        if (scenario == "unknown") Assert.Empty(_target.Questions);
        else Assert.Single(_target.Questions);
        if (scenario == "build") Assert.DoesNotContain(Target, _target.Reads);
        Assert.Null(page.PendingText);
        Unchanged(scenario == "unknown" ? StateValue.DWord(3) : scenario == "changed" ? Off : StateValue.Missing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LaterEditsAndUnavailableStateAreNotOverwrittenByUndo(bool unavailable)
    {
        _target.Tweaks.Enable(Choice);
        if (unavailable) _target.Unreadable = true;
        else Registry.Seed(Target, Off);
        Assert.True(_target.Tweaks.DisableOwned(Choice)!.RequiresReview);
        Assert.Single(Registry.Writes);
        Assert.False(Assert.Single(_target.Journal.GetAll()).RolledBack);
        Assert.Equal(unavailable ? On : Off, Registry.Read(Target));
    }
}
