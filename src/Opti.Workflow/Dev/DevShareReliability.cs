using Opti.Workflow.Monitoring;

namespace Opti.Workflow.Dev;

/// <summary>Projection only: fixed source/ID/timestamp aggregates from an already returned local Event Log receipt.
/// Retained event records are not a complete historical archive, distinct incidents or a cause verdict.</summary>
internal static class DevShareReliability
{
    internal enum EvidenceSource { WindowsRetainedEventLogMetadata }
    internal enum Source { Hardware, Disk, StorageController, FileSystem, Display, KernelPower, UnexpectedShutdown,
        AppCrash, AppHang, WindowsErrorReporting, ResourceExhaustion, DnsClient }
    internal enum QueryState { CompleteRetained, PartialLimit, AccessDenied, Unavailable, Failed, Cancelled, BudgetExceeded }
    private const int MaximumSources = WindowsReliabilityEvidence.MaximumSourceRows;
    private const int MaximumEventRowsPerSource = 5;
    internal sealed record EventRow(int EventId, int Count7d, int Count24h, int CountDuring, DateTimeOffset LatestUtc);
    internal sealed record SourceRow(Source Source, QueryState? State, int? ReportedEventRows,
        int? OmittedEventRows, IReadOnlyList<EventRow>? Events, bool InputLimitReached);
    internal sealed record Summary(EvidenceSource Source, bool ContextMatched, bool WindowValid,
        DateTimeOffset? ReadThroughUtc, DateTimeOffset? MonitoringStartedUtc, DateTimeOffset? MonitoringEndedUtc,
        bool RetainedRecordsOnly, bool UniqueIncidents, bool CauseEstablished, int MaximumRecordsPerSource,
        int? ReportedSourceRows, int? OmittedSourceRows, IReadOnlyList<SourceRow>? Sources, bool InputLimitReached);

    internal static Summary Project(ReliabilityResult result, MonitoringResult monitoring, DateTimeOffset? created)
    {
        // Never attach a previous/different Event Log window to this monitoring run.
        bool matched = result.MonitoringStartedUtc == monitoring.StartedUtc && result.MonitoringEndedUtc == monitoring.EndedUtc
            && result.ReadThroughUtc == monitoring.EndedUtc;
        DateTimeOffset? start = matched ? Utc(result.MonitoringStartedUtc) : null;
        DateTimeOffset? through = matched ? Utc(result.ReadThroughUtc) : null;
        bool window = matched && start is not null && through is not null && created is not null
            && start <= through && through <= created && through - start <= TimeSpan.FromHours(2);
        var list = matched ? result.Sources : null;
        bool limit = list?.Count > MaximumSources;
        SourceRow[]? rows = null;
        if (!limit && list is not null)
        {
            rows = list.Where(r => r is not null).Select(r => (Kind: KnownSource(r.Source), Receipt: r))
                .Where(r => r.Kind is not null).GroupBy(r => r.Kind!.Value).Where(g => g.Count() == 1).OrderBy(g => g.Key)
                .Select(g => ProjectSource(g.Key, g.Single().Receipt, window ? start : null, window ? through : null)).ToArray();
        }
        return new(EvidenceSource.WindowsRetainedEventLogMetadata, matched, window,
            window ? through : null, window ? start : null, window ? through : null, true, false, false,
            WindowsReliabilityEvidence.MaximumRecordsPerSource, limit ? null : list?.Count,
            rows is null ? null : list!.Count - rows.Length, rows, limit);
    }

    private static SourceRow ProjectSource(Source source, ReliabilitySourceSummary receipt, DateTimeOffset? start, DateTimeOffset? through)
    {
        var state = KnownState(receipt.State);
        var events = receipt.Events;
        bool limit = events?.Count > MaximumEventRowsPerSource;
        if (events is null || limit)
            return new(source, null, limit ? null : events?.Count, null, null, limit);
        if (source == Source.DnsClient && events.Count > 0 && state is QueryState.Unavailable or QueryState.AccessDenied)
            return new(source, null, events.Count, events.Count, null, false);
        // An unavailable/cancelled query after wall-clock correction may have an honest empty receipt.
        // A claimed complete history or positive count without a time window is not usable evidence.
        if (start is null || through is null)
            return events.Count == 0 && state is not (QueryState.CompleteRetained or QueryState.PartialLimit)
                ? new(source, state, 0, 0, [], false) : new(source, null, events.Count, events.Count, null, false);
        var accepted = new List<EventRow>();
        foreach (var group in events.Where(e => e is not null && WindowsReliabilityEvidence.IsAllowed(receipt.Source, e.EventId))
            .GroupBy(e => e.EventId).OrderBy(g => g.Key))
        {
            if (group.Count() != 1) continue;
            var e = group.Single();
            var latest = e.LatestUtc is { } at ? Utc(at) : null;
            // Producer lists only positive matches. The windows are nested by construction; latest must be
            // consistent with each nonzero count. No missing/invalid receipt becomes a zero-event result.
            if (e.Count7d is <= 0 or > WindowsReliabilityEvidence.MaximumRecordsPerSource || e.Count24h < 0 || e.CountDuring < 0
                || e.CountDuring > e.Count24h || e.Count24h > e.Count7d || latest is null
                || latest < through.Value.AddDays(-7) || latest > through
                || (latest >= through.Value.AddDays(-1)) != (e.Count24h > 0) || (latest >= start) != (e.CountDuring > 0))
                continue;
            accepted.Add(new(e.EventId, e.Count7d, e.Count24h, e.CountDuring, latest.Value));
        }
        if (accepted.Sum(e => e.Count7d) > WindowsReliabilityEvidence.MaximumRecordsPerSource)
            return new(source, null, events.Count, events.Count, null, true);
        int omitted = events.Count - accepted.Count;
        // If a row could not be represented, never preserve a claimed complete/retained result.
        return new(source, omitted == 0 ? state : null, events.Count, omitted, accepted, false);
    }

    private static Source? KnownSource(ReliabilitySource value) => value switch
    {
        ReliabilitySource.Hardware => Source.Hardware, ReliabilitySource.Disk => Source.Disk,
        ReliabilitySource.StorageController => Source.StorageController, ReliabilitySource.FileSystem => Source.FileSystem,
        ReliabilitySource.Display => Source.Display, ReliabilitySource.KernelPower => Source.KernelPower,
        ReliabilitySource.UnexpectedShutdown => Source.UnexpectedShutdown, ReliabilitySource.AppCrash => Source.AppCrash,
        ReliabilitySource.AppHang => Source.AppHang, ReliabilitySource.WindowsErrorReporting => Source.WindowsErrorReporting,
        ReliabilitySource.ResourceExhaustion => Source.ResourceExhaustion, ReliabilitySource.DnsClient => Source.DnsClient, _ => null,
    };
    private static QueryState? KnownState(ReliabilityQueryState value) => value switch
    {
        ReliabilityQueryState.CompleteRetained => QueryState.CompleteRetained,
        ReliabilityQueryState.PartialLimit => QueryState.PartialLimit,
        ReliabilityQueryState.AccessDenied => QueryState.AccessDenied,
        ReliabilityQueryState.Unavailable => QueryState.Unavailable,
        ReliabilityQueryState.Failed => QueryState.Failed,
        ReliabilityQueryState.Cancelled => QueryState.Cancelled,
        ReliabilityQueryState.BudgetExceeded => QueryState.BudgetExceeded, _ => null,
    };
    private static DateTimeOffset? Utc(DateTimeOffset value) => value.UtcDateTime.Year is >= 2000 and <= 2100
        ? value.ToUniversalTime() : null;
}
