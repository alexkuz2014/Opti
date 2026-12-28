using Opti.Workflow.Monitoring;

namespace Opti.Workflow.Reports;

/// <summary>Safe, immutable historical receipt for the exact returned Brain window. No prior
/// counter rows, process details, raw event records, or permission to act are carried into reports.</summary>
public sealed class BrainMonitoringReport
{
    public enum ReceiptQuality { Unconfirmed, CompletedWindowBounds }
    public sealed record RetainedEventCount(ReliabilitySource Source, int EventId, ReliabilityQueryState State,
        int EarlierRecords, int FinalWindowRecords, int OverallRecords);
    public sealed record RetainedEventSummary(BrainReliabilityCoverage Coverage, int? CompleteSources,
        IReadOnlyList<RetainedEventCount>? Earlier);

    private readonly MonitoringResult _exactFinal;
    private readonly ReliabilityResult? _exactFinalReliability;
    private BrainMonitoringReport(MonitoringResult final, ReliabilityResult? reliability, ReceiptQuality quality,
        BrainObservationReason? reason, bool? extensionApproved, int? completedWindows, int? budgetSeconds,
        double? elapsedSeconds, DateTimeOffset? start, DateTimeOffset? finalStart, DateTimeOffset? end, RetainedEventSummary? events, BrainWorkloadResourceReport? workloadResources = null, BrainGpuResourceReport? gpuResources = null,
        BrainOwnProcessOverhead? ownProcessOverhead = null, PowerSourceWindowComparison? powerComparison = null, BrainGameEligibilityReceipt? gameEligibility = null)
    {
        (_exactFinal, _exactFinalReliability) = (final, reliability);
        (WorkloadResources, GpuResources, OwnProcessOverhead, PowerComparison, GameEligibility) = (workloadResources, gpuResources, ownProcessOverhead, powerComparison, gameEligibility);
        (Quality, Reason, ExtensionApproved, CompletedWindows, BudgetSeconds, ElapsedSeconds, OverallStartedUtc,
            FinalWindowStartedUtc, OverallEndedUtc, RetainedEvents) =
            (quality, reason, extensionApproved, completedWindows, budgetSeconds, elapsedSeconds, start, finalStart, end, events);
    }

    public ReceiptQuality Quality { get; }
    public BrainObservationReason? Reason { get; }
    public bool? ExtensionApproved { get; }
    public int? CompletedWindows { get; }
    public int? BudgetSeconds { get; }
    public double? ElapsedSeconds { get; }
    public DateTimeOffset? OverallStartedUtc { get; }
    public DateTimeOffset? FinalWindowStartedUtc { get; }
    public DateTimeOffset? OverallEndedUtc { get; }
    public RetainedEventSummary? RetainedEvents { get; }
    public BrainWorkloadResourceReport? WorkloadResources { get; }
    public BrainGpuResourceReport? GpuResources { get; }
    public BrainOwnProcessOverhead? OwnProcessOverhead { get; }
    public PowerSourceWindowComparison? PowerComparison { get; }
    public BrainGameEligibilityReceipt? GameEligibility { get; }

    /// <summary>Same exact historical final-window receipt; never replaces its duration or event scope.</summary>
    public BrainMonitoringReport WithWorkloadResources(BrainWorkloadResourceReport workload)
    {
        if (Quality != ReceiptQuality.CompletedWindowBounds || WorkloadResources is not null || !workload.Matches(_exactFinal)) return this;
        return new(_exactFinal, _exactFinalReliability, Quality, Reason, ExtensionApproved, CompletedWindows, BudgetSeconds,
            ElapsedSeconds, OverallStartedUtc, FinalWindowStartedUtc, OverallEndedUtc, RetainedEvents, workload, GpuResources, OwnProcessOverhead, PowerComparison, GameEligibility);
    }
    public BrainMonitoringReport WithGpuResources(BrainGpuResourceReport gpu)
    {
        if (Quality != ReceiptQuality.CompletedWindowBounds || GpuResources is not null || !gpu.Matches(_exactFinal)) return this;
        return new(_exactFinal, _exactFinalReliability, Quality, Reason, ExtensionApproved, CompletedWindows, BudgetSeconds,
            ElapsedSeconds, OverallStartedUtc, FinalWindowStartedUtc, OverallEndedUtc, RetainedEvents, WorkloadResources, gpu, OwnProcessOverhead, PowerComparison, GameEligibility);
    }
    public BrainMonitoringReport DiscardPressureResources() =>
        WorkloadResources?.Scope != BrainWorkloadResourceReport.ObservationScope.FollowingCoveredPressurePolls ? this :
            new(_exactFinal, _exactFinalReliability, Quality, Reason, ExtensionApproved, CompletedWindows, BudgetSeconds,
                ElapsedSeconds, OverallStartedUtc, FinalWindowStartedUtc, OverallEndedUtc, RetainedEvents, gpuResources: GpuResources, ownProcessOverhead: OwnProcessOverhead, powerComparison: PowerComparison, gameEligibility: GameEligibility);
    public BrainMonitoringReport DiscardOwnProcessOverhead() =>
        OwnProcessOverhead is null ? this :
            new(_exactFinal, _exactFinalReliability, Quality, Reason, ExtensionApproved, CompletedWindows, BudgetSeconds,
                ElapsedSeconds, OverallStartedUtc, FinalWindowStartedUtc, OverallEndedUtc, RetainedEvents, WorkloadResources, GpuResources, powerComparison: PowerComparison, gameEligibility: GameEligibility);
    public BrainMonitoringReport DiscardGameEligibility() => GameEligibility is null ? this :
        new(_exactFinal, _exactFinalReliability, Quality, Reason, ExtensionApproved, CompletedWindows, BudgetSeconds,
            ElapsedSeconds, OverallStartedUtc, FinalWindowStartedUtc, OverallEndedUtc, RetainedEvents, WorkloadResources, GpuResources, OwnProcessOverhead, PowerComparison);

    /// <summary>One historical practical workload choice from the exact accepted receipt.
    /// Both local detail and HTML use the same validated last-window context (or earlier pressure
    /// trigger), not today's profile or stale imported settings. No authority to act.</summary>
    public PracticalResolutionCard? WorkloadPracticalCard()
    {
        if (Quality != ReceiptQuality.CompletedWindowBounds || WorkloadResources is not { } workload ||
            !workload.Matches(_exactFinal) || RetainedEvents?.Coverage == BrainReliabilityCoverage.Invalid ||
            RetainedEvents?.Earlier?.Any(row => row.Source is ReliabilitySource.Hardware or ReliabilitySource.Disk or
                ReliabilitySource.StorageController or ReliabilitySource.FileSystem) == true) return null;
        return workload.CompactCard(PracticalMonitoringResolution.EvaluateSnapshot(_exactFinal, _exactFinalReliability));
    }

    public IEnumerable<string> WorkloadDetailLines()
    {
        if (WorkloadResources is not { } workload || !workload.Matches(_exactFinal)) yield break;
        foreach (var line in workload.DetailLines()) yield return line;
        // Never accept caller-supplied free text into this allowlisted projection.
        if (WorkloadPracticalCard() is { } choice)
        {
            yield return choice.Observed;
            yield return "Следующая проверка: " + choice.NextTest;
            yield return "Что сравнить: " + choice.CheckResult;
            yield return "Граница: " + choice.Tradeoff;
        }
    }

    // A reference binding prevents an archived receipt from being attached to a different
    // run with the same timestamps; later explicit export of the same accepted run is valid.
    internal bool Matches(MonitoringResult final, ReliabilityResult? reliability)
        => ReferenceEquals(_exactFinal, final) && ReferenceEquals(_exactFinalReliability, reliability);

    public static BrainMonitoringReport? Capture(BrainObservationResult? observation, BrainReliabilitySummary? whole,
        MonitoringResult final, ReliabilityResult? finalReliability, DateTimeOffset terminalUtc, bool includePressureResources = true, bool includeOwnProcessOverhead = true, bool includeGameEligibility = true)
    {
        if (observation is null || !ReferenceEquals(observation.LastWindow, final)) return null;
        static bool SafeDate(DateTimeOffset t) => t.UtcDateTime.Year is >= 2000 and <= 2100;
        var reason = observation.Reason switch
        {
            BrainObservationReason.QualifiedSystemEvidence or BrainObservationReason.NeedSelectedTarget or
            BrainObservationReason.RepeatedTrendObserved or BrainObservationReason.TrendNotRepeated or
            BrainObservationReason.CoverageUnavailable or BrainObservationReason.RadarUnavailable or
            BrainObservationReason.InvalidWindow or BrainObservationReason.ExtensionNotApproved or
            BrainObservationReason.BudgetReached or BrainObservationReason.Cancelled or
            BrainObservationReason.TimedOut or BrainObservationReason.ProviderUnavailable => (BrainObservationReason?)observation.Reason,
            _ => null,
        };
        // The own-process receipt measures a different interval (the accepted passive call).
        // Even a cancelled system window can have a valid, explicitly partial pair.
        var ownProcess = includeOwnProcessOverhead && SafeDate(terminalUtc) && SafeDate(final.EndedUtc) &&
            final.EndedUtc <= terminalUtc ? observation.OwnProcessOverhead : null;
        BrainMonitoringReport Unconfirmed() => new(final, finalReliability, ReceiptQuality.Unconfirmed,
            reason, null, null, null, null, null, null, null, null, ownProcessOverhead: ownProcess,
            gameEligibility: includeGameEligibility ? BrainGameEligibilityEvidence.Assess(observation.GameEligibility, final, false) : null);
        int count = observation.CompletedWindows;
        var budget = new BrainObservationBudget(observation.ExtensionApproved);
        var tolerance = TimeSpan.FromSeconds(5);
        var five = TimeSpan.FromMinutes(5);
        if (reason is null or BrainObservationReason.InvalidWindow || count < 1 || count > budget.MaximumWindows ||
            observation.Elapsed is not TimeSpan elapsed || elapsed < count * five || elapsed > budget.MaximumDuration ||
            observation.OverallStartedUtc is not DateTimeOffset start || observation.OverallEndedUtc is not DateTimeOffset end ||
            !SafeDate(terminalUtc) || !SafeDate(start) || !SafeDate(end) || !SafeDate(final.StartedUtc) ||
            final.Cancelled || final.Duration != MonitoringDuration.Minutes5 || end != final.EndedUtc ||
            terminalUtc < end || terminalUtc - end > TimeSpan.FromMinutes(2) ||
            start > final.StartedUtc || final.StartedUtc >= end ||
            (count == 1) != (start == final.StartedUtc) ||
            end - start > elapsed + tolerance || end - start < count * five - tolerance ||
            observation.PriorWindows is null || observation.PriorWindows.Count != Math.Min(count - 1, 3))
            return Unconfirmed();

        bool ValidWindow(MonitoringResult w)
        {
            if (w.Cancelled || w.Duration != MonitoringDuration.Minutes5 || w.Elapsed < five || w.Elapsed > five + tolerance)
                return false;
            var details = DiagnosticDecisionEngine.ValidatedDetails(w, null, w.EndedUtc);
            return details.LedgerValid && details.ClockAligned;
        }
        if (!ValidWindow(final)) return Unconfirmed();
        DateTimeOffset nextStart = final.StartedUtc;
        foreach (var prior in observation.PriorWindows.Reverse())
        {
            if (prior is null || prior.StartedUtc < start || prior.EndedUtc > nextStart || !ValidWindow(prior))
                return Unconfirmed();
            nextStart = prior.StartedUtc;
        }
        if (count <= 4 && nextStart != start) return Unconfirmed();

        RetainedEventSummary? events = count == 1 ? null :
            ProjectEvents(whole, observation, final, finalReliability, terminalUtc, start, end);
        return new(final, finalReliability, ReceiptQuality.CompletedWindowBounds, reason,
            observation.ExtensionApproved, count, (int)budget.MaximumDuration.TotalSeconds,
            Math.Round(elapsed.TotalSeconds, 3), start.ToUniversalTime(), final.StartedUtc.ToUniversalTime(), end.ToUniversalTime(), events,
            includePressureResources ? BrainWorkloadResourceReport.CapturePressure(observation, final, terminalUtc) : null,
            ownProcessOverhead: ownProcess, powerComparison: PowerSourceEvidence.CompareRetained(observation.PriorWindows, final, terminalUtc),
            gameEligibility: includeGameEligibility ? BrainGameEligibilityEvidence.Assess(observation.GameEligibility, final, true) : null);
    }

    private static RetainedEventSummary ProjectEvents(BrainReliabilitySummary? whole, BrainObservationResult observation,
        MonitoringResult final, ReliabilityResult? reliability, DateTimeOffset now, DateTimeOffset start, DateTimeOffset end)
    {
        RetainedEventSummary Invalid() => new(BrainReliabilityCoverage.Invalid, null, null);
        if (whole is null || whole.Coverage == BrainReliabilityCoverage.NotRecorded)
            return new(BrainReliabilityCoverage.NotRecorded, null, null);
        if (whole.Coverage is not (BrainReliabilityCoverage.Partial or BrainReliabilityCoverage.CompleteRetained) ||
            !whole.MatchesSource(observation, reliability) || whole.OverallStartedUtc != start ||
            whole.LastWindowStartedUtc != final.StartedUtc || whole.EndedUtc != end ||
            whole.CompleteSources is not int complete || whole.Earlier is not { Count: <= 55 } earlier)
            return Invalid();
        var validated = DiagnosticDecisionEngine.ValidatedReliabilityScope(reliability, final.StartedUtc, end, now);
        if (!validated.Aligned || validated.Sources.Count != reliability!.Sources.Count ||
            complete != validated.Sources.Values.Count(r => r.State == ReliabilityQueryState.CompleteRetained) ||
            complete < 0 || complete > 11 || (complete == 11) != (whole.Coverage == BrainReliabilityCoverage.CompleteRetained))
            return Invalid();
        var rows = new List<RetainedEventCount>(earlier.Count);
        var seen = new HashSet<(ReliabilitySource, int)>();
        foreach (var row in earlier)
        {
            if (row is null || !Enum.IsDefined(row.Source) || !Enum.IsDefined(row.State) ||
                !seen.Add((row.Source, row.EventId)) || !validated.Sources.TryGetValue(row.Source, out var source) ||
                source.State != row.State || row.EarlierRecords is <= 0 or > 128 ||
                row.FinalWindowRecords < 0 || row.OverallRecords > 128 ||
                (long)row.EarlierRecords + row.FinalWindowRecords != row.OverallRecords)
                return Invalid();
            var e = source.Events.SingleOrDefault(r => r.EventId == row.EventId);
            if (e is null || e.CountDuring != row.FinalWindowRecords || e.Count24h < row.OverallRecords)
                return Invalid();
            rows.Add(new(row.Source, row.EventId, row.State, row.EarlierRecords, row.FinalWindowRecords, row.OverallRecords));
        }
        return new(whole.Coverage, complete, Array.AsReadOnly(rows.ToArray()));
    }
}
