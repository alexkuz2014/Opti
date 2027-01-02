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
    public void LazySlotsSealExactlyAndProjectImmutableIndependentCompletedValues()
    {
        var domain = new MonitoringReadDomain(new Clock());
        var builder = new MonitoringTimingLedger.Builder(domain, 0, 60);
        var sample = Sample();
        builder.Attempt(0, 0, S(1), new(0, S(1)), MonitoringSlotState.Completed, sample);
        sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(30);
        builder.Attempt(1, S(5), S(6), new(S(5), S(6)), MonitoringSlotState.Completed, sample);
        builder.Skip(2, 4);
        builder.Attempt(4, S(20), S(21), null, MonitoringSlotState.Failed, sample);
        builder.Attempt(5, S(25), S(26), null, MonitoringSlotState.Failed, sample);
        builder.Attempt(6, S(30), S(31), null, MonitoringSlotState.Unknown, sample);
        var ledger = Assert.IsType<MonitoringTimingLedger>(builder.Seal(S(31), 5, 2, true));
        Assert.Equal(60, ledger.Slots.Count);
        for (int i = 0; i < ledger.Slots.Count; i++)
        {
            Assert.Equal(i, ledger.Slots[i].Slot);
            Assert.Equal(S(i * 5), ledger.Slots[i].ScheduledTick);
        }
        Assert.Equal(20d, ledger.Slots[0].Metrics.Single(m => m.Metric == MonitoringMetric.CpuPercent).Value);
        Assert.Equal(30d, ledger.Slots[1].Metrics.Single(m => m.Metric == MonitoringMetric.CpuPercent).Value);
        Assert.NotSame(ledger.Slots[0].Metrics, ledger.Slots[1].Metrics);
        Assert.Same(ledger.Slots[4].Metrics, ledger.Slots[5].Metrics);
        Assert.NotSame(ledger.Slots[4].Metrics, ledger.Slots[6].Metrics);
        foreach (var slot in ledger.Slots.Skip(4).Take(3))
        {
            Assert.Equal(Enum.GetValues<MonitoringMetric>(), slot.Metrics.Select(m => m.Metric));
            Assert.All(slot.Metrics, m =>
            {
                Assert.Null(m.Value);
                Assert.Equal(m.Metric == MonitoringMetric.GpuUtilizationPercent ? MonitoringAvailability.Unavailable :
                    slot.State == MonitoringSlotState.Failed ? MonitoringAvailability.Failed : MonitoringAvailability.Unknown, m.Availability);
            });
            var readOnly = Assert.IsAssignableFrom<IList<MonitoringTimedMetric>>(slot.Metrics);
            Assert.True(readOnly.IsReadOnly);
            Assert.Throws<NotSupportedException>(() => readOnly[0] = default);
        }
        Assert.All(ledger.Slots.Skip(7), slot =>
        {
            Assert.Equal(MonitoringSlotState.NotScheduled, slot.State);
            Assert.Empty(slot.Metrics);
            Assert.Null(slot.ActualRead);
        });
        // Seal now owns the private array; no method can mutate it afterwards.
        builder.Skip(7, 60);
        builder.Attempt(7, S(35), S(36), null, MonitoringSlotState.Completed, sample);
        Assert.Null(builder.Seal(S(300), 6, 54, false));
        Assert.Equal(MonitoringSlotState.NotScheduled, ledger.Slots[7].State);
    }

    [Fact]
    public void UnattemptedTailOnCompleteSealAndCheckedOverflowRemainExact()
    {
        var domain = new MonitoringReadDomain(new Clock());
        var builder = new MonitoringTimingLedger.Builder(domain, 0, 60);
        builder.Attempt(0, 0, S(1), null, MonitoringSlotState.Completed, Sample());
        var ledger = Assert.IsType<MonitoringTimingLedger>(builder.Seal(S(300), 1, 59, false));
        Assert.All(ledger.Slots.Skip(1), slot => Assert.Equal(MonitoringSlotState.Skipped, slot.State));
        var overflow = new MonitoringTimingLedger.Builder(domain, long.MaxValue - S(5), 60);
        Assert.Null(overflow.Seal(long.MaxValue, 0, 60, false));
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
