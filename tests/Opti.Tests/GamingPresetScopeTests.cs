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

public sealed class GamingPresetScopeTests : IDisposable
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
        public Action? AfterRowCheck;
        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target)
        {
            Reads.Add(target);
            var value = Registry.Read(target);
            // Для одного твика: просмотр набора, сверка всего выбора, затем сверка строки.
            if (Reads.Count == 3 && Questions.Count == 1) AfterRowCheck?.Invoke();
            return value;
        }
        public void Write(string target, StateValue value) => Registry.Write(target, value);
        public Task<bool> ConfirmAsync(string title, string message) { Questions.Add(message); return Task.FromResult(true); }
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

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-gaming-preset-");
    private readonly Services _target;
    private const string Button = "NO_GAMEBAR_BUTTON", Visual = "NO_TRANSPARENCY", Tips = "NO_GAMEBAR_TIPS";
    private static string Key(Tweak t) => Targets.Reg(t.Values.Single().Key, t.Values.Single().Name);
    private static TweakItem Row(TweaksViewModel page, Tweak t) =>
        page.Groups.SelectMany(g => g.Items).Single(i => i.Tweak.Id == t.Id);

    public GamingPresetScopeTests() => _target = new Services(_dir.FullName);
    public void Dispose() => _dir.Delete(true);

    private TweaksViewModel Page(Services services)
    {
        var main = new MainViewModel(services);
        main.Navigate(main.Tweaks);
        main.Tweaks.ConfigPath = Path.Combine(_dir.FullName, "selection.json");
        services.Reads.Clear();
        return main.Tweaks;
    }

    private TweaksViewModel Preset(Tweak requested, StateValue before, bool includeTips = false)
    {
        var source = new Services(_dir.FullName);
        source.Registry.Seed(Key(requested), StateValue.DWord(0));
        if (includeTips) source.Registry.Seed(Key(TweakCatalog.Find(Tips)!), StateValue.DWord(0));
        var page = Page(source);
        page.ExportConfigCommand.Execute(null);
        Assert.True(File.Exists(page.ConfigPath), page.Main.Toast);
        Assert.Empty(source.Registry.Writes);

        _target.Registry.Seed(Key(requested), before);
        return Page(_target);
    }

    [Fact]
    public void ReviewedEntryNeverAcceptsOtherControlsOrAnUnknownBaseline()
    {
        Assert.Throws<ChangeAbortedException>(() =>
            _target.Tweaks.EnableReviewedImmediateGaming(TweakCatalog.Find(Tips)!, StateValue.Missing));
        foreach (var invalid in new[] { StateValue.DWord(0), StateValue.DWord(2), StateValue.Str("1") })
            Assert.Throws<ChangeAbortedException>(() =>
                _target.Tweaks.EnableReviewedImmediateGaming(TweakCatalog.Find(Button)!, invalid));
        Assert.Empty(_target.Reads);
        Assert.Empty(_target.Registry.Writes);
        Assert.Empty(_target.Journal.GetSessions());
        Assert.Empty(_target.Journal.GetAll());
    }

    [Theory]
    [InlineData(Button)]
    [InlineData(Visual)]
    public async Task UnrecognizedModeIsNotPreviewedButTheKnownSiblingRemainsReviewable(string id)
    {
        var tweak = TweakCatalog.Find(id)!;
        var sibling = TweakCatalog.Find(Tips)!;
        var page = Preset(tweak, StateValue.DWord(2), includeTips: true);
        await page.ImportConfigCommand.ExecuteAsync(null);

        Assert.False(Row(page, tweak).CanToggle);
        var review = Assert.Single(_target.Questions);
        Assert.DoesNotContain(tweak.Title, review);
        Assert.Contains(sibling.Title, review);
        Assert.Contains("Недоступно: 1", review);
        Assert.Equal(Key(sibling), Assert.Single(_target.Registry.Writes).Target);
        Assert.Equal(Key(sibling), Assert.Single(_target.Journal.GetAll()).Target);
        Assert.Equal(StateValue.DWord(2), _target.Registry.Read(Key(tweak)));
        Assert.Single(_target.Reads, key => key == Key(tweak));
    }

    [Theory]
    [InlineData(Button, false)]
    [InlineData(Visual, false)]
    [InlineData(Button, true)]
    [InlineData(Visual, true)]
    public async Task ExistingExternalZeroOrUnexpectedTypeCannotBecomeOurs(string id, bool wrongType)
    {
        var tweak = TweakCatalog.Find(id)!;
        var before = wrongType ? StateValue.Str("0") : StateValue.DWord(0);
        var page = Preset(tweak, before);
        await page.ImportConfigCommand.ExecuteAsync(null);

        Assert.Equal(!wrongType, Row(page, tweak).IsExternal);
        Assert.Empty(_target.Questions);
        Assert.Empty(_target.Registry.Writes);
        Assert.Empty(_target.Journal.GetAll());
        Assert.Equal(Key(tweak), Assert.Single(_target.Reads));
        Assert.Equal(before, _target.Registry.Read(Key(tweak)));
    }

    [Theory]
    [InlineData(Button, "explicit")]
    [InlineData(Visual, "missing")]
    [InlineData(Button, "zero")]
    [InlineData(Visual, "type")]
    [InlineData(Button, "other")]
    public async Task LastMinuteChangesAreNotRebasedOrAttributedToThePreset(string id, string change)
    {
        var tweak = TweakCatalog.Find(id)!;
        var before = change == "explicit" ? StateValue.Missing : StateValue.DWord(1);
        var later = change switch
        {
            "explicit" => StateValue.DWord(1),
            "missing" => StateValue.Missing,
            "zero" => StateValue.DWord(0),
            "type" => StateValue.Str("1"),
            _ => StateValue.DWord(2),
        };
        var page = Preset(tweak, before);
        _target.AfterRowCheck = () => _target.Registry.Seed(Key(tweak), later);
        await page.ImportConfigCommand.ExecuteAsync(null);

        Assert.Contains(tweak.Title, Assert.Single(_target.Questions));
        Assert.Empty(_target.Registry.Writes);
        Assert.Empty(_target.Journal.GetAll());
        Assert.Equal(later, _target.Registry.Read(Key(tweak)));
        Assert.NotNull(Row(page, tweak).Error);
        Assert.Contains("Включено из набора: 0.", page.Main.Toast);
        Assert.Contains("Не подтверждено: 1", page.Main.Toast);
        Assert.Equal(Enumerable.Repeat(Key(tweak), 5), _target.Reads);
    }

    [Theory]
    [InlineData(Button, false)]
    [InlineData(Button, true)]
    [InlineData(Visual, false)]
    [InlineData(Visual, true)]
    public async Task ApprovedSingleSettingUsesTheExistingReadsAndRestoresTheExactChoice(string id, bool explicitOne)
    {
        var tweak = TweakCatalog.Find(id)!;
        var before = explicitOne ? StateValue.DWord(1) : StateValue.Missing;
        var page = Preset(tweak, before);
        await page.ImportConfigCommand.ExecuteAsync(null);

        Assert.Contains(tweak.Title, Assert.Single(_target.Questions));
        Assert.Equal((Key(tweak), StateValue.DWord(0)), Assert.Single(_target.Registry.Writes));
        var record = Assert.Single(_target.Journal.GetAll());
        Assert.Equal(TweakService.SessionId, record.SessionId);
        Assert.Equal(tweak.FixId, record.FixId);
        Assert.Equal(before, record.Before);
        Assert.Equal(before, record.Previous);
        Assert.Equal(Enumerable.Repeat(Key(tweak), 6), _target.Reads);
        Assert.Contains("Включено из набора: 1.", page.Main.Toast);

        await page.DisableAllCommand.ExecuteAsync(null);
        Assert.True(record.RolledBack);
        Assert.Equal(before, _target.Registry.Read(Key(tweak)));
        Assert.Equal(2, _target.Registry.Writes.Count);
    }
}
