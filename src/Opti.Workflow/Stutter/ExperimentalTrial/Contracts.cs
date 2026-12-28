namespace Opti.Workflow.Stutter.ExperimentalTrial;

// The only public entry point accepts one of these fixed, invented fixtures.
public enum TrialDemoScenario
{
    VerifiedSyntheticImprovement = 1,
    NoSyntheticImprovement,
    IncompleteEvidence,
    ImportedReport,
    MonitorAll,
    ProtectedContext,
    NoConsent,
    Cancelled,
    ExternalSyntheticChange,
    UnconfirmedReadback,
}

public enum TrialDemoOutcome
{
    NoAction, RecommendationOnly, TrialReverted, TrialEffectObservedAndReverted, RecoveryReviewRequired,
}

public enum TrialDemoReason
{
    None, UnsupportedSource, IncompleteEvidence, ProtectedContext, OwnershipUnconfirmed, InvalidFixture,
    Busy, ConsentDeclined, ConsentExpired, ConsentNotCurrent, SnapshotChanged, Cancelled, TimedOut,
    JournalUnconfirmed, ApplyRefused, ApplyUnconfirmed, ComparisonInsufficient, NoVerifiedImprovement,
    SyntheticImprovement, ExternalValueChanged, RestoreUnconfirmed, TrialNotActive,
}

public enum TrialDemoComparison { NotRun, Insufficient, NoVerifiedImprovement, HypotheticalImprovement }

/// <summary>Separate synthetic receipts, never permission to apply or infer a native effect.</summary>
public sealed class TrialDemoReceipt
{
    internal TrialDemoReceipt(TrialDemoOutcome outcome, TrialDemoReason reason, bool intent, bool readback,
        TrialDemoComparison comparison, bool restoreReadback, bool retired)
        => (Outcome, Reason, IntentConfirmed, ApplyReadbackVerified, Comparison, RollbackReadbackVerified, JournalRetired)
            = (outcome, reason, intent, readback, comparison, restoreReadback, retired);

    public TrialDemoOutcome Outcome { get; }
    public TrialDemoReason Reason { get; }
    public bool IntentConfirmed { get; }
    public bool ApplyReadbackVerified { get; }
    public TrialDemoComparison Comparison { get; }
    public bool RollbackReadbackVerified { get; }
    public bool JournalRetired { get; }
    public bool IsSimulated => true;
    public bool IsNativeEvidence => false;
    public bool IsComparable => false;
}

// Internal fixture-only vocabulary: no process identifier, path, registry target or native command.
internal enum TrialSource { Unknown, SyntheticTargeted, ImportedReport, MonitorAll, NativeUnspecified }
internal enum TrialValue { Original, Temporary }
internal enum FakeWriteBehavior { Accepted, Refused, Unconfirmed, AcceptedWithoutChange }
internal enum FakeWriteResult { Refused, Accepted, Unconfirmed }

internal readonly record struct TrialTarget(int Fixture, long Lifetime)
{
    public bool IsValid => Fixture > 0 && Lifetime > 0;
}

internal readonly record struct TrialContext(TrialSource Source, bool Complete, bool Eligible, bool OwnerVerified);
internal readonly record struct TrialSnapshot(TrialTarget Target, long Revision, TrialValue Value, Guid? Owner);
internal readonly record struct TrialBaseline(TrialTarget Target, long SampleId, long ObservedAt, double Milliseconds, bool Independent, bool Complete);
internal readonly record struct TrialAfter(Guid TrialId, TrialTarget Target, long SampleId, long ObservedAt,
    double Milliseconds, bool Independent, bool Complete, bool SameScenario, bool NoRegression);

internal sealed record OfflineTrialPlan(TrialSnapshot Before, TrialContext Context, TrialBaseline Baseline,
    double MinimumRelativeImprovement, long ReviewedAt);
internal sealed record OfflineTrialConsent(OfflineTrialPlan Plan, long ApprovedAt);

internal sealed record TrialIntent(Guid Id, TrialSnapshot Before)
{
    internal TrialSnapshot Applied => new(Before.Target, checked(Before.Revision + 1), TrialValue.Temporary, Id);
    internal TrialSnapshot Restored => new(Before.Target, checked(Before.Revision + 2), Before.Value, null);
}

internal readonly record struct TrialReview(OfflineTrialPlan? Plan, TrialDemoReason Reason);
internal readonly record struct TrialStart(bool AwaitingComparison, TrialDemoReceipt? Receipt);
