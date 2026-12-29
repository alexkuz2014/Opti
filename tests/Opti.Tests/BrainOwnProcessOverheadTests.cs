using System.Text.Json;
using System.Runtime.InteropServices;
using Opti.Native;
using Opti.Analysis;
using Opti.ViewModels;
using Opti.Workflow.Dev;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class BrainOwnProcessOverheadTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        private readonly DateTimeOffset _epoch = new(2031, 5, 6, 9, 0, 0, TimeSpan.Zero);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => _epoch.AddTicks(GetTimestamp());
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
        public Task Delay(TimeSpan by, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Advance(by); return Task.CompletedTask; }
    }

    private sealed class PrivateIdentity
    {
        public override string ToString() => "PRIVATE_SYNTHETIC_OWN_SOURCE";
    }

    private sealed class CounterSource(string scenario = "valid") : IOwnProcessCounterSource
    {
        private readonly object _identity = new PrivateIdentity();
        public int Reads { get; private set; }
        public bool Disposed { get; private set; }
        public OwnProcessCounterReading Read()
        {
            int read = ++Reads;
            if (scenario == "missing-start" && read == 1 || scenario == "missing-middle" && read == 2 ||
                scenario == "missing-end" && read == 3)
                throw new InvalidOperationException("PRIVATE_SYNTHETIC_READ_ERROR");
            var identity = scenario == "identity-change" && read == 3 ? new PrivateIdentity() : _identity;
            long cpu = TimeSpan.FromMilliseconds(scenario == "zero-cpu" ? 1000 : scenario == "cpu-regression" && read == 3 ? 0 : 1000 + read * 500).Ticks;
            long bytes = (read == 1 ? 64 : read == 2 ? 96 : 80) * 1024L * 1024;
            if (scenario == "invalid-memory" && read == 3) bytes = -1;
            return new(identity, cpu, bytes);
        }
        public void Dispose() => Disposed = true;
    }

    private static MonitoringSample Poll(int slot, bool rising = false)
    {
        var s = BrainPressureCaptureTests.Poll(false);
        if (rising) s[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(new[] { 57d, 62, 69, 75, 79 }[(slot % 60) / 12]);
        return s;
    }

    private static Task<BrainObservationResult> Run(Clock clock, CounterSource? source, bool extension = false,
        Func<int, MonitoringSample>? sample = null, CancellationToken token = default)
    {
        int polls = 0;
        return WindowsMonitoringService.RunBrainCoreAsync(clock, new(extension),
            () => Task.FromResult((sample ?? (i => Poll(i)))(polls++)), null, token,
            delay: clock.Delay, ownProcessSource: source is null ? null : () => source);
    }

    [Theory]
    [InlineData(false, 1, 300d, 1000d, 3.333, 3)]
    [InlineData(true, 2, 600d, 1500d, 2.5, 4)]
    public async Task ActualPassiveCoreProducesOneBoundedOwnProcessPairAndRetainsItAcrossOtherReceiptCopies(
        bool extension, int windows, double seconds, double cpuMs, double rate, int reads)
    {
        var clock = new Clock();
        var source = new CounterSource();
        var run = await Run(clock, source, extension, i => Poll(i, rising: extension));
        Assert.Equal(windows, run.CompletedWindows);
        var own = Assert.IsType<BrainOwnProcessOverhead>(run.OwnProcessOverhead);
        Assert.Equal(BrainOwnProcessOverhead.ReceiptState.MeasuredEndpoints, own.State);
        Assert.False(own.ObservationInterrupted);
        Assert.Equal(reads, source.Reads);
        Assert.True(source.Disposed);
        Assert.Equal(reads, own.AttemptedCheckpoints);
        Assert.Equal(reads, own.ValidCheckpoints);
        Assert.Equal(seconds, own.ElapsedSeconds);
        Assert.Equal(cpuMs, own.CpuMilliseconds);
        Assert.Equal(rate, own.CpuMillisecondsPerSecond);
        Assert.Equal(64L * 1024 * 1024, own.FirstPrivateBytes);
        Assert.Equal(80L * 1024 * 1024, own.LastPrivateBytes);
        Assert.Equal(96L * 1024 * 1024, own.MaximumObservedPrivateBytes);
        Assert.Same(own, run.DiscardPressureCapture().OwnProcessOverhead);
        Assert.Null(run.DiscardOwnProcessOverhead().OwnProcessOverhead);
        Assert.False(run.CanClaimNativeTargetFrames);
        Assert.False(run.CanApplyAutomatically);

        var final = run.LastWindow!;
        var report = BrainMonitoringReport.Capture(run, null, final, null, clock.GetUtcNow())!;
        Assert.Same(own, report.OwnProcessOverhead);
        Assert.Null(report.DiscardOwnProcessOverhead().OwnProcessOverhead);
        Assert.Equal(report.Quality, report.DiscardOwnProcessOverhead().Quality);
        Assert.Null(BrainMonitoringReport.Capture(run, null, final with { }, null, clock.GetUtcNow()));
        Assert.Null(BrainMonitoringReport.Capture(run, null, final, null, clock.GetUtcNow(), includeOwnProcessOverhead: false)!.OwnProcessOverhead);

        DevShareReport Share(MonitoringResult selected, DevShareSections sections, DevShareStage stage) =>
            DevShareReport.Build(null, DevShareBuildIdentity.Unknown, clock.GetUtcNow().AddSeconds(1),
                sections: sections, stage: stage, monitoring: selected, brain: report);
        var snapshot = Share(final, DevShareSections.Monitoring, DevShareStage.MonitoringCompleted);
        using var root = JsonDocument.Parse(snapshot.ToJson());
        var json = root.RootElement.GetProperty("brainObservation").GetProperty("ownProcessOverhead");
        Assert.Equal("entireOptiProcessDuringPassiveBrainCall", json.GetProperty("scope").GetString());
        Assert.Equal("measuredEndpoints", json.GetProperty("state").GetString());
        Assert.Equal(rate, json.GetProperty("cpuMillisecondsPerSecond").GetDouble());
        Assert.Equal(3 + (windows - 1), json.GetProperty("attemptedCheckpoints").GetInt32());
        Assert.True(json.GetProperty("includesOtherOptiActivity").GetBoolean());
        foreach (var name in new[] { "incrementalMonitoringCostEstablished", "wholePcUtilizationEstablished", "framePerformanceEstablished" })
            Assert.False(json.GetProperty(name).GetBoolean());
        Assert.Equal(new[] { "scope", "state", "observationInterrupted", "attemptedCheckpoints", "validCheckpoints",
            "elapsedSeconds", "cpuMilliseconds", "cpuMillisecondsPerSecond", "firstPrivateBytes", "lastPrivateBytes",
            "maximumObservedPrivateBytes", "includesOtherOptiActivity", "incrementalMonitoringCostEstablished",
            "wholePcUtilizationEstablished", "framePerformanceEstablished" }.Order(), json.EnumerateObject().Select(p => p.Name).Order());
        Assert.DoesNotContain("PRIVATE_SYNTHETIC", snapshot.ToJson());
        Assert.True(DevShareReportFile.Prepare(snapshot).IsReady);
        foreach (var other in new[] { Share(final with { }, DevShareSections.All, DevShareStage.MonitoringCompleted),
            Share(final, DevShareSections.ReliabilityEvidence, DevShareStage.MonitoringCompleted),
            Share(final, DevShareSections.All, DevShareStage.ActionCompleted) })
        {
            using var excluded = JsonDocument.Parse(other.ToJson());
            Assert.False(excluded.RootElement.TryGetProperty("brainObservation", out _));
        }
        var html = MonitoringHtmlReport.Build(final, brain: report);
        Assert.Contains("Нагрузка самого процесса Opti", html);
        Assert.Contains("не дополнительная стоимость именно мониторинга", html);
        Assert.Contains("не является пиком", html);
        Assert.DoesNotContain("PRIVATE_SYNTHETIC", html);
        Assert.DoesNotContain("Нагрузка самого процесса Opti", MonitoringHtmlReport.Build(final with { }, brain: report));
        Assert.DoesNotContain("Нагрузка самого процесса Opti", MonitoringHtmlReport.Build(final, brain: report.DiscardOwnProcessOverhead()));
    }

    [Theory]
    [InlineData("missing-start", 2)]
    [InlineData("missing-end", 2)]
    [InlineData("identity-change", 2)]
    [InlineData("cpu-regression", 2)]
    [InlineData("invalid-memory", 2)]
    public async Task UnusableEndpointsDoNotCreateNumbersOrLeakReadErrors(string scenario, int valid)
    {
        var clock = new Clock();
        var source = new CounterSource(scenario);
        var run = await Run(clock, source);
        Assert.Equal(1, run.CompletedWindows); // optional read failure did not fail passive monitoring
        var own = Assert.IsType<BrainOwnProcessOverhead>(run.OwnProcessOverhead);
        Assert.Equal(BrainOwnProcessOverhead.ReceiptState.Unavailable, own.State);
        Assert.Equal(3, own.AttemptedCheckpoints);
        Assert.Equal(valid, own.ValidCheckpoints);
        Assert.Null(own.ElapsedSeconds);
        Assert.Null(own.CpuMilliseconds);
        Assert.Null(own.CpuMillisecondsPerSecond);
        Assert.Null(own.FirstPrivateBytes);
        Assert.Null(own.LastPrivateBytes);
        Assert.Null(own.MaximumObservedPrivateBytes);
        Assert.Equal(3, source.Reads);
        Assert.True(source.Disposed);
        var final = run.LastWindow!;
        var receipt = BrainMonitoringReport.Capture(run, null, final, null, clock.GetUtcNow())!;
        var snapshot = DevShareReport.Build(null, DevShareBuildIdentity.Unknown, clock.GetUtcNow(),
            stage: DevShareStage.MonitoringCompleted, monitoring: final, brain: receipt);
        using var json = JsonDocument.Parse(snapshot.ToJson());
        var row = json.RootElement.GetProperty("brainObservation").GetProperty("ownProcessOverhead");
        Assert.Equal("unavailable", row.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("cpuMillisecondsPerSecond").ValueKind);
        Assert.DoesNotContain("PRIVATE_SYNTHETIC", snapshot.ToJson());
        Assert.Contains("подходящей пары чтений нет", MonitoringHtmlReport.Build(final, brain: receipt));
    }

    [Fact]
    public async Task MissingIntermediateDoesNotFalsifyPairAndCoverageOrRetry()
    {
        var clock = new Clock();
        var source = new CounterSource("missing-middle");
        var run = await Run(clock, source);
        var own = run.OwnProcessOverhead!;
        Assert.Equal(BrainOwnProcessOverhead.ReceiptState.MeasuredEndpoints, own.State);
        Assert.Equal(3, own.AttemptedCheckpoints);
        Assert.Equal(2, own.ValidCheckpoints);
        Assert.Equal(1000d, own.CpuMilliseconds);
        Assert.Equal(80L * 1024 * 1024, own.MaximumObservedPrivateBytes);
        Assert.Equal(3, source.Reads);
    }

    [Fact]
    public async Task MeasuredZeroCpuRemainsZeroButUnavailableSourceIsNotZeroOrRetried()
    {
        var clock = new Clock();
        var zero = await Run(clock, new CounterSource("zero-cpu"));
        Assert.Equal(BrainOwnProcessOverhead.ReceiptState.MeasuredEndpoints, zero.OwnProcessOverhead!.State);
        Assert.Equal(0d, zero.OwnProcessOverhead.CpuMilliseconds);
        Assert.Equal(0d, zero.OwnProcessOverhead.CpuMillisecondsPerSecond);
        int createCalls = 0;
        var unavailable = await WindowsMonitoringService.RunBrainCoreAsync(clock, new(false),
            () => Task.FromResult(Poll(0)), null, default, delay: clock.Delay,
            ownProcessSource: () => { createCalls++; throw new InvalidOperationException("PRIVATE_SYNTHETIC_SOURCE"); });
        Assert.Equal(1, createCalls);
        Assert.Equal(1, unavailable.CompletedWindows);
        Assert.Equal(BrainOwnProcessOverhead.ReceiptState.Unavailable, unavailable.OwnProcessOverhead!.State);
        Assert.Equal(0, unavailable.OwnProcessOverhead.ValidCheckpoints);
        Assert.Equal(3, unavailable.OwnProcessOverhead.AttemptedCheckpoints);
        Assert.Null(unavailable.OwnProcessOverhead.CpuMillisecondsPerSecond);
    }

    [Fact]
    public async Task CancellationUsesOnlyAvailablePartialPairAndNeverCompletesFutureWindows()
    {
        var clock = new Clock();
        var source = new CounterSource();
        using var stop = new CancellationTokenSource();
        var run = await Run(clock, source, extension: true, sample: i =>
        {
            if (i == 66) stop.Cancel();
            return Poll(i, rising: true);
        }, token: stop.Token);
        Assert.Equal(BrainObservationReason.Cancelled, run.Reason);
        Assert.Equal(1, run.CompletedWindows);
        Assert.False(run.AllowsCurrentConfigurationReview);
        var own = run.OwnProcessOverhead!;
        Assert.Equal(BrainOwnProcessOverhead.ReceiptState.PartialObservation, own.State);
        Assert.True(own.ObservationInterrupted);
        Assert.InRange(own.ElapsedSeconds!.Value, 300, 360);
        Assert.Equal(3, source.Reads);
        Assert.True(source.Disposed);
        var final = run.LastWindow!;
        var receipt = BrainMonitoringReport.Capture(run, null, final, null, clock.GetUtcNow())!;
        Assert.Same(own, receipt.OwnProcessOverhead);
        var html = MonitoringHtmlReport.Build(final, brain: receipt);
        Assert.Contains("Наблюдение не завершено штатно", html);
        Assert.Contains("завершение всех фоновых чтений из неё не следует", html);
    }

    [Fact]
    public async Task PreCancelledAndFallbackRunsNeverConstructOrReadImplicitProcessSource()
    {
        var clock = new Clock();
        var calls = 0;
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        var run = await WindowsMonitoringService.RunBrainCoreAsync(clock, new(false),
            () => throw new InvalidOperationException("poll should not start"), null, stop.Token, delay: clock.Delay,
            ownProcessSource: () => { calls++; return new CounterSource(); });
        Assert.Equal(0, calls);
        Assert.Null(run.OwnProcessOverhead);
        Assert.Equal(BrainObservationReason.Cancelled, run.Reason);
        Assert.Null((await Run(clock, null)).OwnProcessOverhead);
    }

    [Fact]
    public void NativeOwnCounterDecodeUsesExactExistingExLayoutAndNeverFabricatesUnwrittenCounters()
    {
        if (IntPtr.Size == 8)
        {
            Assert.Equal(80, Marshal.SizeOf<ProcessMemoryNative.ProcessMemoryCountersEx>());
            Assert.Equal(72, Marshal.OffsetOf<ProcessMemoryNative.ProcessMemoryCountersEx>("PrivateUsage").ToInt32());
        }
        var measured = ProcessMemoryNative.DecodeOwnProcessCounters(100_000, 200_000, 4_194_304);
        Assert.Equal((300_000L, 4_194_304L), measured!.Value);
        Assert.Equal((0L, 4_194_304L), ProcessMemoryNative.DecodeOwnProcessCounters(0, 0, 4_194_304)!.Value);
        Assert.Null(ProcessMemoryNative.DecodeOwnProcessCounters(-1, 0, 4_194_304));
        Assert.Null(ProcessMemoryNative.DecodeOwnProcessCounters(0, -1, 4_194_304));
        Assert.Null(ProcessMemoryNative.DecodeOwnProcessCounters(long.MaxValue, 1, 4_194_304));
        Assert.Null(ProcessMemoryNative.DecodeOwnProcessCounters(0, 0, nuint.MaxValue));
        Assert.Null(ProcessMemoryNative.DecodeOwnProcessCounters(0, 0, 0));
        if (!OperatingSystem.IsWindows())
            Assert.Null(ProcessMemoryNative.ReadOwnProcessCounters()); // guard; no native call
    }

    [Fact]
    public void RecorderCapsReadCountAndRejectsReversedOrOverBudgetTime()
    {
        BrainObservationResult SyntheticResult() => new(BrainObservationReason.BudgetReached, 1,
            TimeSpan.FromMinutes(5), null, [], true);
        foreach (var scenario in new[] { "bounded", "clock-regression", "over-budget", "zero" })
        {
            var clock = new Clock();
            var source = new CounterSource();
            using var recorder = new BrainOwnProcessRecorder(clock, new(true), () => source);
            if (scenario == "clock-regression") clock.Advance(TimeSpan.FromSeconds(-1));
            if (scenario == "bounded" || scenario == "over-budget") clock.Advance(TimeSpan.FromMinutes(scenario == "bounded" ? 5 : 61));
            for (int i = 0; i < 50; i++) recorder.Checkpoint();
            var receipt = recorder.Complete(SyntheticResult(), false);
            recorder.Checkpoint(); // no late accepted callback/read
            Assert.Equal(14, source.Reads);
            Assert.Equal(14, receipt.AttemptedCheckpoints);
            Assert.Equal(scenario == "bounded" ? BrainOwnProcessOverhead.ReceiptState.MeasuredEndpoints : BrainOwnProcessOverhead.ReceiptState.Unavailable, receipt.State);
            Assert.Equal(scenario == "bounded", receipt.CpuMillisecondsPerSecond.HasValue);
        }
    }

    private sealed class ControlledBrain(Clock clock, CounterSource source) : IBrainMonitoringService
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("Only Brain accepted route expected.");
        public async Task<BrainObservationResult> RunBrainAsync(BrainObservationBudget budget, IProgress<BrainObservationProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            return await Run(clock, source, budget.ExtensionApproved, token: cancellationToken);
        }
    }

    [Fact]
    public async Task DeclinedConsentNeverStartsTheOwnProcessSource()
    {
        var dir = Directory.CreateTempSubdirectory("opti-own-receipt-declined-").FullName;
        try
        {
            var clock = new Clock();
            var source = new CounterSource();
            var service = new ControlledBrain(clock, source);
            var host = new ViewModelTests.FakeServices(dir, "desktop-rtx", _ => 16)
                { SystemMonitoring = service, MonitoringClock = clock, ConfirmAnswer = false };
            var main = new MainViewModel(host);
            await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
            Assert.False(service.Entered.Task.IsCompleted);
            Assert.Equal(0, source.Reads);
            Assert.False(main.QuickMonitor.HasResult);
            Assert.Empty(host.Journal.GetAll());
#if DEV
            Assert.Empty(host.DevMonitoringReceipts);
#endif
            main.QuickMonitor.Shutdown();
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("same")]
    [InlineData("analysis-handoff")]
    [InlineData("owner-change-and-return")]
    [InlineData("provider-change")]
    public async Task ActualConsentAndTerminalExportKeepOnlyExactOwnedAttempt(string scenario)
    {
        var dir = Directory.CreateTempSubdirectory("opti-own-receipt-").FullName;
        try
        {
            var clock = new Clock();
            var source = new CounterSource();
            var service = new ControlledBrain(clock, source);
            var host = new ViewModelTests.FakeServices(dir, "desktop-rtx", _ => 16)
            { SystemMonitoring = service, MonitoringClock = clock };
            if (scenario == "analysis-handoff")
            {
                host.MonitoringAnalysisFixture = _ =>
                {
                    host.Profile.CollectedAt = clock.GetUtcNow();
                    return Task.FromResult<AnalysisResult?>(SystemAnalyzer.FromProfile(host.Profile));
                };
            }
            var main = new MainViewModel(host);
            var task = main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
            await service.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (scenario == "owner-change-and-return") { main.Session = new TuneSession(); main.Session = null; }
            if (scenario == "provider-change") host.SystemMonitoring = null;
            service.Release.TrySetResult();
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            bool keep = scenario is "same" or "analysis-handoff";
            if (scenario == "analysis-handoff")
                Assert.True(Assert.IsType<TuneSession>(main.Session).MonitoringReviewOnly);
            Assert.True(main.QuickMonitor.HasResult);
            Assert.Equal(keep, main.QuickMonitor.BrainObservation?.OwnProcessOverhead is not null);
            Assert.Equal(3, source.Reads);
            await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
            var html = File.ReadAllText(Assert.Single(host.Opened));
            Assert.Equal(keep, html.Contains("Нагрузка самого процесса Opti", StringComparison.Ordinal));
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
#if DEV
            var terminal = Assert.Single(host.DevMonitoringReceipts);
            Assert.Equal(keep, terminal.Brain?.OwnProcessOverhead is not null);
            Assert.Equal(0, host.DevStandaloneAnalyses);
#endif
            main.QuickMonitor.Shutdown();
        }
        finally { Directory.Delete(dir, true); }
    }
}
