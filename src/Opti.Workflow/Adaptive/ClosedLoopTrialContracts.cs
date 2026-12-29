using Opti.Measure.Stats;
using Opti.Native;
using Opti.Workflow.Adaptive.EcoQos;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Workflow.Adaptive;

// Fixed presentation-only contract; the local approval/owner/handle never leaves the coordinator.
public enum ClosedLoopTrialApp { Paint, Photos }
public enum ClosedLoopTrialSetting { EcoQos }
public enum ClosedLoopTrialPhase { Unavailable, Preparing, AwaitingApproval, Applying, Comparing, RetainingWithinLease, Restoring, Finished }
public enum ClosedLoopTrialOutcome { Unavailable, NotStarted, Completed, Stopped, RecoveryRequired }
public enum ClosedLoopTrialEffect { NotMeasured, Inconclusive, RepeatedResourceRelief, RegressionOrQualityUnconfirmed }
public enum ClosedLoopTrialRestoration { NotRequired, OriginalObserved, ProcessExited, Restored, Unconfirmed }

/// <summary>One local, expiring approval. Only the exact offered object is accepted; no PID, name,
/// journal or owner token can be supplied by a screen or serialized into a report.</summary>
public sealed class ClosedLoopTrialOffer
{
    internal ClosedLoopTrialOffer(ClosedLoopTrialScope scope, ClosedLoopBaseline baseline, EcoQosLeaseReview leaseReview,
        long preparedTick, DateTimeOffset expiresAtUtc, int budgetSeconds)
    {
        if (scope.Target.App is not (BackgroundFocusApp.Paint or BackgroundFocusApp.Photos) || budgetSeconds is <1 or >60)
            throw new ArgumentException("Invalid scoped trial offer.");
        (Scope, Baseline, LeaseReview, PreparedTick, ApprovalExpiresAtUtc, MaximumTrialSeconds) =
            (scope, baseline, leaseReview, preparedTick, expiresAtUtc, budgetSeconds);
    }
    internal ClosedLoopTrialScope Scope { get; }
    internal ClosedLoopBaseline Baseline { get; }
    internal EcoQosLeaseReview LeaseReview { get; }
    internal long PreparedTick { get; }
    public ClosedLoopTrialApp App => Scope.Target.App == BackgroundFocusApp.Paint ? ClosedLoopTrialApp.Paint : ClosedLoopTrialApp.Photos;
    public ClosedLoopTrialSetting Setting => ClosedLoopTrialSetting.EcoQos;
    public int MaximumTrialSeconds { get; }
    public DateTimeOffset ApprovalExpiresAtUtc { get; }
}

/// <summary>Bounded, safe terminal projection. A resource comparison cannot establish game frame
/// rate, latency or net benefit. Current disconnected adapters are not native evidence.</summary>
public sealed record ClosedLoopTrialReceipt(ClosedLoopTrialOutcome Outcome, ClosedLoopTrialEffect Effect,
    ClosedLoopTrialRestoration Restoration, bool ApplyReadbackConfirmed, bool PendingJournal,
    int ComparablePairs = 0, bool RetainedWithinLease = false)
{
    public bool IsNativeEvidence => false;
    public bool CanClaimFps => false;
    public bool CanKeepAutomatically => false;
}

// Internal entry seam: Responsive's actual one-shot, owner-bound eligibility capability is passed
// by method group (TryTakeForReview). Neither GameReserve's data-only candidate nor a UI is a supplier.
internal delegate bool TakeClosedLoopEligibility(out ForegroundGame game, out BackgroundFocusProcess target);
internal sealed record ClosedLoopTrialAdmission(object Owner, BrainObservationResult Brain, MonitoringResult Final,
    ReliabilityResult Reliability, BrainMonitoringReport AcceptedReport, DiagnosticDecisionResult Decision,
    Func<bool> OwnerStillCurrent, CancellationToken OwnerLifetime, TakeClosedLoopEligibility TakeEligibility)
{
    public override string ToString() => "Local accepted trial admission";
}

internal sealed class ClosedLoopTrialScope(ClosedLoopTrialAdmission admission, ForegroundGame game, BackgroundFocusProcess target)
{
    internal ClosedLoopTrialAdmission Admission { get; } = admission;
    internal ForegroundGame Game { get; } = game;
    internal BackgroundFocusProcess Target { get; } = target;
    public override string ToString() => "Local scoped trial";
}

internal enum ClosedLoopObservationStage { BaselineFirst, BaselineSecond, CandidateFirst, CandidateSecond, Retention }
internal sealed record ClosedLoopProtectedMetric(AdaptiveAuxMetric Metric, double? Value);

/// <summary>Internal fixed resource receipt from a separately verified same-lifetime source.
/// The provider must read a held exact identity independently of ReviewBackground's SystemManaged
/// filter; a disappeared target is missing evidence, never measured CPU relief. Protected workloads,
/// scene and settings IDs are local assertions requiring independent qualification. No current live
/// adapter satisfies this contract; fixtures may exercise it but cannot produce native evidence.</summary>
internal sealed record ClosedLoopResourceWindow(ClosedLoopTrialScope Scope, ClosedLoopObservationStage Stage,
    Guid CaptureId, Guid WorkloadKey, Guid QualityKey, DateTimeOffset StartedUtc, DateTimeOffset EndedUtc,
    long StartedTick, long EndedTick, int CoveredIntervals, int MissingIntervals, BackgroundEfficiency TargetSetting,
    bool IndependentHeldRead, bool SameSceneAndQualityVerified, bool ForegroundContinuityVerified,
    bool PowerContinuousVerified, bool? OnAcPower, AdaptiveThermalState ThermalState,
    bool ProtectedScopeVerified, bool ProtectedContinuityVerified, bool TargetDisjointFromProtectedVerified,
    bool OtherAppsUnchangedVerified, AdaptiveProtectedWorkload ProtectedWorkloads,
    double SystemBusyPercent, double GameSharePercent, double TargetSharePercent,
    IReadOnlyList<ClosedLoopProtectedMetric> ProtectedMetrics)
{
    // Fresh opaque identity of the *same retained independent read target and monotonic clock scope*,
    // minted by that qualified acquisition owner before the policy change. Never derive from PID,
    // names, earlier eligibility snapshots, or a reopened target. A key alone is not source proof.
    internal Guid HeldReadSourceKey { get; init; }
    public override string ToString() => "Local bounded resource window";
}

/// <summary>Already observed bounded baseline pair within the accepted Brain window, not a new
/// pre-consent read. ScopeLost must signal loss of the exact owning context/focus/lifetime.</summary>
internal sealed record ClosedLoopBaseline(ClosedLoopResourceWindow First, ClosedLoopResourceWindow Second,
    CancellationToken ScopeLost)
{
    public override string ToString() => "Local accepted resource baseline";
}

internal interface IClosedLoopObservationPort
{
    bool IsReady { get; }
    ClosedLoopBaseline? TryReadAcceptedBaseline(ClosedLoopTrialScope scope);
    // Read-only, bounded; no setters, rescheduling, native capture activation or fake zero on missing target.
    // A verified future source must supply prompt scope loss cancellation independently of this operation.
    ValueTask<ClosedLoopResourceWindow?> ObserveAsync(ClosedLoopTrialScope scope, ClosedLoopObservationStage stage,
        TimeSpan maximumDuration, CancellationToken token);
}
