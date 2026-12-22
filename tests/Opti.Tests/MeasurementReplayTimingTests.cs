using Opti.Analysis;
using Opti.Core.Fixes;
using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Measuring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class MeasurementReplayTimingTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-replay-");
    public void Dispose() => _dir.Delete(true);

    // Report exact requests. Deliberately record a different frame span from the requested window.
    private static MeasurementRun Run(double? duration, double? warmup, string label = "test", string? game = null) => new()
    {
        Label = label, Source = game is null ? "Opti.Bench" : "ETW",
        FrameTimesMs = Enumerable.Repeat(10d, 3000).ToList(),
        Conditions = new RunConditions
        {
            RequestedDurationSec = duration, WarmupSec = warmup, ProcessName = game ?? "Opti.Bench", OnAcPower = true
        }
    };

    private sealed class Recorder(ViewModelTests.FakeServices inner) : IMeasureRunner, IAppServices
    {
        public string Name => "fake";
        public List<MeasureRequest> Requests { get; } = [];
        public Func<MeasureRequest, Task<MeasurementRun>>? Respond { get; set; }
        public Task<MeasurementRun> RunAsync(MeasureRequest request, IProgress<MeasureProgress>? progress, CancellationToken ct)
        {
            Requests.Add(request);
            return Respond?.Invoke(request) ?? Task.FromResult(Run(request.DurationSec, request.WarmupSec, request.Label, request.ProcessName));
        }
        public IMeasureRunner CreateRunner(MeasureMode mode) => this;
        public bool IsModeAvailable(MeasureMode mode) => true;
        public TuneWorkflow Workflow => inner.Workflow;
        public OptiSettings Settings => inner.Settings;
        public IChangeJournal Journal => inner.Journal;
        public string AppVersion => inner.AppVersion;
        public string ReportsDir => inner.ReportsDir;
        public string DataDir => inner.DataDir;
        public string ResumeExePath => inner.ResumeExePath;
        public string? StartupNotice => null;
        public void OpenPath(string path) => throw new InvalidOperationException();
        public void RestartComputer() => throw new InvalidOperationException();
        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(false);
        public Task<UpdateInfo?> CheckForUpdatesAsync() => Task.FromResult<UpdateInfo?>(null);
        public Task<AnalysisResult> AnalyzeAsync(IProgress<string> progress, CancellationToken ct) => inner.AnalyzeAsync(progress, ct);
        public IReadOnlyList<Opti.Workflow.Cleanup.ICleanupTarget> CleanupTargets() => [];
        public Opti.Fixes.Services.TweakService Tweaks => inner.Tweaks;
    }

    private async Task<(MainViewModel Main, Recorder Recorder, TuneSession Session)> Analyze()
    {
        var recorder = new Recorder(new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 10));
        var main = new MainViewModel(recorder);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        return (main, recorder, main.Session!);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 17)]
    public async Task ResumeFromHome_RepeatsOnlyTheCorrespondingSeries_EvenAfterStopAndRetry(bool ab, int warmup)
    {
        var (initial, recorder, session) = await Analyze();
        initial.Analysis.MeasureBeforeCommand.Execute(null);
        var before = Assert.IsType<MeasureViewModel>(initial.CurrentPage);
        before.Duration = 31;
        before.Warmup = warmup;
        await before.StartCommand.ExecuteAsync(null);
        await before.FinishCommand.ExecuteAsync(null);
        Assert.Equal(2, session.Before.Count);
        if (ab)
        {
            session.AbTests.Add(new AbTestRecord { FixId = FixIds.HagsAb, Phase = AbPhase.MeasureB, RunsA = session.Before });
            session.Before = [Run(29, 6)]; // Not the A series.
        }
        session.Stage = SessionStage.Applied;
        session.MeasureDurationSec = 90;
        session.MeasureRuns = 7;
        recorder.Workflow.Store.Save(session);
        recorder.Settings.SyntheticDurationSec = 88;
        recorder.Requests.Clear();

        var resumed = new MainViewModel(recorder);
        await resumed.InitializeAsync();
        resumed.Home.ContinueSessionCommand.Execute(null);
        var page = Assert.IsType<MeasureViewModel>(resumed.CurrentPage);
        Assert.Equal(ab ? MeasurePhase.AbB : MeasurePhase.After, page.Phase);
        Assert.Equal(2, page.Runs);
        Assert.Contains("30 с", page.BaselineText);
        Assert.Contains("31 с", page.BaselineTimingText);
        Assert.Contains($"прогрев {warmup} с", page.BaselineTimingText);
        Assert.False(page.HasTimingWarning);
        Assert.False(page.TimingEditable);
        page.Duration = 90;
        page.Warmup = 18;

        var late = new TaskCompletionSource<MeasurementRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.Respond = r => recorder.Requests.Count == 2 ? late.Task : Task.FromResult(Run(31, warmup, r.Label));
        var running = page.StartCommand.ExecuteAsync(null);
        Assert.Single(page.Completed);
        page.CancelCommand.Execute(null);
        late.SetResult(Run(31, warmup, "late"));
        await running;
        Assert.Single(page.Completed);
        Assert.False(page.FinishCommand.CanExecute(null));
        page.RemoveRunCommand.Execute(page.Completed[0]);
        Assert.False(page.TimingEditable);
        page.DurationText = "39";
        page.WarmupText = "8";
        await page.StartCommand.ExecuteAsync(null);
        Assert.True(page.SeriesReady);
        Assert.Equal(4, recorder.Requests.Count);
        Assert.All(recorder.Requests, r => Assert.Equal((31, warmup), (r.DurationSec, r.WarmupSec)));
        Assert.Empty(recorder.Journal.GetAll());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GameReplaySupportsLongRequestedWindowsAndCustomWarmup(bool ab)
    {
        var (main, recorder, session) = await Analyze();
        session.Stage = SessionStage.Applied;
        session.MeasureMode = MeasureMode.Game;
        session.MeasureDurationSec = 60;
        recorder.Settings.MeasureWarmupSec = 8;
        var baseline = new List<MeasurementRun> { Run(371, 23, game: "Studio.Game") };
        if (ab) session.AbTests.Add(new AbTestRecord { FixId = FixIds.HagsAb, Phase = AbPhase.MeasureB, RunsA = baseline });
        else session.Before = baseline;
        main.Navigate(main.Home);
        main.Home.ContinueSessionCommand.Execute(null);
        var page = Assert.IsType<MeasureViewModel>(main.CurrentPage);
        Assert.Equal((371, 23), (page.Duration, page.Warmup));
        Assert.False(page.TimingEditable);
        await page.StartCommand.ExecuteAsync(null);
        var request = Assert.Single(recorder.Requests);
        Assert.Equal((371, 23, "Studio.Game"), (request.DurationSec, request.WarmupSec, request.ProcessName));
        Assert.Empty(recorder.Journal.GetAll());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticAfter_KnownPlanOrExplicitlyUnverifiedLegacyFallback_NeverRewritesHistory(bool legacy)
    {
        var (main, recorder, session) = await Analyze();
        session.AutoMode = true;
        session.Stage = SessionStage.Applied;
        session.MeasureDurationSec = 29;
        session.Before = legacy ? [Run(null, null), Run(null, null)] : [Run(31, 11), Run(31, 11)];
        var page = MeasureViewModel.ForAfter(main, auto: true);
        Assert.Equal(legacy, page.HasTimingWarning);
        if (legacy) Assert.Contains("совпадение не подтверждено", page.BaselineTimingText);
        main.Navigate(page);
        var compare = await ViewModelTests.WaitForPage<CompareViewModel>(main);
        Assert.Equal(2, recorder.Requests.Count);
        Assert.All(recorder.Requests, r => Assert.Equal(legacy ? (29, 5) : (31, 11), (r.DurationSec, r.WarmupSec)));
        var loaded = recorder.Workflow.Store.Load(session.Id)!;
        if (legacy)
        {
            Assert.False(compare.Result.Reliable);
            Assert.All(loaded.Before, r =>
            {
                Assert.Null(r.Conditions.RequestedDurationSec);
                Assert.Null(r.Conditions.WarmupSec);
            });
        }
        else Assert.True(compare.Result.Reliable);
        Assert.Empty(recorder.Journal.GetAll());
    }

    [Theory]
    [InlineData(30d, 0d, 30d, 5d, "различались", 30, -1)]
    [InlineData(31d, 5d, 30d, 5d, "различались", -1, 5)]
    [InlineData(null, null, 30d, 5d, "не во всех", -1, -1)]
    [InlineData(30d, null, null, 5d, "не во всех", -1, -1)]
    [InlineData(30d, null, 30d, null, "не во всех", 30, -1)]
    [InlineData(30.5, 5d, 30.5, 5d, "нельзя повторить", -1, 5)]
    [InlineData(301d, -1d, 301d, -1d, "нельзя повторить", -1, -1)]
    [InlineData(9d, 121d, 9d, 121d, "нельзя повторить", -1, -1)]
    public async Task SuspectBaseline_PausesAutomaticRunAndRequiresManualInput(
        double? d1, double? w1, double? d2, double? w2, string reason, int expectedDuration, int expectedWarmup)
    {
        var (main, recorder, session) = await Analyze();
        session.Stage = SessionStage.Applied;
        session.AutoMode = true;
        session.Before = [Run(d1, w1), Run(d2, w2)];
        recorder.Workflow.Store.Save(session);
        var page = MeasureViewModel.ForAfter(main, auto: true);
        main.Navigate(page);
        Assert.True(page.HasTimingWarning);
        Assert.Contains(reason, page.BaselineTimingText);
        Assert.True(page.ShowAdvanced);
        Assert.True(page.TimingEditable);
        Assert.Equal((expectedDuration, expectedWarmup), (page.Duration, page.Warmup));
        Assert.False(page.StartCommand.CanExecute(null));
        await page.StartCommand.ExecuteAsync(null);
        Assert.Empty(recorder.Requests);
        Assert.False(recorder.Workflow.Store.Load(session.Id)!.AutoMode);
        page.Duration = 30;
        page.Warmup = 5;
        Assert.True(page.StartCommand.CanExecute(null));
        await page.StartCommand.ExecuteAsync(null);
        Assert.True(page.FinishCommand.CanExecute(null));
        Assert.Empty(session.After); // No automatic finish following explicit retry.
        Assert.Empty(recorder.Journal.GetAll());
    }

    [Theory]
    [InlineData(double.NaN, 5)]
    [InlineData(30, double.PositiveInfinity)]
    [InlineData(30, 0.5)]
    public async Task UnusableVariantA_DoesNotBecomeAKnownPair(double duration, double warmup)
    {
        var (main, recorder, session) = await Analyze();
        session.AbTests.Add(new AbTestRecord
        {
            FixId = FixIds.HagsAb, Phase = AbPhase.MeasureB, RunsA = [Run(duration, warmup), Run(duration, warmup)]
        });
        var b = MeasureViewModel.ForAbB(main);
        main.Navigate(b);
        Assert.True(b.HasTimingWarning);
        Assert.Contains("откатить B", b.BaselineTimingText);
        Assert.False(b.StartCommand.CanExecute(null));
        Assert.Empty(recorder.Requests);
        Assert.Empty(recorder.Journal.GetAll());
    }

    [Theory]
    [InlineData(30d, 12d)]
    [InlineData(30d, null)]
    [InlineData(null, null)]
    public async Task ContradictoryOrMixedLiveRequests_StopBeforeAutomaticWrites(double? duration, double? warmup)
    {
        var (main, recorder, session) = await Analyze();
        session.AutoMode = true;
        session.MeasureDurationSec = 30;
        session.MeasureRuns = 2;
        recorder.Respond = r => Task.FromResult(recorder.Requests.Count == 1
            ? Run(r.DurationSec, r.WarmupSec, r.Label) : Run(duration, warmup, r.Label));
        var before = MeasureViewModel.ForBefore(main, auto: true);
        main.Navigate(before);
        Assert.Same(before, main.CurrentPage);
        Assert.Single(before.Completed);
        Assert.False(session.AutoMode);
        Assert.Empty(session.Before);
        Assert.Empty(recorder.Journal.GetAll());
    }
}
