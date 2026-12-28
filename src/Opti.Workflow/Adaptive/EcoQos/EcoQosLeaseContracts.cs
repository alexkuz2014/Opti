using Opti.Core.Stutter;
using Opti.Native;

namespace Opti.Workflow.Adaptive.EcoQos;

// A safe presentation receipt only. No process/window/account/boot identifiers, raw journal values
// or arbitrary text leave this contract. The new provider is deliberately not deployed.
public enum EcoQosLeaseOutcome { Idle, NotStarted, Active, OriginalObserved, ProcessExited, Restored, RecoveryRequired, Unavailable }
public enum EcoQosLeaseReason
{
    None, ProviderUnavailable, Busy, InvalidScope, TargetIneligible, ConsentNotCurrent, ConsentExpired,
    Cancelled, LeaseNotCurrent, ScopeChanged, ClockChanged, JournalUnverified, JournalPending, CapacityReached,
    OriginalNotConfirmed, AppliedStateUnconfirmed, ApplyRefused, ApplyUnconfirmed, ExternalChange,
    RestoreRefused, RestoreUnconfirmed, StartupIntentPending, StartupAppliedPending, StartupRestorePending,
    FocusLost, DeadlineReached, Requested, Shutdown, OriginalVerified, OriginalLifetimeEnded,
}

public sealed record EcoQosLeaseReceipt(EcoQosLeaseOutcome Outcome, EcoQosLeaseReason Reason = EcoQosLeaseReason.None,
    GameReserveRecoveryTrigger? Trigger = null, bool IntentDurable = false, bool AppliedReadbackConfirmed = false,
    bool AppliedReceiptDurable = false, bool RestoreReadbackConfirmed = false, bool JournalRetired = false,
    bool PendingJournal = false)
{
    public bool CanContinue => Outcome == EcoQosLeaseOutcome.Active && IntentDurable && AppliedReadbackConfirmed && AppliedReceiptDurable && PendingJournal;
    public bool Restored => Outcome == EcoQosLeaseOutcome.Restored && RestoreReadbackConfirmed && JournalRetired && !PendingJournal;
    public bool IsNativeEvidence => false;
    public bool CanActivateProduct => false;
    public bool CanClaimPerformanceEffect => false;
}

/// <summary>There is no production native/custody adapter or activation flag for this automatic trial.</summary>
public static class EcoQosTrialAvailability
{
    public static bool ProductAvailable => false;
}

// Opaque verified local account/boot/controller identity, not a hash of a process name or a guessed user.
// A future provider must independently attest these values; the only current inputs are synthetic fixtures.
internal readonly record struct EcoQosOwnerScope(Guid Boot, Guid Owner, Guid ControllerSession, uint InteractiveSession)
{
    internal bool IsValid => Boot != Guid.Empty && Owner != Guid.Empty && ControllerSession != Guid.Empty && InteractiveSession != 0;
    public override string ToString() => "Local owner scope";
}

internal sealed record EcoQosTrialContext(EcoQosOwnerScope Owner, ReplayProcessIdentity? Game, bool OwnerVerified, bool ForegroundConfirmed)
{
    internal bool Eligible => OwnerVerified && Owner.IsValid && Game is { IsValid: true } && ForegroundConfirmed;
    public override string ToString() => "Local trial context";
}

// The only allowed state change. No memory priority, HIGH_QOS, other masks or arbitrary setting API.
internal readonly record struct EcoQosPowerTuple(uint Version, uint ControlMask, uint StateMask)
{
    internal static readonly EcoQosPowerTuple Original = new(1, 0, 0);
    internal static readonly EcoQosPowerTuple Applied = new(1, 1, 1);
}

// Only the app/lifetime/session fields necessary to recognize the original process survive in the
// private journal. HWND is held in-process, never persisted or exported.
internal readonly record struct EcoQosDurableTarget(BackgroundFocusApp App, int Pid, long CreatedFileTime, uint Session)
{
    internal bool IsValid => App is BackgroundFocusApp.Paint or BackgroundFocusApp.Photos && Pid > 0 && CreatedFileTime > 0 && Session > 0;
    internal static EcoQosDurableTarget From(BackgroundFocusProcess process) => new(process.App, process.ProcessId, process.CreatedFileTime, process.SessionId);
    public override string ToString() => "Local process lifetime";
}

/// <summary>A provider must independently establish the exact held target, owner and policy revision.
/// The Windows BackgroundFocusTarget API does not expose a revision/owner-CAS guarantee; there is no
/// real adapter. The synthetic seam deliberately models an atomic conditional transition so a same-
/// value external write is not misattributed to Opti. A guessed revision is not sufficient.</summary>
internal sealed record EcoQosTargetObservation(BackgroundFocusProcess Identity, EcoQosOwnerScope Owner,
    EcoQosPowerTuple? Policy, bool? IsBackground, long Revision, Guid? OwnedLease = null, bool OriginalLifetimeExited = false)
{
    internal bool KnownRevision => Revision is > 0 and <= long.MaxValue - 2 && OwnedLease != Guid.Empty;
    public override string ToString() => "Held target observation";
}

internal interface IEcoQosLeaseTarget : IDisposable
{
    BackgroundFocusProcess Identity { get; }
    EcoQosTargetObservation? Read();
    // These are conditional exact expected-state operations, not general process writes. A native
    // IBackgroundFocusTarget alone cannot satisfy this contract. Refused/unknown are never retried.
    BackgroundFocusWrite EnableFromSystemManaged(EcoQosTargetObservation expected, Guid lease);
    BackgroundFocusWrite RestoreSystemManaged(EcoQosTargetObservation expected, Guid lease);
}

internal enum EcoQosTrialSourceKind { Unavailable, SyntheticFixture }
internal interface IEcoQosTrialSource
{
    EcoQosTrialSourceKind Kind { get; }
    EcoQosTrialContext? ReadContext();
    IReadOnlyList<BackgroundFocusProcess>? ReviewTargets();
    IEcoQosLeaseTarget? OpenExact(BackgroundFocusProcess expected);
}

internal sealed class EcoQosLeaseReview(BackgroundFocusProcess target, EcoQosTrialContext context,
    TimeSpan duration, DateTimeOffset reviewedUtc, long reviewedTick)
{
    internal BackgroundFocusProcess Target { get; } = target;
    internal EcoQosTrialContext Context { get; } = context;
    internal TimeSpan Duration { get; } = duration;
    internal DateTimeOffset ReviewedUtc { get; } = reviewedUtc;
    internal long ReviewedTick { get; } = reviewedTick;
    public override string ToString() => "Single local trial review";
}
internal sealed class EcoQosLeaseConsent(EcoQosLeaseReview review, DateTimeOffset approvedUtc, long approvedTick)
{
    internal EcoQosLeaseReview Review { get; } = review;
    internal DateTimeOffset ApprovedUtc { get; } = approvedUtc;
    internal long ApprovedTick { get; } = approvedTick;
    public override string ToString() => "Single local trial consent";
}
internal sealed class EcoQosLeaseHandle(Guid id, DateTimeOffset deadlineUtc)
{
    internal Guid Id { get; } = id;
    internal DateTimeOffset DeadlineUtc { get; } = deadlineUtc;
    public override string ToString() => "Single local trial lease";
}
internal sealed record EcoQosLeaseStart(EcoQosLeaseHandle? Lease, EcoQosLeaseReceipt Receipt);

internal interface IEcoQosTrialLeasePort
{
    EcoQosLeaseReview? Review(BackgroundFocusProcess target, TimeSpan duration);
    EcoQosLeaseConsent? Authorize(EcoQosLeaseReview review, bool explicitlyApproved);
    ValueTask<EcoQosLeaseStart> ClaimAndApplyAsync(EcoQosLeaseConsent consent, CancellationToken ct = default);
    ValueTask<EcoQosLeaseReceipt> PollAsync(EcoQosLeaseHandle lease, GameReserveRecoveryTrigger trigger, CancellationToken ct = default);
    ValueTask<EcoQosLeaseReceipt> RestoreAsync(EcoQosLeaseHandle lease, GameReserveRecoveryTrigger reason);
    ValueTask<EcoQosLeaseReceipt> ShutdownAsync();
    EcoQosLeaseReceipt ReviewStartup();
}

internal sealed record EcoQosLeaseIntent(Guid Lease, EcoQosOwnerScope Owner, ReplayProcessIdentity Game,
    EcoQosDurableTarget Target, DateTimeOffset StartedUtc, DateTimeOffset DeadlineUtc, long OriginalRevision)
{
    internal static readonly TimeSpan MaximumDuration = TimeSpan.FromSeconds(60);
    internal static bool ValidUtc(DateTimeOffset utc) => utc.Offset == TimeSpan.Zero && utc.Year is >= 2000 and <= 2100;
    internal bool IsValid => Lease != Guid.Empty && Owner.IsValid && Game.IsValid && Target.IsValid &&
        Target.Session == Owner.InteractiveSession && Target.Pid != Game.Pid && ValidUtc(StartedUtc) && ValidUtc(DeadlineUtc) &&
        DeadlineUtc > StartedUtc && DeadlineUtc - StartedUtc <= MaximumDuration && DeadlineUtc - StartedUtc >= TimeSpan.FromSeconds(1) &&
        Target.CreatedFileTime <= StartedUtc.ToFileTime() && OriginalRevision is > 0 and <= long.MaxValue - 2;
    public override string ToString() => "Private local trial intent";
}
