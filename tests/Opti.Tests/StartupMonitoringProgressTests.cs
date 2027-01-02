using System.Text.Json;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class StartupMonitoringProgressTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddYears(55).AddTicks(_ticks);
        internal Task Delay(TimeSpan by, CancellationToken token) { token.ThrowIfCancellationRequested(); _ticks += by.Ticks; return Task.CompletedTask; }
    }
    private sealed class HeldContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();
        internal int Posted, Peak;
        internal int Pending => _queue.Count;
        public override void Post(SendOrPostCallback d, object? state)
        {
            Posted++;
            _queue.Enqueue((d, state));
            Peak = Math.Max(Peak, Pending);
        }
        internal void DeliverOne() { var (callback, state) = _queue.Dequeue(); callback(state); }
    }
    private sealed class InlineContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => d(state);
    }
    private sealed class InlineProgress(Action<MonitoringProgress> callback) : IProgress<MonitoringProgress>
    {
        public void Report(MonitoringProgress value) => callback(value);
    }
    private static MonitoringProgress At(int completed) => new(MonitoringDuration.Minutes5,
        TimeSpan.FromSeconds(completed * 5), 60, completed, 0,
        [new(MonitoringMetric.CpuPercent, MonitoringAvailability.Partial, completed, 0, 0, 0, 10, 10, 10, 100d * completed / 60)]);

    [Fact]
    public void DelayedDispatcherKeepsOnlyLatestReportAndNeverBuildsABacklog()
    {
        var context = new HeldContext();
        var delivered = new List<MonitoringProgress>();
        using var sink = new StartupMonitoringProgress(delivered.Add, context);
        for (int i = 1; i <= 60; i++) sink.Report(At(i));
        Assert.Empty(delivered);
        Assert.Equal(1, context.Posted);
        Assert.Equal(1, context.Pending);
        Assert.Equal(1, context.Peak);
        context.DeliverOne();
        var last = Assert.Single(delivered);
        Assert.Equal(60, last.AttemptedSamples);
        Assert.Equal(TimeSpan.FromMinutes(5), last.Elapsed);
        Assert.Empty(last.Metrics);
        Assert.Equal(0, context.Pending);
        // A later window's stale queued report is ignored once the sink is retired.
        sink.Report(At(59));
        sink.Dispose();
        context.DeliverOne();
        sink.Report(At(60));
        Assert.Single(delivered);
        Assert.Equal(0, context.Pending);
    }

    [Fact]
    public void ReentrantProducerKeepsOnlyOneFollowupWithoutConcurrentDelivery()
    {
        var context = new HeldContext();
        var delivered = new List<MonitoringProgress>();
        StartupMonitoringProgress? sink = null;
        sink = new StartupMonitoringProgress(value =>
        {
            delivered.Add(value);
            if (value.AttemptedSamples == 1)
            {
                sink!.Report(At(2));
                sink.Report(At(3));
            }
        }, context);
        using (sink)
        {
            sink.Report(At(1));
            context.DeliverOne();
            Assert.Single(delivered);
            Assert.Equal(1, context.Pending);
            context.DeliverOne();
            Assert.Equal(new[] { 1, 3 }, delivered.Select(v => v.AttemptedSamples));
            Assert.Equal(1, context.Peak);
            Assert.Equal(0, context.Pending);
        }
    }

    [Fact]
    public async Task RetirementSerializesWithInFlightDeliveryWithoutBlockingProducer()
    {
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCallback = new ManualResetEventSlim();
        int callbacks = 0;
        using var sink = new StartupMonitoringProgress(value =>
        {
            Interlocked.Increment(ref callbacks);
            if (value.AttemptedSamples == 1)
            {
                callbackEntered.TrySetResult();
                releaseCallback.Wait(TimeSpan.FromSeconds(5));
            }
        }, new InlineContext());
        var delivering = Task.Run(() => sink.Report(At(1)));
        Task? retiring = null;
        try
        {
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            retiring = Task.Run(() => { disposeEntered.TrySetResult(); sink.Dispose(); });
            await disposeEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.False(retiring.IsCompleted);
            // The callback is blocked and retirement waits only for that callback;
            // the provider's progress Report still returns without waiting on UI work.
            await Task.Run(() => sink.Report(At(2))).WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(1, Volatile.Read(ref callbacks));
        }
        finally { releaseCallback.Set(); }
        await delivering.WaitAsync(TimeSpan.FromSeconds(4));
        await retiring!.WaitAsync(TimeSpan.FromSeconds(4));
        int retiredCallbacks = Volatile.Read(ref callbacks);
        sink.Report(At(3));
        Assert.Equal(retiredCallbacks, Volatile.Read(ref callbacks));
    }

    private static Task<MonitoringResult> Run(IProgress<MonitoringProgress> progress, Action? poll = null)
    {
        var clock = new Clock();
        return new MonitoringRunner(clock, clock.Delay).RunAsync(MonitoringDuration.Minutes5, () =>
        {
            poll?.Invoke();
            var sample = MonitoringSample.Unknown();
            sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(40);
            sample[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(55);
            return Task.FromResult(sample);
        }, progress, default);
    }

    [Fact]
    public async Task ActualRunnerKeepsExactFinalResultAndAllPollTimingWithCounterOnlySink()
    {
        int baselinePolls = 0, startupPolls = 0;
        var baselineProgress = new List<MonitoringProgress>();
        var baseline = await Run(new InlineProgress(baselineProgress.Add), () => baselinePolls++);
        var context = new HeldContext();
        var startupProgress = new List<MonitoringProgress>();
        using var sink = new StartupMonitoringProgress(startupProgress.Add, context);
        var measured = await Run(sink, () => startupPolls++);
        // All 60 real runner dispatches and final duration/evidence are unchanged even
        // while the progress consumer does not service its single queued callback.
        Assert.Equal(60, baselinePolls);
        Assert.Equal(baselinePolls, startupPolls);
        Assert.Equal(JsonSerializer.Serialize(baseline), JsonSerializer.Serialize(measured));
        var before = Assert.IsType<MonitoringTimingLedger>(MonitoringTimingLedger.ForExactResult(baseline));
        var after = Assert.IsType<MonitoringTimingLedger>(MonitoringTimingLedger.ForExactResult(measured));
        Assert.Equal(before.EndTick - before.StartTick, after.EndTick - after.StartTick);
        Assert.Equal(before.Slots.Count, after.Slots.Count);
        for (int i = 0; i < before.Slots.Count; i++)
        {
            Assert.Equal(before.Slots[i].State, after.Slots[i].State);
            Assert.Equal(before.Slots[i].ScheduledTick, after.Slots[i].ScheduledTick);
            Assert.Equal(before.Slots[i].DispatchObservation, after.Slots[i].DispatchObservation);
            Assert.Equal(before.Slots[i].Metrics.ToArray(), after.Slots[i].Metrics.ToArray());
        }
        Assert.Equal(61, baselineProgress.Count); // 60 slots plus terminal progress
        Assert.All(baselineProgress, p => Assert.NotEmpty(p.Metrics));
        Assert.Empty(startupProgress);
        Assert.Equal(1, context.Posted);
        context.DeliverOne();
        var final = Assert.Single(startupProgress);
        Assert.Equal(measured.Elapsed, final.Elapsed);
        Assert.Equal(measured.AttemptedSamples, final.AttemptedSamples);
        Assert.Empty(final.Metrics);
    }

    [Fact]
    public void ActualRunnerAvoidsInterimMetricSnapshotAllocationsWhenStartupConsumesOnlyCounters()
    {
        static long Allocated(IProgress<MonitoringProgress> progress)
        {
            int thread = Environment.CurrentManagedThreadId;
            long before = GC.GetAllocatedBytesForCurrentThread();
            var run = Run(progress);
            Assert.True(run.IsCompletedSuccessfully); // deterministic fixture stays synchronous
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(thread, Environment.CurrentManagedThreadId);
            Assert.Equal(60, run.GetAwaiter().GetResult().AttemptedSamples);
            return allocated;
        }
        int detailedRecords = 0, lightweightRecords = 0, lightweightCallbacks = 0;
        var detailed = new InlineProgress(v => detailedRecords += v.Metrics.Count);
        using var lightweight = new StartupMonitoringProgress(v => { lightweightRecords += v.Metrics.Count; lightweightCallbacks++; }, new InlineContext());
        // Warm both exact paths before comparing thread-local allocation totals; no timing or FPS claim.
        _ = Allocated(detailed); _ = Allocated(lightweight);
        detailedRecords = lightweightRecords = lightweightCallbacks = 0;
        long baseline = Allocated(detailed);
        long startup = Allocated(lightweight);
        Assert.Equal(61 * Enum.GetValues<MonitoringMetric>().Length, detailedRecords);
        Assert.Equal(61, lightweightCallbacks);
        Assert.Equal(0, lightweightRecords);
        // Each eliminated interim projection contains many record objects; require a
        // conservative lower bound instead of an environment-specific exact byte figure.
        Assert.True(baseline - startup > 16_384, $"Detailed: {baseline}; startup: {startup}");
    }
}
