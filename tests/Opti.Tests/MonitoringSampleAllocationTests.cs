using System.Security.Cryptography;
using System.Text.Json;
using Opti.Workflow.Monitoring;
using Xunit.Abstractions;

namespace Opti.Tests;

public sealed class MonitoringSampleAllocationTests(ITestOutputHelper output)
{
    private static readonly MonitoringMetric[] Metrics = Enum.GetValues<MonitoringMetric>();

    [Fact]
    public void FixedSampleSchemaPreservesReadingsBoundsAndIndependentOwnership()
    {
        // Guard the fixed contiguous layout, including future metric additions.
        Assert.Equal(Enumerable.Range(0, 18), Metrics.Select(m => (int)m));
        var first = MonitoringSample.Unknown();
        var second = MonitoringSample.Failed();
        foreach (var metric in Metrics)
        {
            Assert.Equal(metric == MonitoringMetric.GpuUtilizationPercent ? MetricReading.Unavailable : MetricReading.Unknown, first[metric]);
            Assert.Equal(metric == MonitoringMetric.GpuUtilizationPercent ? MetricReading.Unavailable : MetricReading.Failed, second[metric]);
            // Preserve even a deliberately malformed reading for the downstream validator.
            // Compact storage must not turn unknown/invalid into a valid zero.
            var reading = new MetricReading((MonitoringAvailability)((int)metric % 5), (int)metric % 3 == 0 ? null : (int)metric + .5);
            first[metric] = reading;
            Assert.Equal(metric == MonitoringMetric.GpuUtilizationPercent ? MetricReading.Unavailable : reading, first[metric]);
            Assert.Equal(metric == MonitoringMetric.GpuUtilizationPercent ? MetricReading.Unavailable : MetricReading.Failed, second[metric]);
        }
        first[MonitoringMetric.CpuPercent] = MetricReading.Valid(double.NaN);
        Assert.True(double.IsNaN(first[MonitoringMetric.CpuPercent].Value!.Value));
        first[MonitoringMetric.CpuPercent] = MetricReading.Valid(0);
        Assert.Equal(MetricReading.Valid(0), first[MonitoringMetric.CpuPercent]);
        first[MonitoringMetric.GpuUtilizationPercent] = MetricReading.Valid(73);
        Assert.Equal(MetricReading.Unavailable, first[MonitoringMetric.GpuUtilizationPercent]);
        Assert.Throws<IndexOutOfRangeException>(() => _ = first[(MonitoringMetric)(-1)]);
        Assert.Throws<IndexOutOfRangeException>(() => first[(MonitoringMetric)Metrics.Length] = MetricReading.Valid(1));
    }

    private static MonitoringSample Mixed(int i)
    {
        var sample = i % 9 == 0 ? MonitoringSample.Failed() : MonitoringSample.Unknown();
        sample.InputActivity = i % 3 == 0 ? IdleInputReading.Idle : i % 3 == 1 ? IdleInputReading.Active : IdleInputReading.Unknown;
        sample.PowerSource = i % 2 == 0 ? PowerSourceReading.Ac : PowerSourceReading.Unknown;
        foreach (var metric in Metrics)
        {
            double value = ((int)metric + i) % 70;
            sample[metric] = ((i + (int)metric) % 7) switch
            {
                0 => MetricReading.Unknown,
                1 => MetricReading.Unavailable,
                2 => MetricReading.Failed,
                _ => MetricReading.Valid(value)
            };
        }
        return sample;
    }

    [Fact]
    public void CreatingActualSamplesUsesOneBoundedStoreWithoutReducingCoverage()
    {
        for (int i = 0; i < 2048; i++) GC.KeepAlive(Mixed(i));
        const int repeats = 20000;
        long before = GC.GetAllocatedBytesForCurrentThread();
        double checksum = 0;
        for (int i = 0; i < repeats; i++)
        {
            var s = Mixed(i);
            checksum += s[MonitoringMetric.CpuPercent].Value.GetValueOrDefault();
            GC.KeepAlive(s);
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"OPTI_SAMPLE_MIXED_ALLOCATION_BYTES={bytes};PER_SAMPLE={bytes / repeats};CHECKSUM={checksum:R}");
        Assert.Equal(411114d, checksum);
        // Managed allocation budget calibrated on the exact x64 production baseline.
        // No wall-clock, process residency, native allocation or FPS claim.
        if (IntPtr.Size == 8) Assert.True(bytes <= 512L * repeats, $"Actual per-sample managed allocation: {bytes / repeats} bytes");
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddYears(55).AddTicks(_ticks);
        internal Task Delay(TimeSpan span, CancellationToken token) { token.ThrowIfCancellationRequested(); _ticks += span.Ticks; return Task.CompletedTask; }
    }

    [Fact]
    public async Task ActualPassiveRunnerRetainsExactMixedSummariesAndTimingLedger()
    {
        var clock = new Clock();
        int slot = -1;
        var result = await new MonitoringRunner(clock, clock.Delay, (task, _, _) => task)
            .RunAsync(MonitoringDuration.Minutes5, () =>
            {
                slot++;
                return slot % 11 == 0 ? null : Task.FromResult(Mixed(slot));
            }, null, default);
        Assert.False(result.Cancelled);
        Assert.Equal(60, result.ExpectedSamples);
        Assert.Equal(54, result.AttemptedSamples);
        Assert.Equal(6, result.SkippedSamples);
        foreach (var m in result.Metrics)
            Assert.Equal(result.AttemptedSamples, m.ValidSamples + m.UnavailableSamples + m.UnknownSamples + m.FailedSamples);
        var gpu = Assert.Single(result.Metrics, m => m.Metric == MonitoringMetric.GpuUtilizationPercent);
        Assert.Equal(MonitoringAvailability.Unavailable, gpu.Availability);
        Assert.Equal(54, gpu.UnavailableSamples);
        var ledger = Assert.IsType<MonitoringTimingLedger>(MonitoringTimingLedger.ForExactResult(result));
        Assert.Equal(60, ledger.Slots.Count);
        Assert.Equal(54, ledger.Slots.Count(s => s.State == MonitoringSlotState.Completed));
        Assert.Equal(6, ledger.Slots.Count(s => s.State == MonitoringSlotState.Skipped));
        var serialized = JsonSerializer.SerializeToUtf8Bytes(new { result, slots = ledger.Slots });
        var digest = Convert.ToHexString(SHA256.HashData(serialized)).ToLowerInvariant();
        output.WriteLine($"OPTI_SAMPLE_MIXED_RUNNER_SUMMARY_SHA256={digest}");
        // Independent expected bytes captured from the unchanged qualified baseline.
        Assert.Equal("ee17cd1c9bedffb012d30cd1f95c2d25ece889319baed76bc45516326d7b3bc9", digest);
    }
}
