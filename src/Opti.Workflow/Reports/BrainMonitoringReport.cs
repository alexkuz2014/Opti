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
    private readonly BrainPersistentPressure? _persistentPressure;
    private BrainMonitoringReport(MonitoringResult final, ReliabilityResult? reliability, ReceiptQuality quality,
        BrainObservationReason? reason, bool? extensionApproved, int? completedWindows, int? budgetSeconds,
        double? elapsedSeconds, DateTimeOffset? start, DateTimeOffset? finalStart, DateTimeOffset? end, RetainedEventSummary? events, BrainWorkloadResourceReport? workloadResources = null, BrainGpuResourceReport? gpuResources = null,
        BrainOwnProcessOverhead? ownProcessOverhead = null, PowerSourceWindowComparison? powerComparison = null, BrainGameEligibilityReceipt? gameEligibility = null,
        SecurityEvidenceReceipt? securityEvidence = null, DateTimeOffset? securityAcceptedUtc = null,
        IdleHardwareTrendAssessment? idleTrend = null, BrainHardwareBehaviorResolution? hardwareBehavior = null, BrainIdleProcessResolution? idleProcesses = null, BrainPersistentPressure? persistentPressure = null)
    {
        (_exactFinal, _exactFinalReliability) = (final, reliability);
        _persistentPressure = persistentPressure;
        (WorkloadResources, GpuResources, OwnProcessOverhead, PowerComparison, GameEligibility) = (workloadResources, gpuResources, ownProcessOverhead, powerComparison, gameEligibility);
        (SecurityEvidence, SecurityAcceptedUtc, IdleTrend, HardwareBehavior, IdleProcesses) = (securityEvidence, securityAcceptedUtc, idleTrend, hardwareBehavior, idleProcesses);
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
    public SecurityEvidenceReceipt? SecurityEvidence { get; }
    public DateTimeOffset? SecurityAcceptedUtc { get; }
    public IdleHardwareTrendAssessment? IdleTrend { get; }
    public BrainHardwareBehaviorResolution? HardwareBehavior { get; }
    public BrainIdleProcessResolution? IdleProcesses { get; }
    public BrainMonitoringReport WithHardwareBehavior(BrainHardwareBehaviorResolution receipt) =>
        Quality == ReceiptQuality.CompletedWindowBounds && HardwareBehavior is null && receipt.Matches(_exactFinal)
        ? CopyFollowups(receipt, IdleProcesses) : this;
    public BrainMonitoringReport WithIdleProcesses(BrainIdleProcessResolution receipt) =>
        Quality == ReceiptQuality.CompletedWindowBounds && IdleProcesses is null && receipt.Matches(_exactFinal,_exactFinalReliability) &&
        RetainedEvents?.Coverage != BrainReliabilityCoverage.Invalid && RetainedEvents?.Earlier?.Any(row=>row.Source is ReliabilitySource.Hardware or ReliabilitySource.Disk or ReliabilitySource.StorageController or ReliabilitySource.FileSystem) != true
        ? CopyFollowups(HardwareBehavior, receipt) : this;
    public BrainMonitoringReport DiscardHardwareBehavior() => HardwareBehavior is null ? this : CopyFollowups(null, IdleProcesses);
    public BrainMonitoringReport DiscardIdleProcesses() => IdleProcesses is null ? this : CopyFollowups(HardwareBehavior, null);
    private BrainMonitoringReport CopyFollowups(BrainHardwareBehaviorResolution? hardware, BrainIdleProcessResolution? processes) =>
        new(_exactFinal, _exactFinalReliability, Quality, Reason, ExtensionApproved, CompletedWindows, BudgetSeconds, ElapsedSeconds,
            OverallStartedUtc, FinalWindowStartedUtc, OverallEndedUtc, RetainedEvents, WorkloadResources, GpuResources, OwnProcessOverhead,
            PowerComparison, GameEligibility, SecurityEvidence, SecurityAcceptedUtc, IdleTrend, hardware, processes, _persistentPressure);

    /// <summary>Separate bounded security read accepted for this exact completed window, not a cause or authority.</summary>
    public BrainMonitoringReport WithSecurityEvidence(SecurityEvidenceReceipt receipt, DateTimeOffset acceptedUtc)
    {
        if (Quality != ReceiptQuality.CompletedWindowBounds || SecurityEvidence is not null || !BrainSecurityResolution.MatchesWindow(receipt, _exactFinal, acceptedUtc)) return this;
        return new(_exactFinal, _exactFinalReliability, Quality, Reason, ExtensionApproved, CompletedWindows, BudgetSeconds, ElapsedSeconds,
            OverallStartedUtc, FinalWindowStartedUtc, OverallEndedUtc, RetainedEvents, WorkloadResources, GpuResources, OwnProcessOverhead, PowerComparison, GameEligibility,
            BrainSecurityResolution.Normalize(receipt), acceptedUtc, IdleTrend, HardwareBehavior, IdleProcesses, _persistentPressure);
    }
    public BrainMonitoringReport DiscardSecurityEvidence() => SecurityEvidence is null ? this :
        new(_exactFinal, _exactFinalReliability, Quality, Reason, ExtensionApproved, CompletedWindows, BudgetSeconds, ElapsedSeconds,
            OverallStartedUtc, FinalWindowStartedUtc, OverallEndedUtc, RetainedEvents, WorkloadResources, GpuResources, OwnProcessOverhead,
            PowerComparison, GameEligibility, idleTrend: IdleTrend, hardwareBehavior: HardwareBehavior, idleProcesses: IdleProcesses, persistentPressure: _persistentPressure);
    public PracticalResolutionCard? SecurityCard() => SecurityAcceptedUtc is { } accepted ? BrainSecurityResolution.Project(SecurityEvidence, _exactFinal, accepted) : null;
    public IEnumerable<string> SecurityDetailLines() => SecurityAcceptedUtc is { } accepted ? BrainSecurityResolution.DetailLines(SecurityEvidence, _exactFinal, accepted) : [];

    /// <summary>Same exact historical final-window receipt; never replaces its duration or event scope.</summary>
    public BrainMonitoringReport WithWorkloadResources(BrainWorkloadResourceReport workload)
    {
        if (Quality != ReceiptQuality.CompletedWindowBounds || WorkloadResources is not null || !workload.Matches(_exactFinal)) return this;
        return new(_exactFinal, _exactFinalReliability, Quality, Reason, ExtensionApproved, CompletedWindows, BudgetSeconds,
            ElapsedSeconds, OverallStartedUtc, FinalWindowStartedUtc, OverallEndedUtc, RetainedEvents, workload, GpuResources, OwnProcessOverhead, PowerComparison, GameEligibility, SecurityEvidence, SecurityAcceptedUtc, IdleTrend, HardwareBehavior, IdleProcesses, _persistentPressure);
    }
    public BrainMonitoringReport WithGpuResources(BrainGpuResourceReport gpu)
    {
        if (Quality != ReceiptQuality.CompletedWindowBounds || GpuResources is not null || !gpu.Matches(_exactFinal)) return this;
        return new(_exactFinal, _exactFinalReliability, Quality, Reason, ExtensionApproved, CompletedWindows, BudgetSeconds,
            ElapsedSeconds, OverallStartedUtc, FinalWindowStartedUtc, OverallEndedUtc, RetainedEvents, WorkloadResources, gpu, OwnProcessOverhead, PowerComparison, GameEligibility, SecurityEvidence, SecurityAcceptedUtc, IdleTrend, HardwareBehavior, IdleProcesses, _persistentPressure);
    }
    public BrainMonitoringReport DiscardPressureResources() =>
        WorkloadResources?.Scope != BrainWorkloadResourceReport.ObservationScope.FollowingCoveredPressurePolls ? this :
            new(_exactFinal, _exactFinalReliability, Quality, Reason, ExtensionApproved, CompletedWindows, BudgetSeconds,
                ElapsedSeconds, OverallStartedUtc, FinalWindowStartedUtc, OverallEndedUtc, RetainedEvents, gpuResources: GpuResources, ownProcessOverhead: OwnProcessOverhead, powerComparison: PowerComparison, gameEligibility: GameEligibility, securityEvidence: SecurityEvidence, securityAcceptedUtc: SecurityAcceptedUtc, idleTrend: IdleTrend, hardwareBehavior: HardwareBehavior, idleProcesses: IdleProcesses, persistentPressure: _persistentPressure);
    public BrainMonitoringReport DiscardOwnProcessOverhead() =>
        OwnProcessOverhead is null ? this :
            new(_exactFinal, _exactFinalReliability, Quality, Reason, ExtensionApproved, CompletedWindows, BudgetSeconds,
                ElapsedSeconds, OverallStartedUtc, FinalWindowStartedUtc, OverallEndedUtc, RetainedEvents, WorkloadResources, GpuResources, powerComparison: PowerComparison, gameEligibility: GameEligibility, securityEvidence: SecurityEvidence, securityAcceptedUtc: SecurityAcceptedUtc, idleTrend: IdleTrend, hardwareBehavior: HardwareBehavior, idleProcesses: IdleProcesses, persistentPressure: _persistentPressure);
    public BrainMonitoringReport DiscardGameEligibility() => GameEligibility is null ? this :
        new(_exactFinal, _exactFinalReliability, Quality, Reason, ExtensionApproved, CompletedWindows, BudgetSeconds,
            ElapsedSeconds, OverallStartedUtc, FinalWindowStartedUtc, OverallEndedUtc, RetainedEvents, WorkloadResources, GpuResources, OwnProcessOverhead, PowerComparison, securityEvidence: SecurityEvidence, securityAcceptedUtc: SecurityAcceptedUtc, idleTrend: IdleTrend, hardwareBehavior: HardwareBehavior, idleProcesses: IdleProcesses, persistentPressure: _persistentPressure);

    public BrainMonitoringReport DiscardPersistentPressure() => _persistentPressure is null ? this :
        new(_exactFinal, _exactFinalReliability, Quality, Reason, ExtensionApproved, CompletedWindows, BudgetSeconds, ElapsedSeconds,
            OverallStartedUtc, FinalWindowStartedUtc, OverallEndedUtc, RetainedEvents, WorkloadResources, GpuResources, OwnProcessOverhead,
            PowerComparison, GameEligibility, SecurityEvidence, SecurityAcceptedUtc, IdleTrend, HardwareBehavior, IdleProcesses);

    internal BrainPersistentPressure? PersistentPressureFor(MonitoringResult final, ReliabilityResult? reliability) =>
        Matches(final, reliability) && Quality == ReceiptQuality.CompletedWindowBounds &&
        RetainedEvents?.Coverage != BrainReliabilityCoverage.Invalid && RetainedEvents?.Earlier?.Any(row =>
            row.Source is ReliabilitySource.Hardware or ReliabilitySource.Disk or ReliabilitySource.StorageController or ReliabilitySource.FileSystem) != true
        ? _persistentPressure : null;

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
        MonitoringResult final, ReliabilityResult? finalReliability, DateTimeOffset terminalUtc, bool includePressureResources = true, bool includeOwnProcessOverhead = true, bool includeGameEligibility = true, bool includePersistentPressure = true)
    {
        if (observation is null || !ReferenceEquals(observation.LastWindow, final)) return null;
        static bool SafeDate(DateTimeOffset t) => t.UtcDateTime.Year is >= 2000 and <= 2100;
        var reason = observation.Reason switch
        {
            BrainObservationReason.QualifiedSystemEvidence or BrainObservationReason.NeedSelectedTarget or
            BrainObservationReason.RepeatedTrendObserved or BrainObservationReason.TrendNotRepeated or
            BrainObservationReason.CoverageUnavailable or BrainObservationReason.RadarUnavailable or
            BrainObservationReason.InvalidWindow or BrainObservationReason.ExtensionNotApproved or
            BrainObservationReason.BudgetReached or BrainObservationReason.OwnResourceBudgetReached or BrainObservationReason.Cancelled or
            BrainObservationReason.TimedOut or BrainObservationReason.ProviderUnavailable => (BrainObservationReason?)observation.Reason,
            _ => null,
        };
        // The own-process receipt measures a different interval (the accepted passive call).
        // Even a cancelled system window can have a valid, explicitly partial pair.
        var ownProcess = includeOwnProcessOverhead && SafeDate(terminalUtc) && SafeDate(final.EndedUtc) &&
            final.EndedUtc <= terminalUtc ? observation.OwnProcessOverhead : null;
        if (ownProcess?.ExtensionSkip is { } skip &&
            (reason != BrainObservationReason.OwnResourceBudgetReached || !observation.ExtensionApproved || !skip.Matches(final)))
            ownProcess = ownProcess.WithoutExtensionSkip();
        BrainMonitoringReport Unconfirmed() => new(final, finalReliability, ReceiptQuality.Unconfirmed,
            reason, null, null, null, null, null, null, null, null, ownProcessOverhead: ownProcess?.WithoutExtensionSkip(),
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
            gameEligibility: includeGameEligibility ? BrainGameEligibilityEvidence.Assess(observation.GameEligibility, final, true) : null,
            idleTrend: AcceptedIdleTrend(observation, final, count, terminalUtc),
            persistentPressure: includePersistentPressure ? BrainPersistentPressure.Capture(observation, final, terminalUtc) : null);
    }

    private static IdleHardwareTrendAssessment AcceptedIdleTrend(BrainObservationResult observation, MonitoringResult final, int count, DateTimeOffset terminalUtc)
    {
        var last = IdleHardwareTrendEvidence.Assess(final, terminalUtc);
        // Overall summary is constructed on accepted windows by the runner. It is not stitched from
        // retained endpoints or from imported means; each handoff breaks consecutive runs.
        if (count > 1 && observation.OverallIdleHardwareTrend is { } all && all.Matches(observation, final, count) &&
            all.Summary.Minutes.Count == 5 * count && all.Summary.Minutes.Count <= 60 &&
            all.Coverage is IdleHardwareTrendCoverage.Covered or IdleHardwareTrendCoverage.Partial && last.Summary is not null)
            return new(all.Coverage, all.Summary);
        return last;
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
            whole.CompleteSources is not int complete || whole.Earlier is not { Count: <= WindowsReliabilityEvidence.MaximumOverallEventRows } earlier)
            return Invalid();
        var validated = DiagnosticDecisionEngine.ValidatedReliabilityScope(reliability, final.StartedUtc, end, now);
        if (!validated.Aligned || validated.Sources.Count != reliability!.Sources.Count ||
            complete != validated.Sources.Values.Count(r => r.State == ReliabilityQueryState.CompleteRetained) ||
            complete < 0 || complete > WindowsReliabilityEvidence.MaximumSourceRows || (complete == WindowsReliabilityEvidence.MaximumSourceRows) != (whole.Coverage == BrainReliabilityCoverage.CompleteRetained))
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
