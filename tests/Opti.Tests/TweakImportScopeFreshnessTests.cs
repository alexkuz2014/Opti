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

public sealed class TweakImportScopeFreshnessTests : IDisposable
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
        public bool Approve;
        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target) { Reads.Add(target); return Registry.Read(target); }
        public void Write(string target, StateValue value) => Registry.Write(target, value);
        public Task<bool> ConfirmAsync(string title, string message) { Questions.Add(message); return Task.FromResult(Approve); }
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

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-preset-scope-");
    private readonly Services _target;
    private static readonly Tweak Align = TweakCatalog.Find("TASKBAR_LEFT")!;
    private static readonly Tweak Launch = TweakCatalog.Find("EXPLORER_THIS_PC")!;
    private static string Key(Tweak t) => Targets.Reg(t.Values.Single().Key, t.Values.Single().Name);
    private static TweakItem Row(TweaksViewModel page, Tweak t) =>
        page.Groups.SelectMany(g => g.Items).Single(i => i.Tweak.Id == t.Id);

    public TweakImportScopeFreshnessTests() => _target = new Services(_dir.FullName);
    public void Dispose() => _dir.Delete(true);

    private TweaksViewModel Page(Services services)
    {
        var main = new MainViewModel(services);
        main.Navigate(main.Tweaks);
        main.Tweaks.ConfigPath = Path.Combine(_dir.FullName, "selection.json");
        services.Reads.Clear();
        return main.Tweaks;
    }

    private void Export(bool align = true, bool launch = false)
    {
        var source = new Services(_dir.FullName);
        if (align) source.Registry.Seed(Key(Align), StateValue.DWord(0));
        if (launch) source.Registry.Seed(Key(Launch), StateValue.DWord(1));
        var page = Page(source);
        page.ExportConfigCommand.Execute(null);
        Assert.True(File.Exists(page.ConfigPath), page.Main.Toast);
        Assert.Empty(source.Registry.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothDirectionsRefreshBeforePreviewAndStillRequireReview(bool previouslyExternal)
    {
        Export();
        _target.Registry.Seed(Key(Align), StateValue.DWord(previouslyExternal ? 0u : 1u));
        var page = Page(_target);
        _target.Registry.Seed(Key(Align), StateValue.DWord(previouslyExternal ? 1u : 0u));
        _target.Approve = true;
        await page.ImportConfigCommand.ExecuteAsync(null);

        Assert.Empty(_target.Questions);
        Assert.Empty(_target.Registry.Writes);
        Assert.Empty(_target.Journal.GetAll());
        Assert.Equal(!previouslyExternal, Row(page, Align).IsExternal);
        Assert.Contains("Загрузите набор ещё раз", page.Main.Toast);
        Assert.Equal(Key(Align), Assert.Single(_target.Reads));

        await page.ImportConfigCommand.ExecuteAsync(null);
        if (previouslyExternal)
        {
            Assert.Contains(Align.Title, Assert.Single(_target.Questions));
            Assert.Equal((Key(Align), StateValue.DWord(0)), Assert.Single(_target.Registry.Writes));
        }
        else
        {
            Assert.Empty(_target.Questions);
            Assert.Empty(_target.Registry.Writes);
        }
    }

    [Fact]
    public async Task AStaleHiddenRowStopsTheWholeImportBeforeOfferingASubset()
    {
        Export(launch: true);
        _target.Registry.Seed(Key(Align), StateValue.DWord(0));
        var page = Page(_target);
        page.Search = Launch.Title;
        _target.Registry.Seed(Key(Align), StateValue.DWord(1));
        _target.Approve = true;
        await page.ImportConfigCommand.ExecuteAsync(null);
        Assert.Empty(_target.Questions);
        Assert.Empty(_target.Registry.Writes);
        Assert.Empty(_target.Journal.GetSessions());

        _target.Approve = false;
        await page.ImportConfigCommand.ExecuteAsync(null);
        var question = Assert.Single(_target.Questions);
        Assert.Contains(Launch.Title, question);
        Assert.Contains(Align.Title, question);
        Assert.Empty(_target.Registry.Writes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(19045)]
    public async Task UnknownOrOlderBuildSkipsUnsupportedTargetWithoutReadingIt(int build)
    {
        Export(launch: true);
        _target.OsBuild = build;
        var page = Page(_target);
        await page.ImportConfigCommand.ExecuteAsync(null);
        var question = Assert.Single(_target.Questions);
        Assert.DoesNotContain(Align.Title, question);
        Assert.Contains(Launch.Title, question);
        Assert.Contains("Недоступно: 1", question);
        Assert.Equal(Key(Launch), Assert.Single(_target.Reads));
        Assert.Empty(_target.Registry.Writes);
    }

    [Fact]
    public async Task LossOfBuildEvidenceRequiresANewReviewBeforeFiltering()
    {
        Export(launch: true);
        var page = Page(_target);
        _target.OsBuild = 0;
        await page.ImportConfigCommand.ExecuteAsync(null);
        Assert.Empty(_target.Questions);
        Assert.False(Row(page, Align).IsAvailable);
        Assert.DoesNotContain(Key(Align), _target.Reads);
        await page.ImportConfigCommand.ExecuteAsync(null);
        var question = Assert.Single(_target.Questions);
        Assert.Contains(Launch.Title, question);
        Assert.DoesNotContain(Align.Title, question);
        Assert.DoesNotContain(Key(Align), _target.Reads);
        Assert.Empty(_target.Registry.Writes);
    }

    [Fact]
    public async Task UnrequestedRowsAreNotReadOrAddedToTheReview()
    {
        Export(align: false, launch: true);
        var page = Page(_target);
        _target.Registry.Seed(Key(Align), StateValue.DWord(0));
        await page.ImportConfigCommand.ExecuteAsync(null);
        Assert.Equal(Key(Launch), Assert.Single(_target.Reads));
        Assert.DoesNotContain(Align.Title, Assert.Single(_target.Questions));
        Assert.Empty(_target.Registry.Writes);
    }
}
