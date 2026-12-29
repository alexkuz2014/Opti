using System.Runtime.CompilerServices;

namespace Opti.Workflow.Monitoring;

internal enum HeldRecorderExitHistory { NoCompletedWindows, ExactLocalSystemHistory }
internal sealed record HeldRecorderExitSummary(HeldForegroundSummary Foreground, HeldRecorderExitHistory HistoryState,
    FlightRecorderSummary? SystemHistory)
{
    public bool CanAuthorizeAction => false;
    public bool HasTargetFrameEvidence => false;
    public bool HasPerProcessMetricEvidence => false;
}

/// <summary>Disconnected pure fixture binding. System-wide measurements made during held game custody
/// remain system-wide: no per-process attribution, no game frame evidence, no production route.
/// One explicit selection, one session, one private recorder scope and one timing-domain owner.</summary>
internal sealed class HeldRecorderFixtureBridge : IDisposable
{
    private static readonly ConditionalWeakTable<MonitoringReadDomain, object> ClaimedDomains = new();
    private readonly object _gate = new(), _recorderOwner = new();
    private readonly object _owner, _epoch;
    private readonly HeldForegroundClock _clock;
    private readonly MonitoringReadDomain _readDomain;
    private readonly HeldForegroundSession _held;
    private readonly PassiveFlightRecorder _recorder;
    private readonly FlightRecorderHeldGameScope _scope = new();
    private bool _busy, _closed;
    private long _highWater;
    private Ticket? _pending;
    private MonitoringTimingRunClaim? _pendingRunClaim;
    private HeldRecorderExitSummary? _exit;
    internal sealed class Ticket(PassiveFlightRecorder.Ticket recorderTicket)
    { internal PassiveFlightRecorder.Ticket RecorderTicket { get; } = recorderTicket; }
    private HeldRecorderFixtureBridge(object owner, object epoch, HeldForegroundClock clock, MonitoringReadDomain readDomain,
        HeldForegroundSession held, long stamp)
    {
        _owner = owner; _epoch = epoch; _clock = clock; _readDomain = readDomain; _held = held; _highWater = stamp;
        _recorder = new(clock.Clock); _recorder.Start(_recorderOwner);
    }
    internal static HeldRecorderFixtureBridge? TryStart(object owner, object epoch, HeldGameSelection selection,
        HeldForegroundClock clock, MonitoringReadDomain domain, IHeldForegroundFixturePort port)
    {
        if (clock is null || domain is null || !ReferenceEquals(clock.Clock, domain.Clock) || selection is null ||
            !ReferenceEquals(owner, selection.Owner) || !ReferenceEquals(epoch, selection.Epoch) || !selection.ExplicitlyVerified ||
            !ReadClock(clock, out long stamp)) return null;
        lock (ClaimedDomains)
        {
            if (ClaimedDomains.TryGetValue(domain, out _)) return null;
            ClaimedDomains.Add(domain, new object()); // one fixture use, weak key; no cross-session domain reuse
        }
        var held = HeldForegroundSession.TryStart(owner, epoch, selection, clock, port);
        if (held is null) return null;
        if (!ReadClock(clock, out long end) || end < stamp) { held.Dispose(); return null; }
        return new(owner, epoch, clock, domain, held, end);
    }
    internal Ticket? BeginWindow(object owner, object epoch)
    {
        lock (_gate)
        {
            if (!Owns(owner, epoch) || _closed || _busy || _pending is not null) return null;
            _busy = true;
            try
            {
                if (!PollCore(out long boundary, out _)) return null;
                var ticket = _recorder.BeginWindow(_recorderOwner, _scope);
                if (!AdvanceClock(out long after) || _closed) { CloseCore(); return null; }
                if (ticket is null || ticket.StartedAt < boundary || ticket.StartedAt > after)
                { if (ticket is not null) _recorder.AbandonWindow(_recorderOwner, ticket); return null; }
                _pendingRunClaim = null;
                return _pending = new(ticket);
            }
            catch { CloseCore(); return null; }
            finally { _busy = false; }
        }
    }
    internal MonitoringTimingRunClaim? ClaimRun(object owner, object epoch, Ticket ticket)
    {
        lock (_gate)
        {
            if (!Owns(owner, epoch) || _closed || _busy || ticket is null || !ReferenceEquals(ticket, _pending) || _pendingRunClaim is not null) return null;
            return _pendingRunClaim = new(_readDomain);
        }
    }
    internal bool AcceptWindow(object owner, object epoch, Ticket ticket, MonitoringResult result)
    {
        lock (_gate)
        {
            if (!Owns(owner, epoch) || _closed || _busy || !ReferenceEquals(ticket, _pending) || ticket is null) return false;
            _busy = true; _pending = null; // one shot even if evidence is invalid
            var claim = _pendingRunClaim; _pendingRunClaim = null;
            try
            {
                if (claim is null || result is null || MonitoringTimingLedger.ForExactResult(result) is not { } timing || !timing.MatchesClockOwner(_readDomain) ||
                    !timing.MatchesFixtureRun(claim) ||
                    timing.Frequency != _clock.Frequency || timing.StartTick < ticket.RecorderTicket.StartedAt ||
                    timing.StartTick - ticket.RecorderTicket.StartedAt > 5 * _clock.Frequency || timing.EndTick <= timing.StartTick ||
                    timing.Slots.Count != 60 || result.Cancelled || !PollCore(out long boundary, out long readStartedAt) ||
                    timing.EndTick > readStartedAt || timing.EndTick > boundary)
                { _recorder.AbandonWindow(_recorderOwner, ticket.RecorderTicket); return false; }
                bool accepted = _recorder.AcceptWindow(_recorderOwner, ticket.RecorderTicket, result, _scope);
                if (!AdvanceClock(out _) || _closed) { CloseCore(); return false; }
                return accepted;
            }
            catch { CloseCore(); return false; }
            finally { _busy = false; }
        }
    }
    internal bool Observe(object owner, object epoch)
    {
        lock (_gate)
        {
            if (!Owns(owner, epoch) || _closed || _busy) return false;
            _busy = true;
            try { return PollCore(out _, out _); }
            catch { CloseCore(); return false; }
            finally { _busy = false; }
        }
    }
    private bool PollCore(out long boundary, out long readStartedAt)
    {
        boundary = readStartedAt = 0;
        if (!AdvanceClock(out long before) || _closed) { CloseCore(); return false; }
        readStartedAt = before;
        _held.Observe(_owner, _epoch);
        if (_closed) return false; // a reentrant close cannot resurrect the route
        if (_held.State != HeldForegroundSessionState.Observing)
        {
            SealExitOrClose(); return false;
        }
        if (!AdvanceClock(out long after) || _closed) { CloseCore(); return false; }
        return _held.TryTakeLiveBoundary(_owner, _epoch, _held.Scope, _clock, out boundary) && boundary >= before && boundary <= after;
    }
    private void SealExitOrClose()
    {
        HeldRecorderExitSummary? detached = null;
        try
        {
            if (_held.TakeExitSummary(_owner, _epoch, _held.Scope, out long exitedAt) is { } exit &&
                AdvanceClock(out long before) && before >= exitedAt && !_closed)
            {
                // Pending window is stale at exit. Seal only the completed exact scope while
                // its recorder reference is still alive; never request null/system-wide scope.
                if (_pending is { } pending) _recorder.AbandonWindow(_recorderOwner, pending.RecorderTicket);
                _pending = null; _pendingRunClaim = null;
                var history = _recorder.Snapshot(_recorderOwner, _scope);
                if (AdvanceClock(out _) && !_closed && history is not null)
                {
                    if (history.Windows.Count == 0)
                        detached = new(exit, HeldRecorderExitHistory.NoCompletedWindows, null);
                    else if (history.ExactHeldGameScopeMatched)
                        detached = new(exit, HeldRecorderExitHistory.ExactLocalSystemHistory, history);
                }
            }
        }
        finally
        {
            bool route = !_closed;
            CloseCore();
            if (route) _exit = detached;
        }
    }
    private static bool ReadClock(HeldForegroundClock clock, out long stamp)
    {
        stamp = 0;
        try
        {
            if (clock.Frequency is <= 0 or > 10_000_000_000L || clock.Clock.TimestampFrequency != clock.Frequency) return false;
            stamp = clock.Clock.GetTimestamp();
            return stamp >= 0 && clock.Clock.TimestampFrequency == clock.Frequency;
        }
        catch { return false; }
    }
    private bool AdvanceClock(out long stamp)
    {
        if (!ReadClock(_clock, out stamp) || stamp < _highWater) return false;
        _highWater = stamp; return true;
    }
    private bool Owns(object owner, object epoch) => ReferenceEquals(owner, _owner) && ReferenceEquals(epoch, _epoch);
    internal HeldRecorderExitSummary? TakeExitSummary(object owner, object epoch)
    {
        lock (_gate)
        {
            if (!Owns(owner, epoch) || _busy) return null;
            var exit = _exit; _exit = null; return exit;
        }
    }
    // Disconnected presentation route consumes the same owner-bound receipt as the typed
    // summary. Callers cannot submit their own aggregate or a "recent" window to this route.
    // It is intentionally not exposed by the production UI or report/DEV exporters.
    internal string? TakeExitSummaryText(object owner, object epoch)
    {
        lock (_gate)
        {
            var exit = TakeExitSummary(owner, epoch);
            if (exit is null || exit.Foreground.State != HeldForegroundSessionState.Exited) return null;
            const string opening = "Проверочный отчёт: завершение выбранного экземпляра подтверждено в модели наблюдения, не на реальном ПК. ";
            const string limits = " Показания относятся ко всему ПК, не к отдельному процессу. Кадры игры и причина фризов не измерены.";
            if (exit.HistoryState == HeldRecorderExitHistory.NoCompletedWindows && exit.SystemHistory is null)
                return opening + "Завершённых системных окон нет." + limits;
            if (exit.HistoryState != HeldRecorderExitHistory.ExactLocalSystemHistory ||
                exit.SystemHistory is not { ExactHeldGameScopeMatched: true } history || history.Windows.Count is < 1 or > PassiveFlightRecorder.MaximumWindows)
                return null;
            var last = history.Windows[^1];
            string coverage = last.Coverage switch
            {
                FlightRecorderCoverage.Complete => "ЦП, ОЗУ и выделенная память: показания во всех запланированных опросах",
                FlightRecorderCoverage.Partial => "показания частичные",
                _ => "нет пригодных показаний"
            };
            var facts = new List<string>(3);
            foreach (var (metric, label) in new (MonitoringMetric, string)[]
                { (MonitoringMetric.CpuPercent, "ЦП"), (MonitoringMetric.MemoryUsedPercent, "ОЗУ"), (MonitoringMetric.CommitUsedPercent, "выделенная память") })
            {
                var row = last.Metrics.FirstOrDefault(r => r.Metric == metric && r.ValidSamples > 0);
                if (row?.Maximum is not double maximum || !MetricAccumulator.IsValidValue(metric, maximum) || row.ValidSamples > last.PlannedSlots) continue;
                facts.Add($"{label} {maximum:0.#}% ({row.ValidSamples}/{last.PlannedSlots})");
            }
            var gap = history.UnobservedHandoffTime > TimeSpan.Zero
                ? $" Между окнами без наблюдения {Math.Ceiling(history.UnobservedHandoffTime.TotalSeconds):0} с." : "";
            var peaks = facts.Count > 0 ? " Пики последнего окна: " + string.Join(" · ", facts) + "." : "";
            return opening + $"Завершённых системных окон: {history.Windows.Count}; опросов {history.AttemptedSlots}/{history.PlannedSlots}, пропущено {history.SkippedSlots}. " +
                $"Последнее окно — историческое: {coverage}. Это выборочные опросы, а не непрерывное измерение." + gap + peaks + limits;
        }
    }
    internal bool Close(object owner, object epoch)
    { lock (_gate) { if (!Owns(owner, epoch)) return false; CloseCore(); return true; } }
    private void CloseCore()
    {
        _exit = null;
        if (_closed) return;
        _closed = true; _pending = null; _pendingRunClaim = null; _recorder.Close(_recorderOwner); _scope.Dispose(); _held.Dispose();
    }
    public void Dispose() { lock (_gate) CloseCore(); }
}
