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

public sealed class TweakListLoadTests : IDisposable
{
    private sealed class Services : IAppServices, IStateBackend
    {
        public Services(string folder, IChangeJournal journal)
        {
            DataDir = folder;
            Journal = journal;
            var backends = new BackendRegistry([this]);
            Workflow = new TuneWorkflow(Settings, new SessionStore(Path.Combine(folder, "sessions")), backends, Journal);
            Tweaks = new TweakService(backends, Journal);
        }

        public readonly InMemoryBackend Registry = new(ChangeType.Registry);
        public readonly List<string> Reads = [], Questions = [];
        public int OsBuild { get; set; } = 26100;
        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target) { Reads.Add(target); return Registry.Read(target); }
        public void Write(string target, StateValue value) => Registry.Write(target, value);
        public Task<bool> ConfirmAsync(string title, string message) { Questions.Add(message); return Task.FromResult(true); }
        public OptiSettings Settings { get; } = new() { CheckForUpdates = false };
        public IChangeJournal Journal { get; }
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

    private sealed class Queries(IChangeJournal store) : IChangeJournal
    {
        public int Displays, FullReads, Rows;
        public bool FailDisplay, FailFull;

        public IReadOnlyList<ChangeRecord> GetActiveRegistryLayers()
        {
            Displays++;
            if (FailDisplay) throw new InvalidDataException();
            var rows = store.GetActiveRegistryLayers();
            Rows += rows.Count;
            return rows;
        }

        public IReadOnlyList<ChangeRecord> GetAll()
        {
            FullReads++;
            if (FailFull) throw new InvalidDataException();
            var rows = store.GetAll();
            Rows += rows.Count;
            return rows;
        }

        public long Append(ChangeRecord row) => store.Append(row);
        public StateValue? GetActiveOriginal(ChangeType type, string target) => store.GetActiveOriginal(type, target);
        public void Remove(long id) => store.Remove(id);
        public void MarkRolledBack(long id, DateTimeOffset at) => store.MarkRolledBack(id, at);
        public void SaveSession(SessionInfo session) => store.SaveSession(session);
        public IReadOnlyList<SessionInfo> GetSessions() => store.GetSessions();
    }

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-list-load-");
    private static readonly Tweak Launch = TweakCatalog.Find("EXPLORER_THIS_PC")!;
    private static readonly string Target = Targets.Reg(Launch.Values.Single().Key, Launch.Values.Single().Name);
    private static readonly DateTimeOffset Time = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.FromHours(3)).AddTicks(57);
    public void Dispose() => _dir.Delete(true);

    private TweaksViewModel Open(Services services)
    {
        var main = new MainViewModel(services);
        main.Navigate(main.Tweaks);
        main.Tweaks.ConfigPath = Path.Combine(_dir.FullName, "selection.json");
        return main.Tweaks;
    }

    private static TweakItem LaunchRow(TweaksViewModel page) =>
        page.Groups.SelectMany(g => g.Items).Single(i => i.Tweak == Launch);

    private static ChangeRecord Choice(bool owned = true, long? parent = null) => new()
    {
        SessionId = owned ? TweakService.SessionId : "earlier", FixId = owned ? Launch.FixId : "another",
        Target = Target, Type = ChangeType.Registry, Timestamp = Time,
        Before = StateValue.Missing, Previous = !owned ? null : parent is null ? StateValue.Missing : StateValue.DWord(2),
        After = StateValue.DWord(owned ? 1u : 2u), ParentId = parent,
    };

    private static long AddHistory(IChangeJournal journal)
    {
        for (int i = 0; i < 64; i++) journal.MarkRolledBack(journal.Append(Choice()), Time.AddMinutes(1));
        long earlier = journal.Append(Choice(owned: false));
        journal.Append(new ChangeRecord
        {
            SessionId = "display", FixId = "display", Target = "screen", Type = ChangeType.Display,
            Before = StateValue.Str("60"), After = StateValue.Str("75"), Timestamp = Time,
        });
        return journal.Append(Choice(parent: earlier));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(19045)]
    [InlineData(26100)]
    public void OneDisplayQueryPerLoad_OneReadPerSupportedValue_NoneWhileTyping(int build)
    {
        var store = new InMemoryChangeJournal();
        long newest = AddHistory(store);
        var queries = new Queries(store);
        var services = new Services(_dir.FullName, queries) { OsBuild = build };
        services.Registry.Seed(Target, StateValue.DWord(1));
        var expected = TweakCatalog.All.Where(t => services.Tweaks.IsAvailable(t, build))
            .SelectMany(t => t.Values.Select(v => Targets.Reg(v.Key, v.Name))).ToArray();

        var page = Open(services);
        Assert.True(LaunchRow(page).CanToggle);
        Assert.Equal((1, 0, 2), (queries.Displays, queries.FullReads, queries.Rows));
        Assert.Equal(expected, services.Reads);
        services.Reads.Clear();
        page.Search = "про";
        page.Search = "проводник";
        page.Search = null;
        Assert.Empty(services.Reads);
        Assert.Equal((1, 0, 2), (queries.Displays, queries.FullReads, queries.Rows));

        store.MarkRolledBack(newest, Time.AddMinutes(2));
        page.RefreshCommand.Execute(null);
        Assert.True(LaunchRow(page).IsExternal);
        Assert.Equal((2, 0, 3), (queries.Displays, queries.FullReads, queries.Rows));
        Assert.Equal(expected, services.Reads);
        Assert.Empty(services.Registry.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SqliteAndDefaultFallbackKeepExactRegistryLayersInOriginalOrder(bool sqlite)
    {
        using var db = sqlite ? new SqliteChangeJournal(Path.Combine(_dir.FullName, "journal.db")) : null;
        IChangeJournal store = db is null ? new InMemoryChangeJournal() : db;
        long newest = AddHistory(store);
        var all = store.GetAll();
        Assert.Equal(67, all.Count);
        var expected = all.Where(r => !r.RolledBack && r.Type == ChangeType.Registry).ToArray();
        var active = store.GetActiveRegistryLayers();
        Assert.Equal(2, active.Count);
        Assert.Equal(expected.Select(r => r.Id), active.Select(r => r.Id));
        for (int i = 0; i < active.Count; i++)
            Assert.Equal(expected[i].Id, SqliteChangeJournal.VerifyAppend(expected[i].Id, expected[i], active[i]));
        Assert.Null(active[0].Previous);
        Assert.Equal(active[0].Id, active[1].ParentId);
        Assert.Equal(newest, active[1].Id);

        var queries = new Queries(store);
        var services = new Services(_dir.FullName, queries);
        services.Registry.Seed(Target, StateValue.DWord(1));
        var page = Open(services);
        Assert.True(LaunchRow(page).CanToggle);
        Assert.Equal((1, 0, 2), (queries.Displays, queries.FullReads, queries.Rows));
        store.MarkRolledBack(newest, Time.AddMinutes(2));
        services.Registry.Seed(Target, StateValue.DWord(2));
        page.RefreshCommand.Execute(null);
        Assert.False(LaunchRow(page).IsOn);
        Assert.True(LaunchRow(page).CanToggle);
        Assert.Equal((2, 0, 3), (queries.Displays, queries.FullReads, queries.Rows));
        Assert.Empty(services.Registry.Writes);
    }

    [Fact]
    public void UnreadableActiveRowsBlockPreviewUntilFreshSuccessfulQuery()
    {
        var queries = new Queries(new InMemoryChangeJournal()) { FailDisplay = true };
        queries.Append(Choice());
        var services = new Services(_dir.FullName, queries);
        services.Registry.Seed(Target, StateValue.DWord(1));
        var page = Open(services);
        Assert.False(LaunchRow(page).CanToggle);
        Assert.Contains("Журнал Opti недоступен", LaunchRow(page).ApplyText);
        Assert.Empty(services.Reads);
        Assert.Equal((1, 0), (queries.Displays, queries.FullReads));

        queries.FailDisplay = false;
        page.RefreshCommand.Execute(null);
        Assert.True(LaunchRow(page).CanToggle);
        Assert.Equal((2, 0), (queries.Displays, queries.FullReads));
        Assert.Empty(services.Registry.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedFullReadAfterApprovalStillBlocksApplyAndUndo(bool undo)
    {
        var queries = new Queries(new InMemoryChangeJournal()) { FailFull = true };
        var services = new Services(_dir.FullName, queries);
        if (undo)
        {
            queries.Append(Choice());
            services.Registry.Seed(Target, StateValue.DWord(1));
        }
        var page = Open(services);
        if (undo) await page.DisableAllCommand.ExecuteAsync(null);
        else await page.EnableRecommendedCommand.ExecuteAsync(null);

        Assert.NotEmpty(services.Questions);
        Assert.Equal((1, 1), (queries.Displays, queries.FullReads));
        Assert.Contains("Ничего не изменено", page.Main.Toast);
        Assert.Empty(services.Registry.Writes);
    }

    [Fact]
    public async Task ImportAndExportCannotUseDisplayInsteadOfFullHistory()
    {
        var source = new Services(_dir.FullName, new InMemoryChangeJournal());
        source.Registry.Seed(Target, StateValue.DWord(1));
        var preset = Open(source);
        preset.ExportConfigCommand.Execute(null);
        var bytes = File.ReadAllBytes(preset.ConfigPath);
        Assert.Contains(Launch.Id, File.ReadAllText(preset.ConfigPath));

        var queries = new Queries(new InMemoryChangeJournal()) { FailFull = true };
        var services = new Services(_dir.FullName, queries);
        var page = Open(services);
        await page.ImportConfigCommand.ExecuteAsync(null);
        Assert.Equal((1, 1), (queries.Displays, queries.FullReads));
        Assert.Empty(services.Questions);
        Assert.Empty(services.Registry.Writes);
        page.RefreshCommand.Execute(null);
        page.ExportConfigCommand.Execute(null);
        Assert.Equal((2, 2), (queries.Displays, queries.FullReads));
        Assert.Contains("Набор не сохранён", page.Main.Toast);
        Assert.Equal(bytes, File.ReadAllBytes(page.ConfigPath));
    }
}
