using System.Text.Json;
using Opti.Workflow.Adaptive;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class PassiveOptimizerLedgerProjectionTests
{
    private sealed class Clock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddYears(55).AddTicks(GetTimestamp());
        internal void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
        internal Task Delay(TimeSpan by, CancellationToken token) { token.ThrowIfCancellationRequested(); Advance(by); return Task.CompletedTask; }
    }
    private sealed class Probe(Clock clock, double cpu, bool missing = false) : IMonitoringProbe
    {
        internal int Calls;
        public MonitoringSample Read(CancellationToken token)
        {
            Interlocked.Increment(ref Calls); clock.Advance(TimeSpan.FromMilliseconds(20));
            return Sample(cpu, missing);
        }
        public void Dispose() { }
    }
    private static MonitoringSample Sample(double cpu = 20, bool missing = false)
    {
        var s = MonitoringSample.Unknown();
        s[MonitoringMetric.CpuPercent] = MetricReading.Valid(cpu);
        s[MonitoringMetric.CommitUsedPercent] = MetricReading.Valid(40);
        s[MonitoringMetric.MemoryAvailableMiB] = missing ? MetricReading.Unknown : MetricReading.Valid(4096);
        s[MonitoringMetric.DiskQueueLength] = MetricReading.Valid(0);
        s[MonitoringMetric.DiskReadOperationsPerSecond] = MetricReading.Valid(0);
        s[MonitoringMetric.DiskWriteOperationsPerSecond] = MetricReading.Valid(0);
        return s;
    }
    [Theory]
    [InlineData(20, false, 0)]
    [InlineData(95, false, 3)]
    [InlineData(20, true, 1)]
    public async Task ExactActualWorkerLedgerAndNoAdditionalPolls(double cpu, bool missing, int expected)
    {
        var clock = new Clock(); var probe = new Probe(clock, cpu, missing);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new MonitoringWorker(probe, () => released.SetResult(), clock);
        try
        {
            var result = await new MonitoringRunner(clock, clock.Delay, readDomain: worker.ReadDomain)
                .RunAsync(MonitoringDuration.Minutes5, worker.TryStart, null, default);
            Assert.Equal(60, probe.Calls);
            Assert.Equal((PassiveOptimizerOutcome)expected, PassiveOptimizerLedgerProjection.Evaluate(result, worker.ReadDomain, PassiveOptimizerOwnWork.ComputeChunk));
            Assert.Equal(60, probe.Calls);
            Assert.Equal(PassiveOptimizerOutcome.UnknownOrStale, PassiveOptimizerLedgerProjection.Evaluate(result with { }, worker.ReadDomain, PassiveOptimizerOwnWork.ComputeChunk));
            Assert.Equal(PassiveOptimizerOutcome.UnknownOrStale, PassiveOptimizerLedgerProjection.Evaluate(result, new MonitoringReadDomain(clock), PassiveOptimizerOwnWork.ComputeChunk));
            clock.Advance(TimeSpan.FromMilliseconds(21)); // final actual read at 295.020s, now 300.021s
            Assert.Equal(PassiveOptimizerOutcome.UnknownOrStale, PassiveOptimizerLedgerProjection.Evaluate(result, worker.ReadDomain, PassiveOptimizerOwnWork.ComputeChunk));
            Assert.Equal(60, probe.Calls);
            var json = JsonSerializer.Serialize(result);
            Assert.DoesNotContain("ActualRead", json); Assert.DoesNotContain("PassiveOptimizer", json);
        }
        finally { worker.Finish(); await released.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
    }
    [Fact]
    public async Task DispatchOnlyCompletedAndCancelledNeverBecomePrediction()
    {
        var clock = new Clock(); var domain = new MonitoringReadDomain(clock);
        var result = await new MonitoringRunner(clock, clock.Delay, readDomain: domain)
            .RunAsync(MonitoringDuration.Minutes5, () => Task.FromResult(Sample()), null, default);
        Assert.Equal(60, result.AttemptedSamples);
        Assert.Equal(PassiveOptimizerOutcome.UnknownOrStale, PassiveOptimizerLedgerProjection.Evaluate(result, domain, PassiveOptimizerOwnWork.ComputeChunk));
        using var cts = new CancellationTokenSource(); cts.Cancel();
        var cancelled = await new MonitoringRunner(clock, clock.Delay, readDomain: domain)
            .RunAsync(MonitoringDuration.Minutes5, () => Task.FromResult(Sample()), null, cts.Token);
        Assert.True(cancelled.Cancelled);
        Assert.Equal(PassiveOptimizerOutcome.UnknownOrStale, PassiveOptimizerLedgerProjection.Evaluate(cancelled, domain, PassiveOptimizerOwnWork.ComputeChunk));
    }
}
