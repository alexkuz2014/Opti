using System.Runtime.CompilerServices;

namespace Opti.Workflow.Monitoring;

// Unique local ownership, in addition to the time provider/frequency. No PID or wall-clock correlation.
internal sealed class MonitoringReadDomain(TimeProvider clock)
{
    internal TimeProvider Clock { get; } = clock;
}
// Optional fixture-only ticket claim. Ordinary/Brain runs keep their existing reusable worker
// domain. A particular claim can enter at most one runner and seal at most one sidecar.
internal sealed class MonitoringTimingRunClaim(MonitoringReadDomain domain)
{
    private MonitoringTimingRunLease? _lease;
    internal MonitoringTimingRunLease? TryBegin(MonitoringReadDomain exactDomain)
    {
        if (!ReferenceEquals(domain, exactDomain)) return null;
        var lease = new MonitoringTimingRunLease(this, exactDomain);
        return Interlocked.CompareExchange(ref _lease, lease, null) is null ? lease : null;
    }
    internal bool Owns(MonitoringTimingRunLease lease) => ReferenceEquals(Volatile.Read(ref _lease), lease);
}
internal sealed class MonitoringTimingRunLease(MonitoringTimingRunClaim claim, MonitoringReadDomain domain)
{
    private int _sealed;
    internal bool TrySeal(MonitoringReadDomain exactDomain) => ReferenceEquals(domain, exactDomain) && claim.Owns(this) &&
        Interlocked.Exchange(ref _sealed, 1) == 0;
    internal bool Matches(MonitoringTimingRunClaim expected) => ReferenceEquals(claim, expected) && expected.Owns(this) && Volatile.Read(ref _sealed) != 0;
}
internal readonly record struct MonitoringReadBracket(long Start, long End);
internal readonly record struct MonitoringReadReceipt(MonitoringReadBracket Bracket, bool ProbeReturned);

// A task-scoped stamp is only read after the exact task has completed; late results cannot mutate the ledger.
internal sealed class MonitoringTaskTiming(MonitoringReadDomain domain)
{
    private static readonly ConditionalWeakTable<Task<MonitoringSample>, MonitoringTaskTiming> Stamps = new();
    private MonitoringReadReceipt? _completed;
    internal void Complete(long start, long end, bool probeReturned) => _completed = new(new(start, end), probeReturned);
    internal void Attach(Task<MonitoringSample> task) => Stamps.Add(task, this);
    internal static MonitoringReadReceipt? ReadAccepted(Task<MonitoringSample> task, MonitoringSample sample, MonitoringReadDomain owner)
        => task.IsCompletedSuccessfully && ReferenceEquals(task.Result, sample) && Stamps.TryGetValue(task, out var stamp) &&
            ReferenceEquals(stamp.Domain, owner) ? stamp._completed : null;
    private MonitoringReadDomain Domain { get; } = domain;
}
internal enum MonitoringSlotState { NotScheduled, Skipped, Completed, Failed, Unknown }
internal enum MonitoringTimeMeaning { InstantaneousWithinRead, IntervalBoundsUnconfirmed, Unavailable }
internal readonly record struct MonitoringTimedMetric(MonitoringMetric Metric, MonitoringAvailability Availability,
    double? Value, MonitoringTimeMeaning Meaning);
internal sealed record MonitoringTimedSlot(int Slot, long ScheduledTick, MonitoringSlotState State,
    MonitoringReadBracket? DispatchObservation, MonitoringReadBracket? ActualRead, IReadOnlyList<MonitoringTimedMetric> Metrics);

/// <summary>Local-only detached immutable sidecar. Actual probe brackets are optional, not dispatch estimates,
/// and interval-counter timing remains unconfirmed. No native frame or process scope can be inferred.</summary>
internal sealed class MonitoringTimingLedger
{
    private static readonly ConditionalWeakTable<MonitoringResult, MonitoringTimingLedger> Ledgers = new();
    private readonly MonitoringReadDomain _domain;
    private readonly MonitoringTimingRunLease? _runLease;
    private int _boundToResult;
    private MonitoringTimingLedger(MonitoringReadDomain domain, long start, long end, long frequency, IReadOnlyList<MonitoringTimedSlot> slots, MonitoringTimingRunLease? runLease)
        => (_domain, StartTick, EndTick, Frequency, Slots, _runLease) = (domain, start, end, frequency, slots, runLease);
    internal long StartTick { get; }
    internal long EndTick { get; }
    internal long Frequency { get; }
    internal IReadOnlyList<MonitoringTimedSlot> Slots { get; }
    internal bool MatchesClockOwner(MonitoringReadDomain exact) => ReferenceEquals(_domain, exact);
    internal bool MatchesFixtureRun(MonitoringTimingRunClaim claim) => _runLease?.Matches(claim) == true;
    internal static MonitoringTimingLedger? ForExactResult(MonitoringResult result) => Ledgers.TryGetValue(result, out var ledger) ? ledger : null;
    internal static bool Attach(MonitoringResult result, MonitoringTimingLedger? ledger)
    {
        if (ledger is null) return false;
        lock (Ledgers)
        {
            if (Ledgers.TryGetValue(result, out _) || Interlocked.Exchange(ref ledger._boundToResult, 1) != 0) return false;
            Ledgers.Add(result, ledger);
            return true;
        }
    }

    internal sealed class Builder
    {
        private readonly MonitoringReadDomain _domain;
        private readonly MonitoringTimingRunLease? _runLease;
        private readonly long _start, _nominalEnd, _frequency;
        private readonly MonitoringTimedSlot[] _slots;
        private bool _invalid, _sealed;
        private long _lastObservation;
        private int _lastSlot = -1;
        internal Builder(MonitoringReadDomain domain, long start, int count, MonitoringTimingRunLease? runLease = null)
        {
            _runLease = runLease; _domain = domain; _start = _lastObservation = start; _frequency = domain.Clock.TimestampFrequency;
            if (count is < 1 or > 720 || _frequency <= 0) { _invalid = true; _slots = []; return; }
            _slots = new MonitoringTimedSlot[count];
            try
            {
                _nominalEnd = checked(start + checked(5L * count * _frequency));
                for (int i = 0; i < count; ++i)
                    _slots[i] = new(i, checked(start + checked(5L * i * _frequency)), MonitoringSlotState.NotScheduled, null, null, []);
            }
            catch (OverflowException) { _invalid = true; }
        }
        internal void Skip(int first, int end)
        {
            if (_invalid || _sealed) return;
            if (first != _lastSlot + 1 || first < 0 || first > end || end > _slots.Length) { _invalid = true; return; }
            for (int i = first; i < end; i++)
            {
                if (_slots[i].State != MonitoringSlotState.NotScheduled || i <= _lastSlot) { _invalid = true; return; }
                _slots[i] = _slots[i] with { State = MonitoringSlotState.Skipped };
                _lastSlot = i;
            }
        }
        internal void Attempt(int slot, long dispatch, long observed, MonitoringReadBracket? read,
            MonitoringSlotState state, MonitoringSample sample)
        {
            if (_invalid || _sealed) return;
            if (slot < 0 || slot >= _slots.Length || slot != _lastSlot + 1 || _slots[slot].State != MonitoringSlotState.NotScheduled ||
                state is not (MonitoringSlotState.Completed or MonitoringSlotState.Failed or MonitoringSlotState.Unknown) ||
                dispatch < _slots[slot].ScheduledTick || dispatch < _lastObservation || observed < dispatch)
            { _invalid = true; return; }
            // Dispatch can cross the slot boundary due to a real scheduler delay, but cannot be attributed to an earlier slot.
            long slotEnd = slot + 1 < _slots.Length ? _slots[slot + 1].ScheduledTick : _nominalEnd;
            if (dispatch >= slotEnd) { _invalid = true; return; }
            if (state == MonitoringSlotState.Completed && observed >= _nominalEnd)
            { _invalid = true; return; } // runner and ledger must make the identical decision
            if (read is { } actual && (actual.Start < dispatch || actual.End < actual.Start || actual.End > observed))
                read = null; // independent bracket unavailable, never substitute dispatch timestamps
            if (state == MonitoringSlotState.Unknown) read = null;
            var metrics = Enum.GetValues<MonitoringMetric>().Select(m => Project(m, sample[m], state)).ToArray();
            _slots[slot] = new(slot, _slots[slot].ScheduledTick, state, new(dispatch, observed), read, Array.AsReadOnly(metrics));
            _lastSlot = slot; _lastObservation = observed;
        }
        internal MonitoringTimingLedger? Seal(long end, int attempts, int skipped, bool cancelled)
        {
            if (_sealed) return null;
            _sealed = true;
            if (_invalid || _domain.Clock.TimestampFrequency != _frequency || end < _lastObservation || end < _start ||
                attempts < 0 || skipped < 0 || attempts + skipped > _slots.Length || (!cancelled && (end < _nominalEnd || attempts + skipped != _slots.Length))) return null;
            if (!cancelled)
                for (int i = _lastSlot + 1; i < _slots.Length; i++) _slots[i] = _slots[i] with { State = MonitoringSlotState.Skipped };
            if (_slots.Count(s => s.State == MonitoringSlotState.Skipped) != skipped ||
                _slots.Count(s => s.State is MonitoringSlotState.Completed or MonitoringSlotState.Failed or MonitoringSlotState.Unknown) != attempts) return null;
            if (_runLease is not null && !_runLease.TrySeal(_domain)) return null;
            return new(_domain, _start, end, _frequency, Array.AsReadOnly(_slots.ToArray()), _runLease);
        }
    }
    private static MonitoringTimedMetric Project(MonitoringMetric metric, MetricReading reading, MonitoringSlotState state)
    {
        var meaning = metric switch
        {
            MonitoringMetric.MemoryUsedPercent or MonitoringMetric.MemoryAvailableMiB or MonitoringMetric.CommitUsedPercent => MonitoringTimeMeaning.InstantaneousWithinRead,
            MonitoringMetric.GpuUtilizationPercent => MonitoringTimeMeaning.Unavailable,
            _ => MonitoringTimeMeaning.IntervalBoundsUnconfirmed
        };
        var availability = state switch
        {
            MonitoringSlotState.Failed => metric == MonitoringMetric.GpuUtilizationPercent ? MonitoringAvailability.Unavailable : MonitoringAvailability.Failed,
            MonitoringSlotState.Unknown => metric == MonitoringMetric.GpuUtilizationPercent ? MonitoringAvailability.Unavailable : MonitoringAvailability.Unknown,
            _ when reading.Availability == MonitoringAvailability.Available && reading.Value is double value && MetricAccumulator.IsValidValue(metric, value) => MonitoringAvailability.Available,
            _ when reading.Availability is MonitoringAvailability.Unavailable or MonitoringAvailability.Failed => reading.Availability,
            _ => MonitoringAvailability.Unknown
        };
        return new(metric, availability, availability == MonitoringAvailability.Available ? reading.Value : null, meaning);
    }
}
