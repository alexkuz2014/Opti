using System.Runtime.InteropServices;
using Opti.Native;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class MonitoringEngineTests
{
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        private readonly DateTimeOffset _epoch = new(2031, 2, 3, 4, 5, 0, TimeSpan.Zero);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => _epoch.AddTicks(_ticks);
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
        public Task Delay(TimeSpan by, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Advance(by); return Task.CompletedTask; }
    }

    private sealed class ProgressCollector : IProgress<MonitoringProgress>
    {
        public readonly List<MonitoringProgress> Reports = [];
        public void Report(MonitoringProgress value) => Reports.Add(value);
    }

    private static MonitoringSample WithMemory(double value)
    {
        var sample = MonitoringSample.Unknown();
        sample[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(value);
        return sample;
    }
    private static MonitoringMetricSummary Metric(MonitoringResult result, MonitoringMetric metric) =>
        Assert.Single(result.Metrics, x => x.Metric == metric);
    private static void AssertLedger(MonitoringResult result)
    {
        Assert.Equal(Enum.GetValues<MonitoringMetric>().Length, result.Metrics.Count);
        Assert.InRange(result.AttemptedSamples + result.SkippedSamples, 0, result.ExpectedSamples);
        foreach (var m in result.Metrics)
        {
            Assert.Equal(result.AttemptedSamples, m.ValidSamples + m.UnavailableSamples + m.UnknownSamples + m.FailedSamples);
            Assert.Equal(100.0 * m.ValidSamples / result.ExpectedSamples, m.CoveragePercent);
            if (m.ValidSamples == 0) { Assert.Null(m.Minimum); Assert.Null(m.Average); Assert.Null(m.Maximum); }
            else { Assert.NotNull(m.Minimum); Assert.NotNull(m.Average); Assert.NotNull(m.Maximum); Assert.InRange(m.Average!.Value, m.Minimum!.Value, m.Maximum!.Value); }
        }
    }

    [Theory]
    [InlineData(MonitoringDuration.Minutes5, 60)]
    [InlineData(MonitoringDuration.Minutes20, 240)]
    [InlineData(MonitoringDuration.Minutes30, 360)]
    [InlineData(MonitoringDuration.Minutes60, 720)]
    public async Task FixedDurationHasTrueCountAndMonotoneProgress(MonitoringDuration duration, int expected)
    {
        var clock = new ManualClock(); var progress = new ProgressCollector();
        var runner = new MonitoringRunner(clock, clock.Delay);
        var result = await runner.RunAsync(duration, () => Task.FromResult(WithMemory(0)), progress, default);
        Assert.False(result.Cancelled); Assert.Equal(expected, result.ExpectedSamples);
        Assert.Equal(expected, result.AttemptedSamples); Assert.Equal(0, result.SkippedSamples);
        Assert.Equal(TimeSpan.FromMinutes((int)duration), result.Elapsed); Assert.Equal(TimeSpan.FromSeconds(5), result.SamplingInterval);
        Assert.Equal(MonitoringAvailability.Available, Metric(result, MonitoringMetric.MemoryUsedPercent).Availability);
        Assert.Equal(0, Metric(result, MonitoringMetric.MemoryUsedPercent).Average); // measured zero is not missing
        Assert.Equal(MonitoringAvailability.Unavailable, Metric(result, MonitoringMetric.GpuUtilizationPercent).Availability);
        Assert.Equal(expected, progress.Reports.Last().AttemptedSamples);
        Assert.All(progress.Reports.Zip(progress.Reports.Skip(1)), pair => Assert.True(pair.First.Elapsed <= pair.Second.Elapsed));
        AssertLedger(result);
    }

    [Fact]
    public async Task EarlyTimerWakeDoesNotStartBeforeSlotOrCompleteBeforeDeadline()
    {
        var clock = new ManualClock();
        var reads = new List<long>();
        Task Early(TimeSpan by, CancellationToken token)
        {
            // Simulate one timer granularity tick of early wake on longer scheduled waits.
            token.ThrowIfCancellationRequested();
            clock.Advance(by > TimeSpan.FromMilliseconds(1) ? by - TimeSpan.FromMilliseconds(1) : by);
            return Task.CompletedTask;
        }
        var result = await new MonitoringRunner(clock, Early).RunAsync(MonitoringDuration.Minutes5,
            () => { reads.Add(clock.GetTimestamp()); return Task.FromResult(WithMemory(50)); }, null, default);
        Assert.Equal(60, reads.Count);
        Assert.All(reads.Select((tick, index) => (tick, index)), pair => Assert.True(pair.tick >= TimeSpan.FromSeconds(5 * pair.index).Ticks));
        Assert.True(result.Elapsed >= TimeSpan.FromMinutes(5));
        AssertLedger(result);
    }

    [Fact]
    public async Task InvalidDurationRejectedWithoutStartingProbe()
    {
        var clock = new ManualClock(); bool called = false;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => new MonitoringRunner(clock, clock.Delay)
            .RunAsync((MonitoringDuration)6, () => { called = true; return Task.FromResult(WithMemory(1)); }, null, default));
        Assert.False(called);
    }

    [Fact]
    public async Task CountsSeparateUnknownFailedUnavailableAndValidNoFakeZeros()
    {
        var clock = new ManualClock(); int count = 0;
        var result = await new MonitoringRunner(clock, clock.Delay).RunAsync(MonitoringDuration.Minutes5, () =>
        {
            var sample = MonitoringSample.Unknown();
            sample[MonitoringMetric.CpuPercent] = (++count) switch
            {
                1 => MetricReading.Valid(0), 2 => MetricReading.Valid(20), 3 => MetricReading.Failed,
                4 => MetricReading.Unavailable, 5 => MetricReading.Valid(101), 6 => MetricReading.Valid(double.NaN),
                7 => MetricReading.Valid(double.PositiveInfinity), 8 => MetricReading.Valid(-1), _ => MetricReading.Unknown
            };
            sample[MonitoringMetric.DpcPercent] = MetricReading.Failed;
            sample[MonitoringMetric.InterruptPercent] = MetricReading.Unavailable;
            sample[MonitoringMetric.GpuUtilizationPercent] = MetricReading.Valid(20); // unqualified GPU must stay unavailable
            return Task.FromResult(sample);
        }, null, default);
        var cpu = Metric(result, MonitoringMetric.CpuPercent);
        Assert.Equal(MonitoringAvailability.Partial, cpu.Availability); Assert.Equal(2, cpu.ValidSamples);
        Assert.Equal(0, cpu.Minimum); Assert.Equal(10, cpu.Average); Assert.Equal(20, cpu.Maximum);
        Assert.Equal(1, cpu.FailedSamples); Assert.Equal(1, cpu.UnavailableSamples); Assert.Equal(56, cpu.UnknownSamples);
        Assert.Equal(MonitoringAvailability.Failed, Metric(result, MonitoringMetric.DpcPercent).Availability);
        Assert.Equal(MonitoringAvailability.Unavailable, Metric(result, MonitoringMetric.InterruptPercent).Availability);
        Assert.Equal(MonitoringAvailability.Unknown, Metric(result, MonitoringMetric.DiskQueueLength).Availability);
        Assert.Equal(MonitoringAvailability.Unavailable, Metric(result, MonitoringMetric.GpuUtilizationPercent).Availability);
        AssertLedger(result);
    }

    [Fact]
    public async Task LongReadSkipsMissedSlotsInsteadOfBurstAndRejectsLateValue()
    {
        var clock = new ManualClock(); int calls = 0;
        var runner = new MonitoringRunner(clock, clock.Delay, (task, _, _) =>
        { if (calls == 1) clock.Advance(TimeSpan.FromSeconds(16)); return task; });
        var result = await runner.RunAsync(MonitoringDuration.Minutes5, () => { calls++; return Task.FromResult(WithMemory(10)); }, null, default);
        Assert.Equal(58, calls); Assert.Equal(58, result.AttemptedSamples); Assert.Equal(2, result.SkippedSamples);
        var memory = Metric(result, MonitoringMetric.MemoryUsedPercent); Assert.Equal(57, memory.ValidSamples);
        Assert.Equal(1, memory.FailedSamples); Assert.Equal(MonitoringAvailability.Partial, memory.Availability);
        AssertLedger(result);
    }

    [Fact]
    public async Task BusyWorkerIsSkippedNotCountedAsAttemptAndNoZero()
    {
        var clock = new ManualClock(); int requests = 0;
        var result = await new MonitoringRunner(clock, clock.Delay).RunAsync(MonitoringDuration.Minutes5,
            () => ++requests < 4 ? null : Task.FromResult(WithMemory(10)), null, default);
        Assert.Equal(57, result.AttemptedSamples); Assert.Equal(3, result.SkippedSamples);
        var memory = Metric(result, MonitoringMetric.MemoryUsedPercent); Assert.Equal(57, memory.ValidSamples);
        Assert.Equal(MonitoringAvailability.Partial, memory.Availability);
        Assert.Equal(95, memory.CoveragePercent); AssertLedger(result);
    }

    [Fact]
    public async Task TimeoutCountsFailureAndLaterSamplesDoNotUseLateValue()
    {
        var clock = new ManualClock(); int calls = 0;
        var runner = new MonitoringRunner(clock, clock.Delay, (task, _, _) => calls == 1
            ? Task.FromException<MonitoringSample>(new TimeoutException()) : task);
        var result = await runner.RunAsync(MonitoringDuration.Minutes5,
            () => { calls++; return Task.FromResult(WithMemory(calls == 1 ? 99 : 20)); }, null, default);
        var memory = Metric(result, MonitoringMetric.MemoryUsedPercent);
        Assert.Equal(1, memory.FailedSamples); Assert.Equal(59, memory.ValidSamples); Assert.Equal(20, memory.Maximum);
        AssertLedger(result);
    }

    [Fact]
    public async Task CancellationBeforeAnyReadLeavesFutureSlotsUnscheduled()
    {
        using var cts = new CancellationTokenSource(); cts.Cancel();
        var clock = new ManualClock(); bool called = false;
        var result = await new MonitoringRunner(clock, clock.Delay).RunAsync(MonitoringDuration.Minutes60,
            () => { called = true; return Task.FromResult(WithMemory(10)); }, null, cts.Token);
        Assert.False(called); Assert.True(result.Cancelled); Assert.Equal(720, result.ExpectedSamples);
        Assert.Equal(0, result.AttemptedSamples); Assert.Equal(0, result.SkippedSamples); AssertLedger(result);
    }

    [Fact]
    public async Task CancellationDuringReadCountsUnknownAttemptWithoutAcceptingLateResult()
    {
        using var cts = new CancellationTokenSource(); var clock = new ManualClock();
        var runner = new MonitoringRunner(clock, clock.Delay, (_, _, ct) => { cts.Cancel(); return Task.FromCanceled<MonitoringSample>(ct); });
        var result = await runner.RunAsync(MonitoringDuration.Minutes5, () => Task.FromResult(WithMemory(10)), null, cts.Token);
        Assert.True(result.Cancelled); Assert.Equal(1, result.AttemptedSamples); Assert.Equal(0, result.SkippedSamples);
        Assert.Equal(1, Metric(result, MonitoringMetric.MemoryUsedPercent).UnknownSamples);
        AssertLedger(result);
    }

    [Fact]
    public async Task LargeSchedulerDelayAccountsAllUnobservedSlots()
    {
        var clock = new ManualClock(); int reads = 0;
        var runner = new MonitoringRunner(clock, (d, ct) => { clock.Advance(d + TimeSpan.FromMinutes(10)); return Task.CompletedTask; });
        var result = await runner.RunAsync(MonitoringDuration.Minutes5, () => { reads++; return Task.FromResult(WithMemory(10)); }, null, default);
        Assert.Equal(1, reads); Assert.Equal(1, result.AttemptedSamples); Assert.Equal(59, result.SkippedSamples);
        Assert.True(result.Elapsed > TimeSpan.FromMinutes(5)); AssertLedger(result);
    }

    private static Dictionary<string, InterfaceBytes> Interfaces(params (string Key, long Rx, long Tx)[] values) =>
        values.ToDictionary(v => v.Key, v => new InterfaceBytes(v.Rx, v.Tx), StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void NetworkDerivesActualElapsedRatesAndCountsZero()
    {
        var tracker = new NetworkRateTracker(); var gap = TimeSpan.FromSeconds(10);
        var warmup = tracker.Observe(Interfaces(("synthetic-a", 50, 80), ("synthetic-b", 100, 200)), 0, 1000, gap);
        Assert.Equal(MetricReading.Unknown, warmup.Received);
        var measured = tracker.Observe(Interfaces(("synthetic-a", 110, 125), ("synthetic-b", 190, 245)), 3000, 1000, gap);
        Assert.Equal(MetricReading.Valid(50), measured.Received); Assert.Equal(MetricReading.Valid(30), measured.Sent);
        var zero = tracker.Observe(Interfaces(("synthetic-a", 110, 125), ("synthetic-b", 190, 245)), 6000, 1000, gap);
        Assert.Equal(MetricReading.Valid(0), zero.Received); Assert.Equal(MetricReading.Valid(0), zero.Sent);
    }

    [Fact]
    public void NetworkResetTopologyGapAndInvalidCounterRemainUnknown()
    {
        var tracker = new NetworkRateTracker(); var gap = TimeSpan.FromSeconds(10);
        tracker.Observe(Interfaces(("synthetic-a", 80, 90)), 0, 1000, gap);
        var reset = tracker.Observe(Interfaces(("synthetic-a", 1, 150)), 3000, 1000, gap);
        Assert.Equal(MetricReading.Unknown, reset.Received); Assert.Equal(MetricReading.Valid(20), reset.Sent);
        var changed = tracker.Observe(Interfaces(("synthetic-b", 500, 1400)), 6000, 1000, gap);
        Assert.Equal(MetricReading.Unknown, changed.Received); Assert.Equal(MetricReading.Unknown, changed.Sent);
        var longGap = tracker.Observe(Interfaces(("synthetic-b", 510, 1410)), 18000, 1000, gap);
        Assert.Equal(MetricReading.Unknown, longGap.Received); Assert.Equal(MetricReading.Unknown, longGap.Sent);
        Assert.Equal(MetricReading.Unknown, tracker.Observe(Interfaces(("synthetic-b", -1, 1410)), 20000, 1000, gap).Received);
        Assert.Equal(MetricReading.Unknown, tracker.Observe(Interfaces(("synthetic-b", 1, 2)), 21000, 1000, gap).Received);
        Assert.Equal(MetricReading.Unavailable, tracker.Observe(Interfaces(), 22000, 1000, gap).Received);
        Assert.Equal(MetricReading.Unknown, tracker.Observe(Interfaces(("synthetic-b", 1, 2)), 23000, 1000, gap).Received);
    }

    [Fact]
    public void SyntheticPdhAbiAndStatusNoNumericFallbackAndMemoryCounters()
    {
#pragma warning disable CA1416 // These are pure decoding/layout functions; no native import is invoked here.
        Assert.Equal(16, Marshal.SizeOf<PdhSystemCounters.FormattedCounterValue>());
        Assert.Equal(0, Marshal.OffsetOf<PdhSystemCounters.FormattedCounterValue>(nameof(PdhSystemCounters.FormattedCounterValue.Status)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<PdhSystemCounters.FormattedCounterValue>(nameof(PdhSystemCounters.FormattedCounterValue.DoubleValue)).ToInt32());
        Assert.Equal(MetricReading.Valid(0), PdhSystemCounters.DecodeFormatted(0, 0, 0));
        Assert.Equal(MetricReading.Valid(9000000), PdhSystemCounters.DecodeFormatted(0, 1, 9000000));
        Assert.Equal(MetricReading.Unavailable, PdhSystemCounters.DecodeFormatted(0xC0000BC6, 0x800007D1, 0));
        Assert.Equal(MetricReading.Unknown, PdhSystemCounters.DecodeFormatted(0, 0xC0000BBA, 0));
        Assert.Equal(MetricReading.Failed, PdhSystemCounters.DecodeFormatted(0xC0000BDB, 0, 0));
        Assert.Equal(MetricReading.Unknown, PdhSystemCounters.DecodeFormatted(0, 1, double.NaN));
        Assert.All(PdhSystemCounters.Paths, p => Assert.DoesNotContain("Process(", p.Path));
        var sample = MonitoringSample.Unknown();
        WindowsMonitoringProbe.FillMemory(sample, new MemoryPerformanceReading(8 * 1048576, 2 * 1048576, 100, 200));
        Assert.Equal(MetricReading.Valid(75), sample[MonitoringMetric.MemoryUsedPercent]);
        Assert.Equal(MetricReading.Valid(2), sample[MonitoringMetric.MemoryAvailableMiB]);
        Assert.Equal(MetricReading.Valid(50), sample[MonitoringMetric.CommitUsedPercent]);
#pragma warning restore CA1416
    }

    [Fact]
    public void DeepCountersKeepAppendOnlyIdsAndUnits()
    {
        Assert.Equal(12, (int)MonitoringMetric.MemoryPagesInputPerSecond);
        Assert.Equal(13, (int)MonitoringMetric.DiskReadOperationsPerSecond);
        Assert.Equal(14, (int)MonitoringMetric.DiskWriteOperationsPerSecond);
        Assert.Equal(15, (int)MonitoringMetric.DiskAverageReadLatencyMilliseconds);
        Assert.Equal(16, (int)MonitoringMetric.DiskAverageWriteLatencyMilliseconds);
        Assert.Equal(17, (int)MonitoringMetric.CpuUtilityPercentOfNominalCapacity);
        Assert.Equal(18, Enum.GetValues<MonitoringMetric>().Length);
#pragma warning disable CA1416 // Static contract only; no native import occurs.
        Assert.Equal(0x00009200u, PdhSystemCounters.PdhFmtDoubleNoScaleNoCap);
        Assert.Contains(PdhSystemCounters.Paths, p => p.Metric == MonitoringMetric.MemoryPagesInputPerSecond && p.Path == @"\Memory\Pages Input/sec");
        Assert.Contains(PdhSystemCounters.Paths, p => p.Metric == MonitoringMetric.DiskAverageReadLatencyMilliseconds && p.Path == @"\PhysicalDisk(_Total)\Avg. Disk sec/Read");
        Assert.Contains(PdhSystemCounters.Paths, p => p.Metric == MonitoringMetric.CpuUtilityPercentOfNominalCapacity && p.Path == @"\Processor Information(_Total)\% Processor Utility");
#pragma warning restore CA1416
    }

    [Fact]
    public void DiskLatencyNeedsPositiveSameIntervalOperationRateAndUsesMilliseconds()
    {
#pragma warning disable CA1416 // Pure source conversion only, no P/Invoke.
        Assert.Equal(MetricReading.Valid(12.5), PdhSystemCounters.ConvertObservedLatency(MetricReading.Valid(0.0125), MetricReading.Valid(2)));
        Assert.Equal(MetricReading.Valid(0), PdhSystemCounters.ConvertObservedLatency(MetricReading.Valid(0), MetricReading.Valid(2)));
        Assert.Equal(MetricReading.Unknown, PdhSystemCounters.ConvertObservedLatency(MetricReading.Valid(0), MetricReading.Valid(0)));
        Assert.Equal(MetricReading.Unknown, PdhSystemCounters.ConvertObservedLatency(MetricReading.Valid(0.01), MetricReading.Failed));
        Assert.Equal(MetricReading.Unavailable, PdhSystemCounters.ConvertObservedLatency(MetricReading.Unavailable, MetricReading.Valid(8)));
        Assert.Equal(MetricReading.Unknown, PdhSystemCounters.ConvertObservedLatency(MetricReading.Valid(double.MaxValue), MetricReading.Valid(1)));
        Assert.Equal(MetricReading.Unknown, PdhSystemCounters.ConvertObservedLatency(MetricReading.Valid(1), MetricReading.Valid(double.NaN)));
#pragma warning restore CA1416
    }

    [Fact]
    public void CpuUtilityAllowsBoostNotBusyRatioAndRejectsImplausibleOrNonFiniteValues()
    {
        var utility = new MetricAccumulator(MonitoringMetric.CpuUtilityPercentOfNominalCapacity);
        utility.Add(MetricReading.Valid(150)); utility.Add(MetricReading.Valid(1100)); utility.Add(MetricReading.Valid(double.PositiveInfinity));
        var summary = utility.Snapshot(3);
        Assert.Equal(150, summary.Average); Assert.Equal(1, summary.ValidSamples); Assert.Equal(2, summary.UnknownSamples);
        var busy = new MetricAccumulator(MonitoringMetric.CpuPercent); busy.Add(MetricReading.Valid(150));
        Assert.Null(busy.Snapshot(1).Average);
        var pages = new MetricAccumulator(MonitoringMetric.MemoryPagesInputPerSecond); pages.Add(MetricReading.Valid(10000));
        Assert.Equal(10000, pages.Snapshot(1).Average);
    }

    [Fact]
    public void NetworkDoesNotTreatSubsecondCatchupAsValidRate()
    {
        var tracker = new NetworkRateTracker(); var gap = TimeSpan.FromSeconds(10);
        tracker.Observe(Interfaces(("synthetic-a", 0, 0)), 0, 1000, gap);
        var fast = tracker.Observe(Interfaces(("synthetic-a", 1, 1)), 100, 1000, gap);
        Assert.Equal(MetricReading.Unknown, fast.Received); Assert.Equal(MetricReading.Unknown, fast.Sent);
        var next = tracker.Observe(Interfaces(("synthetic-a", 11, 11)), 1100, 1000, gap);
        Assert.Equal(MetricReading.Valid(10), next.Received);
    }

    private sealed class BlockingFakeProbe : IMonitoringProbe
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim Release = new(false);
        internal bool Disposed;
        public MonitoringSample Read(CancellationToken cancellationToken)
        { Entered.TrySetResult(); Release.Wait(); return WithMemory(10); }
        public void Dispose() { Disposed = true; Release.Dispose(); }
    }

    [Fact]
    public async Task TimedOutOrCancelledWorkerKeepsLeaseUntilActualReadDrains()
    {
        var fake = new BlockingFakeProbe();
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new MonitoringWorker(fake, () => released.TrySetResult());
        try
        {
            Assert.NotNull(worker.TryStart());
            await fake.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Null(worker.TryStart()); // no overlap, no queued calls
            worker.Finish();
            Assert.Null(worker.TryStart()); Assert.False(released.Task.IsCompleted); Assert.False(fake.Disposed);
        }
        finally { fake.Release.Set(); worker.Finish(); }
        await released.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.True(fake.Disposed);
    }

    [Fact]
    public async Task OptInIsolatedWindowsCounterSmoke()
    {
        // Explicit opt-in on a disposable Windows CI/VM only; never perform a real host probe on test import or Linux.
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            Environment.GetEnvironmentVariable("OPTI_MONITORING_WINDOWS_SMOKE") != "1") return;
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new MonitoringWorker(new WindowsMonitoringProbe(), () => released.TrySetResult());
        try
        {
            var first = await worker.TryStart()!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(MetricReading.Unknown, first[MonitoringMetric.CpuPercent]);
            Assert.Equal(MonitoringAvailability.Available, first[MonitoringMetric.MemoryUsedPercent].Availability);
            await Task.Delay(TimeSpan.FromSeconds(5));
            var second = await worker.TryStart()!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(MonitoringAvailability.Available, second[MonitoringMetric.CpuPercent].Availability);
            Assert.InRange(second[MonitoringMetric.CpuPercent].Value!.Value, 0, 100);
            Assert.Equal(MetricReading.Unavailable, second[MonitoringMetric.GpuUtilizationPercent]);
        }
        finally { worker.Finish(); await released.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
    }
}
