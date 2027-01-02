using System.Text.Json;
using Opti.ViewModels;
using Opti.Workflow.Monitoring;
using Xunit.Abstractions;

namespace Opti.Tests;

[CollectionDefinition("Opti isolated progress allocation", DisableParallelization = true)]
public sealed class IsolatedProgressAllocationCollection { }

[Collection("Opti isolated progress allocation")]
public sealed class ForegroundMonitoringProgressTests(ITestOutputHelper output)
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(GetTimestamp());
        internal Task Delay(TimeSpan by, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Interlocked.Add(ref _ticks, by.Ticks); return Task.CompletedTask; }
    }

    private sealed class HeldContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();
        internal int Posted, Peak;
        internal int Pending { get { lock (_queue) return _queue.Count; } }
        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_queue)
            {
                Posted++; _queue.Enqueue((d, state)); Peak = Math.Max(Peak, _queue.Count);
            }
        }
        internal void DeliverOne()
        {
            (SendOrPostCallback Callback, object? State) work;
            lock (_queue) work = _queue.Dequeue();
            work.Callback(work.State);
        }
        internal void Drain() { while (Pending > 0) DeliverOne(); }
    }

    private static IProgress<T> GenericProgress<T>(HeldContext context, Action<T> callback)
    {
        var prior = SynchronizationContext.Current;
        try { SynchronizationContext.SetSynchronizationContext(context); return new Progress<T>(callback); }
        finally { SynchronizationContext.SetSynchronizationContext(prior); }
    }

    private static MonitoringProgress At(int count, MonitoringDuration duration = MonitoringDuration.Minutes5) =>
        new(duration, TimeSpan.FromSeconds(count * 5), (int)duration * 12, count, 0,
            [new(MonitoringMetric.CpuPercent, MonitoringAvailability.Partial, count, 0, 0, 0, 30, 30, 30, 100d * count / 60)]);

    private static BrainObservationProgress BrainAt(int window, MonitoringProgress? progress) =>
        new(window, 12, window == 1 ? BrainObservationReason.InitialObservation : BrainObservationReason.VerifyEmergingTrend,
            progress, TimeSpan.FromMinutes(5 * (window - 1)) + (progress?.Elapsed ?? TimeSpan.Zero), TimeSpan.FromMinutes(60));

    [Fact]
    public void ForegroundPendingDeliveryRejectsInvalidDurationAndOlderElapsed()
    {
        var ctx = new HeldContext(); var seen = new List<MonitoringProgress>();
        using var sink = new ForegroundMonitoringProgress(MonitoringDuration.Minutes5, seen.Add, ctx);
        sink.Report(At(3)); sink.Report(At(2)); sink.Report(At(59, MonitoringDuration.Minutes20));
        Assert.Equal(1, ctx.Pending); Assert.Equal(1, ctx.Peak);
        ctx.DeliverOne();
        var last = Assert.Single(seen); Assert.Equal(3, last.AttemptedSamples); Assert.Empty(last.Metrics);
        sink.Report(At(4)); sink.Dispose(); ctx.Drain(); sink.Report(At(5));
        Assert.Single(seen); Assert.Equal(0, ctx.Pending);
    }

    [Fact]
    public void BrainPendingDeliveryPreservesNewestPhaseAndSampleAndNeverKeepsMetricProjection()
    {
        var ctx = new HeldContext(); var seen = new List<BrainObservationProgress>();
        using var sink = new BrainMonitoringUiProgress(2, seen.Add, ctx);
        sink.Report(BrainAt(1, At(60))); sink.Report(BrainAt(2, null)); sink.Report(BrainAt(2, At(4)));
        sink.Report(BrainAt(1, At(60))); sink.Report(BrainAt(2, At(3))); sink.Report(BrainAt(2, null));
        sink.Report(BrainAt(3, At(5))); sink.Report(BrainAt(2, At(9, MonitoringDuration.Minutes20)));
        Assert.Equal(1, ctx.Pending); Assert.Equal(1, ctx.Peak);
        ctx.DeliverOne();
        var last = Assert.Single(seen);
        Assert.Equal(2, last.WindowIndex); Assert.Equal(4, last.WindowProgress!.AttemptedSamples);
        Assert.Empty(last.WindowProgress.Metrics);
        sink.Report(BrainAt(2, At(60))); sink.Dispose(); ctx.Drain(); sink.Report(BrainAt(2, At(59)));
        Assert.Single(seen); Assert.Equal(0, ctx.Pending);
    }

    private static MonitoringSample Sample(int slot, bool rising)
    {
        var s = MonitoringSample.Unknown();
        s[MonitoringMetric.CpuPercent] = MetricReading.Valid(45);
        s[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(rising ? new[] {57d, 62, 69, 75, 79}[slot / 12] : 53);
        s[MonitoringMetric.CommitUsedPercent] = MetricReading.Valid(55);
        s[MonitoringMetric.MemoryPagesInputPerSecond] = MetricReading.Valid(0);
        s[MonitoringMetric.DiskReadOperationsPerSecond] = MetricReading.Valid(0);
        return s;
    }

    private static Task<MonitoringResult> Window(Clock clock, IProgress<MonitoringProgress>? progress,
        CancellationToken token = default, bool rising = false)
    {
        int slot = 0;
        return new MonitoringRunner(clock, clock.Delay).RunAsync(MonitoringDuration.Minutes5,
            () => Task.FromResult(Sample(slot++, rising)), progress, token);
    }

    private static void EqualEvidence(MonitoringResult first, MonitoringResult second)
    {
        Assert.Equal(JsonSerializer.Serialize(first), JsonSerializer.Serialize(second));
        var left = Assert.IsType<MonitoringTimingLedger>(MonitoringTimingLedger.ForExactResult(first));
        var right = Assert.IsType<MonitoringTimingLedger>(MonitoringTimingLedger.ForExactResult(second));
        Assert.Equal(left.StartTick, right.StartTick); Assert.Equal(left.EndTick, right.EndTick);
        Assert.Equal(left.Slots.Count, right.Slots.Count);
        for (int i = 0; i < left.Slots.Count; i++)
        {
            Assert.Equal(left.Slots[i].State, right.Slots[i].State);
            Assert.Equal(left.Slots[i].ScheduledTick, right.Slots[i].ScheduledTick);
            Assert.Equal(left.Slots[i].DispatchObservation, right.Slots[i].DispatchObservation);
            Assert.Equal(left.Slots[i].Metrics.ToArray(), right.Slots[i].Metrics.ToArray());
        }
    }

    private static (MonitoringResult Result, long Allocated) Measure(IProgress<MonitoringProgress> progress, Clock clock,
        CancellationToken token = default, bool rising = false)
    {
        int thread = Environment.CurrentManagedThreadId;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var task = Window(clock, progress, token, rising);
        Assert.True(task.IsCompletedSuccessfully); // virtual clock, no asynchronous provider wait
        var result = task.GetAwaiter().GetResult();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(thread, Environment.CurrentManagedThreadId);
        return (result, allocated);
    }

    private static async Task<(BrainObservationResult Result, long Allocated)> MeasureBrain(IProgress<BrainObservationProgress> progress)
    {
        var clock = new Clock(); long allocated = 0;
        var result = await new BrainObservationRunner(clock).RunAsync(new(true), (sink, token) =>
        {
            var measured = Measure(sink!, clock, token, true);
            Interlocked.Add(ref allocated, measured.Allocated);
            return Task.FromResult(measured.Result);
        }, progress, default);
        return (result, allocated);
    }

    [Fact]
    public async Task ActualOwnRunnerUnderSyntheticCpuLoadEliminatesInterimSnapshotsAndDispatcherBacklog()
    {
        // Bounded own workers, no process mutation or user measurement. Managed
        // allocation and queue counts are measured; wall-time/FPS are not inferred.
        int stop = 0; long chunks = 0;
        var workers = Enumerable.Range(0, 2).Select(_ => new Thread(() =>
        {
            while (Volatile.Read(ref stop) == 0) { Thread.SpinWait(512); Interlocked.Increment(ref chunks); }
        }) { IsBackground = true }).ToArray();
        foreach (var worker in workers) worker.Start();
        try
        {
            // Warm actual production paths and generic Progress<T> before measuring.
            var warmCtx = new HeldContext();
            _ = Measure(GenericProgress<MonitoringProgress>(warmCtx, _ => { }), new Clock()); warmCtx.Drain();
            using (var warm = new ForegroundMonitoringProgress(MonitoringDuration.Minutes5, _ => { }, warmCtx))
                _ = Measure(warm, new Clock()); warmCtx.Drain();
            _ = await MeasureBrain(GenericProgress<BrainObservationProgress>(warmCtx, _ => { })); warmCtx.Drain();
            using (var warm = new BrainMonitoringUiProgress(12, _ => { }, warmCtx)) _ = await MeasureBrain(warm); warmCtx.Drain();

            var oldContext = new HeldContext(); var newContext = new HeldContext();
            var detailed = new List<MonitoringProgress>(); var counters = new List<MonitoringProgress>();
            var ordinaryOld = Measure(GenericProgress<MonitoringProgress>(oldContext, detailed.Add), new Clock());
            using var ordinarySink = new ForegroundMonitoringProgress(MonitoringDuration.Minutes5, counters.Add, newContext);
            var ordinaryNew = Measure(ordinarySink, new Clock());
            Assert.Equal(60, ordinaryOld.Result.AttemptedSamples); EqualEvidence(ordinaryOld.Result, ordinaryNew.Result);
            Assert.Equal(61, oldContext.Pending); Assert.Equal(1, newContext.Pending);
            oldContext.Drain(); newContext.Drain();
            Assert.All(detailed, p => Assert.NotEmpty(p.Metrics)); Assert.Empty(Assert.Single(counters).Metrics);
            Assert.True(ordinaryOld.Allocated - ordinaryNew.Allocated > 16_384);

            var oldBrainContext = new HeldContext(); var newBrainContext = new HeldContext();
            var detailedBrain = new List<BrainObservationProgress>(); var countersBrain = new List<BrainObservationProgress>();
            var brainOld = await MeasureBrain(GenericProgress<BrainObservationProgress>(oldBrainContext, detailedBrain.Add));
            using var brainSink = new BrainMonitoringUiProgress(12, countersBrain.Add, newBrainContext);
            var brainNew = await MeasureBrain(brainSink);
            Assert.Equal(2, brainOld.Result.CompletedWindows);
            Assert.Equal(brainOld.Result.Reason, brainNew.Result.Reason);
            EqualEvidence(brainOld.Result.LastWindow!, brainNew.Result.LastWindow!);
            EqualEvidence(Assert.Single(brainOld.Result.PriorWindows), Assert.Single(brainNew.Result.PriorWindows));
            Assert.Equal(124, oldBrainContext.Pending); Assert.Equal(1, newBrainContext.Pending);
            oldBrainContext.Drain(); newBrainContext.Drain();
            Assert.All(detailedBrain.Where(p => p.WindowProgress is not null), p => Assert.NotEmpty(p.WindowProgress!.Metrics));
            var last = Assert.Single(countersBrain); Assert.Equal(2, last.WindowIndex); Assert.Empty(last.WindowProgress!.Metrics);
            Assert.True(brainOld.Allocated - brainNew.Allocated > 32_768);
            Assert.True(Interlocked.Read(ref chunks) > 0);
            output.WriteLine($"OWN_SYNTHETIC_PROGRESS ordinary old/new allocation {ordinaryOld.Allocated}/{ordinaryNew.Allocated} B, queued peak {oldContext.Peak}/{newContext.Peak}; Brain old/new allocation {brainOld.Allocated}/{brainNew.Allocated} B, queued peak {oldBrainContext.Peak}/{newBrainContext.Peak}; native measurement=false; FPS=false");
        }
        finally { Volatile.Write(ref stop, 1); foreach (var worker in workers) Assert.True(worker.Join(TimeSpan.FromSeconds(5))); }
    }

    private sealed class RouteProvider(Clock clock) : IBrainMonitoringService
    {
        internal IProgress<MonitoringProgress>? OrdinaryProgress;
        internal IProgress<BrainObservationProgress>? BrainProgress;
        public Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            OrdinaryProgress = progress;
            return Window(clock, progress, cancellationToken);
        }
        public Task<BrainObservationResult> RunBrainAsync(BrainObservationBudget budget, IProgress<BrainObservationProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            BrainProgress = progress;
            return new BrainObservationRunner(clock).RunAsync(budget, (p, ct) => Window(clock, p, ct), progress, cancellationToken);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualQuickMonitorRoutesUseExplicitCounterOnlySinksAndRetireBeforeTerminalPresentation(bool brain)
    {
        var dir = Directory.CreateTempSubdirectory("opti-foreground-progress-route-").FullName;
        try
        {
            var clock = new Clock(); var provider = new RouteProvider(clock);
            var host = new ViewModelTests.FakeServices(dir, "desktop-rtx", _ => 16)
            { SystemMonitoring = provider, MonitoringClock = clock, Confirm = (_, _) => Task.FromResult(true) };
            var main = new MainViewModel(host);
            try
            {
                if (brain) await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
                else await main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
                Assert.False(main.QuickMonitor.IsRunning); Assert.True(main.QuickMonitor.HasResult);
                var status = main.QuickMonitor.StatusText;
                var progress = main.QuickMonitor.ProgressPercent;
                if (brain)
                {
                    var sink = Assert.IsType<BrainMonitoringUiProgress>(provider.BrainProgress);
                    Assert.NotNull(main.QuickMonitor.BrainObservation);
                    sink.Report(BrainAt(1, At(1)));
                }
                else Assert.IsType<ForegroundMonitoringProgress>(provider.OrdinaryProgress).Report(At(1));
                // A retired sink cannot post a late callback at all. The terminal
                // result and exact user's command outcome remain untouched.
                Assert.Equal(status, main.QuickMonitor.StatusText); Assert.Equal(progress, main.QuickMonitor.ProgressPercent);
                Assert.Empty(host.Journal.GetAll()); Assert.All(host.Map.Values, b => Assert.Empty(b.Writes));
            }
            finally { main.QuickMonitor.Shutdown(); }
        }
        finally { Directory.Delete(dir, true); }
    }
}
