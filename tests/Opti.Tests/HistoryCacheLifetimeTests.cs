using System.Runtime.CompilerServices;
using Xunit.Abstractions;
using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

// Do not introduce forced GC pauses into unrelated parallel timing tests.
[CollectionDefinition("History cache lifetime", DisableParallelization = true)]
public sealed class HistoryCacheLifetimeCollection { }

[Collection("History cache lifetime")]
public sealed class HistoryCacheLifetimeTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-history-cache-");
    private readonly ViewModelTests.FakeServices _services;
    private readonly MainViewModel _main;
    private readonly ITestOutputHelper _output;
    private SessionStore Store => _services.Workflow.Store;
    private HistoryViewModel History => _main.History;

    public HistoryCacheLifetimeTests(ITestOutputHelper output)
    {
        _output = output;
        _services = new(_dir.FullName, "desktop-rtx", _ => 8);
        _main = new(_services);
    }

    public void Dispose() => _dir.Delete(recursive: true);

    private void VisitHistory() => _main.Home.OpenHistoryCommand.Execute(null);
    private void VisitHome() => _main.NavigateToCommand.Execute(_main.Nav[0]);

    private static MeasurementRun Run(int length) => new()
    {
        Label = "synthetic", Source = "Opti.Bench",
        FrameTimesMs = Enumerable.Repeat(16d, length).ToList(),
    };

    private void SaveFixture(string id, int frames = 32)
    {
        Store.Save(new TuneSession
        {
            Id = id, CreatedAt = TestProfiles.Now, Goal = UserGoal.Smoothness, Stage = SessionStage.Closed,
            Before = [Run(frames)], After = [Run(frames)],
            AbTests = [new() { FixId = "fixture-ab", Phase = AbPhase.Decided, RunsA = [Run(frames)], RunsB = [Run(frames)] }],
            Notes = ["synthetic history receipt"],
        });
    }

    // Separate stack frame: retain only weak references to the *actual* deserialized
    // lists and record their backing payload capacity, never a synthetic stand-in cache.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference[] References, long FramePayloadBytes) ObservePayload(HistoryViewModel history)
    {
        var lists = history.Sessions.SelectMany(item => item.Session.Before.Concat(item.Session.After)
            .Concat(item.Session.AbTests.SelectMany(ab => ab.RunsA.Concat(ab.RunsB))))
            .Select(run => run.FrameTimesMs).ToArray();
        return (lists.Select(list => new WeakReference(list)).ToArray(), lists.Sum(list => (long)list.Capacity * sizeof(double)));
    }

    // Forced collection is allowed only in this test fixture; product merely releases references.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CollectTestObjects()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    [Fact]
    public void LeavingHistory_ReleasesRealFramePayloadAndReopensWithoutChangingSavedBytes()
    {
        for (int i = 0; i < 3; i++) SaveFixture("memory-fixture-" + i, 65536);
        var paths = Enumerable.Range(0, 3).Select(i => Store.PathOf("memory-fixture-" + i)).ToArray();
        var before = paths.Select(File.ReadAllBytes).ToArray();
        // A live selected session is still owned by Main; only its separately
        // deserialized history presentation may be released.
        var live = Store.Load("memory-fixture-0")!;
        _main.Session = live;
        VisitHistory();
        Assert.Same(History, _main.CurrentPage);
        var observed = ObservePayload(History);
        Assert.Equal(12, observed.References.Length);
        Assert.True(observed.FramePayloadBytes >= 6L * 1024 * 1024);
        CollectTestObjects();
        Assert.All(observed.References, r => Assert.True(r.IsAlive));

        VisitHome();
        Assert.Same(_main.Home, _main.CurrentPage);
        Assert.Empty(History.Sessions);
        CollectTestObjects();
        Assert.All(observed.References, r => Assert.False(r.IsAlive));
        Assert.Same(live, _main.Session);
        Assert.Equal(65536, live.Before[0].FrameTimesMs.Count);
        _output.WriteLine($"HISTORY_FRAME_CACHE liveListsBefore={observed.References.Length}; liveListsAfter=0; managedBackingPayloadBytes={observed.FramePayloadBytes}; osRssClaim=false");

        // The recovery path refreshes off-page. It must not recreate presentation roots.
        History.Refresh();
        Assert.Empty(History.Sessions);
        Assert.NotNull(History.Summary);
        Assert.Null(History.RecoveryNotice);
        VisitHistory();
        var reopened = ObservePayload(History);
        Assert.Equal(observed.FramePayloadBytes, reopened.FramePayloadBytes);
        Assert.Equal(observed.References.Length, reopened.References.Length);
        Assert.All(reopened.References, r => Assert.True(r.IsAlive));
        for (int i = 0; i < paths.Length; i++) Assert.Equal(before[i], File.ReadAllBytes(paths[i]));
        Assert.Empty(_services.Journal.GetAll());
    }

    [Fact]
    public async Task OffPageCannotReuseOldCardsAndReopenedReportAndRollbackUseSavedScope()
    {
        const string id = "scope-fixture";
        SaveFixture(id);
        var saved = Store.Load(id)!;
        var abId = TuneWorkflow.AbSessionId(saved, Assert.Single(saved.AbTests));
        var reg = _services.Map[ChangeType.Registry];
        var ctx = new ChangeContext(_services.Workflow.BackendsForRollback, _services.Journal, abId, "fixture", _services.Profile);
        ctx.Set(ChangeType.Registry, "owned", StateValue.DWord(1));
        new ChangeContext(_services.Workflow.BackendsForRollback, _services.Journal, abId + "-different", "fixture", _services.Profile)
            .Set(ChangeType.Registry, "foreign", StateValue.DWord(2));
        int confirms = 0;
        _services.Confirm = (_, _) => { confirms++; return Task.FromResult(true); };
        VisitHistory();
        var old = Assert.Single(History.Sessions);
        Assert.True(History.OpenReportCommand.CanExecute(old));
        Assert.True(History.RollbackSessionCommand.CanExecute(old));
        VisitHome();
        Assert.Empty(History.Sessions);
        Assert.Equal(2, History.PendingCount);
        Assert.False(History.OpenReportCommand.CanExecute(old));
        Assert.False(History.RollbackSessionCommand.CanExecute(old));
        Assert.False(History.RollbackAllCommand.CanExecute(null));
        History.OpenReportCommand.Execute(old);
        await History.RollbackSessionCommand.ExecuteAsync(old);
        await History.RollbackAllCommand.ExecuteAsync(null);
        Assert.Empty(_services.Opened);
        Assert.Equal(0, confirms);
        Assert.Equal(StateValue.DWord(1), reg.Read("owned"));
        VisitHistory();
        var newRow = Assert.Single(History.Sessions);
        Assert.NotSame(old, newRow);
        Assert.False(History.OpenReportCommand.CanExecute(old));
        History.OpenReportCommand.Execute(newRow);
        Assert.Contains("synthetic history receipt", File.ReadAllText(Assert.Single(_services.Opened)));
        await History.RollbackSessionCommand.ExecuteAsync(newRow);
        Assert.Equal(1, confirms);
        Assert.Equal(StateValue.Missing, reg.Read("owned"));
        Assert.Equal(StateValue.DWord(2), reg.Read("foreign"));
        Assert.Equal(saved.Before[0].FrameTimesMs, Store.Load(id)!.Before[0].FrameTimesMs);
    }

    [Fact]
    public async Task InFlightRollbackOwnScopeSurvivesPresentationReleaseWithoutRepopulatingHiddenCards()
    {
        const string id = "active-rollback-fixture";
        SaveFixture(id);
        new ChangeContext(_services.Workflow.BackendsForRollback, _services.Journal, id, "fixture", _services.Profile)
            .Set(ChangeType.Registry, "owned", StateValue.DWord(3));
        var approval = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _services.Confirm = (_, _) => approval.Task;
        VisitHistory();
        var rolling = History.RollbackAllCommand.ExecuteAsync(null);
        Assert.True(History.IsBusy);
        // Programmatic navigation covers the lifetime race even though normal navigation is held while busy.
        _main.Navigate(_main.Home);
        Assert.Empty(History.Sessions);
        approval.SetResult(true);
        await rolling;
        Assert.False(History.IsBusy);
        Assert.Same(_main.Home, _main.CurrentPage);
        Assert.Empty(History.Sessions);
        Assert.Equal(0, History.PendingCount);
        Assert.NotNull(History.Summary);
        Assert.Equal(StateValue.Missing, _services.Map[ChangeType.Registry].Read("owned"));
        VisitHistory();
        Assert.False(Assert.Single(History.Sessions).CanRollback);
    }
}
