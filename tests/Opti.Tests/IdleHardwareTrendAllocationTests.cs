using System.Security.Cryptography;
using System.Text.Json;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class IdleHardwareTrendAllocationTests
{
    private const int Slots = 720;
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2031, 3, 4, 0, 0, 0, TimeSpan.Zero).AddTicks(_ticks);
        internal Task Delay(TimeSpan span, CancellationToken token) { token.ThrowIfCancellationRequested(); _ticks += span.Ticks; return Task.CompletedTask; }
    }

    private static MonitoringSample[] Samples()
    {
        // Reuse independently constructed sample objects to isolate ownership of the accumulator.
        var samples = new MonitoringSample[12];
        for (int i = 0; i < samples.Length; i++)
        {
            var sample = MonitoringSample.Unknown();
            sample.InputActivity = i < 6 ? IdleInputReading.Idle : i < 10 ? IdleInputReading.Active : IdleInputReading.Unknown;
            sample.PowerSource = i < 6 ? PowerSourceReading.Ac : PowerSourceReading.Unknown;
            sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(i < 6 ? 48 + 4*i : 4);
            sample[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(80);
            sample[MonitoringMetric.CommitUsedPercent] = MetricReading.Valid(i < 6 ? 96 : 56);
            sample[MonitoringMetric.MemoryAvailableMiB] = i == 2 ? MetricReading.Unknown : MetricReading.Valid(2048);
            sample[MonitoringMetric.DiskQueueLength] = MetricReading.Valid(i < 6 ? 2 : 0);
            sample[MonitoringMetric.DiskReadOperationsPerSecond] = MetricReading.Valid(i < 6 ? 4 : 0);
            sample[MonitoringMetric.DiskWriteOperationsPerSecond] = MetricReading.Valid(0);
            sample[MonitoringMetric.DiskAverageReadLatencyMilliseconds] = MetricReading.Valid(i < 6 ? 32 : 0);
            sample[MonitoringMetric.NetworkReceivedBytesPerSecond] = MetricReading.Valid(256);
            sample[MonitoringMetric.NetworkSentBytesPerSecond] = i == 3 ? MetricReading.Failed : MetricReading.Valid(128);
            samples[i] = sample;
        }
        return samples;
    }

    private static IdleHardwareTrendAccumulator Build(MonitoringSample[] samples)
    {
        var accumulator = new IdleHardwareTrendAccumulator(Slots);
        for (int slot = 0; slot < Slots; slot++)
            if (slot % 12 != 5) accumulator.Record(slot, samples[slot % samples.Length]);
        return accumulator;
    }

    [Fact]
    public void AccumulatorKeepsSameEvidenceWithoutPerMeanHeapObjects()
    {
        var samples = Samples();
        for (int i = 0; i < 4; i++) GC.KeepAlive(Build(samples));
        const int repeats = 20;
        var before = GC.GetAllocatedBytesForCurrentThread();
        IdleHardwareTrendAccumulator? last = null;
        for (int i = 0; i < repeats; i++) last = Build(samples);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var snapshot = last!.Snapshot();
        var serialized = JsonSerializer.SerializeToUtf8Bytes(snapshot);
        Console.WriteLine($"IDLE_HARDWARE_ACCUMULATOR_60MIN_X20_BYTES={bytes};SUMMARY_SHA256={Convert.ToHexString(SHA256.HashData(serialized)).ToLowerInvariant()}");
        // Deliberately generous headroom above the compact representation's expected allocation,
        // but below the baseline's 13 independent mean objects for each of 180 groups.
        Assert.InRange(bytes, 0, 1400000);
        Assert.Equal(60, snapshot.Minutes.Count);
        Assert.Equal(300, snapshot.IdleSlots);
        Assert.Equal(240, snapshot.ActiveSlots);
        Assert.Equal(120, snapshot.UnknownSlots);
        Assert.Equal(5, snapshot.LongestIdleRun);
        var group = snapshot.Minutes[0].Idle;
        Assert.Equal(5, group.CoreCoveredSlots);
        Assert.Equal(56d, group.CpuAverage);
        Assert.Equal(96d, group.CommitAverage);
        Assert.Equal(4, Assert.Single(group.Counters, c => c.Metric == MonitoringMetric.MemoryAvailableMiB).CoveredSlots);
        Assert.Equal(2048d, Assert.Single(group.Counters, c => c.Metric == MonitoringMetric.MemoryAvailableMiB).Average);
        Assert.Equal(4, Assert.Single(group.Counters, c => c.Metric == MonitoringMetric.NetworkSentBytesPerSecond).CoveredSlots);
        Assert.Equal(128d, Assert.Single(group.Counters, c => c.Metric == MonitoringMetric.NetworkSentBytesPerSecond).Average);
    }

    [Fact]
    public async Task ActualPassiveRunnerPreservesMixedEvidenceAndUnattemptedSlots()
    {
        var samples = Samples(); var clock = new Clock(); int slot = -1;
        var result = await new MonitoringRunner(clock, clock.Delay).RunAsync(MonitoringDuration.Minutes60, () =>
        {
            slot++;
            return slot % 12 == 5 ? null : Task.FromResult(samples[slot % samples.Length]);
        }, null, default);
        var expected = JsonSerializer.SerializeToUtf8Bytes(Build(samples).Snapshot());
        var actual = JsonSerializer.SerializeToUtf8Bytes(result.IdleHardwareTrend!);
        Assert.Equal(expected, actual);
        // The idle evidence must still be admitted by the same real runner and evidence validator.
        var assessment = IdleHardwareTrendEvidence.Assess(result);
        Assert.Equal(IdleHardwareTrendCoverage.Partial, assessment.Coverage);
        Assert.False(assessment.HasSustainedIdleHighCpu); // mixed unknown activity cannot authorize a positive assessment
        Assert.False(assessment.CanAuthorizeAction);
        Console.WriteLine($"IDLE_HARDWARE_RUNNER_SUMMARY_SHA256={Convert.ToHexString(SHA256.HashData(actual)).ToLowerInvariant()}");
    }
}
