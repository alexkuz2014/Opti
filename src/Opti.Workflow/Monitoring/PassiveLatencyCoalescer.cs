namespace Opti.Workflow.Monitoring;

// Only dispensable Opti-local maintenance intents. No mandatory journal, rollback,
// security work, active user action, external process or raw input is admitted.
internal enum PassiveLatencyIntent { RefreshDerivedSummary, MaintainOptionalReportCache, CheckUpdateMetadata }
internal enum PassiveLatencyRequest { Queued, Merged, Unsupported, Closed }
internal enum PassiveLatencyWake { Completed, NoPending, DuplicateWake, InvalidWake, Busy, Spacing, Cancelled, Failed, Closed }
internal readonly record struct PassiveLatencyReceipt(long Requests, long Merged, long Expired, long DroppedOnClose,
    long AcceptedWakes, long Started, long Completed, long Cancelled, long Failed, int Pending, bool Active, bool Closed);

/// <summary>Coalesces optional work on already-existing, caller-qualified wake points.
/// No timer, polling, task creation, queue of callbacks, thread priority change or system setting.
/// The caller still owns QuietOwnWorkBudget admission, real provider drain and policy consent.
/// This prototype is not connected to the normal Opti path and proves no FPS/audio/network benefit.</summary>
internal sealed class PassiveLatencyCoalescer(TimeProvider clock, CancellationToken ownerToken)
{
    internal static readonly TimeSpan MinimumSpacing = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan IntentLifetime = TimeSpan.FromMinutes(10);
    private readonly object _gate = new();
    // Fixed cardinality: one pending age per admitted intent, no payload/delegate retained.
    private readonly long?[] _pending = new long?[3];
    private long? _lastClock, _lastStarted;
    private long _lastWake;
    private PassiveLatencyIntent? _active;
    private bool _closed;
    private long _requests, _merged, _expired, _dropped, _wakes, _started, _completed, _cancelled, _failed;

    private static void Increment(ref long count) { if (count < long.MaxValue) count++; }
    private static int Index(PassiveLatencyIntent kind) => kind switch
    {
        PassiveLatencyIntent.RefreshDerivedSummary => 0,
        PassiveLatencyIntent.MaintainOptionalReportCache => 1,
        PassiveLatencyIntent.CheckUpdateMetadata => 2,
        _ => -1,
    };
    private void CloseLocked()
    {
        if (_closed) return;
        _closed = true;
        for (int i = 0; i < _pending.Length; i++)
            if (_pending[i].HasValue) { _pending[i] = null; Increment(ref _dropped); }
        // Never retire the active lease here: its actual callback must finish first.
    }
    private bool TryNowLocked(out long now)
    {
        now = 0;
        if (_closed || ownerToken.IsCancellationRequested) { CloseLocked(); return false; }
        try
        {
            now = clock.GetTimestamp();
            if (_lastClock is long last && (now < last || clock.GetElapsedTime(last, now) < TimeSpan.Zero))
            { CloseLocked(); return false; }
            _lastClock = now;
            return true;
        }
        catch (Exception) { CloseLocked(); return false; }
    }
    private bool ExpireLocked(long now)
    {
        try
        {
            for (int i = 0; i < _pending.Length; i++)
                if (_pending[i] is long first)
                {
                    var age = clock.GetElapsedTime(first, now);
                    if (age < TimeSpan.Zero) { CloseLocked(); return false; }
                    if (age >= IntentLifetime) { _pending[i] = null; Increment(ref _expired); }
                }
            return true;
        }
        catch (Exception) { CloseLocked(); return false; }
    }

    internal PassiveLatencyRequest Request(PassiveLatencyIntent kind)
    {
        int index = Index(kind);
        if (index < 0) return PassiveLatencyRequest.Unsupported;
        lock (_gate)
        {
            if (!TryNowLocked(out long now) || !ExpireLocked(now)) return PassiveLatencyRequest.Closed;
            Increment(ref _requests);
            if (_active == kind || _pending[index].HasValue)
            {
                // An idempotent request does not extend the first request's deadline.
                Increment(ref _merged);
                return PassiveLatencyRequest.Merged;
            }
            _pending[index] = now;
            return PassiveLatencyRequest.Queued;
        }
    }

    /// <summary>Call once after an existing accepted post-window/idle wake, on an own
    /// background context, never on a UI/audio/remote or active passive-reader thread.
    /// A strictly increasing owner-local ordinal prevents replays; never schedule a wake
    /// solely for this object. Caller supplies an exact allowlisted Opti callback, including
    /// actual lease drain in its Task. Each callback must recheck existing consent and
    /// QuietOwnWorkBudget; denial/failure is not queued again. No catch-up batch.</summary>
    internal async Task<PassiveLatencyWake> DispatchAtExistingWakeAsync(long wakeOrdinal,
        Func<PassiveLatencyIntent, CancellationToken, Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        PassiveLatencyIntent selected;
        lock (_gate)
        {
            if (!TryNowLocked(out long now) || !ExpireLocked(now)) return PassiveLatencyWake.Closed;
            if (wakeOrdinal <= 0) return PassiveLatencyWake.InvalidWake;
            if (wakeOrdinal <= _lastWake) return PassiveLatencyWake.DuplicateWake;
            // Consume even a busy/spacing wake; never replay it when the worker retires.
            _lastWake = wakeOrdinal;
            Increment(ref _wakes);
            if (_active.HasValue) return PassiveLatencyWake.Busy;
            try
            {
                if (_lastStarted is long last && clock.GetElapsedTime(last, now) < MinimumSpacing)
                    return PassiveLatencyWake.Spacing;
            }
            catch (Exception) { CloseLocked(); return PassiveLatencyWake.Closed; }
            int oldest = -1;
            for (int i = 0; i < _pending.Length; i++)
                if (_pending[i] is long ageStart && (oldest < 0 || ageStart < _pending[oldest]!.Value)) oldest = i;
            if (oldest < 0) return PassiveLatencyWake.NoPending;
            selected = (PassiveLatencyIntent)oldest;
            _pending[oldest] = null;
            _active = selected;
            _lastStarted = now;
        }
        PassiveLatencyWake outcome = PassiveLatencyWake.Failed;
        bool admitted = false, callbackCompleted = false;
        try
        {
            // Revalidate after releasing the gate, so no callback runs under the lock.
            // Cancellation can race with the subsequent call; it receives the owner token.
            // No claim of atomic admission/start across that asynchronous boundary.
            lock (_gate)
            {
                if (TryNowLocked(out _)) { admitted = true; Increment(ref _started); }
            }
            if (admitted)
            {
                await work(selected, ownerToken).ConfigureAwait(false); // actual completion, not WaitAsync timeout
                callbackCompleted = true;
            }
        }
        catch (OperationCanceledException) when (ownerToken.IsCancellationRequested) { }
        catch (Exception) { } // no exception strings, no automatic retry
        finally
        {
            lock (_gate)
            {
                // Recheck actual owner and monotonic clock at the same terminal boundary
                // at which the callback is drained and the lease is retired. A concurrent
                // request/snapshot may have closed this owner while the work was blocked.
                outcome = !TryNowLocked(out _) ? PassiveLatencyWake.Cancelled :
                    callbackCompleted ? PassiveLatencyWake.Completed : PassiveLatencyWake.Failed;
                if (outcome == PassiveLatencyWake.Completed) Increment(ref _completed);
                else if (outcome == PassiveLatencyWake.Cancelled) Increment(ref _cancelled);
                else Increment(ref _failed);
                _active = null; // actual callback returned/threw, never an observer timeout
            }
        }
        return outcome;
    }

    internal PassiveLatencyReceipt Snapshot()
    {
        lock (_gate)
        {
            if (TryNowLocked(out long now)) _ = ExpireLocked(now);
            return new(_requests, _merged, _expired, _dropped, _wakes, _started, _completed, _cancelled, _failed,
                _pending.Count(p => p.HasValue), _active.HasValue, _closed);
        }
    }
}
