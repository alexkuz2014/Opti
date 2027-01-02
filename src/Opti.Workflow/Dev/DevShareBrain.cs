using Opti.Native;
using System.Text.Json.Serialization;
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
    internal sealed record WorkloadOutcome(WorkloadPairOutcome Outcome, int Count);
    internal sealed record WorkloadCpu(int Covered, double? CapacityPercent, bool InconsistentAggregate);
    internal sealed record WorkloadIo(int Covered, long? TransferBytes);
    internal sealed record WorkloadMemory(int Covered, long? FirstBytes, long? LastBytes);
    internal sealed record WorkloadGroup(WorkloadResourceClass Class, int InitialCandidates, int PairedProcesses,
        IReadOnlyList<WorkloadOutcome> Outcomes, double? MinimumPairedMilliseconds, double? MaximumPairedMilliseconds, WorkloadCpu Cpu,
        WorkloadIo ReadIo, WorkloadIo WriteIo, WorkloadIo OtherIo, WorkloadMemory PrivateResident, WorkloadMemory PrivateCommit);
    internal sealed record PressureTriggerSummary(DateTimeOffset WindowStartedUtc, DateTimeOffset? WindowEndedUtc, DateTimeOffset TriggeredAtUtc,
        int FirstSlot, int TriggerSlot, int CoveredPolls, int CpuPressurePolls, int MemoryPressurePolls, int PageInputCoveredPolls, int PressureAndPageInputPolls,
        double CpuPercent, double RamUsedPercent, double CommitUsedPercent, double? PagesInputPerSecond, double? AvailableMemoryMiB);
    internal sealed record WorkloadSummary(BrainWorkloadResourceReport.Quality State, BrainWorkloadResourceReport.ObservationScope Scope,
        PressureTriggerSummary? PressureTrigger, DateTimeOffset? StartedUtc, DateTimeOffset? EndedUtc,
        double? ElapsedMilliseconds, bool? EnumerationComplete, bool? LimitReached, int? LogicalProcessorCount,
        IReadOnlyList<WorkloadGroup>? Groups, bool InitialCohortOnly, bool ApproximateStaggeredCpu, bool SeparateFromMonitoringWindow, bool SeparateFromTriggerPoll,
        bool AppIdentityOrActivityEstablished, bool DiskOrNetworkAttributionEstablished, bool CauseEstablished);
    internal sealed record GpuSegment(GpuResourceAvailability Availability, long? CommittedBytes, long? ResidentBytes);
    internal sealed record GpuAdapter(int LogicalOrdinal, int PhysicalOrdinal, GpuResourceVendor LogicalVendor, bool? LogicalIntegrated, GpuSegment Dedicated, GpuSegment Shared,
        GpuMemoryCapacityReading? Capacity, long? NominalDedicatedDifferenceBytes, GpuDedicatedMemoryPair? DedicatedPair, GpuMemoryClockReading? MemoryClock);
    internal sealed record GpuCoverage(int EnumeratedLogical, int ConfirmedHardwareLogical, int ExcludedSoftwareLogical, int UnresolvedLogical, int EnumeratedPhysical, int ValidDedicated, int ValidShared);
    internal sealed record GpuSummary(BrainGpuResourceReport.Quality State, GpuResourceReason? Reason, DateTimeOffset? CapturedUtc,
        GpuCoverage? Coverage, IReadOnlyList<GpuAdapter>? Adapters, bool SeparateFromMonitoringWindow, bool TargetAssociated, bool NativeFrameEvidence, bool CauseEstablished);
    internal enum OwnProcessScope { EntireOptiProcessDuringPassiveBrainCall }
    internal sealed record OwnProcessSummary(OwnProcessScope Scope, BrainOwnProcessOverhead.ReceiptState State,
        bool ObservationInterrupted, int AttemptedCheckpoints, int ValidCheckpoints, double? ElapsedSeconds,
        double? CpuMilliseconds, double? CpuMillisecondsPerSecond, long? FirstPrivateBytes, long? LastPrivateBytes,
        long? MaximumObservedPrivateBytes, bool IncludesOtherOptiActivity, bool IncrementalMonitoringCostEstablished,
        bool WholePcUtilizationEstablished, bool FramePerformanceEstablished);
    internal sealed record GameEligibilitySummary(BrainGameEligibilityState State, int? PlannedSlots, int? ObservedPassiveSlots,
        int? CpuCoveredPassiveSlots, int? AttemptedNativeReads, int? ValidNativeSnapshots, int? UnavailableNativeReads,
        int? DiscardedNativeReads, int? OverlapSkippedSlots, BrainGameEligibilityRole? CandidateRole,
        int? ConsecutivePressureIntervals, double? MinimumTotalCpuPercent, double? MinimumBackgroundShareOfTotalCpuPercent,
        bool ActionAuthorized, bool PerformanceEffectEstablished, bool ProtectedWorkloadQualityKnown);
    internal sealed record SecurityCenterSummary(SecurityEvidenceCoverage Coverage, SecurityCenterAntivirusHealth? Health);
    internal sealed record SecurityCurrentSummary(SecurityEvidenceCoverage Coverage, bool? Antivirus, bool? RealTime, int? ActiveTypes);
    internal sealed record SecurityEventsSummary(SecurityEvidenceCoverage Coverage, int? DetectionRecords, int? ActionRecords, int? ActionFailureRecords);
    internal sealed record SecuritySummary(DateTimeOffset ReadThroughUtc, DateTimeOffset AcceptedUtc, SecurityCenterSummary Center,
        SecurityCurrentSummary Defender, SecurityEventsSummary RetainedEvents24h, bool ScanStarted,
        bool RemediationEstablished, bool CauseEstablished);
    internal sealed record Summary(BrainMonitoringReport.ReceiptQuality Quality, BrainObservationReason? Reason,
        bool? ExtensionApproved, int? CompletedWindows, int? BudgetSeconds, double? ElapsedSeconds,
        DateTimeOffset? OverallStartedUtc, DateTimeOffset? FinalWindowStartedUtc, DateTimeOffset? OverallEndedUtc,
        CounterScope SystemCounterScope, bool ContinuousCoverageEstablished, bool TargetFrameEvidence,
        bool CauseEstablished, EventSummary? WholeRetainedEventContext,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] WorkloadSummary? WorkloadResources,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] GpuSummary? GpuResources,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] OwnProcessSummary? OwnProcessOverhead,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] GameEligibilitySummary? GameEligibility,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] SecuritySummary? SecurityEvidence,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] DevShareIdleHardware.Summary? IdleHardwareEvidence,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] DevShareIdleProcesses.Summary? IdleProcesses);
    internal static Summary? Project(BrainMonitoringReport report, MonitoringResult observation, ReliabilityResult? reliability,
        DateTimeOffset? created, bool includeRetainedEvents, bool includeWorkloadResources = false, bool includeGpuResources = false, bool includeSecurityEvidence = false, bool includeIdleHardwareEvidence = false)
    {
        if (!report.Matches(observation, reliability) || created is null || observation.EndedUtc > created.Value)
            return null;
        var events = includeRetainedEvents && report.RetainedEvents is { } e
            ? new EventSummary(e.Coverage, e.CompleteSources, e.Earlier?.Select(r => new EventRow(
                r.Source, r.EventId, r.State, r.EarlierRecords, r.FinalWindowRecords, r.OverallRecords)).ToArray(), true, false) : null;
        return new(report.Quality, report.Reason, report.ExtensionApproved, report.CompletedWindows, report.BudgetSeconds,
            report.ElapsedSeconds, report.OverallStartedUtc, report.FinalWindowStartedUtc, report.OverallEndedUtc,
            CounterScope.LastReturnedWindow, false, false, false, events,
            includeWorkloadResources && report.WorkloadResources is { } w && w.Matches(observation) &&
                (w.EndedUtc is null || w.EndedUtc <= created) ? ProjectWorkload(w) : null,
            includeGpuResources && report.GpuResources is { } g && g.Matches(observation) &&
                (g.CapturedUtc is null || g.CapturedUtc <= created) ? ProjectGpu(g) : null,
            report.OwnProcessOverhead is { } own ? ProjectOwnProcess(own) : null,
            includeWorkloadResources && report.GameEligibility is { } eligibility ? ProjectGameEligibility(eligibility) : null,
            includeSecurityEvidence ? ProjectSecurity(report, observation, created.Value) : null,
            includeIdleHardwareEvidence ? DevShareIdleHardware.Project(report,observation,reliability,created.Value) : null,
            includeWorkloadResources ? DevShareIdleProcesses.Project(report,observation,reliability,created.Value) : null);
    }
    private static SecuritySummary? ProjectSecurity(BrainMonitoringReport report, MonitoringResult observation, DateTimeOffset created)
    {
        if (report.Quality != BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds ||
            report.SecurityEvidence is not { } raw || report.SecurityAcceptedUtc is not { } accepted ||
            accepted > created || raw.ReadThroughUtc.UtcDateTime.Year is < 2000 or > 2100 ||
            accepted.UtcDateTime.Year is < 2000 or > 2100 ||
            !BrainSecurityResolution.MatchesWindow(raw, observation, accepted)) return null;
        var normalized = BrainSecurityResolution.Normalize(raw);
        // Defense in depth: no impossible Complete state is serialized even if another
        // caller constructs a malformed receipt. Excluded/unknown fields remain null.
        var c = normalized.SecurityCenter;
        var center = c.Coverage == SecurityEvidenceCoverage.Complete && c.Health.HasValue
            ? new SecurityCenterSummary(c.Coverage, c.Health)
            : new SecurityCenterSummary(c.Coverage == SecurityEvidenceCoverage.Complete ? SecurityEvidenceCoverage.Unavailable : c.Coverage, null);
        var d = normalized.Defender;
        var dCoverage = d.Coverage == SecurityEvidenceCoverage.Complete &&
            (!d.Antivirus.HasValue || !d.RealTime.HasValue || !d.ActiveTypes.HasValue) ? SecurityEvidenceCoverage.Partial : d.Coverage;
        var defender = new SecurityCurrentSummary(dCoverage, d.Antivirus, d.RealTime, d.ActiveTypes);
        var e = normalized.DefenderEvents24h;
        var eCoverage = e.Coverage == SecurityEvidenceCoverage.CompleteRetained &&
            (!e.DetectionRecords.HasValue || !e.ActionRecords.HasValue || !e.ActionFailureRecords.HasValue)
            ? SecurityEvidenceCoverage.Failed : e.Coverage;
        var events = eCoverage == SecurityEvidenceCoverage.Failed
            ? new SecurityEventsSummary(eCoverage, null, null, null)
            : new SecurityEventsSummary(eCoverage, e.DetectionRecords, e.ActionRecords, e.ActionFailureRecords);
        return new(raw.ReadThroughUtc.ToUniversalTime(), accepted.ToUniversalTime(), center, defender, events, false, false, false);
    }

    private static GameEligibilitySummary ProjectGameEligibility(BrainGameEligibilityReceipt r) => BrainGameEligibilityEvidence.HasMeasuredCounts(r)
        ? new(r.State, r.PlannedSlots, r.ObservedPassiveSlots, r.CpuCoveredPassiveSlots, r.AttemptedNativeReads,
            r.ValidNativeSnapshots, r.UnavailableNativeReads, r.DiscardedNativeReads, r.OverlapSkippedSlots, r.CandidateRole,
            r.ConsecutivePressureIntervals, r.MinimumTotalCpuPercent, r.MinimumBackgroundShareOfTotalCpuPercent, false, false, false)
        : new(r.State, null, null, null, null, null, null, null, null, null, null, null, null, false, false, false);
    private static OwnProcessSummary ProjectOwnProcess(BrainOwnProcessOverhead own) =>
        new(OwnProcessScope.EntireOptiProcessDuringPassiveBrainCall, own.State, own.ObservationInterrupted,
            own.AttemptedCheckpoints, own.ValidCheckpoints, own.ElapsedSeconds, own.CpuMilliseconds,
            own.CpuMillisecondsPerSecond, own.FirstPrivateBytes, own.LastPrivateBytes, own.MaximumObservedPrivateBytes,
            true, false, false, false);

    private static GpuSummary ProjectGpu(BrainGpuResourceReport g)
    {
        static GpuSegment Segment(BrainGpuResourceReport.Segment s) => new(s.Availability, s.CommittedBytes, s.ResidentBytes);
        var c = g.Coverage;
        return new(g.State, g.Reason, g.CapturedUtc, c is null ? null : new(c.EnumeratedLogical, c.ConfirmedHardwareLogical,
            c.ExcludedSoftwareLogical, c.UnresolvedLogical, c.EnumeratedPhysical, c.ValidDedicated, c.ValidShared),
            g.Adapters?.Select(a => new GpuAdapter(a.LogicalOrdinal, a.PhysicalOrdinal, a.LogicalVendor, a.LogicalIntegrated,
                Segment(a.Dedicated), Segment(a.Shared), a.Capacity is { } cap ? cap with { } : null,
                a.NominalDedicatedDifferenceBytes, a.DedicatedPair is { } pair ? pair with { } : null,
                a.MemoryClock is { } clock ? clock with { } : null)).ToArray(), true, false, false, false);
    }
    private static WorkloadSummary ProjectWorkload(BrainWorkloadResourceReport w)
    {
        static WorkloadIo Io(BrainWorkloadResourceReport.IoMetric m) => new(m.Covered, m.TransferBytes);
        static WorkloadMemory Memory(BrainWorkloadResourceReport.MemoryMetric m) => new(m.Covered, m.FirstBytes, m.LastBytes);
        var trigger = w.PressureTrigger is { } t ? new PressureTriggerSummary(t.WindowStartedUtc, t.WindowEndedUtc, t.TriggeredAtUtc,
            t.FirstSlot, t.TriggerSlot, t.CoveredPolls, t.CpuPressurePolls, t.MemoryPressurePolls, t.PageInputCoveredPolls, t.PressureAndPageInputPolls,
            t.CpuPercent, t.RamUsedPercent, t.CommitUsedPercent, t.PagesInputPerSecond, t.AvailableMemoryMiB) : null;
        return new(w.State, w.Scope, trigger, w.StartedUtc, w.EndedUtc, w.ElapsedMilliseconds, w.EnumerationComplete, w.LimitReached, w.LogicalProcessorCount,
            w.Groups?.Select(g => new WorkloadGroup(g.Class, g.InitialCandidates, g.PairedProcesses,
                g.Outcomes.Select(o => new WorkloadOutcome(o.Outcome, o.Count)).ToArray(), g.MinimumPairedMilliseconds,
                g.MaximumPairedMilliseconds, new(g.Cpu.Covered, g.Cpu.CapacityPercent, g.Cpu.InconsistentAggregate),
                Io(g.ReadIo), Io(g.WriteIo), Io(g.OtherIo), Memory(g.PrivateResident), Memory(g.PrivateCommit))).ToArray(),
            true, true, w.Scope == BrainWorkloadResourceReport.ObservationScope.PostWindow, true, false, false, false);
    }
}
