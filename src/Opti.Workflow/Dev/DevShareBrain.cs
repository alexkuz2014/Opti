using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Workflow.Dev;

/// <summary>Allowlisted, bounded same-slot DEV projection, never a serialization of Brain's
/// underlying monitoring receipts. Last-window metrics/event rows retain their existing scope.</summary>
internal static class DevShareBrain
{
    internal enum CounterScope { LastReturnedWindow }
    internal sealed record EventRow(ReliabilitySource Source, int EventId, ReliabilityQueryState State,
        int EarlierRecords, int FinalWindowRecords, int OverallRecords);
    internal sealed record EventSummary(BrainReliabilityCoverage Coverage, int? CompleteSources,
        IReadOnlyList<EventRow>? Earlier, bool RetainedRecordsOnly, bool UniqueIncidents);
    internal sealed record Summary(BrainMonitoringReport.ReceiptQuality Quality, BrainObservationReason? Reason,
        bool? ExtensionApproved, int? CompletedWindows, int? BudgetSeconds, double? ElapsedSeconds,
        DateTimeOffset? OverallStartedUtc, DateTimeOffset? FinalWindowStartedUtc, DateTimeOffset? OverallEndedUtc,
        CounterScope SystemCounterScope, bool ContinuousCoverageEstablished, bool TargetFrameEvidence,
        bool CauseEstablished, EventSummary? WholeRetainedEventContext);
    internal static Summary? Project(BrainMonitoringReport report, MonitoringResult observation, ReliabilityResult? reliability,
        DateTimeOffset? created, bool includeRetainedEvents)
    {
        if (!report.Matches(observation, reliability) || created is null || observation.EndedUtc > created.Value)
            return null;
        var events = includeRetainedEvents && report.RetainedEvents is { } e
            ? new EventSummary(e.Coverage, e.CompleteSources, e.Earlier?.Select(r => new EventRow(
                r.Source, r.EventId, r.State, r.EarlierRecords, r.FinalWindowRecords, r.OverallRecords)).ToArray(), true, false) : null;
        return new(report.Quality, report.Reason, report.ExtensionApproved, report.CompletedWindows, report.BudgetSeconds,
            report.ElapsedSeconds, report.OverallStartedUtc, report.FinalWindowStartedUtc, report.OverallEndedUtc,
            CounterScope.LastReturnedWindow, false, false, false, events);
    }
}
