using System.Text.Json;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class InterruptTimeEvidenceTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddYears(55).AddTicks(GetTimestamp());
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
        public Task Delay(TimeSpan by, CancellationToken token) { token.ThrowIfCancellationRequested(); Advance(by); return Task.CompletedTask; }
    }

    private static MonitoringSample ReadSample(int index, string pattern)
    {
        var sample = MonitoringSample.Unknown();
        sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(30);
        sample[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(40);
        sample[MonitoringMetric.CommitUsedPercent] = MetricReading.Valid(40);
        sample[MonitoringMetric.DpcPercent] = MetricReading.Valid(0);
        sample[MonitoringMetric.InterruptPercent] = MetricReading.Valid(0);
        switch (pattern)
        {
            case "separated":
                if (index is 4 or 5 or 20) sample[MonitoringMetric.DpcPercent] = MetricReading.Valid(20);
                if (index is 7 or 40 or 41) sample[MonitoringMetric.InterruptPercent] = MetricReading.Valid(15);
                break;
            case "single":
                if (index is 4 or 5 or 6) sample[MonitoringMetric.DpcPercent] = MetricReading.Valid(20);
                break;
            case "gap":
                if (index is 4 or 6 or 7) sample[MonitoringMetric.DpcPercent] = MetricReading.Valid(20);
                if (index == 5) sample[MonitoringMetric.DpcPercent] = MetricReading.Unknown;
                break;
            case "sparse":
                if (index is 4 or 5 or 20) sample[MonitoringMetric.DpcPercent] = MetricReading.Valid(20);
                else if (index >= 45) sample[MonitoringMetric.DpcPercent] = MetricReading.Unknown;
                break;
            case "mean":
                sample[MonitoringMetric.DpcPercent] = MetricReading.Valid(15);
                break;
        }
        return sample;
    }

    private sealed class Probe(Clock clock, string pattern) : IMonitoringProbe
    {
        private int _index;
        public MonitoringSample Read(CancellationToken cancellationToken)
        {
            clock.Advance(TimeSpan.FromMilliseconds(20));
            return ReadSample(_index++, pattern);
        }
        public void Dispose() { }
    }

    private static async Task<MonitoringResult> Run(Clock clock, string pattern, bool actualRead = true, CancellationToken token = default)
    {
        if (!actualRead)
        {
            int index = 0;
            return await new MonitoringRunner(clock, clock.Delay)
                .RunAsync(MonitoringDuration.Minutes5, () => Task.FromResult(ReadSample(index++, pattern)), null, token);
        }
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new MonitoringWorker(new Probe(clock, pattern), () => released.SetResult(), clock);
        try
        {
            return await new MonitoringRunner(clock, clock.Delay, readDomain: worker.ReadDomain)
                .RunAsync(MonitoringDuration.Minutes5, worker.TryStart, null, token);
        }
        finally { worker.Finish(); await released.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    private static DiagnosticDecisionResult Decide(MonitoringResult result, DateTimeOffset now,
        DiagnosticDecisionScope scope = DiagnosticDecisionScope.SystemMonitorAll) =>
        DiagnosticDecisionEngine.Evaluate(new(result, null, null, now, scope));

    [Fact]
    public async Task RepeatedElevatedReadGroupsReachExistingCardAndOfflineReportWithoutDriverOrFrameClaims()
    {
        var clock = new Clock();
        var result = await Run(clock, "separated");
        var signals = InterruptTimeEvidence.Assess(result, clock.GetUtcNow());
        Assert.Equal(2, signals.Count);
        Assert.All(signals, s => { Assert.Equal(3, s.ElevatedSamples); Assert.Equal(2, s.SeparatedHighGroups); Assert.Equal(60, s.CoveredSamples); });
        Assert.All(result.Metrics.Where(m => m.Metric is MonitoringMetric.DpcPercent or MonitoringMetric.InterruptPercent), m => Assert.True(m.Average < 10));
        var decision = Decide(result, clock.GetUtcNow());
        var step = Assert.Single(decision.NextSteps, r => r.Step == DiagnosticDecisionStep.MeasureInterruptDurations);
        Assert.Equal(2, step.Evidence.Count);
        Assert.All(step.Evidence, e => { Assert.Equal(DiagnosticDecisionReason.RepeatedElevatedInterruptCpuShare,e.Reason); Assert.Equal(3,e.PatternSlots); Assert.Equal(60,e.Covered); });
        Assert.False(decision.HasNativeFrameEvidence);
        Assert.False(decision.CanApplyAutomatically);
        var card = Assert.Single(PracticalMonitoringResolution.Project(result), c => c.Title == "Прерывания и звук");
        Assert.Contains("3/60", card.Observed);
        Assert.Contains("DPC", card.Observed);
        Assert.Contains("ISR", card.Observed);
        Assert.Contains("Нет доказательства виновного драйвера", card.Tradeoff);
        var html = System.Net.WebUtility.HtmlDecode(MonitoringHtmlReport.Build(result));
        Assert.Contains("Прерывания и звук", html);
        Assert.Contains("3/60 подтверждённых опросах", html);
        Assert.Contains("Нет доказательства виновного драйвера", html);
        Assert.DoesNotContain("ActualRead", html);

        var clone = result with { };
        Assert.Empty(InterruptTimeEvidence.Assess(clone, clock.GetUtcNow()));
        Assert.DoesNotContain(Decide(clone, clock.GetUtcNow()).NextSteps, r => r.Step == DiagnosticDecisionStep.MeasureInterruptDurations);
        Assert.DoesNotContain(PracticalMonitoringResolution.Project(clone), c => c.Title == "Прерывания и звук");
        Assert.DoesNotContain("3/60 подтверждённых опросах", System.Net.WebUtility.HtmlDecode(MonitoringHtmlReport.Build(clone)));
        // A report's bounded copy may carry the original source only for identical
        // scalar chronology and a metric row which still equals the exact original.
        var mismatched = result with { Metrics = result.Metrics.Select(m => m.Metric == MonitoringMetric.DpcPercent
            ? m with { Maximum = 21 } : m).ToArray() };
        var mismatchDecision = DiagnosticDecisionEngine.Evaluate(new(mismatched, null, null, clock.GetUtcNow(),
            DiagnosticDecisionScope.SystemMonitorAll), result);
        Assert.DoesNotContain(mismatchDecision.NextSteps.SelectMany(r => r.Evidence),
            e => e.Reason == DiagnosticDecisionReason.RepeatedElevatedInterruptCpuShare && e.Metric == MonitoringMetric.DpcPercent);
        Assert.DoesNotContain(Decide(result, clock.GetUtcNow().AddMinutes(6)).NextSteps,
            r => r.Evidence.Any(e => e.Reason == DiagnosticDecisionReason.RepeatedElevatedInterruptCpuShare));

        Assert.DoesNotContain(Decide(result, clock.GetUtcNow(), DiagnosticDecisionScope.ImportedReport).NextSteps,
            r => r.Evidence.Any(e => e.Reason == DiagnosticDecisionReason.RepeatedElevatedInterruptCpuShare));
        var serialized = JsonSerializer.Serialize(result);
        Assert.DoesNotContain(nameof(InterruptTimeSignal), serialized);
        Assert.DoesNotContain("ActualRead", serialized);
    }

    [Theory]
    [InlineData("single")]
    [InlineData("gap")]
    [InlineData("sparse")]
    public async Task UnknownGapSingleGroupAndInsufficientCoverageDoNotInventRepeatedBurden(string pattern)
    {
        var clock = new Clock();
        var result = await Run(clock, pattern);
        Assert.Empty(InterruptTimeEvidence.Assess(result, clock.GetUtcNow()));
        Assert.DoesNotContain(Decide(result, clock.GetUtcNow()).NextSteps, r => r.Step == DiagnosticDecisionStep.MeasureInterruptDurations);
    }

    [Fact]
    public async Task DispatchOnlySamplesDoNotQualifyAndExistingHighMeanRuleRemains()
    {
        var clock = new Clock();
        var dispatchOnly = await Run(clock, "separated", actualRead: false);
        Assert.Empty(InterruptTimeEvidence.Assess(dispatchOnly, clock.GetUtcNow()));
        Assert.DoesNotContain(Decide(dispatchOnly, clock.GetUtcNow()).NextSteps, r => r.Step == DiagnosticDecisionStep.MeasureInterruptDurations);
        var mean = await Run(clock, "mean");
        var step = Assert.Single(Decide(mean,clock.GetUtcNow()).NextSteps,r=>r.Step==DiagnosticDecisionStep.MeasureInterruptDurations);
        Assert.Equal(DiagnosticDecisionReason.HighMeanInterruptCpuShare, Assert.Single(step.Evidence).Reason);
    }

    private sealed class StartupProvider(Clock clock) : IMonitoringService
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Complete = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;
        public async Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Assert.Equal(MonitoringDuration.Minutes5, duration);
            if (Interlocked.Increment(ref Calls) == 1)
            {
                Started.TrySetResult();
                await Complete.Task.WaitAsync(cancellationToken);
                return await Run(clock, "separated", token: cancellationToken);
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The next uncompleted window must not return.");
        }
    }

    [Fact]
    public async Task ActualHomeHistoryActionShowsQualifiedRepeatedReadCueWithoutRestartingProviderOrAnalyzing()
    {
        string dir = Directory.CreateTempSubdirectory("opti-interrupt-history-").FullName;
        var clock = new Clock();
        var provider = new StartupProvider(clock);
        var host = new ViewModelTests.FakeServices(dir, "desktop-rtx", _ => throw new InvalidOperationException("No benchmark"))
        { SystemMonitoring = provider, MonitoringClock = clock, Confirm = (_, _) => throw new InvalidOperationException("No consent") };
        host.Settings.StartupPassiveObservation = true;
        host.Settings.ExcludedFixIds = host.Workflow.Catalog.Select(f => f.Id).ToList();
        var main = new MainViewModel(host);
        var quick = main.QuickMonitor;
        try
        {
            quick.StartStartupObservation();
            await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            provider.Complete.TrySetResult();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            while (main.Home.PrimaryAction?.Title != "Посмотреть наблюдения") await Task.Delay(10, timeout.Token);
            var card = Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
            await main.Home.ExecutePrimaryCommand.ExecuteAsync(card);
            Assert.Contains("Повторная нагрузка DPC (история всего ПК", quick.FlightRecorderSummaryText);
            Assert.Contains("3/60", quick.FlightRecorderSummaryText);
            Assert.Contains("не длительность прерывания или виновный драйвер", quick.FlightRecorderSummaryText);
            Assert.Equal(1, provider.Calls);
            Assert.Equal(0, host.MonitoringAnalyses);
            Assert.Null(main.Session);
            Assert.False(quick.HasReviewPlan);
            Assert.Empty(host.Opened);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
        }
        finally { quick.Shutdown(); Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task FlightRecorderKeepsOnlyBoundedHistoricalCueWhenLaterWindowIsCalmAndAfterPause()
    {
        var clock = new Clock();
        var recorder = new PassiveFlightRecorder(clock);
        var owner = new object();
        Assert.True(recorder.Start(owner));
        var firstTicket = recorder.BeginWindow(owner)!;
        var first = await Run(clock, "separated");
        Assert.True(recorder.AcceptWindow(owner, firstTicket, first));
        var firstSummary = recorder.Snapshot(owner)!.Windows[0];
        Assert.Equal(2, firstSummary.InterruptTimeSignals.Count);
        Assert.False(firstSummary.HasTargetFrameEvidence);
        Assert.False(firstSummary.CanAuthorizeAction);
        var secondTicket = recorder.BeginWindow(owner)!;
        var calm = await Run(clock, "single");
        Assert.True(recorder.AcceptWindow(owner, secondTicket, calm));
        var history = recorder.Snapshot(owner)!;
        Assert.Empty(history.Windows[^1].InterruptTimeSignals);
        var text = FlightRecorderSummaryPresentation.Format(history, clock.GetUtcNow(), recorder.LatestForBrain(owner));
        Assert.Contains("Повторная нагрузка DPC (история всего ПК", text);
        Assert.Contains("3/60", text);
        Assert.Contains("это не длительность прерывания или виновный драйвер", text);
        Assert.True(recorder.Pause(owner));
        Assert.Null(recorder.LatestForBrain(owner));
        Assert.Contains("история всего ПК", FlightRecorderSummaryPresentation.Format(recorder.Snapshot(owner)!, clock.GetUtcNow(), null));
        Assert.Null(recorder.Snapshot(new object()));
    }
}
