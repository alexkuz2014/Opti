using System.Text.Json;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class MonitoringTimingLedgerTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddYears(55).AddTicks(GetTimestamp());
        internal void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
        internal Task Delay(TimeSpan by, CancellationToken token) { token.ThrowIfCancellationRequested(); Advance(by); return Task.CompletedTask; }
    }
    private sealed class Probe(Clock clock, bool fail = false) : IMonitoringProbe
    {
        public MonitoringSample Read(CancellationToken cancellationToken)
        {
            clock.Advance(TimeSpan.FromMilliseconds(20));
            if (fail) throw new InvalidOperationException("synthetic");
            return Sample();
        }
        public void Dispose() { }
    }
    private static MonitoringSample Sample()
    {
        var sample = MonitoringSample.Unknown();
        sample[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(0);
        sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(20);
        return sample;
    }
    private static long S(int seconds) => TimeSpan.FromSeconds(seconds).Ticks;

    [Fact]
    public async Task ActualWorkerRunnerEntryKeepsOnlyLocalImmutableReadBracketsAndNoSerialization()
    {
        var clock = new Clock(); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new MonitoringWorker(new Probe(clock), () => release.SetResult(), clock);
        try
        {
            var result = await new MonitoringRunner(clock, clock.Delay, readDomain: worker.ReadDomain)
                .RunAsync(MonitoringDuration.Minutes5, worker.TryStart, null, default);
            var ledger = Assert.IsType<MonitoringTimingLedger>(MonitoringTimingLedger.ForExactResult(result));
            Assert.Equal(60, ledger.Slots.Count); Assert.Equal(S(300), ledger.EndTick - ledger.StartTick);
            Assert.True(ledger.MatchesClockOwner(worker.ReadDomain));
            Assert.False(ledger.MatchesClockOwner(new MonitoringReadDomain(clock)));
            Assert.All(ledger.Slots, slot =>
            {
                Assert.Equal(MonitoringSlotState.Completed, slot.State);
                var actual = Assert.IsType<MonitoringReadBracket>(slot.ActualRead);
                Assert.Equal(slot.ScheduledTick, actual.Start);
                Assert.Equal(TimeSpan.FromMilliseconds(20).Ticks, actual.End - actual.Start);
                Assert.Equal(actual, slot.DispatchObservation!.Value);
                var memory = Assert.Single(slot.Metrics, m => m.Metric == MonitoringMetric.MemoryUsedPercent);
                Assert.Equal(0d, memory.Value); Assert.Equal(MonitoringTimeMeaning.InstantaneousWithinRead, memory.Meaning);
                var cpu = Assert.Single(slot.Metrics, m => m.Metric == MonitoringMetric.CpuPercent);
                Assert.Equal(MonitoringTimeMeaning.IntervalBoundsUnconfirmed, cpu.Meaning);
                var gpu = Assert.Single(slot.Metrics, m => m.Metric == MonitoringMetric.GpuUtilizationPercent);
                Assert.Null(gpu.Value); Assert.Equal(MonitoringTimeMeaning.Unavailable, gpu.Meaning);
            });
            Assert.True(((IList<MonitoringTimedSlot>)ledger.Slots).IsReadOnly);
            var copy = result with { };
            Assert.False(MonitoringTimingLedger.Attach(copy, ledger));
            Assert.Null(MonitoringTimingLedger.ForExactResult(copy));
            var serialized = JsonSerializer.Serialize(result);
            Assert.DoesNotContain("ActualRead", serialized); Assert.DoesNotContain("ScheduledTick", serialized);
            Assert.DoesNotContain("DispatchObservation", serialized); Assert.DoesNotContain("IntervalBoundsUnconfirmed", serialized);
        }
        finally { worker.Finish(); await release.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task ActualCompletedProviderFailureHasReadBracketButNoNumericObservation()
    {
        var clock = new Clock(); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new MonitoringWorker(new Probe(clock, true), () => release.SetResult(), clock);
        try
        {
            var result = await new MonitoringRunner(clock, clock.Delay, readDomain: worker.ReadDomain)
                .RunAsync(MonitoringDuration.Minutes5, worker.TryStart, null, default);
            var ledger = Assert.IsType<MonitoringTimingLedger>(MonitoringTimingLedger.ForExactResult(result));
            Assert.All(ledger.Slots, slot =>
            {
                Assert.Equal(MonitoringSlotState.Failed, slot.State);
                Assert.NotNull(slot.ActualRead);
                Assert.All(slot.Metrics, metric => Assert.Null(metric.Value));
            });
        }
        finally { worker.Finish(); await release.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task DispatchOnlyFallbackMissingBracketAndLateValueCannotQualifyTiming()
    {
        var clock = new Clock(); int attempts = 0;
        var result = await new MonitoringRunner(clock, clock.Delay, (task, _, _) =>
        { if (attempts == 1) clock.Advance(TimeSpan.FromSeconds(16)); return task; })
            .RunAsync(MonitoringDuration.Minutes5, () => { attempts++; return Task.FromResult(Sample()); }, null, default);
        var ledger = Assert.IsType<MonitoringTimingLedger>(MonitoringTimingLedger.ForExactResult(result));
        Assert.Equal(MonitoringSlotState.Failed, ledger.Slots[0].State);
        Assert.Null(ledger.Slots[0].ActualRead);
        Assert.Equal(S(16), ledger.Slots[0].DispatchObservation!.Value.End);
        Assert.Equal(MonitoringSlotState.Skipped, ledger.Slots[1].State);
        Assert.Equal(MonitoringSlotState.Skipped, ledger.Slots[2].State);
        Assert.Null(ledger.Slots[1].DispatchObservation);
        Assert.Equal(MonitoringSlotState.Completed, ledger.Slots[3].State);
        Assert.Null(ledger.Slots[3].ActualRead); // a dispatch bracket isn't a read receipt
        Assert.Equal(S(15), ledger.Slots[3].ScheduledTick);
        Assert.Equal(S(16), ledger.Slots[3].DispatchObservation!.Value.Start);
        Assert.All(ledger.Slots[0].Metrics, metric => Assert.Null(metric.Value));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task DispatchOverheadAtOrPastExactWindowEndCannotEnterAggregateOrLedger(int extraMilliseconds)
    {
        var clock = new Clock(); int attempts = 0;
        var runner = new MonitoringRunner(clock, clock.Delay, (task, _, _) =>
        { if (attempts == 60) clock.Advance(TimeSpan.FromSeconds(4)); return task; });
        var result = await runner.RunAsync(MonitoringDuration.Minutes5, () =>
        {
            if (++attempts == 60) clock.Advance(TimeSpan.FromSeconds(1).Add(TimeSpan.FromMilliseconds(extraMilliseconds)));
            return Task.FromResult(Sample());
        }, null, default);
        var memory = Assert.Single(result.Metrics, m => m.Metric == MonitoringMetric.MemoryUsedPercent);
        Assert.Equal(59, memory.ValidSamples); Assert.Equal(1, memory.FailedSamples);
        var ledger = Assert.IsType<MonitoringTimingLedger>(MonitoringTimingLedger.ForExactResult(result));
        var last = ledger.Slots[^1]; Assert.Equal(MonitoringSlotState.Failed, last.State);
        Assert.Null(last.ActualRead); Assert.All(last.Metrics, m => Assert.Null(m.Value));
    }

    [Fact]
    public async Task CancellationKeepsFutureSlotsNotScheduledAndUnobservedReadUnknown()
    {
        using var cts = new CancellationTokenSource(); var clock = new Clock();
        var result = await new MonitoringRunner(clock, clock.Delay, (_, _, ct) => { cts.Cancel(); return Task.FromCanceled<MonitoringSample>(ct); })
            .RunAsync(MonitoringDuration.Minutes5, () => Task.FromResult(Sample()), null, cts.Token);
        var ledger = Assert.IsType<MonitoringTimingLedger>(MonitoringTimingLedger.ForExactResult(result));
        Assert.Equal(MonitoringSlotState.Unknown, ledger.Slots[0].State);
        Assert.Null(ledger.Slots[0].ActualRead);
        Assert.All(ledger.Slots.Skip(1), s => { Assert.Equal(MonitoringSlotState.NotScheduled, s.State); Assert.Empty(s.Metrics); });
    }

    [Fact]
    public void PureBuilderRejectsOverlapsDisorderWrongCountAndNoClockOwnerSubstitution()
    {
        var domain = new MonitoringReadDomain(new Clock());
        var b = new MonitoringTimingLedger.Builder(domain, 0, 60);
        b.Attempt(0, 0, S(6), null, MonitoringSlotState.Completed, Sample());
        b.Attempt(1, S(5), S(7), null, MonitoringSlotState.Completed, Sample());
        Assert.Null(b.Seal(S(300), 2, 58, false));
        b = new(domain, 0, 60); b.Attempt(1, S(5), S(6), null, MonitoringSlotState.Completed, Sample());
        Assert.Null(b.Seal(S(300), 1, 59, false));
        b = new(domain, 0, 60); b.Skip(0, 1);
        Assert.Null(b.Seal(S(300), 0, 58, false));
        var exact = Task.FromResult(Sample()); var stamp = new MonitoringTaskTiming(domain);
        stamp.Complete(0, 10, true); stamp.Attach(exact);
        Assert.NotNull(MonitoringTaskTiming.ReadAccepted(exact, exact.Result, domain));
        Assert.Null(MonitoringTaskTiming.ReadAccepted(exact, exact.Result, new MonitoringReadDomain(domain.Clock)));
        Assert.Null(MonitoringTaskTiming.ReadAccepted(exact, Sample(), domain));
        Assert.Null(MonitoringTaskTiming.ReadAccepted(Task.FromResult(exact.Result), exact.Result, domain));
    }
}
