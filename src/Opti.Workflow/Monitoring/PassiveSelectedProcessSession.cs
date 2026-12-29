using Opti.Workflow.Game;

namespace Opti.Workflow.Monitoring;

// A distinct lifetime-only passive fixture. It never mints SelectedExecutableIdentity,
// HeldGameSelection, an action consent, or a verified game/executable classification.
internal sealed class SelectedProcessClick
{
    private int _used;
    private readonly object _owner, _epoch;
    private readonly ProcInfo _selected;
    private readonly TimeProvider _clock;
    private readonly MonitoringReadDomain _domain;
    private readonly IPassiveSelectedProcessFixturePort _port;
    private readonly long _created, _frequency;
    private readonly CancellationToken _lifetime;
    private SelectedProcessClick(object owner, object epoch, ProcInfo selected, TimeProvider clock, MonitoringReadDomain domain, IPassiveSelectedProcessFixturePort port, long created, long frequency, CancellationToken lifetime)
        => (_owner, _epoch, _selected, _clock, _domain, _port, _created, _frequency, _lifetime) = (owner, epoch, selected, clock, domain, port, created, frequency, lifetime);
    internal static SelectedProcessClick? TryCreate(object owner, object epoch, IReadOnlyList<ProcInfo> currentChoices,
        ProcInfo selected, bool explicitCurrentClick, TimeProvider clock, MonitoringReadDomain domain, IPassiveSelectedProcessFixturePort port, CancellationToken lifetime = default)
    {
        if (owner is null || epoch is null || !explicitCurrentClick || lifetime.IsCancellationRequested ||
            selected is null || selected.Pid <= 0 || selected.Pid == Environment.ProcessId || !selected.HasWindow ||
            selected.StartedAtUtcTicks is not long created || created <= 0 || created > DateTime.MaxValue.Ticks ||
            domain is null || port is null || !ReferenceEquals(domain.Clock, clock) || currentChoices is not { Count: > 0 and <= 256 } ||
            currentChoices.Count(p => ReferenceEquals(p, selected)) != 1 || currentChoices.Count(p => p?.Pid == selected.Pid) != 1 ||
            !TryClock(clock, out long stamp, out long frequency)) return null;
        return new(owner, epoch, selected, clock, domain, port, stamp, frequency, lifetime);
    }
    internal bool TryConsume(object owner, object epoch, ProcInfo exactCurrentSelection, TimeProvider clock, MonitoringReadDomain domain, IPassiveSelectedProcessFixturePort port,
        out SelectedProcessOpenRequest request)
    {
        request = default;
        if (!ReferenceEquals(owner, _owner) || !ReferenceEquals(epoch, _epoch) || !ReferenceEquals(exactCurrentSelection, _selected) ||
            !ReferenceEquals(clock, _clock) || !ReferenceEquals(domain, _domain) || !ReferenceEquals(port, _port) || !IsCurrent() || Interlocked.Exchange(ref _used, 1) != 0) return false;
        request = new(_selected.Pid, _selected.StartedAtUtcTicks!.Value);
        return true;
    }
    internal bool OwnerAlive => !_lifetime.IsCancellationRequested;
    private bool IsCurrent() => OwnerAlive && TryClock(_clock, out var stamp, out var frequency) && frequency == _frequency &&
        stamp >= _created && stamp - _created <= 10 * _frequency;
    internal static bool TryClock(TimeProvider clock, out long stamp, out long frequency)
    {
        stamp = frequency = 0;
        try
        {
            frequency = clock.TimestampFrequency;
            if (frequency is <= 0 or > 10_000_000_000L) return false;
            stamp = clock.GetTimestamp();
            return stamp >= 0 && clock.TimestampFrequency == frequency;
        }
        catch { return false; }
    }
}
// Raw selection fields stay inside the local fixture port; never project or serialize them.
internal readonly record struct SelectedProcessOpenRequest(int Pid, long CreatedUtcTicks);
internal sealed class SelectedProcessLease(SelectedProcessOpenRequest observed, TimeProvider clock, long acquiredAt, Action retire) : IDisposable
{
    private int _claimed, _retired, _closed;
    internal SelectedProcessOpenRequest Observed { get; } = observed;
    internal TimeProvider Clock { get; } = clock;
    internal long AcquiredAt { get; } = acquiredAt;
    internal bool IsHeld => Volatile.Read(ref _retired) == 0;
    internal bool ClosureConfirmed => Volatile.Read(ref _closed) != 0;
    internal bool TryClaim() => Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _retired, 1) != 0) return;
        try { retire(); Volatile.Write(ref _closed, 1); } catch { }
    }
}
internal enum SelectedProcessPointKind { AliveForeground, AliveNotForeground, AliveForegroundUnknown, Exited, HandleLost }
internal sealed record SelectedProcessPoint(SelectedProcessLease Lease, SelectedProcessOpenRequest Observed, TimeProvider Clock,
    long ObservedAt, SelectedProcessPointKind Kind);
internal interface IPassiveSelectedProcessFixturePort
{
    // One explicit initial open. No name/image-path classification, enumeration or later PID reopen.
    SelectedProcessLease? OpenSelected(SelectedProcessOpenRequest request, TimeProvider clock);
    SelectedProcessPoint? ReadHeld(SelectedProcessLease lease);
}
internal enum PassiveSelectedProcessState { Observing, Exited, Unavailable, Closed, LimitReached }
internal sealed record PassiveSelectedProcessExit(IReadOnlyList<FlightRecorderWindowSummary> CompletedSystemWindows,
    int ForegroundPoints, int NonForegroundPoints, int UnknownForegroundPoints, int UnavailablePointReads)
{
    public bool ExecutableIdentityVerified => false;
    public bool GameClassified => false;
    public bool CanAuthorizeAction => false;
    public bool HasTargetFrameEvidence => false;
    public bool HasPerProcessMetricEvidence => false;
}

/// <summary>Source-only fake route: explicitly selected running *process*, not a verified game.
/// Exact lifetime observations at boundaries may retain system-wide windows; a point never proves
/// continuous foreground, FPS, causality or per-process counter attribution.</summary>
internal sealed class PassiveSelectedProcessSession : IDisposable
{
    private readonly object _gate = new(), _recorderOwner = new();
    private readonly object _owner, _epoch;
    private readonly SelectedProcessClick _click;
    private readonly Func<bool> _contextCurrent;
    private readonly IPassiveSelectedProcessFixturePort _port;
    private readonly SelectedProcessLease _lease;
    private readonly TimeProvider _clock;
    private readonly MonitoringReadDomain _domain;
    private readonly PassiveFlightRecorder _recorder;
    private readonly FlightRecorderHeldGameScope _scope = new(); // private equality token only; no game classification exported
    private readonly long _frequency, _start;
    private long _highWater;
    private bool _busy;
    private int _reads, _foreground, _background, _unknown, _unavailable;
    private PassiveSelectedProcessState _state = PassiveSelectedProcessState.Observing;
    private PassiveSelectedProcessExit? _exit;
    private Ticket? _pending;
    private MonitoringTimingRunClaim? _claim;
    internal sealed class Ticket(PassiveFlightRecorder.Ticket recorderTicket)
    { internal PassiveFlightRecorder.Ticket RecorderTicket { get; } = recorderTicket; }
    private PassiveSelectedProcessSession(object owner, object epoch, SelectedProcessClick click, Func<bool> current,
        IPassiveSelectedProcessFixturePort port, SelectedProcessLease lease, TimeProvider clock, MonitoringReadDomain domain, long frequency, long stamp)
    {
        _owner = owner; _epoch = epoch; _click = click; _contextCurrent = current; _port = port; _lease = lease; _clock = clock; _domain = domain;
        _frequency = frequency; _start = lease.AcquiredAt; _highWater = stamp; _recorder = new(clock); _recorder.Start(_recorderOwner);
    }
    internal static PassiveSelectedProcessSession? TryStart(object owner, object epoch, SelectedProcessClick click, ProcInfo exactCurrentSelection,
        TimeProvider clock, MonitoringReadDomain domain, Func<bool> current, IPassiveSelectedProcessFixturePort port)
    {
        if (click is null || domain is null || port is null || !ReferenceEquals(domain.Clock, clock) ||
            !click.TryConsume(owner, epoch, exactCurrentSelection, clock, domain, port, out var request) || !Current(click, current) ||
            !SelectedProcessClick.TryClock(clock, out long requested, out long frequency)) return null;
        SelectedProcessLease? lease;
        try { lease = port.OpenSelected(request, clock); }
        catch { return null; }
        if (lease is null || !lease.TryClaim()) return null; // reused object belongs to original holder
        if (!Current(click, current) || !SelectedProcessClick.TryClock(clock, out long end, out long f) || f != frequency ||
            !lease.IsHeld || lease.Observed != request || !ReferenceEquals(lease.Clock, clock) || lease.AcquiredAt < requested ||
            lease.AcquiredAt > end || end < requested || end - requested > frequency)
        { lease.Dispose(); return null; }
        return new(owner, epoch, click, current, port, lease, clock, domain, frequency, end);
    }
    internal PassiveSelectedProcessState State { get { lock (_gate) return _state; } }
    private static bool Current(SelectedProcessClick click, Func<bool> current)
    { try { return click.OwnerAlive && current() && click.OwnerAlive; } catch { return false; } }
    private bool Owns(object owner, object epoch) => ReferenceEquals(owner, _owner) && ReferenceEquals(epoch, _epoch);
    private bool Advance(out long stamp)
    {
        if (!SelectedProcessClick.TryClock(_clock, out stamp, out long frequency) || frequency != _frequency || stamp < _highWater) return false;
        _highWater = stamp; return true;
    }
    private bool LiveContext() => _state == PassiveSelectedProcessState.Observing && Current(_click, _contextCurrent) && _state == PassiveSelectedProcessState.Observing;
    private bool Poll(out long boundary, out long requested)
    {
        boundary = requested = 0;
        if (!LiveContext() || !Advance(out requested) || !_lease.IsHeld || !LiveContext()) { Stop(PassiveSelectedProcessState.Unavailable); return false; }
        if (_reads == 4096 || requested - _start >= 3600 * _frequency) { Stop(PassiveSelectedProcessState.LimitReached); return false; }
        SelectedProcessPoint? point;
        try { point = _port.ReadHeld(_lease); } catch { point = null; }
        if (!LiveContext() || !Advance(out long after) || !_lease.IsHeld || !LiveContext()) { Stop(PassiveSelectedProcessState.Unavailable); return false; }
        if (after - _start >= 3600 * _frequency) { Stop(PassiveSelectedProcessState.LimitReached); return false; }
        _reads++;
        if (point is null || after - requested > _frequency) { _unavailable++; return false; }
        if (!ReferenceEquals(point.Lease, _lease) || point.Observed != _lease.Observed || !ReferenceEquals(point.Clock, _clock) ||
            point.ObservedAt < requested || point.ObservedAt > after || !Enum.IsDefined(point.Kind))
        { Stop(PassiveSelectedProcessState.Unavailable); return false; }
        if (point.Kind == SelectedProcessPointKind.HandleLost) { Stop(PassiveSelectedProcessState.Unavailable); return false; }
        if (point.Kind == SelectedProcessPointKind.Exited) { SealExit(); return false; }
        if (point.Kind == SelectedProcessPointKind.AliveForeground) _foreground++;
        else if (point.Kind == SelectedProcessPointKind.AliveNotForeground) _background++;
        else _unknown++;
        boundary = point.ObservedAt; return true;
    }
    internal bool Observe(object owner, object epoch)
    {
        lock (_gate)
        {
            if (!Owns(owner, epoch) || _busy || _state != PassiveSelectedProcessState.Observing) return false;
            _busy = true;
            try { return Poll(out _, out _); } catch { Stop(PassiveSelectedProcessState.Unavailable); return false; }
            finally { _busy = false; }
        }
    }
    internal Ticket? BeginWindow(object owner, object epoch)
    {
        lock (_gate)
        {
            if (!Owns(owner, epoch) || _busy || _pending is not null || _state != PassiveSelectedProcessState.Observing) return null;
            _busy = true;
            try
            {
                if (!Poll(out long boundary, out _)) return null;
                var ticket = _recorder.BeginWindow(_recorderOwner, _scope);
                if (!Advance(out long after) || !LiveContext()) { Stop(PassiveSelectedProcessState.Unavailable); return null; }
                if (ticket is null || ticket.StartedAt < boundary || ticket.StartedAt > after)
                { if (ticket is not null) _recorder.AbandonWindow(_recorderOwner, ticket); return null; }
                return _pending = new(ticket);
            }
            catch { Stop(PassiveSelectedProcessState.Unavailable); return null; }
            finally { _busy = false; }
        }
    }
    internal MonitoringTimingRunClaim? ClaimRun(object owner, object epoch, Ticket ticket)
    {
        lock (_gate)
        {
            if (!Owns(owner, epoch) || _busy || _state != PassiveSelectedProcessState.Observing || ticket is null ||
                !ReferenceEquals(_pending, ticket) || _claim is not null) return null;
            _busy = true;
            try
            {
                if (!LiveContext() || !_lease.IsHeld || !Advance(out _) || !LiveContext())
                { Stop(PassiveSelectedProcessState.Unavailable); return null; }
                return _claim = new(_domain);
            }
            finally { _busy = false; }
        }
    }
    internal bool AcceptWindow(object owner, object epoch, Ticket ticket, MonitoringResult result)
    {
        lock (_gate)
        {
            if (!Owns(owner, epoch) || _busy || _state != PassiveSelectedProcessState.Observing || ticket is null || !ReferenceEquals(_pending, ticket)) return false;
            var claim = _claim; _pending = null; _claim = null; _busy = true;
            try
            {
                if (claim is null || result is null || result.Cancelled || MonitoringTimingLedger.ForExactResult(result) is not { } timing ||
                    !timing.MatchesClockOwner(_domain) || !timing.MatchesFixtureRun(claim) || timing.Frequency != _frequency ||
                    timing.StartTick < ticket.RecorderTicket.StartedAt || timing.StartTick - ticket.RecorderTicket.StartedAt > 5 * _frequency ||
                    timing.EndTick <= timing.StartTick || timing.Slots.Count != 60 || !Poll(out long boundary, out long requested) ||
                    timing.EndTick > requested || timing.EndTick > boundary)
                { _recorder.AbandonWindow(_recorderOwner, ticket.RecorderTicket); return false; }
                bool accepted = _recorder.AcceptWindow(_recorderOwner, ticket.RecorderTicket, result, _scope);
                if (!Advance(out _) || !LiveContext()) { Stop(PassiveSelectedProcessState.Unavailable); return false; }
                return accepted;
            }
            catch { Stop(PassiveSelectedProcessState.Unavailable); return false; }
            finally { _busy = false; }
        }
    }
    private void SealExit()
    {
        // Seal only same private scope, never null/system-wide fallback. Detach windows without
        // exposing FlightRecorder's game-named scope flag or any process/clock identity.
        var history = _recorder.Snapshot(_recorderOwner, _scope);
        if (!Advance(out _) || !LiveContext() || history is null || (history.Windows.Count > 0 && !history.ExactHeldGameScopeMatched))
        { Stop(PassiveSelectedProcessState.Unavailable); return; }
        var windows = Array.AsReadOnly(history.Windows.ToArray());
        Stop(PassiveSelectedProcessState.Exited);
        if (_state == PassiveSelectedProcessState.Exited && _lease.ClosureConfirmed && Current(_click, _contextCurrent) && _state == PassiveSelectedProcessState.Exited)
            _exit = new(windows, _foreground, _background, _unknown, _unavailable);
    }
    private void Stop(PassiveSelectedProcessState state)
    {
        if (_state != PassiveSelectedProcessState.Observing) return;
        _state = state; _pending = null; _claim = null; _recorder.Close(_recorderOwner); _scope.Dispose(); _lease.Dispose();
    }
    internal PassiveSelectedProcessExit? TakeExit(object owner, object epoch)
    {
        lock (_gate)
        {
            if (!Owns(owner, epoch) || _busy || _state != PassiveSelectedProcessState.Exited) return null;
            _busy = true;
            try
            {
                if (!Current(_click, _contextCurrent) || _state != PassiveSelectedProcessState.Exited) { _exit = null; return null; }
                var result = _exit; _exit = null; return result;
            }
            finally { _busy = false; }
        }
    }
    internal bool Close(object owner, object epoch)
    { lock (_gate) { if (!Owns(owner, epoch)) return false; DisposeCore(); return true; } }
    private void DisposeCore()
    { _exit = null; if (_state == PassiveSelectedProcessState.Observing) Stop(PassiveSelectedProcessState.Closed); else _state = PassiveSelectedProcessState.Closed; }
    public void Dispose() { lock (_gate) DisposeCore(); }
}
