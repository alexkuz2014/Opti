using System.Text.Json.Serialization;

namespace Opti.Workflow.Monitoring;

public enum PassiveFlightRecorderState { Closed, Observing, Paused }
public enum FlightRecorderCoverage { Complete, Partial, Unknown }

/// <summary>Opaque local identity of an independently held game instance. No PID, path,
/// basename, acquisition, or action authority. The owner must retire it on handle loss.
/// No production code currently acquires this identity; system windows remain unbound.</summary>
public sealed class FlightRecorderHeldGameScope : IDisposable
{
    internal FlightRecorderHeldGameScope() { }
    private int _retired;
    internal bool IsHeld => Volatile.Read(ref _retired) == 0;
    public void Dispose() => Interlocked.Exchange(ref _retired, 1);
    public override string ToString() => "Local held-game observation scope";
}

/// <summary>Immutable aggregate, not a reconstruction of the individual slot locations.</summary>
public sealed record FlightRecorderWindowSummary(DateTimeOffset StartedUtc, DateTimeOffset EndedUtc,
    int PlannedSlots, int AttemptedSlots, int SkippedSlots, FlightRecorderCoverage Coverage,
    IReadOnlyList<MonitoringMetricSummary> Metrics)
{
    // Fixed five-minute aggregate from the same accepted system polls, not an event trace.
    // NotRecorded/Invalid/Partial never means that no pressure occurred.
    public CongestionRadarResult? Congestion { get; init; }
    internal IReadOnlyList<InterruptTimeSignal> InterruptTimeSignals { get; init; } = [];
    public bool CanAuthorizeAction => false;
    public bool HasTargetFrameEvidence => false;
}

/// <summary>Finite local in-memory history. Gaps between accepted windows are not counted as samples.
/// This does not read hardware, run capture, persist records, or grant a native action capability.</summary>
public sealed record FlightRecorderSummary(PassiveFlightRecorderState State,
    IReadOnlyList<FlightRecorderWindowSummary> Windows, int PlannedSlots, int AttemptedSlots,
    int SkippedSlots, TimeSpan UnobservedHandoffTime, bool ExactHeldGameScopeMatched)
{
    public bool CanAuthorizeAction => false;
    public bool HasTargetFrameEvidence => false;
}

/// <summary>Single owner (e.g. UI dispatcher) and monotonic lifecycle. No raw samples retained.
/// Each ticket seals at most one result; pause/reopen/owner loss invalidate stale completions.</summary>
public sealed class PassiveFlightRecorder(TimeProvider clock)
{
    public const int MaximumWindows = 12;
    public static readonly TimeSpan WindowLength = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MaxHistoryAge = TimeSpan.FromHours(1);
    public static readonly TimeSpan BrainFreshness = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(5);
    private sealed record Retained(FlightRecorderWindowSummary Summary, long ReceivedAt,
        FlightRecorderHeldGameScope? Scope);
    private readonly List<Retained> _history = [];
    private readonly PassivePressureRecurrenceTracker _recurrence = new();
    private static readonly TimeSpan MaximumRecurrenceHandoff = TimeSpan.FromSeconds(30);
    private object? _owner;
    private Ticket? _pending;
    // One immutable system-wide projection, shared by repeated UI reads only while the
    // exact history and recorder state remain unchanged. A scoped read is never cached.
    private FlightRecorderSummary? _systemSnapshot;
    // A resumed observation may keep history, but only a window accepted after
    // resumption can become the recent context for Brain.
    private FlightRecorderWindowSummary? _latestAcceptedSinceResume;
    public PassiveFlightRecorderState State { get; private set; }

    public sealed class Ticket
    {
        internal Ticket(long startedAt, DateTimeOffset startedUtc, FlightRecorderHeldGameScope? scope)
            => (StartedAt, StartedUtc, Scope) = (startedAt, startedUtc, scope);
        internal long StartedAt { get; }
        internal DateTimeOffset StartedUtc { get; }
        [JsonIgnore] internal FlightRecorderHeldGameScope? Scope { get; }
    }

    public bool Start(object owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (State != PassiveFlightRecorderState.Closed) return false;
        _owner = owner; _history.Clear(); _pending = null; _latestAcceptedSinceResume = null; _systemSnapshot = null; _recurrence.Reset();
        State = PassiveFlightRecorderState.Observing; return true;
    }

    public bool Pause(object owner)
    {
        if (!Owns(owner) || State != PassiveFlightRecorderState.Observing) return false;
        _pending = null; _latestAcceptedSinceResume = null; _systemSnapshot = null; _recurrence.Reset(); State = PassiveFlightRecorderState.Paused; return true;
    }

    public bool Resume(object owner)
    {
        if (!Owns(owner) || State != PassiveFlightRecorderState.Paused) return false;
        // Preserve the same owner's completed bounded history across a pause. It
        // remains historical until a new full window has actually completed.
        Prune(); _latestAcceptedSinceResume = null; _systemSnapshot = null; _recurrence.Reset(); State = PassiveFlightRecorderState.Observing; return true;
    }

    public bool Close(object owner)
    {
        if (!Owns(owner)) return false;
        _pending = null; _history.Clear(); _owner = null; _latestAcceptedSinceResume = null; _systemSnapshot = null; _recurrence.Reset();
        State = PassiveFlightRecorderState.Closed; return true;
    }

    public Ticket? BeginWindow(object owner, FlightRecorderHeldGameScope? exactScope = null)
    {
        if (!Owns(owner) || State != PassiveFlightRecorderState.Observing || _pending is not null ||
            exactScope is { IsHeld: false }) return null;
        Prune();
        return _pending = new Ticket(clock.GetTimestamp(), clock.GetUtcNow(), exactScope);
    }

    public bool AbandonWindow(object owner, Ticket ticket)
    {
        if (!Owns(owner) || !ReferenceEquals(_pending, ticket)) return false;
        _pending = null; _recurrence.Reset(); return true;
    }

    public bool AcceptWindow(object owner, Ticket ticket, MonitoringResult result,
        FlightRecorderHeldGameScope? exactScope = null)
    {
        if (!Owns(owner) || State != PassiveFlightRecorderState.Observing || !ReferenceEquals(_pending, ticket)) return false;
        _pending = null; // no retry with a different result, even if the first is invalid.
        bool Reject() { _recurrence.Reset(); return false; }
        if (!ReferenceEquals(ticket.Scope, exactScope) || exactScope is { IsHeld: false }) return Reject();
        var now = clock.GetUtcNow(); var stamp = clock.GetTimestamp();
        var age = clock.GetElapsedTime(ticket.StartedAt, stamp);
        if (result.Cancelled || result.Duration != MonitoringDuration.Minutes5 || result.ExpectedSamples != 60 ||
            age < WindowLength - ClockTolerance || age > WindowLength + ClockTolerance ||
            result.Elapsed < WindowLength || result.Elapsed > WindowLength + ClockTolerance ||
            result.StartedUtc < ticket.StartedUtc || result.StartedUtc - ticket.StartedUtc > ClockTolerance ||
            now < result.EndedUtc || now - result.EndedUtc > ClockTolerance ||
            (now - ticket.StartedUtc - age).Duration() > ClockTolerance ||
            _history.Count > 0 && result.StartedUtc < _history[^1].Summary.EndedUtc) return Reject();
        var details = DiagnosticDecisionEngine.ValidatedDetails(result, null, now);
        if (!details.LedgerValid || !details.ClockAligned) return Reject();
        var rows = details.Metrics.ToArray();
        var core = new[] { MonitoringMetric.CpuPercent, MonitoringMetric.MemoryUsedPercent, MonitoringMetric.CommitUsedPercent };
        int covered = core.Count(m => rows.Any(r => r.Metric == m && r.ValidSamples == result.ExpectedSamples));
        var coverage = covered == core.Length ? FlightRecorderCoverage.Complete : rows.Any(r => r.ValidSamples > 0)
            ? FlightRecorderCoverage.Partial : FlightRecorderCoverage.Unknown;
        // Preserve the already-collected synchronized minute aggregates, not raw samples and
        // not an additional provider call. The same 12-window / one-hour bound applies.
        CongestionRadarResult congestion;
        try { congestion = CongestionRadar.Evaluate(result, now); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IndexOutOfRangeException or OverflowException or NullReferenceException)
        {
            // An inconsistent optional aggregate must not erase the independently validated
            // system metrics or become evidence of absent pressure.
            congestion = new(CongestionCoverage.Invalid, null, null, null, []);
        }
        var summary = new FlightRecorderWindowSummary(result.StartedUtc, result.EndedUtc, result.ExpectedSamples,
            result.AttemptedSamples, result.SkippedSamples, coverage, Array.AsReadOnly(rows)) { Congestion = congestion, InterruptTimeSignals = InterruptTimeEvidence.Assess(result, now) };
        Prune();
        // Both monotonic handoff and wall time must agree. Neither a pause,
        // rejected ticket, old game scope nor a long optional follow-up is
        // treated as one continuous covered observation.
        bool contiguous = false;
        if (exactScope is null && _history.LastOrDefault() is { Scope: null } previous)
        {
            var monotonicGap = clock.GetElapsedTime(previous.ReceivedAt, ticket.StartedAt);
            var wallGap = summary.StartedUtc - previous.Summary.EndedUtc;
            contiguous = monotonicGap >= TimeSpan.Zero && monotonicGap <= MaximumRecurrenceHandoff &&
                wallGap >= TimeSpan.Zero && wallGap <= MaximumRecurrenceHandoff && (wallGap - monotonicGap).Duration() <= ClockTolerance;
        }
        if (exactScope is null) _recurrence.Observe(summary, contiguous); else _recurrence.Reset();
        _history.Add(new(summary, stamp, exactScope));
        _latestAcceptedSinceResume = summary;
        if (_history.Count > MaximumWindows) _history.RemoveAt(0);
        _systemSnapshot = null;
        return true;
    }

    /// <summary>History for the current owner only. A null scope requests system-wide history
    /// regardless of optional bound observations; it never claims game identity.</summary>
    public FlightRecorderSummary? Snapshot(object owner, FlightRecorderHeldGameScope? exactScope = null)
    {
        if (!Owns(owner) || exactScope is { IsHeld: false }) return null;
        // Always revalidate both clocks before returning the projection: a cache hit
        // cannot extend the retention bound or resurrect a pruned observation.
        Prune();
        if (exactScope is null && _systemSnapshot is { } cached) return cached;
        var snapshot = BuildSnapshot(exactScope);
        if (exactScope is null) _systemSnapshot = snapshot;
        return snapshot;
    }

    // Keep the capturing projection outside the cache-hit path; the compiler otherwise
    // allocates its closure before the early return even when no projection is rebuilt.
    private FlightRecorderSummary BuildSnapshot(FlightRecorderHeldGameScope? exactScope)
    {
        var windows = _history.Where(w => exactScope is null || ReferenceEquals(w.Scope, exactScope))
            .Select(w => w.Summary).ToArray();
        TimeSpan gap = TimeSpan.Zero;
        for (int i = 1; i < windows.Length; i++) gap += windows[i].StartedUtc - windows[i-1].EndedUtc;
        return new(State, Array.AsReadOnly(windows), windows.Sum(w => w.PlannedSlots),
            windows.Sum(w => w.AttemptedSlots), windows.Sum(w => w.SkippedSlots), gap,
            exactScope is not null && windows.Length > 0);
    }

    /// <summary>A completed recent usable aggregate is immediately available to Brain as historical
    /// context, not a new scan or current configuration/trial review. No target/FPS inference.</summary>
    public FlightRecorderWindowSummary? LatestForBrain(object owner, FlightRecorderHeldGameScope? exactScope = null)
    {
        if (!Owns(owner) || State != PassiveFlightRecorderState.Observing || _latestAcceptedSinceResume is null || exactScope is { IsHeld: false }) return null;
        Prune();
        // Never skip an unknown/latest foreign window to pretend an earlier window is current.
        if (_history.LastOrDefault() is not { } latest || !ReferenceEquals(latest.Summary, _latestAcceptedSinceResume) ||
            latest.Summary.Coverage == FlightRecorderCoverage.Unknown ||
            exactScope is not null && !ReferenceEquals(latest.Scope, exactScope)) return null;
        var age = clock.GetElapsedTime(latest.ReceivedAt, clock.GetTimestamp());
        var utcAge = clock.GetUtcNow() - latest.Summary.EndedUtc;
        return age >= TimeSpan.Zero && age <= BrainFreshness && utcAge >= TimeSpan.Zero && utcAge <= BrainFreshness &&
            (utcAge - age).Duration() <= ClockTolerance ? latest.Summary : null;
    }

    /// <summary>Break only the recurrence chain; completed local history is not deleted.</summary>
    public void BreakRecurrence(object owner) { if (Owns(owner)) _recurrence.Reset(); }

    /// <summary>Latest fresh system-wide recurrence is advisory only, never authorization.</summary>
    public PassivePressureRecurrence? RecentRecurrence(object owner) => LatestForBrain(owner) is { } latest &&
        _recurrence.Current is { } current && current.LatestWindowEndedUtc == latest.EndedUtc ? current : null;

    private bool Owns(object owner) => State != PassiveFlightRecorderState.Closed && ReferenceEquals(owner, _owner);
    private void Prune()
    {
        var stamp = clock.GetTimestamp(); var now = clock.GetUtcNow();
        // The small bounded list is visited without capturing per-read LINQ/delegate
        // objects. Remove in reverse order, keeping the original history order.
        for (int i = _history.Count - 1; i >= 0; i--)
        {
            var entry = _history[i];
            var age = clock.GetElapsedTime(entry.ReceivedAt, stamp);
            var utcAge = now - entry.Summary.EndedUtc;
            if (age < TimeSpan.Zero || age > MaxHistoryAge || utcAge < TimeSpan.Zero ||
                utcAge > MaxHistoryAge || (utcAge - age).Duration() > ClockTolerance)
            {
                if (ReferenceEquals(entry.Summary, _latestAcceptedSinceResume)) { _latestAcceptedSinceResume = null; _recurrence.Reset(); }
                _history.RemoveAt(i);
                _systemSnapshot = null;
            }
        }
    }
}
