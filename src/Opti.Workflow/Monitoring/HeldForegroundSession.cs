namespace Opti.Workflow.Monitoring;

// Pure fixture identities. A future adapter must establish exact file identity from an explicitly
// selected executable, pin a real process object and independently prove its creation time/clock.
// Local reference tokens are not by themselves a native acquisition proof or action authority.
internal sealed class SelectedExecutableIdentity { }
internal sealed class HeldForegroundClock(TimeProvider clock)
{
    internal TimeProvider Clock { get; } = clock;
    internal long Frequency { get; } = clock.TimestampFrequency;
}
internal sealed class HeldGameSelection(object owner, object epoch, SelectedExecutableIdentity executable, bool explicitlyVerified)
{
    internal object Owner { get; } = owner;
    internal object Epoch { get; } = epoch;
    internal SelectedExecutableIdentity Executable { get; } = executable;
    internal bool ExplicitlyVerified { get; } = explicitlyVerified;
    private int _consumed;
    internal bool TryConsume() => Interlocked.Exchange(ref _consumed, 1) == 0;
}
internal sealed class HeldGameLifetime(SelectedExecutableIdentity executable, HeldForegroundClock clock,
    long creationToken, long acquiredAt, Action retire) : IDisposable
{
    private int _retired, _retirementConfirmed, _claimed;
    internal SelectedExecutableIdentity Executable { get; } = executable;
    internal HeldForegroundClock Clock { get; } = clock;
    internal long CreationToken { get; } = creationToken; // local provenance only, never persisted/exported
    internal long AcquiredAt { get; } = acquiredAt;
    internal bool IsHeld => Volatile.Read(ref _retired) == 0;
    internal bool RetirementConfirmed => Volatile.Read(ref _retirementConfirmed) != 0;
    internal bool TryClaim() => Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _retired, 1) != 0) return;
        try { retire(); Volatile.Write(ref _retirementConfirmed, 1); } catch { /* one attempt only; never reacquire */ }
    }
}
internal enum HeldForegroundKind { UnknownInterval, ForegroundPoint, BackgroundPoint, CoveredForeground, CoveredBackground, ExitConfirmed, HandleLost }
internal sealed record HeldForegroundReceipt(HeldGameLifetime Lifetime, HeldForegroundClock Clock, long CreationToken,
    long StartTick, long EndTick, HeldForegroundKind Kind);

/// <summary>Fake-only port for deterministic contract tests. Reads accept only the lifetime returned
/// by the one explicit acquisition; no PID, basename, executable search or automatic target selection.</summary>
internal interface IHeldForegroundFixturePort
{
    HeldGameLifetime? AcquireExplicit(HeldGameSelection selection, HeldForegroundClock clock);
    HeldForegroundReceipt? ReadHeld(HeldGameLifetime lifetime);
}
internal enum HeldForegroundSessionState { Observing, Exited, HandleLost, InvalidEvidence, Closed, LimitReached }
internal sealed class HeldForegroundLocalScope { }
internal sealed record HeldForegroundSummary(HeldForegroundSessionState State, long CoveredForegroundTicks, long CoveredBackgroundTicks,
    long UnknownTicks, int ForegroundPoints, int BackgroundPoints, int CoveredTransitions, int Receipts, long Frequency)
{
    public bool CanAuthorizeAction => false;
    public bool HasTargetFrameEvidence => false;
}

/// <summary>Single local owner/epoch, bounded pure session. Positive exit means the exact held object's
/// termination was observed, not an exact process exit timestamp. Points never become intervals.
/// No production/future adapter can treat this fixture as native proof.</summary>
internal sealed class HeldForegroundSession : IDisposable
{
    internal const int MaximumReceipts = 4096;
    internal const int MaximumDurationSeconds = 3600;
    private readonly object _owner, _epoch;
    private readonly HeldGameLifetime _lifetime;
    private readonly IHeldForegroundFixturePort _port;
    private readonly HeldForegroundClock _clock;
    private readonly long _start;
    private readonly object _gate = new(); // fake-only synchronous port, no production/native blocking I/O
    private long _actualHighWater, _last, _foreground, _background, _unknown;
    private int _foregroundPoints, _backgroundPoints, _transitions, _receipts;
    private HeldForegroundKind? _previousCovered;
    private bool _exitTaken, _reading;
    private long? _liveBoundary;
    private HeldForegroundSessionState _state = HeldForegroundSessionState.Observing;
    internal HeldForegroundLocalScope Scope { get; } = new();
    internal HeldForegroundSessionState State { get { lock (_gate) return _state; } }
    private HeldForegroundSession(object owner, object epoch, HeldGameLifetime lifetime, IHeldForegroundFixturePort port, HeldForegroundClock clock, long observedAt)
    { _owner = owner; _epoch = epoch; _lifetime = lifetime; _port = port; _clock = clock; _start = _last = lifetime.AcquiredAt; _actualHighWater = observedAt; }

    internal static HeldForegroundSession? TryStart(object owner, object epoch, HeldGameSelection selection,
        HeldForegroundClock clock, IHeldForegroundFixturePort port)
    {
        if (owner is null || epoch is null || selection is null || clock is null || port is null ||
            !ReferenceEquals(owner, selection.Owner) || !ReferenceEquals(epoch, selection.Epoch) ||
            !selection.ExplicitlyVerified || selection.Executable is null || clock.Frequency is <= 0 or > 10_000_000_000L ||
            !TryReadClock(clock, out long request) || !selection.TryConsume()) return null;
        HeldGameLifetime? held;
        try { held = port.AcquireExplicit(selection, clock); }
        catch { return null; } // source owns any lifetime it did not positively return
        if (held is null || !held.TryClaim()) return null; // never retire another owner's already claimed object
        if (!TryReadClock(clock, out long observed) || !held.IsHeld || held.CreationToken <= 0 ||
            !ReferenceEquals(held.Executable, selection.Executable) || !ReferenceEquals(held.Clock, clock) ||
            held.AcquiredAt < request || held.AcquiredAt > observed || observed < request || observed - request > clock.Frequency)
        { held.Dispose(); return null; }
        return new(owner, epoch, held, port, clock, observed);
    }

    // No reopen or reacquisition path. Serialize pure owner calls, including a reentrant fake
    // callback: it may close this owner, but cannot start a second read or resurrect the session.
    internal bool Observe(object owner, object epoch)
    {
        lock (_gate)
        {
            if (!Owns(owner, epoch) || _state != HeldForegroundSessionState.Observing || _reading) return false;
            _reading = true; _liveBoundary = null;
            try { return ObserveCore(owner, epoch); }
            finally { _reading = false; }
        }
    }
    private bool ObserveCore(object owner, object epoch)
    {
        if (!TryAdvanceClock(out long before)) return Stop(HeldForegroundSessionState.InvalidEvidence);
        if (!Owns(owner, epoch) || _state != HeldForegroundSessionState.Observing) return false;
        if (!_lifetime.IsHeld) return Stop(HeldForegroundSessionState.HandleLost);
        if (_receipts == MaximumReceipts || before - _start >= MaximumDurationSeconds * _clock.Frequency)
            return Stop(HeldForegroundSessionState.LimitReached);
        HeldForegroundReceipt? receipt;
        try { receipt = _port.ReadHeld(_lifetime); }
        catch { receipt = null; }
        if (!Owns(owner, epoch) || _state != HeldForegroundSessionState.Observing) return false;
        if (!TryAdvanceClock(out long after)) return Stop(HeldForegroundSessionState.InvalidEvidence);
        if (!Owns(owner, epoch) || _state != HeldForegroundSessionState.Observing) return false;
        if (!_lifetime.IsHeld) return Stop(HeldForegroundSessionState.HandleLost);
        if (after - _start >= MaximumDurationSeconds * _clock.Frequency) return Stop(HeldForegroundSessionState.LimitReached);
        _receipts++;
        if (receipt is null || after - before > _clock.Frequency)
        { AddGap(after); return true; } // no late result, stale backfill or fabricated continuity
        if (!ReferenceEquals(receipt.Lifetime, _lifetime) || !ReferenceEquals(receipt.Clock, _clock) ||
            receipt.CreationToken != _lifetime.CreationToken || !Enum.IsDefined(receipt.Kind) ||
            receipt.StartTick < _last || receipt.EndTick < receipt.StartTick || receipt.EndTick > after)
            return Stop(HeldForegroundSessionState.InvalidEvidence);
        bool span = receipt.Kind is HeldForegroundKind.CoveredForeground or HeldForegroundKind.CoveredBackground or HeldForegroundKind.UnknownInterval;
        if (span == (receipt.StartTick == receipt.EndTick) || (!span && receipt.StartTick < before))
            return Stop(HeldForegroundSessionState.InvalidEvidence); // stale point is not current held-state evidence
        AddGap(receipt.StartTick);
        switch (receipt.Kind)
        {
            case HeldForegroundKind.CoveredForeground:
            case HeldForegroundKind.CoveredBackground:
                // Independent covered spans only. A gap or even a point breaks adjacency.
                if (_previousCovered is { } previous && previous != receipt.Kind) _transitions++;
                if (receipt.Kind == HeldForegroundKind.CoveredForeground) _foreground += receipt.EndTick - receipt.StartTick;
                else _background += receipt.EndTick - receipt.StartTick;
                _previousCovered = receipt.Kind; _last = receipt.EndTick; break;
            case HeldForegroundKind.UnknownInterval:
                AddGap(receipt.EndTick); break;
            case HeldForegroundKind.ForegroundPoint:
                _foregroundPoints++; _previousCovered = null; break;
            case HeldForegroundKind.BackgroundPoint:
                _backgroundPoints++; _previousCovered = null; break;
            case HeldForegroundKind.ExitConfirmed:
                // Only an exact positive held termination observation, not an absent foreground/PID.
                Stop(HeldForegroundSessionState.Exited); return true;
            case HeldForegroundKind.HandleLost:
                Stop(HeldForegroundSessionState.HandleLost); return true;
        }
        if (receipt.Kind != HeldForegroundKind.UnknownInterval && receipt.EndTick >= before) _liveBoundary = receipt.EndTick; // actual receipt, never the unobserved callback tail
        return true;
    }
    // Exact positive current read boundary for the fixture bridge, never a native/frame proof.
    internal bool TryTakeLiveBoundary(object owner, object epoch, HeldForegroundLocalScope scope, HeldForegroundClock clock, out long tick)
    {
        lock (_gate)
        {
            tick = 0;
            if (!Owns(owner, epoch) || !ReferenceEquals(scope, Scope) || !ReferenceEquals(clock, _clock) || _reading ||
                _state != HeldForegroundSessionState.Observing || !_lifetime.IsHeld || _liveBoundary is not long value) return false;
            _liveBoundary = null; tick = value; return true;
        }
    }
    private static bool TryReadClock(HeldForegroundClock clock, out long tick)
    {
        tick = 0;
        try
        {
            if (clock.Clock.TimestampFrequency != clock.Frequency) return false;
            tick = clock.Clock.GetTimestamp();
            return tick >= 0 && clock.Clock.TimestampFrequency == clock.Frequency;
        }
        catch { return false; }
    }
    private bool TryAdvanceClock(out long tick)
    {
        if (!TryReadClock(_clock, out tick) || tick < _actualHighWater || tick < _last || tick < _start) return false;
        _actualHighWater = tick; // actual before/after high-water is independent of evidence interval end
        return true;
    }
    private void AddGap(long end)
    {
        if (end > _last) { _unknown += end - _last; _last = end; _previousCovered = null; }
    }
    private bool Owns(object owner, object epoch) => ReferenceEquals(owner, _owner) && ReferenceEquals(epoch, _epoch);
    private bool Stop(HeldForegroundSessionState state)
    {
        if (_state == HeldForegroundSessionState.Observing) { _state = state; _lifetime.Dispose(); }
        return false;
    }
    private HeldForegroundSummary Summary() => new(_state, _foreground, _background, _unknown,
        _foregroundPoints, _backgroundPoints, _transitions, _receipts, _clock.Frequency);
    internal HeldForegroundSummary? Snapshot(object owner, object epoch, HeldForegroundLocalScope scope)
    { lock (_gate) return Owns(owner, epoch) && ReferenceEquals(scope, Scope) ? Summary() : null; }
    // Route a detached retained-session summary once after actual exit observation. Future Recorder
    // integration must seal its exact same-scope history before retiring its held-game reference;
    // it must not use a system-wide/latest window as a replacement. Handle-loss/close/limit are not exit.
    internal HeldForegroundSummary? TakeExitSummary(object owner, object epoch, HeldForegroundLocalScope scope) =>
        TakeExitSummary(owner, epoch, scope, out _);
    internal HeldForegroundSummary? TakeExitSummary(object owner, object epoch, HeldForegroundLocalScope scope, out long observedAt)
    {
        lock (_gate)
        {
            observedAt = 0;
            if (!Owns(owner, epoch) || !ReferenceEquals(scope, Scope) || _reading || _state != HeldForegroundSessionState.Exited || !_lifetime.RetirementConfirmed || _exitTaken) return null;
            _exitTaken = true; observedAt = _actualHighWater; return Summary();
        }
    }
    internal bool Close(object owner, object epoch)
    {
        lock (_gate) { if (!Owns(owner, epoch)) return false; DisposeCore(); return true; }
    }
    public void Dispose() { lock (_gate) DisposeCore(); }
    private void DisposeCore()
    { _exitTaken = true; if (_state == HeldForegroundSessionState.Observing) Stop(HeldForegroundSessionState.Closed); }
}
