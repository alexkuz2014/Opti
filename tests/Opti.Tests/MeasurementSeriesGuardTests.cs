using Opti.Analysis;
using Opti.Core.Fixes;
using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Measuring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class MeasurementSeriesGuardTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-measure-series-");
    public void Dispose() => _dir.Delete(recursive: true);

    // Keep the real Main/Analysis/Measure command path and session store, but never run a native benchmark.
    private sealed class Services(ViewModelTests.FakeServices fake) : IAppServices, IMeasureRunner
    {
        public string Name => "controlled";
        public List<MeasureRequest> Requests { get; } = new();
        public List<IProgress<MeasureProgress>> Progress { get; } = new();
        public Func<MeasureRequest, CancellationToken, Task<MeasurementRun>>? Capture { get; set; }
        public Task<MeasurementRun> RunAsync(MeasureRequest request, IProgress<MeasureProgress>? progress, CancellationToken ct)
        {
            Requests.Add(request);
            Progress.Add(progress!);
            return Capture?.Invoke(request, ct) ?? Task.FromResult(Run(request.Label, request.ProcessName));
        }

        public bool SyntheticAvailable { get; set; } = true;
        public bool IsModeAvailable(MeasureMode mode) => mode == MeasureMode.Game || mode == MeasureMode.Synthetic && SyntheticAvailable;
        public IMeasureRunner CreateRunner(MeasureMode mode) => this;
        public Task<AnalysisResult> AnalyzeAsync(IProgress<string> p, CancellationToken ct) => fake.AnalyzeAsync(p, ct);
        public TuneWorkflow Workflow => fake.Workflow;
        public OptiSettings Settings => fake.Settings;
        public IChangeJournal Journal => fake.Journal;
        public string AppVersion => fake.AppVersion;
        public string ReportsDir => fake.ReportsDir;
        public string DataDir => fake.DataDir;
        public string ResumeExePath => fake.ResumeExePath;
        public string? StartupNotice => null;
        public void RestartComputer() => throw new InvalidOperationException();
        public void OpenPath(string pathOrUrl) => throw new InvalidOperationException();
        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(false);
        public Task<UpdateInfo?> CheckForUpdatesAsync() => Task.FromResult<UpdateInfo?>(null);
        public IReadOnlyList<Opti.Workflow.Cleanup.ICleanupTarget> CleanupTargets() => [];
        public Opti.Fixes.Services.TweakService Tweaks => fake.Tweaks;
    }

    private static MeasurementRun Run(string label, string? process = null) => new()
    {
        Label = label, Source = process is null ? "Opti.Bench" : "ETW",
        FrameTimesMs = Enumerable.Repeat(10.0, 1200).ToList(),
        Conditions = new RunConditions { ProcessName = process ?? "Opti.Bench", OnAcPower = true }
    };

    private async Task<(MainViewModel Main, Services Services, MeasureViewModel Page)> Open(bool synthetic = true)
    {
        var svc = new Services(new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8))
            { SyntheticAvailable = synthetic };
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        main.Analysis.MeasureBeforeCommand.Execute(null);
        return (main, svc, Assert.IsType<MeasureViewModel>(main.CurrentPage));
    }

    [Theory]
    [InlineData("2", "", "0")]
    [InlineData("2", "fifteen", "0")]
    [InlineData("0", "10", "0")]
    [InlineData("11", "10", "0")]
    [InlineData("2", "301", "0")]
    [InlineData("2", "10", "-1")]
    [InlineData("2", "10", "121")]
    public async Task InvalidTextNeverRunsThePreviousValidParameters(string runs, string duration, string warmup)
    {
        var (_, svc, vm) = await Open();
        vm.RunsText = runs;
        vm.DurationText = duration;
        vm.WarmupText = warmup;
        Assert.False(vm.StartCommand.CanExecute(null));
        await vm.StartCommand.ExecuteAsync(null);
        Assert.Empty(svc.Requests);
        vm.Runs = 1;
        vm.Duration = 10;
        vm.Warmup = 0;
        Assert.True(vm.StartCommand.CanExecute(null));
        Assert.Contains("ориентир", vm.EstimateText);
    }

    [Fact]
    public async Task NoFallbackToGame_ExplicitGameChecksTargetBeforeCountdownAndCanStopImmediately()
    {
        var (main, svc, vm) = await Open(synthetic: false);
        Assert.Equal(MeasureMode.Synthetic, vm.SelectedMode.Mode);
        Assert.Contains("недоступен", vm.EstimateText);
        await vm.StartCommand.ExecuteAsync(null);
        Assert.Empty(svc.Requests);
        vm.SelectedMode = vm.Modes.Single(m => m.Mode == MeasureMode.Game);
        vm.ProcessName = "studio.*.exe";
        Assert.False(vm.StartCommand.CanExecute(null));
        vm.ProcessName = @"C:\Games\studio.game.exe";
        Assert.Contains("studio.game.exe", vm.GameHint);
        var started = vm.StartCommand.ExecuteAsync(null);
        Assert.Contains("Переключитесь", vm.Status);
        Assert.False(vm.ModeEditable);
        vm.CancelCommand.Execute(null);
        await started;
        Assert.True(vm.ModeEditable);
        Assert.Empty(svc.Requests);
        Assert.Empty(main.Session!.Before);
        Assert.Contains("остановлен", vm.Status);
    }

    [Fact]
    public async Task DottedGameAndCustomDurationSurviveManualBaselineSetupAndReopen()
    {
        var (main, svc, vm) = await Open();
        vm.SelectedMode = vm.Modes.Single(m => m.Mode == MeasureMode.Game);
        vm.ProcessName = "  Studio.Game.EXE ";
        vm.Runs = 1;
        vm.Duration = 371;
        vm.Warmup = 9;
        await vm.StartCommand.ExecuteAsync(null);
        var request = Assert.Single(svc.Requests);
        Assert.Equal("Studio.Game", request.ProcessName);
        Assert.Equal(371, request.DurationSec);
        Assert.Equal(9, request.WarmupSec);
        await vm.FinishCommand.ExecuteAsync(null);
        Assert.Equal("Studio.Game", main.Session!.GameProcess);
        main.Navigate(main.Analysis);
        await main.Analysis.AutoFixCommand.ExecuteAsync(null);
        var setup = Assert.IsType<AutoSetupViewModel>(main.CurrentPage);
        Assert.Contains("Studio.Game", setup.TestText);
        Assert.Contains("371 с", setup.TestText);

        var saved = Assert.IsType<TuneSession>(svc.Workflow.Store.Load(main.Session.Id));
        saved.Stage = SessionStage.Applied;
        var resumed = new MainViewModel(svc) { Session = saved };
        resumed.Home.ContinueSessionCommand.Execute(null);
        var after = Assert.IsType<MeasureViewModel>(resumed.CurrentPage);
        Assert.Equal(371, after.Duration);
        Assert.Equal("Studio.Game", after.ProcessName);
        Assert.Contains("Замер «до»", after.BaselineText);
        Assert.Contains("Studio.Game.exe", after.BaselineText);
        Assert.Contains("ETW", after.BaselineText);
        Assert.Contains("12 с", after.BaselineText); // measured coverage ≠ configured duration
        Assert.False(after.ModeEditable);
        after.ProcessName = "other";
        after.Runs = 8;
        Assert.Equal("Studio.Game", after.ProcessName);
        Assert.Equal(1, after.Runs);
        Assert.Empty(svc.Journal.GetAll());
    }

    [Fact]
    public async Task StopDiscardsLateResultAndOldProgress_RetryTakesOnlyMissingRuns()
    {
        var (main, svc, vm) = await Open();
        vm.Runs = 2;
        vm.Duration = 27;
        var delayed = new TaskCompletionSource<MeasurementRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        svc.Capture = (r, _) => svc.Requests.Count == 2 ? delayed.Task : Task.FromResult(Run(r.Label));
        var collecting = vm.StartCommand.ExecuteAsync(null);
        Assert.Single(vm.Completed);
        Assert.False(vm.ModeEditable);
        Assert.False(vm.TimingEditable);
        Assert.False(vm.SkipCommand.CanExecute(null));
        await vm.StartCommand.ExecuteAsync(null);
        vm.SkipCommand.Execute(null);
        Assert.Same(vm, main.CurrentPage);
        Assert.Equal(2, svc.Requests.Count);
        vm.CancelCommand.Execute(null);
        Assert.True(vm.IsStopping);
        Assert.False(vm.CancelCommand.CanExecute(null));
        delayed.SetResult(Run("late"));
        await collecting;
        Assert.Single(vm.Completed);
        Assert.False(vm.FinishCommand.CanExecute(null));
        Assert.False(vm.ModeEditable);
        vm.SelectedMode = vm.Modes.Single(m => m.Mode == MeasureMode.Game);
        vm.Duration = 210;
        Assert.False(vm.IsGameMode);
        Assert.Equal(27, vm.Duration);
        await vm.StartCommand.ExecuteAsync(null);
        Assert.True(vm.SeriesReady);
        Assert.False(vm.StartCommand.CanExecute(null));
        await vm.StartCommand.ExecuteAsync(null);
        Assert.Equal(3, svc.Requests.Count);
        Assert.Equal(2, vm.Completed.Count);
        Assert.All(svc.Requests, request => Assert.Equal(27, request.DurationSec));
        svc.Progress[1].Report(new MeasureProgress(4, 27, [1.0], "late", false));
        await Task.Delay(30);
        Assert.Contains("Серия завершена", vm.Status);
        Assert.Equal(100.0, vm.Progress);
        Assert.Equal("100 FPS", vm.LiveFps);

        vm.RemoveRunCommand.Execute(vm.Completed[0]);
        Assert.False(vm.FinishCommand.CanExecute(null));
        await vm.StartCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.Completed.Select(r => r.Label).Distinct().Count());
        await vm.FinishCommand.ExecuteAsync(null);
        await vm.FinishCommand.ExecuteAsync(null);
        Assert.Equal(2, main.Session!.Before.Count);
        Assert.Equal(27, main.Session.MeasureDurationSec);
        Assert.Empty(svc.Journal.GetAll());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacedSessionRejectsALateRunAndAnAlreadyCollectedFinish(bool replaceDuringRun)
    {
        var (main, svc, vm) = await Open();
        vm.Runs = 1;
        var original = main.Session!;
        var answer = new TaskCompletionSource<MeasurementRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        svc.Capture = (_, _) => answer.Task;
        var pending = vm.StartCommand.ExecuteAsync(null);
        if (replaceDuringRun) main.Session = new TuneSession { Id = original.Id, Profile = original.Profile };
        answer.SetResult(Run("complete"));
        await pending;
        if (replaceDuringRun) Assert.Empty(vm.Completed);
        else
        {
            Assert.Single(vm.Completed);
            main.Session = new TuneSession { Id = original.Id, Profile = original.Profile };
        }
        Assert.False(vm.FinishCommand.CanExecute(null));
        await vm.FinishCommand.ExecuteAsync(null);
        Assert.Empty(original.Before);
        Assert.Empty(main.Session!.Before);
        Assert.Empty(svc.Journal.GetAll());
    }

    [Fact]
    public async Task AutoCancelDiscardsRunnerIgnoringItsToken_AndNeverStartsApplying()
    {
        var (main, svc, _) = await Open();
        var session = main.Session!;
        session.AutoMode = true;
        session.MeasureRuns = 1;
        svc.Workflow.Store.Save(session);
        var answer = new TaskCompletionSource<MeasurementRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        svc.Capture = (_, _) => answer.Task;
        var vm = MeasureViewModel.ForBefore(main, auto: true);
        main.Navigate(vm);
        Assert.True(vm.IsRunning);
        vm.CancelCommand.Execute(null);
        answer.SetResult(Run("late"));
        await vm.StartCommand.ExecutionTask!;
        bool savedPause = false;
        for (int i = 0; i < 200 && !savedPause; i++)
        {
            // Cancellation updates the in-memory flag before its async publication is complete.
            try { savedPause = svc.Workflow.Store.Load(session.Id) is { AutoMode: false }; }
            catch (InvalidOperationException) { /* a staged save is still in flight */ }
            if (!savedPause) await Task.Delay(10);
        }
        Assert.True(savedPause, "The canceled automatic session must be durably paused.");
        Assert.False(session.AutoMode);
        Assert.Empty(session.Before);
        Assert.Empty(vm.Completed);
        Assert.False(vm.FinishCommand.CanExecute(null));
        Assert.Same(vm, main.CurrentPage);
        Assert.Empty(svc.Journal.GetAll());
    }

    [Fact]
    public async Task VariantBUsesActualASeries_NotAnUnrelatedEarlierGame_AndRejectsMixedNames()
    {
        var (main, svc, _) = await Open();
        var s = main.Session!;
        s.MeasureMode = MeasureMode.Game;
        s.GameProcess = "old-game";
        var ab = new AbTestRecord { FixId = "controlled", Phase = AbPhase.MeasureB, RunsA = [Run("A #1", "studio.game"), Run("A #2", "other")] };
        s.AbTests.Add(ab);
        main.Navigate(main.Home);
        main.Home.ContinueSessionCommand.Execute(null);
        var b = Assert.IsType<MeasureViewModel>(main.CurrentPage);
        Assert.Contains("Вариант A", b.BaselineText);
        Assert.Equal("studio.game", b.ProcessName);
        Assert.Contains("одну игру", b.EstimateText);
        Assert.False(b.StartCommand.CanExecute(null));
        await b.StartCommand.ExecuteAsync(null);
        Assert.Empty(svc.Requests);
        Assert.Empty(svc.Journal.GetAll());
    }
}
