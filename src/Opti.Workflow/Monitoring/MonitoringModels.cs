namespace Opti.Workflow.Monitoring;

public enum MonitoringDuration { Minutes5 = 5, Minutes20 = 20, Minutes30 = 30, Minutes60 = 60 }

/// <summary>System-wide, unqualified counter readings. No per-process or frame telemetry.</summary>
public enum MonitoringMetric
{
    CpuPercent, DpcPercent, InterruptPercent, MemoryUsedPercent, MemoryAvailableMiB, CommitUsedPercent,
    DiskReadBytesPerSecond, DiskWriteBytesPerSecond, DiskQueueLength,
    NetworkReceivedBytesPerSecond, NetworkSentBytesPerSecond, GpuUtilizationPercent,
    MemoryPagesInputPerSecond, DiskReadOperationsPerSecond, DiskWriteOperationsPerSecond,
    DiskAverageReadLatencyMilliseconds, DiskAverageWriteLatencyMilliseconds, CpuUtilityPercentOfNominalCapacity
}

/// <summary>Availability includes planned-slot completeness; no observed value is distinguished from zero.</summary>
public enum MonitoringAvailability { Available, Partial, Unavailable, Unknown, Failed }

/// <summary>Min/mean/max of valid samples only; CoveragePercent = valid/planned slots × 100.</summary>
public sealed record MonitoringMetricSummary(MonitoringMetric Metric, MonitoringAvailability Availability,
    int ValidSamples, int UnavailableSamples, int UnknownSamples, int FailedSamples,
    double? Minimum, double? Average, double? Maximum, double CoveragePercent);

/// <summary>Only fixed-size summaries; no raw samples, identifiers, native paths or error text.</summary>
public sealed record MonitoringResult(MonitoringDuration Duration, DateTimeOffset StartedUtc, DateTimeOffset EndedUtc,
    TimeSpan Elapsed, TimeSpan SamplingInterval, int ExpectedSamples, int AttemptedSamples, int SkippedSamples,
    bool Cancelled, IReadOnlyList<MonitoringMetricSummary> Metrics)
{
    // Optional for compatibility with prior reports/fixture producers. Never infer this from means.
    public MemoryReadSlotSummary? MemoryReadSlots { get; init; }
    public CongestionRadarSummary? CongestionRadar { get; init; }
    public PowerSourceSlotSummary? PowerSourceSlots { get; init; }
    public IdleHardwareTrendSummary? IdleHardwareTrend { get; init; }
    public LinkCounterSlotSummary? LinkCounters { get; init; }
}

public sealed record MonitoringProgress(MonitoringDuration Duration, TimeSpan Elapsed, int ExpectedSamples,
    int AttemptedSamples, int SkippedSamples, IReadOnlyList<MonitoringMetricSummary> Metrics);

public interface IMonitoringService
{
    Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Optional shared-provider custody barrier after a cancelled window. No capture is started.</summary>
public interface IMonitoringLeaseObserver
{
    Task WaitUntilIdleAsync(CancellationToken cancellationToken);
}

internal readonly record struct MetricReading(MonitoringAvailability Availability, double? Value)
{
    public static MetricReading Valid(double value) => new(MonitoringAvailability.Available, value);
    public static readonly MetricReading Unknown = new(MonitoringAvailability.Unknown, null);
    public static readonly MetricReading Unavailable = new(MonitoringAvailability.Unavailable, null);
    public static readonly MetricReading Failed = new(MonitoringAvailability.Failed, null);
}

internal sealed class MonitoringSample
{
    // Separate categorical source, never averaged into a numeric performance metric.
    internal PowerSourceReading PowerSource { get; set; }
    internal IdleInputReading InputActivity { get; set; }
    internal LinkCounterSample? LinkCounters { get; set; }
    // Each accepted worker owns one short-lived sample. The fixed, contiguous
    // metric schema fits inline: avoid allocating an enum-values copy and a
    // separate reading array on every poll. No pooling or shared mutable slots.
    private const int MetricCount = (int)MonitoringMetric.CpuUtilityPercentOfNominalCapacity + 1;
    [System.Runtime.CompilerServices.InlineArray(MetricCount)]
    private struct MetricReadings { private MetricReading _element0; }
    private MetricReadings _values;
    public MonitoringSample(MetricReading defaultReading)
    {
        ((Span<MetricReading>)_values).Fill(defaultReading);
        // No validated aggregate GPU counter in this release. Never infer GPU from DPC or CPU.
        this[MonitoringMetric.GpuUtilizationPercent] = MetricReading.Unavailable;
    }
    public MetricReading this[MonitoringMetric metric]
    {
        get => _values[(int)metric];
        set => _values[(int)metric] = metric == MonitoringMetric.GpuUtilizationPercent ? MetricReading.Unavailable : value;
    }
    public static MonitoringSample Unknown() => new(MetricReading.Unknown);
    public static MonitoringSample Failed() => new(MetricReading.Failed);
}

internal interface IMonitoringProbe : IDisposable
{
    MonitoringSample Read(CancellationToken cancellationToken);
}
