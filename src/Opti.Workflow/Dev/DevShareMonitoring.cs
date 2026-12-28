using System.Text.Json.Serialization;
using Opti.Workflow.Monitoring;

namespace Opti.Workflow.Dev;

/// <summary>Fixed, bounded projection of an already returned ordinary Windows monitoring receipt.
/// No sampling, data-source discovery, raw observations, text or import takes place here.</summary>
internal static class DevShareMonitoring
{
    // Do not serialize the monitoring producer's object or automatically expose future enum members.
    internal enum Source { WindowsPassiveSystemCounters }
    internal enum Metric
    {
        CpuPercent, DpcPercent, InterruptPercent, MemoryUsedPercent, MemoryAvailableMiB, CommitUsedPercent,
        DiskReadBytesPerSecond, DiskWriteBytesPerSecond, DiskQueueLength,
        NetworkReceivedBytesPerSecond, NetworkSentBytesPerSecond, GpuUtilizationPercent,
        MemoryPagesInputPerSecond, DiskReadOperationsPerSecond, DiskWriteOperationsPerSecond,
        DiskAverageReadLatencyMilliseconds, DiskAverageWriteLatencyMilliseconds, CpuUtilityPercentOfNominalCapacity,
    }
    internal enum Availability { Available, Partial, Unavailable, Unknown, Failed }
    internal enum PowerCoverage { Complete, Partial }
    // Explicit fixed enum/count projection; no raw producer objects, flags, charge, timestamps or text.
    internal sealed record PowerSource(PowerCoverage Coverage, int AcSamples, int BatterySamples,
        int UnknownSamples, int OfflineBatteryUnconfirmedSamples, int AdjacentKnownPairs,
        int? AcToBatteryObservations, int? BatteryToAcObservations);
    private const int MaximumMetricRows = 18;
    private const int MaximumSamples = 720;
    private static Metric? KnownMetric(MonitoringMetric metric) => metric switch
    {
        MonitoringMetric.CpuPercent => Metric.CpuPercent,
        MonitoringMetric.DpcPercent => Metric.DpcPercent,
        MonitoringMetric.InterruptPercent => Metric.InterruptPercent,
        MonitoringMetric.MemoryUsedPercent => Metric.MemoryUsedPercent,
        MonitoringMetric.MemoryAvailableMiB => Metric.MemoryAvailableMiB,
        MonitoringMetric.CommitUsedPercent => Metric.CommitUsedPercent,
        MonitoringMetric.DiskReadBytesPerSecond => Metric.DiskReadBytesPerSecond,
        MonitoringMetric.DiskWriteBytesPerSecond => Metric.DiskWriteBytesPerSecond,
        MonitoringMetric.DiskQueueLength => Metric.DiskQueueLength,
        MonitoringMetric.NetworkReceivedBytesPerSecond => Metric.NetworkReceivedBytesPerSecond,
        MonitoringMetric.NetworkSentBytesPerSecond => Metric.NetworkSentBytesPerSecond,
        MonitoringMetric.GpuUtilizationPercent => Metric.GpuUtilizationPercent,
        MonitoringMetric.MemoryPagesInputPerSecond => Metric.MemoryPagesInputPerSecond,
        MonitoringMetric.DiskReadOperationsPerSecond => Metric.DiskReadOperationsPerSecond,
        MonitoringMetric.DiskWriteOperationsPerSecond => Metric.DiskWriteOperationsPerSecond,
        MonitoringMetric.DiskAverageReadLatencyMilliseconds => Metric.DiskAverageReadLatencyMilliseconds,
        MonitoringMetric.DiskAverageWriteLatencyMilliseconds => Metric.DiskAverageWriteLatencyMilliseconds,
        MonitoringMetric.CpuUtilityPercentOfNominalCapacity => Metric.CpuUtilityPercentOfNominalCapacity,
        _ => null,
    };
    private static Availability? KnownAvailability(MonitoringAvailability value) => value switch
    {
        MonitoringAvailability.Available => Availability.Available,
        MonitoringAvailability.Partial => Availability.Partial,
        MonitoringAvailability.Unavailable => Availability.Unavailable,
        MonitoringAvailability.Unknown => Availability.Unknown,
        MonitoringAvailability.Failed => Availability.Failed,
        _ => null,
    };
    internal sealed record Row(Metric Metric, Availability? Availability,
        int? ValidSamples, int? UnavailableSamples, int? UnknownSamples, int? FailedSamples,
        double? Minimum, double? Average, double? Maximum, double? CoveragePercent);
    internal sealed record Summary(Source Source, int? RequestedMinutes,
        DateTimeOffset? StartedAtUtc, DateTimeOffset? EndedAtUtc, double? ElapsedSeconds, double? SamplingIntervalSeconds,
        int? ExpectedSamples, int? AttemptedSamples, int? SkippedSamples, int? UnscheduledSamples, bool Cancelled,
        int? ReportedMetricRows, int? OmittedMetricRows, IReadOnlyList<Row>? Metrics, bool InputLimitReached,
        bool TargetFrameEvidence, bool CauseEstablished,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] PowerSource? PowerSourceSlots = null);

    internal static Summary Project(MonitoringResult result, DateTimeOffset? reportCreatedAt)
    {
        int? requested = result.Duration switch
        {
            MonitoringDuration.Minutes5 => 5, MonitoringDuration.Minutes20 => 20,
            MonitoringDuration.Minutes30 => 30, MonitoringDuration.Minutes60 => 60, _ => null,
        };
        // The producer uses a monotonic elapsed timer. Wall timestamps cannot replace it, particularly after
        // a clock correction or sleep. Keep the pair only when it describes an ordered past time window.
        DateTimeOffset? start = Utc(result.StartedUtc), end = Utc(result.EndedUtc);
        if (start is null || end is null || reportCreatedAt is null || end < start || end > reportCreatedAt)
            start = end = null;
        double? elapsed = Finite(result.Elapsed.TotalSeconds, 0, 86_400);
        bool cadenceKnown = result.SamplingInterval == TimeSpan.FromSeconds(5);
        var expected = result.ExpectedSamples;
        var attempted = result.AttemptedSamples;
        var skipped = result.SkippedSamples;
        bool slotsKnown = requested is not null && cadenceKnown && expected == requested * 12 && expected is > 0 and <= MaximumSamples
            && attempted >= 0 && skipped >= 0 && (long)attempted + skipped <= expected
            && (result.Cancelled || (long)attempted + skipped == expected);
        var list = result.Metrics;
        bool limit = list?.Count > MaximumMetricRows;
        Row[]? rows = null;
        if (!limit && list is not null)
        {
            // A metric is represented only once. Don't merge duplicate, unknown or null receipts.
            rows = list.Where(m => m is not null).Select(m => (Kind: KnownMetric(m.Metric), Receipt: m))
                .Where(m => m.Kind is not null).GroupBy(m => m.Kind!.Value)
                .Where(g => g.Count() == 1).OrderBy(g => g.Key)
                .Select(g => ProjectRow(g.Key, g.Single().Receipt, slotsKnown ? attempted : null, slotsKnown ? expected : null))
                .ToArray();
        }
        return new(Source.WindowsPassiveSystemCounters, requested, start, end, elapsed, cadenceKnown ? 5 : null,
            slotsKnown ? expected : null, slotsKnown ? attempted : null, slotsKnown ? skipped : null,
            slotsKnown ? expected - attempted - skipped : null, result.Cancelled,
            limit ? null : list?.Count, rows is null ? null : list!.Count - rows.Length, rows, limit,
            false, false, slotsKnown && reportCreatedAt is { } through ? ProjectPowerSource(result, through) : null);
    }

    private static PowerSource? ProjectPowerSource(MonitoringResult result, DateTimeOffset through)
    {
        var assessed = PowerSourceEvidence.Assess(result, through);
        if (assessed.Counts is not { } c) return null;
        return new(assessed.Coverage == PowerSourceCoverage.Complete ? PowerCoverage.Complete : PowerCoverage.Partial,
            c.AcSamples, c.BatterySamples, c.UnknownSamples, c.OfflineBatteryUnconfirmedSamples, c.AdjacentKnownPairs,
            c.AdjacentKnownPairs > 0 ? c.AcToBatteryObservations : null,
            c.AdjacentKnownPairs > 0 ? c.BatteryToAcObservations : null);
    }

    private static Row ProjectRow(Metric metric, MonitoringMetricSummary receipt, int? attempted, int? expected)
    {
        int valid = receipt.ValidSamples, unavailable = receipt.UnavailableSamples,
            unknown = receipt.UnknownSamples, failed = receipt.FailedSamples;
        bool countsKnown = attempted is not null && expected is not null && valid >= 0 && unavailable >= 0 && unknown >= 0 && failed >= 0
            && (long)valid + unavailable + unknown + failed == attempted;
        if (!countsKnown) return new(metric, null, null, null, null, null, null, null, null, null);

        var availability = KnownAvailability(receipt.Availability);
        // The producer distinguishes planned coverage and attempted status. A full planned window of valid
        // slots is required for Available; failed/unknown/no-attempt is not Unavailable or a measured zero.
        var expectedAvailability = valid == expected ? Availability.Available : valid > 0 ? Availability.Partial
            : failed > 0 ? Availability.Failed : unknown > 0 || attempted == 0 ? Availability.Unknown : Availability.Unavailable;
        if (availability != expectedAvailability) availability = null;
        var coverage = 100d * valid / expected!.Value;
        double? acceptedCoverage = double.IsFinite(receipt.CoveragePercent) && Math.Abs(receipt.CoveragePercent - coverage) <= 0.001
            ? Finite(coverage, 0, 100) : null;
        double? min = null, avg = null, max = null;
        if (valid > 0 && receipt.Minimum is { } lo && receipt.Average is { } mean && receipt.Maximum is { } hi
            && lo <= mean && mean <= hi)
        {
            double upper = metric switch
            {
                Metric.CpuPercent or Metric.DpcPercent or Metric.InterruptPercent or Metric.MemoryUsedPercent or
                    Metric.CommitUsedPercent or Metric.GpuUtilizationPercent => 100,
                Metric.CpuUtilityPercentOfNominalCapacity => 1000, // may exceed 100; not CPU busy percent or MHz
                Metric.MemoryAvailableMiB => 1_000_000_000,
                Metric.DiskQueueLength => 1_000_000,
                Metric.DiskAverageReadLatencyMilliseconds or Metric.DiskAverageWriteLatencyMilliseconds => 86_400_000,
                _ => 1_000_000_000_000_000, // byte/page/operation rates; coarse bound, not a speed claim
            };
            if (Finite(lo, 0, upper) is { } a && Finite(mean, 0, upper) is { } b && Finite(hi, 0, upper) is { } c)
                (min, avg, max) = (a, b, c);
        }
        return new(metric, availability, valid, unavailable, unknown, failed, min, avg, max, acceptedCoverage);
    }

    private static DateTimeOffset? Utc(DateTimeOffset value) => value.UtcDateTime.Year is >= 2000 and <= 2100
        ? value.ToUniversalTime() : null;
    private static double? Finite(double value, double minimum, double maximum) =>
        double.IsFinite(value) && value >= minimum && value <= maximum ? Math.Round(value, 3, MidpointRounding.ToEven) : null;
}
