using Opti.Analysis;
using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Measuring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class CanceledNoWriteEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-empty-cancel-");
    public void Dispose() => _dir.Delete(true);

    // Вторая серия нарочно быстрее первой. Никакой нагрузки на ПК и системных записей.
    private sealed class Capture(ViewModelTests.FakeServices fake) : IAppServices, IMeasureRunner
    {
        public int Calls { get; private set; }
        public bool JournalUnavailable { get; set; }
        public string Name => "тест";
        public Task<MeasurementRun> RunAsync(MeasureRequest request, IProgress<MeasureProgress>? progress, CancellationToken ct)
        {
            int ms = Calls++ < 2 ? 20 : 10;
            return Task.FromResult(new MeasurementRun
            {
                Label = request.Label, Source = "Opti.Bench",
                Conditions = new()
                {
                    ProcessName = "Opti.Bench", OnAcPower = true, Scenario = request.Scenario,
                    RequestedDurationSec = request.DurationSec, WarmupSec = request.WarmupSec,
                },
                FrameTimesMs = Enumerable.Repeat((double)ms, request.DurationSec * 1000 / ms).ToList(),
            });
        }

        public bool IsModeAvailable(MeasureMode mode) => mode == MeasureMode.Synthetic;
        public IMeasureRunner CreateRunner(MeasureMode mode) => this;
        public Task<AnalysisResult> AnalyzeAsync(IProgress<string> progress, CancellationToken ct) => fake.AnalyzeAsync(progress, ct);
        public TuneWorkflow Workflow => fake.Workflow;
        public OptiSettings Settings => fake.Settings;
        public IChangeJournal Journal => JournalUnavailable ? throw new IOException("fixture") : fake.Journal;
        public Opti.Fixes.Services.TweakService Tweaks => fake.Tweaks;
        public int OsBuild => fake.OsBuild;
        public string AppVersion => fake.AppVersion;
        public string ReportsDir => fake.ReportsDir;
        public string DataDir => fake.DataDir;
        public string ResumeExePath => fake.ResumeExePath;
        public string? StartupNotice => null;
        public void RestartComputer() => throw new NotSupportedException();
        public void OpenPath(string pathOrUrl) => throw new NotSupportedException();
        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(false);
        public Task<UpdateInfo?> CheckForUpdatesAsync() => Task.FromResult<UpdateInfo?>(null);
        public IReadOnlyList<Opti.Workflow.Cleanup.ICleanupTarget> CleanupTargets() => [];
        public void KeepAwake(bool on) => fake.KeepAwake(on);
    }

    private async Task<(MainViewModel Main, Capture Capture, ApplyViewModel Apply)> StopAtExtras(string scenario)
    {
        var fake = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => throw new NotSupportedException());
        bool display = scenario is "already set" or "failed" or "applied";
        fake.Settings.ExcludedFixIds = fake.Workflow.Catalog.Where(f => !display || f.Id != FixIds.DisplayMaxHz)
            .Select(f => f.Id).ToList();
        var screen = Assert.Single(fake.Profile.Displays);
        if (scenario == "already set") fake.Map[ChangeType.Display].Seed(Targets.DisplayRefresh(screen.DeviceName),
            StateValue.Str(screen.MaxHzAtCurrentResolution.ToString()));
        if (scenario == "failed") fake.Map[ChangeType.Display].FailWriteWhen = _ => true;
        var capture = new Capture(fake);
        var main = new MainViewModel(capture);
        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(main.CurrentPage) || main.CurrentPage is not MaxRunViewModel step) return;
            if (scenario is "owned" or "retired")
            {
                var id = fake.Journal.Append(new ChangeRecord
                {
                    SessionId = main.Session!.Id, FixId = "fixture", Type = ChangeType.Registry, Target = "fixture",
                    Before = StateValue.Missing, After = StateValue.DWord(1),
                });
                if (scenario == "retired") fake.Journal.MarkRolledBack(id, DateTimeOffset.UtcNow);
            }
            capture.JournalUnavailable = scenario == "unreadable";
            step.CancelCommand.Execute(null);
        };
        await main.Home.MaximumCommand.ExecuteAsync(null);
        var apply = await ViewModelTests.WaitForPage<ApplyViewModel>(main);
        Assert.False(fake.Awake);
        Assert.False(main.Session!.AutoMode);
        Assert.Equal(2, capture.Calls);
        if (scenario == "failed")
        {
            // Fail-stop is stronger than cancellation in extras: the failed first receipt must
            // prevent entering that page at all, even if it reports no durable change record.
            Assert.Null(main.Session.MaxSteps);
            Assert.False(main.Session.AutomaticApplyPending);
        }
        else Assert.Empty(main.Session.MaxSteps!);
        return (main, capture, apply);
    }

    [Theory]
    [InlineData("no fixes", false)]
    [InlineData("no fixes", true)]
    [InlineData("already set", false)]
    [InlineData("already set", true)]
    public async Task CanceledWithoutChanges_CannotOfferOrSaveAnImprovement(string scenario, bool reopen)
    {
        var (main, capture, apply) = await StopAtExtras(scenario);
        var id = main.Session!.Id;
        Assert.Empty(capture.Journal.GetAll());
        if (reopen)
        {
            main = new MainViewModel(capture);
            await main.InitializeAsync();
            main.Home.ContinueSessionCommand.Execute(null);
        }
        else apply.ContinueCommand.Execute(null);

        // Пройдём и ошибочно предложенный путь: до исправления он сохранял Improved при пустом журнале.
        if (main.CurrentPage is MeasureViewModel measurement)
        {
            await measurement.StartCommand.ExecuteAsync(null);
            await measurement.FinishCommand.ExecuteAsync(null);
        }
        var saved = Assert.IsType<TuneSession>(capture.Workflow.Store.Load(id));
        Assert.Equal(SessionOutcome.Unknown, saved.Outcome);
        Assert.True(saved.SkipMeasure);
        Assert.False(saved.AutoMode);
        Assert.Empty(saved.After);
        Assert.Equal(2, saved.Before.Count);
        Assert.All(saved.Before, r => Assert.Equal(1000, r.FrameTimesMs.Count));
        Assert.Equal(2, capture.Calls);
        Assert.Contains("остановлена", apply.Headline);
        Assert.Contains("не изменены", apply.Headline);
        Assert.False(apply.SuggestRollback);
        Assert.Same(main.History, main.CurrentPage);
        Assert.Null(main.Compare);
    }

    [Theory]
    [InlineData("applied")]
    [InlineData("failed")]
    [InlineData("owned")]
    [InlineData("retired")]
    [InlineData("unreadable")]
    public async Task PartialOrUnconfirmedOperation_DoesNotClaimNoChanges(string scenario)
    {
        var (main, capture, apply) = await StopAtExtras(scenario);
        var saved = capture.Workflow.Store.Load(main.Session!.Id)!;
        Assert.Equal(scenario == "failed", saved.SkipMeasure); // a stopped zero-row failed batch has no comparable effect
        Assert.Equal(scenario != "failed", apply.SuggestRollback); // no retained record is not an actionable rollback
        Assert.DoesNotContain("не изменены", apply.Headline);
        if (scenario == "failed") Assert.Contains("нет подтверждённых записей", apply.Headline);
        Assert.Empty(saved.After);
        if (scenario == "applied") Assert.Contains(FixIds.DisplayMaxHz, saved.AppliedFixIds);
        if (scenario == "failed") Assert.NotEmpty(saved.FailedFixes);
    }
}
