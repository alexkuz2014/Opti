using Opti.Native;
using Opti.Workflow.Game;

namespace Opti.Workflow.Adaptive.EcoQos;

/// <summary>Single synthetic-only, bounded EcoQoS trial with persistent before-write and before-restore
/// receipts. There is deliberately no Windows/native adapter. The caller owns scheduling and invokes
/// Poll/Shutdown; a frozen caller/provider cannot give a hard-time restoration guarantee.</summary>
internal sealed class EcoQosTrialLeasePort : IEcoQosTrialLeasePort, IDisposable
{
    internal static readonly TimeSpan ReviewLifetime = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan ConsentLifetime = TimeSpan.FromSeconds(15);
    private readonly IEcoQosTrialSource _source;
    private readonly EcoQosLeaseJournal _journal;
    private readonly BackgroundActionGate _actions;
    private readonly TimeProvider _clock;
    private readonly object _sync = new();
    private bool _closed, _needsRecoveryReview;
    private EcoQosLeaseReview? _review;
    private EcoQosLeaseConsent? _consent;
    private Active? _active;
    private EcoQosLeaseReceipt _receipt = new(EcoQosLeaseOutcome.Idle);

    private sealed class Active(EcoQosLeaseReview review, IEcoQosLeaseTarget target, IDisposable gate,
        EcoQosJournalRecord record, long startedTick)
    {
        internal EcoQosLeaseReview Review { get; } = review;
        internal IEcoQosLeaseTarget Target { get; } = target;
        internal IDisposable Gate { get; } = gate;
        internal EcoQosJournalRecord Record { get; set; } = record;
        internal EcoQosLeaseIntent Intent => Record.Intent;
        internal EcoQosLeaseHandle Handle { get; } = new(record.Intent.Lease, record.Intent.DeadlineUtc);
        internal long StartedTick { get; } = startedTick;
        internal bool AppliedReadback, AppliedDurable, RestoreReadback, ApplyAttempted, RestoreAttempted, Poisoned;
    }

    internal EcoQosTrialLeasePort(IEcoQosTrialSource source, EcoQosLeaseJournal journal, BackgroundActionGate actions, TimeProvider? clock = null)
        => (_source, _journal, _actions, _clock) = (source, journal, actions, clock ?? TimeProvider.System);

    public EcoQosLeaseReview? Review(BackgroundFocusProcess target, TimeSpan duration)
    {
        lock (_sync)
        {
            _review = null; _consent = null;
            if (_closed || _active is not null || _actions.IsHeld || !JournalReady() ||
                duration < TimeSpan.FromSeconds(1) || duration > EcoQosLeaseIntent.MaximumDuration ||
                !TryClock(out var now, out var tick) || ReadContext() is not { Eligible: true } scope ||
                !EligibleTarget(scope, target)) return null;
            return _review = new(target, scope, duration, now, tick);
        }
    }

    public EcoQosLeaseConsent? Authorize(EcoQosLeaseReview review, bool explicitlyApproved)
    {
        lock (_sync)
        {
            if (_closed || !ReferenceEquals(_review, review)) return null;
            _review = null; _consent = null;
            if (!explicitlyApproved || _active is not null || _actions.IsHeld || !JournalReady() ||
                !FreshReview(review) || !TryClock(out var now, out var tick)) return null;
            return _consent = new(review, now, tick);
        }
    }

    public ValueTask<EcoQosLeaseStart> ClaimAndApplyAsync(EcoQosLeaseConsent consent, CancellationToken ct = default)
    {
        lock (_sync) return ValueTask.FromResult(BeginLocked(consent, ct));
    }

    private EcoQosLeaseStart BeginLocked(EcoQosLeaseConsent consent, CancellationToken ct)
    {
        if (_closed || _active is not null || consent is null || !ReferenceEquals(_consent, consent))
            return StartRejected(EcoQosLeaseReason.ConsentNotCurrent);
        _consent = null; // single-use even if the remaining checks refuse the trial
        if (ct.IsCancellationRequested) return StartRejected(EcoQosLeaseReason.Cancelled);
        if (!FreshConsent(consent)) return StartRejected(EcoQosLeaseReason.ConsentExpired);
        if (!JournalReady()) return new(null, _receipt);
        IDisposable? gate = _actions.TryAcquire();
        if (gate is null) return StartRejected(EcoQosLeaseReason.Busy);
        IEcoQosLeaseTarget? target = null;
        try
        {
            var review = consent.Review;
            if (!FreshConsent(consent) || ct.IsCancellationRequested) return StartRejected(EcoQosLeaseReason.ScopeChanged);
            target = OpenExact(review.Target);
            if (target is null || ReadTarget(target, review) is not { } original || !OriginalForStart(original) ||
                !FreshConsent(consent) || !TryClock(out var now, out var tick) || ct.IsCancellationRequested)
                return StartRejected(EcoQosLeaseReason.OriginalNotConfirmed);
            var intent = new EcoQosLeaseIntent(Guid.NewGuid(), review.Context.Owner, review.Context.Game!.Value,
                EcoQosDurableTarget.From(review.Target), now, now + review.Duration, original.Revision);
            if (_journal.TryBegin(intent) is not { } record)
            {
                _needsRecoveryReview = true;
                return new(null, _receipt = JournalProblem()); // no target write is permitted on an uncertain intent
            }
            var active = _active = new(review, target, gate, record, tick);
            gate = null; target = null;

            // Reverify the exact durable intent AND actual held state immediately before the single apply.
            if (!_journal.IsPending(record)) return new(null, Poison(active, EcoQosLeaseReason.JournalUnverified));
            var before = ReadTarget(active.Target, review);
            if (before != original || !FreshConsent(consent) || Expired(active, out _) || ct.IsCancellationRequested)
                return new(null, RetireWithoutApply(active, ct.IsCancellationRequested ? EcoQosLeaseReason.Cancelled : EcoQosLeaseReason.ScopeChanged));
            active.ApplyAttempted = true;
            var write = Write(() => active.Target.EnableFromSystemManaged(original, intent.Lease));
            var applied = ReadTarget(active.Target, review); // separate observed state, not the desired value or ACK
            active.AppliedReadback = write == BackgroundFocusWrite.Accepted && IsExactApplied(active, applied);
            if (!active.AppliedReadback)
                return new(null, Poison(active, write == BackgroundFocusWrite.Refused ? EcoQosLeaseReason.ApplyRefused : EcoQosLeaseReason.ApplyUnconfirmed));
            if (_journal.TryAdvance(record, EcoQosJournalPhase.Applied) is not { } durableApplied)
                return new(null, Poison(active, EcoQosLeaseReason.JournalUnverified));
            active.Record = durableApplied;
            active.AppliedDurable = true;

            // Cancellation/focus/expiry after a proved apply still permits only the same owned bounded
            // restore. No cancellation token is passed to the recovery operation itself.
            var observed = PollLocked(active.Handle, GameReserveRecoveryTrigger.ActiveForeground, ct);
            return new(observed.CanContinue ? active.Handle : null, observed);
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return _active is { } active ? new(null, Poison(active, EcoQosLeaseReason.AppliedStateUnconfirmed))
                : StartRejected(EcoQosLeaseReason.ProviderUnavailable);
        }
        finally { DisposeQuiet(target); DisposeQuiet(gate); }
    }

    public ValueTask<EcoQosLeaseReceipt> PollAsync(EcoQosLeaseHandle lease, GameReserveRecoveryTrigger trigger, CancellationToken ct = default)
    {
        lock (_sync) return ValueTask.FromResult(PollLocked(lease, trigger, ct));
    }

    private EcoQosLeaseReceipt PollLocked(EcoQosLeaseHandle lease, GameReserveRecoveryTrigger trigger, CancellationToken ct)
    {
        if (_active is not { } active || !ReferenceEquals(active.Handle, lease) || !Enum.IsDefined(trigger) || trigger == GameReserveRecoveryTrigger.StartupRecovery)
            return new(EcoQosLeaseOutcome.NotStarted, EcoQosLeaseReason.LeaseNotCurrent, PendingJournal: _journal.Read().MayHavePending);
        if (active.Poisoned) return _receipt;
        if (!active.AppliedDurable || !_journal.IsPending(active.Record)) return Poison(active, EcoQosLeaseReason.JournalUnverified, trigger);
        if (ReadContext() is not { } context || !SameOwner(active, context)) return Poison(active, EcoQosLeaseReason.ScopeChanged, trigger);
        var state = ReadTarget(active.Target, active.Review);
        if (IsExited(state)) return Retire(active, EcoQosRetirement.OriginalLifetimeExited, EcoQosLeaseOutcome.ProcessExited, EcoQosLeaseReason.OriginalLifetimeEnded, trigger);
        if (IsOriginalAfterApply(active, state)) return Retire(active, EcoQosRetirement.OriginalObserved, EcoQosLeaseOutcome.OriginalObserved, EcoQosLeaseReason.OriginalVerified, trigger);
        if (!IsExactApplied(active, state)) return Poison(active, state is null || state.Policy is null ? EcoQosLeaseReason.AppliedStateUnconfirmed : EcoQosLeaseReason.ExternalChange, trigger);

        EcoQosLeaseReason reason = TriggerReason(trigger);
        if (ct.IsCancellationRequested) { trigger = GameReserveRecoveryTrigger.Stop; reason = EcoQosLeaseReason.Cancelled; }
        else if (Expired(active, out var clockChanged)) { trigger = GameReserveRecoveryTrigger.Deadline; reason = clockChanged ? EcoQosLeaseReason.ClockChanged : EcoQosLeaseReason.DeadlineReached; }
        else if (trigger == GameReserveRecoveryTrigger.ActiveForeground && (context.Game != active.Intent.Game || !context.ForegroundConfirmed || state!.IsBackground != true))
        { trigger = GameReserveRecoveryTrigger.FocusLost; reason = EcoQosLeaseReason.FocusLost; }
        if (trigger == GameReserveRecoveryTrigger.ActiveForeground)
            return _receipt = Receipt(active, EcoQosLeaseOutcome.Active, EcoQosLeaseReason.None, trigger);
        return RestoreLocked(active, trigger, reason);
    }

    public ValueTask<EcoQosLeaseReceipt> RestoreAsync(EcoQosLeaseHandle lease, GameReserveRecoveryTrigger reason)
    {
        lock (_sync)
        {
            if (reason is GameReserveRecoveryTrigger.ActiveForeground or GameReserveRecoveryTrigger.StartupRecovery || !Enum.IsDefined(reason))
                return ValueTask.FromResult(new EcoQosLeaseReceipt(EcoQosLeaseOutcome.NotStarted, EcoQosLeaseReason.LeaseNotCurrent, PendingJournal: _journal.Read().MayHavePending));
            return ValueTask.FromResult(PollLocked(lease, reason, default));
        }
    }

    private EcoQosLeaseReceipt RestoreLocked(Active active, GameReserveRecoveryTrigger trigger, EcoQosLeaseReason reason)
    {
        if (active.Poisoned || active.RestoreAttempted || !active.AppliedDurable) return Poison(active, EcoQosLeaseReason.RestoreUnconfirmed, trigger);
        if (_journal.TryAdvance(active.Record, EcoQosJournalPhase.RestoreIntent) is not { } restoreIntent)
            return Poison(active, EcoQosLeaseReason.JournalUnverified, trigger);
        active.Record = restoreIntent;
        if (!_journal.IsPending(restoreIntent) || ReadContext() is not { } context || !SameOwner(active, context))
            return Poison(active, EcoQosLeaseReason.ScopeChanged, trigger);
        var state = ReadTarget(active.Target, active.Review);
        if (IsExited(state)) return Retire(active, EcoQosRetirement.OriginalLifetimeExited, EcoQosLeaseOutcome.ProcessExited, EcoQosLeaseReason.OriginalLifetimeEnded, trigger);
        if (IsOriginalAfterApply(active, state)) return Retire(active, EcoQosRetirement.OriginalObserved, EcoQosLeaseOutcome.OriginalObserved, EcoQosLeaseReason.OriginalVerified, trigger);
        if (!IsExactApplied(active, state)) return Poison(active, state is null || state.Policy is null ? EcoQosLeaseReason.RestoreUnconfirmed : EcoQosLeaseReason.ExternalChange, trigger);
        active.RestoreAttempted = true;
        var result = Write(() => active.Target.RestoreSystemManaged(state!, active.Intent.Lease));
        var observed = ReadTarget(active.Target, active.Review);
        active.RestoreReadback = result == BackgroundFocusWrite.Accepted && observed is { OriginalLifetimeExited: false, Policy: { } policy, OwnedLease: null } &&
            policy == EcoQosPowerTuple.Original && observed.Revision == active.Intent.OriginalRevision + 2;
        if (!active.RestoreReadback)
            return Poison(active, result == BackgroundFocusWrite.Refused ? EcoQosLeaseReason.RestoreRefused : EcoQosLeaseReason.RestoreUnconfirmed, trigger);
        return Retire(active, EcoQosRetirement.Restored, EcoQosLeaseOutcome.Restored, reason, trigger);
    }

    private EcoQosLeaseReceipt RetireWithoutApply(Active active, EcoQosLeaseReason reason)
    {
        if (active.ApplyAttempted || ReadContext() is not { } context || !SameOwner(active, context) || !_journal.IsPending(active.Record))
            return Poison(active, EcoQosLeaseReason.JournalUnverified);
        var actual = ReadTarget(active.Target, active.Review);
        if (IsExited(actual)) return Retire(active, EcoQosRetirement.OriginalLifetimeExited, EcoQosLeaseOutcome.ProcessExited, EcoQosLeaseReason.OriginalLifetimeEnded, null);
        if (actual is not { OriginalLifetimeExited: false, Policy: { } policy, OwnedLease: null } || policy != EcoQosPowerTuple.Original || actual.Revision != active.Intent.OriginalRevision)
            return Poison(active, EcoQosLeaseReason.OriginalNotConfirmed);
        return Retire(active, EcoQosRetirement.NoWriteOriginalVerified, EcoQosLeaseOutcome.NotStarted, reason, null);
    }

    private EcoQosLeaseReceipt Retire(Active active, EcoQosRetirement terminal, EcoQosLeaseOutcome outcome, EcoQosLeaseReason reason, GameReserveRecoveryTrigger? trigger)
    {
        if (_journal.TryAdvance(active.Record, EcoQosJournalPhase.Retired, terminal) is not { } retired)
            return Poison(active, EcoQosLeaseReason.JournalUnverified, trigger);
        active.Record = retired;
        var result = Receipt(active, outcome, reason, trigger, retired: true);
        Finish(active);
        return _receipt = result;
    }

    private EcoQosLeaseReceipt Poison(Active active, EcoQosLeaseReason reason, GameReserveRecoveryTrigger? trigger = null)
    {
        active.Poisoned = true; _needsRecoveryReview = true; // never retry an uncertain or refused action, even after a later matching value
        return _receipt = Receipt(active, EcoQosLeaseOutcome.RecoveryRequired, reason, trigger);
    }

    private static EcoQosLeaseReceipt Receipt(Active active, EcoQosLeaseOutcome outcome, EcoQosLeaseReason reason,
        GameReserveRecoveryTrigger? trigger, bool retired = false) => new(outcome, reason, trigger,
        IntentDurable: true, AppliedReadbackConfirmed: active.AppliedReadback, AppliedReceiptDurable: active.AppliedDurable,
        RestoreReadbackConfirmed: active.RestoreReadback, JournalRetired: retired, PendingJournal: !retired);

    public ValueTask<EcoQosLeaseReceipt> ShutdownAsync()
    {
        lock (_sync)
        {
            _closed = true; _review = null; _consent = null;
            if (_active is not { } active) return ValueTask.FromResult(_needsRecoveryReview ? _receipt :
                _receipt.JournalRetired ? _receipt : ReviewStartupLocked());
            var receipt = active.Poisoned ? _receipt : PollLocked(active.Handle, GameReserveRecoveryTrigger.Shutdown, default);
            if (ReferenceEquals(_active, active)) Finish(active); // pending journal survives; no second setter or reopened PID
            return ValueTask.FromResult(receipt);
        }
    }

    public EcoQosLeaseReceipt ReviewStartup()
    {
        lock (_sync) return _active is not null || _needsRecoveryReview ? _receipt : ReviewStartupLocked();
    }
    private EcoQosLeaseReceipt ReviewStartupLocked()
    {
        var snapshot = _journal.Read();
        if (snapshot.Status == EcoQosJournalStatus.Unverified) return new(EcoQosLeaseOutcome.RecoveryRequired, EcoQosLeaseReason.JournalUnverified, GameReserveRecoveryTrigger.StartupRecovery, PendingJournal: true);
        if (snapshot is { Status: EcoQosJournalStatus.Pending, Latest: { } pending })
        {
            var reason = pending.Phase switch
            {
                EcoQosJournalPhase.Intent => EcoQosLeaseReason.StartupIntentPending,
                EcoQosJournalPhase.Applied => EcoQosLeaseReason.StartupAppliedPending,
                _ => EcoQosLeaseReason.StartupRestorePending,
            };
            // Durable history alone is not a held process or owned-state proof after restart.
            return new(EcoQosLeaseOutcome.RecoveryRequired, reason, GameReserveRecoveryTrigger.StartupRecovery,
                IntentDurable: true, AppliedReadbackConfirmed: pending.Phase != EcoQosJournalPhase.Intent,
                AppliedReceiptDurable: pending.Phase != EcoQosJournalPhase.Intent, PendingJournal: true);
        }
        return snapshot.Status == EcoQosJournalStatus.CapacityReached ? new(EcoQosLeaseOutcome.NotStarted, EcoQosLeaseReason.CapacityReached) :
            new(EcoQosLeaseOutcome.Idle);
    }

    private bool JournalReady()
    {
        if (_needsRecoveryReview) return false;
        if (_journal.Read().CanStart) return true;
        _receipt = JournalProblem();
        if (_receipt.PendingJournal) _needsRecoveryReview = true;
        return false;
    }
    private EcoQosLeaseReceipt JournalProblem()
    {
        var status = _journal.Read().Status;
        return status switch
        {
            EcoQosJournalStatus.CapacityReached => new(EcoQosLeaseOutcome.NotStarted, EcoQosLeaseReason.CapacityReached),
            EcoQosJournalStatus.Pending => new(EcoQosLeaseOutcome.RecoveryRequired, EcoQosLeaseReason.JournalPending, PendingJournal: true),
            _ => new(EcoQosLeaseOutcome.RecoveryRequired, EcoQosLeaseReason.JournalUnverified, PendingJournal: true),
        };
    }
    private EcoQosLeaseStart StartRejected(EcoQosLeaseReason reason) => new(null,
        new(EcoQosLeaseOutcome.NotStarted, reason, PendingJournal: _needsRecoveryReview || _journal.Read().MayHavePending));

    private void Finish(Active active)
    {
        _active = null;
        try { DisposeQuiet(active.Target); } finally { DisposeQuiet(active.Gate); }
    }

    private bool FreshReview(EcoQosLeaseReview review) => TryClock(out var now, out var tick) &&
        FreshSince(review.ReviewedUtc, review.ReviewedTick, now, tick, ReviewLifetime) &&
        ReadContext() == review.Context && EligibleTarget(review.Context, review.Target);
    private bool FreshConsent(EcoQosLeaseConsent consent) => TryClock(out var now, out var tick) &&
        FreshSince(consent.ApprovedUtc, consent.ApprovedTick, now, tick, ConsentLifetime) && FreshReview(consent.Review);
    private bool FreshSince(DateTimeOffset utc, long tick, DateTimeOffset now, long currentTick, TimeSpan limit)
    {
        try { var elapsed = _clock.GetElapsedTime(tick, currentTick); return now >= utc && now - utc < limit && elapsed >= TimeSpan.Zero && elapsed < limit; }
        catch (Exception ex) when (Unavailable(ex)) { return false; }
    }
    private bool Expired(Active active, out bool clockChanged)
    {
        clockChanged = true;
        if (!TryClock(out var now, out var tick)) return true;
        try
        {
            var elapsed = _clock.GetElapsedTime(active.StartedTick, tick);
            clockChanged = now < active.Intent.StartedUtc || elapsed < TimeSpan.Zero;
            return clockChanged || now >= active.Intent.DeadlineUtc || elapsed >= active.Review.Duration;
        }
        catch (Exception ex) when (Unavailable(ex)) { return true; }
    }
    private bool TryClock(out DateTimeOffset utc, out long tick)
    {
        utc = default; tick = 0;
        try { utc = _clock.GetUtcNow().ToUniversalTime(); tick = _clock.GetTimestamp(); return EcoQosLeaseIntent.ValidUtc(utc); }
        catch (Exception ex) when (Unavailable(ex)) { return false; }
    }
    private EcoQosTrialContext? ReadContext()
    {
        try { return _source.Kind == EcoQosTrialSourceKind.SyntheticFixture && _source.ReadContext() is { OwnerVerified: true } value && value.Owner.IsValid ? value : null; }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }
    private bool EligibleTarget(EcoQosTrialContext scope, BackgroundFocusProcess target)
    {
        if (!scope.Eligible || !target.IsValid || target.App is not (BackgroundFocusApp.Paint or BackgroundFocusApp.Photos) ||
            target.ProcessId == scope.Game!.Value.Pid || target.SessionId != scope.Owner.InteractiveSession) return false;
        try
        {
            if (_source.ReviewTargets() is not { Count: > 0 and <= 32 } rows) return false;
            int count = rows.Count, matches = 0;
            if (count is <= 0 or > 32) return false;
            for (int i = 0; i < count; i++)
            {
                var row = rows[i];
                if (row.ProcessId != target.ProcessId) continue;
                if (++matches != 1 || row != target) return false;
            }
            return matches == 1 && rows.Count == count;
        }
        catch (Exception ex) when (Unavailable(ex)) { return false; }
    }
    private IEcoQosLeaseTarget? OpenExact(BackgroundFocusProcess expected)
    {
        try { return _source.OpenExact(expected); }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }
    private static EcoQosTargetObservation? ReadTarget(IEcoQosLeaseTarget target, EcoQosLeaseReview review)
    {
        try
        {
            if (target.Identity != review.Target || target.Read() is not { } state || target.Identity != review.Target ||
                state.Identity != review.Target || state.Owner != review.Context.Owner) return null;
            return state;
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }
    private static bool SameOwner(Active active, EcoQosTrialContext current) => current.OwnerVerified && current.Owner == active.Intent.Owner;
    private static bool OriginalForStart(EcoQosTargetObservation state) => !state.OriginalLifetimeExited && state.KnownRevision &&
        state.Policy == EcoQosPowerTuple.Original && state.OwnedLease is null && state.IsBackground == true;
    private static bool IsExited(EcoQosTargetObservation? state) => state is { OriginalLifetimeExited: true, Policy: null, OwnedLease: null };
    private static bool IsExactApplied(Active active, EcoQosTargetObservation? state) => state is { OriginalLifetimeExited: false } &&
        state.Policy == EcoQosPowerTuple.Applied && state.OwnedLease == active.Intent.Lease && state.Revision == active.Intent.OriginalRevision + 1;
    private static bool IsOriginalAfterApply(Active active, EcoQosTargetObservation? state) => state is { OriginalLifetimeExited: false, OwnedLease: null } &&
        state.Policy == EcoQosPowerTuple.Original && state.Revision > active.Intent.OriginalRevision + 1;
    private static EcoQosLeaseReason TriggerReason(GameReserveRecoveryTrigger trigger) => trigger switch
    {
        GameReserveRecoveryTrigger.ActiveForeground => EcoQosLeaseReason.None,
        GameReserveRecoveryTrigger.FocusLost or GameReserveRecoveryTrigger.GameExited => EcoQosLeaseReason.FocusLost,
        GameReserveRecoveryTrigger.Deadline => EcoQosLeaseReason.DeadlineReached,
        GameReserveRecoveryTrigger.Shutdown => EcoQosLeaseReason.Shutdown,
        _ => EcoQosLeaseReason.Requested,
    };
    private static BackgroundFocusWrite Write(Func<BackgroundFocusWrite> action)
    { try { return action(); } catch (Exception ex) when (Unavailable(ex)) { return BackgroundFocusWrite.Unconfirmed; } }
    private static void DisposeQuiet(IDisposable? item)
    { try { item?.Dispose(); } catch (Exception ex) when (Unavailable(ex)) { } }
    private static bool Unavailable(Exception ex) => ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException);
    public void Dispose() => ShutdownAsync().GetAwaiter().GetResult();
}
