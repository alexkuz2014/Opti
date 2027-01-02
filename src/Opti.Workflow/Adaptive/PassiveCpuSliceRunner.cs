namespace Opti.Workflow.Adaptive;

// Own, cooperative work only. An upstream owner must supply accepted, aligned
// observations; this prototype does not acquire a process, change its policy,
// create a timer/worker, or grant permission to execute a foreign task.
internal enum PassiveCpuWindowScope { Unknown, CompleteSingleProcessorGroup }
internal enum PassiveCpuSliceState
{
    Ready, Unavailable, AdmissionDenied, NoSlack, Busy, Stale, Exhausted,
    Progress, Completed, Cancelled, OwnerUpdatePending, MeterUnavailable, InvalidProgress, Overrun, ClockInvalid, Stopped,
}
internal readonly record struct PassiveCpuWindow(long Sequence, long Started, long Ended,
    int LogicalProcessors, long BusyCpuTicks, PassiveCpuWindowScope Scope,
    bool OwnerAdmitted, long OwnerCeilingTicks);
internal readonly record struct PassiveCpuSliceReceipt(PassiveCpuSliceState State, long Sequence,
    int UnitsCompleted, long? ThreadCpuTicks, long? WallTicks, long? ChargedTicks, long RemainingBudgetTicks)
{
    public bool CanClaimPerformanceEffect => false;
}
internal readonly record struct PassiveCpuThreadReading(uint ThreadId, long CpuTicks);
internal interface IPassiveCpuThreadMeter { PassiveCpuThreadReading? ReadCurrent(); }
internal interface IPassiveCpuWork
{
    // The local owner guarantees a fixed bounded synchronous unit, no external
    // effects, threads, async I/O or hidden work. The runner is not a preemptor.
    int RemainingUnits { get; }
    int RunUnits(int maximumUnits);
}

/// <summary>Metered CPU shaping for one already admitted cooperative local task.
/// No accumulated credit, priority/affinity changes, or global performance claim.
/// Each invocation runs at most one bounded callback, scheduled by its caller.</summary>
internal sealed class PassiveCpuSliceRunner(TimeProvider clock, IPassiveCpuThreadMeter meter, IPassiveCpuWork work)
{
    internal const long SliceMaximumTicks = 2 * TimeSpan.TicksPerMillisecond;
    internal const long WindowMaximumTicks = 30 * TimeSpan.TicksPerMillisecond;
    internal const long MinimumChargeTicks = TimeSpan.TicksPerMillisecond / 4;
    private const int MaximumUnitsPerSlice = 16;
    private static readonly TimeSpan MinWindow = TimeSpan.FromMilliseconds(100), MaxWindow = TimeSpan.FromSeconds(5),
        Freshness = TimeSpan.FromSeconds(2);
    private readonly long frequency = CaptureFrequency(clock);
    private const int ActiveBit = 1, RevokeBit = 2;
    private int active;
    private long sequence, lastEnd, currentEnd, budget, unitEstimate = MinimumChargeTicks, lastClock;
    private bool hasWindow, hasEstimate, stopped, hasClock;
    private PassiveCpuSliceState status = PassiveCpuSliceState.Unavailable;

    private PassiveCpuSliceReceipt Receipt(PassiveCpuSliceState state, int units = 0,
        long? cpu = null, long? wall = null, long? charged = 0) => new(state, sequence, units, cpu, wall, charged, budget);
    // A concurrent owner update is itself reason to stop spending the old grant.
    // Use one atomic state so revocation survives the active worker's drain.
    private bool Enter(bool update = false)
    {
        while (true)
        {
            int before = Volatile.Read(ref active);
            if ((before & ActiveBit) != 0)
            {
                if (!update) return false;
                if (Interlocked.CompareExchange(ref active, before | RevokeBit, before) == before) return false;
                continue;
            }
            // A newly admitted update clears only the earlier revocation atomically;
            // a later concurrent update can revoke this one in turn.
            int next = update ? ActiveBit : before | ActiveBit;
            if (Interlocked.CompareExchange(ref active, next, before) == before) return true;
        }
    }
    private bool Revoked => (Volatile.Read(ref active) & RevokeBit) != 0;
    private void Leave() => Interlocked.And(ref active, ~ActiveBit);
    private PassiveCpuSliceReceipt Defer(int units = 0, long? cpu = null, long? wall = null, long? charged = 0)
    { budget = 0; return Receipt(status = PassiveCpuSliceState.OwnerUpdatePending, units, cpu, wall, charged); }

    private static long CaptureFrequency(TimeProvider source)
    {
        try { return source.TimestampFrequency; } catch { return 0; }
    }

    // Every local timestamp belongs to this one injected source and captured frequency.
    // Never let a backward reading resurrect an expired grant, even inside its TTL.
    private bool TryClock(out long now)
    {
        now = 0;
        try
        {
            if (frequency <= 0 || clock.TimestampFrequency != frequency) return false;
            now = clock.GetTimestamp();
            if (clock.TimestampFrequency != frequency || (hasClock && now < lastClock)) return false;
            lastClock = now; hasClock = true; return true;
        }
        catch { return false; }
    }

    private bool Elapsed(long start, long end, out TimeSpan elapsed)
    {
        elapsed = default;
        if (end < start || frequency <= 0) return false;
        // Use the captured frequency, not TimeProvider.GetElapsedTime (which can
        // reinterpret a historical interval using a changing provider frequency).
        decimal ticks = ((decimal)end - start) * TimeSpan.TicksPerSecond / frequency;
        if (ticks > long.MaxValue) return false;
        elapsed = TimeSpan.FromTicks((long)ticks);
        return true;
    }

    private bool Fresh(long now) => hasWindow && Elapsed(currentEnd, now, out var age) && age <= Freshness;

    internal PassiveCpuSliceReceipt Accept(PassiveCpuWindow sample)
    {
        if (!Enter(update: true)) return new(PassiveCpuSliceState.Busy, 0, 0, null, null, 0, 0);
        try
        {
            if (stopped) return Receipt(PassiveCpuSliceState.Stopped);
            if (!TryClock(out long now)) return Stop(PassiveCpuSliceState.ClockInvalid);
            budget = 0; // Every accepted or rejected update discards the previous credit.
            status = PassiveCpuSliceState.Unavailable;
            if (sample.Sequence <= sequence || sample.Sequence <= 0) return Receipt(status);
            sequence = sample.Sequence; // A rejected new sequence cannot be replayed as a grant.
            if (!Elapsed(sample.Started, sample.Ended, out var interval) || interval < MinWindow || interval > MaxWindow ||
                (hasWindow && sample.Started < lastEnd)) return Receipt(status);
            if (!Elapsed(sample.Ended, now, out var age) || age > Freshness)
                return Receipt(status = PassiveCpuSliceState.Stale);
            if (sample.Scope != PassiveCpuWindowScope.CompleteSingleProcessorGroup || sample.LogicalProcessors is < 1 or > 64 ||
                sample.OwnerCeilingTicks < 0 || sample.BusyCpuTicks < 0) return Receipt(status);
            long capacity = interval.Ticks * sample.LogicalProcessors; // Bounds above prevent overflow.
            if (sample.BusyCpuTicks > capacity) return Receipt(status);
            hasWindow = true;
            lastEnd = currentEnd = sample.Ended;
            if (!sample.OwnerAdmitted) return Receipt(status = PassiveCpuSliceState.AdmissionDenied);
            // Deliberately conservative fraction of measured arithmetic slack, not promised free cores.
            long spare = Math.Max(0, capacity * 85 / 100 - sample.BusyCpuTicks);
            budget = Math.Min(WindowMaximumTicks, Math.Min(sample.OwnerCeilingTicks, spare / 8));
            if (budget < MinimumChargeTicks) { budget = 0; return Receipt(status = PassiveCpuSliceState.NoSlack); }
            if (Revoked) return Defer();
            return Receipt(status = PassiveCpuSliceState.Ready);
        }
        finally { Leave(); }
    }

    internal PassiveCpuSliceReceipt TryRun(CancellationToken cancellationToken = default)
    {
        if (!Enter()) return new(PassiveCpuSliceState.Busy, 0, 0, null, null, 0, 0);
        try
        {
            if (stopped) return Receipt(PassiveCpuSliceState.Stopped);
            if (!TryClock(out long now)) return Stop(PassiveCpuSliceState.ClockInvalid);
            if (cancellationToken.IsCancellationRequested) { budget = 0; return Receipt(status = PassiveCpuSliceState.Cancelled); }
            if (Revoked) return Defer();
            if (status != PassiveCpuSliceState.Ready && status != PassiveCpuSliceState.Progress) return Receipt(status);
            if (!Fresh(now)) { budget = 0; return Receipt(status = PassiveCpuSliceState.Stale); }
            long slice = Math.Min(budget, SliceMaximumTicks);
            if (slice < Math.Max(MinimumChargeTicks, unitEstimate)) return Receipt(status = PassiveCpuSliceState.Exhausted);
            int remaining;
            try { remaining = work.RemainingUnits; }
            catch { return Stop(PassiveCpuSliceState.InvalidProgress); }
            if (remaining < 0) return Stop(PassiveCpuSliceState.InvalidProgress);
            if (remaining == 0) return Receipt(status = PassiveCpuSliceState.Completed);
            int maximum = hasEstimate ? (int)Math.Min(MaximumUnitsPerSlice, slice / unitEstimate) : 1;
            maximum = Math.Min(maximum, remaining);
            if (maximum < 1) return Receipt(status = PassiveCpuSliceState.Exhausted);
            if (!TryClock(out long start)) return Stop(PassiveCpuSliceState.ClockInvalid);
            var before = ReadMeter();
            if (!TryClock(out long beforeWork)) return Stop(PassiveCpuSliceState.ClockInvalid);
            if (before is not { ThreadId: > 0, CpuTicks: >= 0 }) return Stop(PassiveCpuSliceState.MeterUnavailable);
            if (!Fresh(beforeWork) || cancellationToken.IsCancellationRequested)
            { budget = 0; return Receipt(status = cancellationToken.IsCancellationRequested ? PassiveCpuSliceState.Cancelled : PassiveCpuSliceState.Stale); }
            if (Revoked) return Defer();
            int processed, left;
            try { processed = work.RunUnits(maximum); left = work.RemainingUnits; }
            catch { return Stop(PassiveCpuSliceState.InvalidProgress); }
            var after = ReadMeter();
            bool clockOk = TryClock(out long end);
            bool progressOk = processed > 0 && processed <= maximum && left == remaining - processed;
            bool cpuOk = after is { ThreadId: > 0, CpuTicks: >= 0 } && before.Value.ThreadId == after.Value.ThreadId &&
                after.Value.CpuTicks >= before.Value.CpuTicks;
            long? cpuObserved = cpuOk ? after!.Value.CpuTicks - before.Value.CpuTicks : null;
            if (!clockOk || !Elapsed(start, end, out var elapsed))
                return Stop(PassiveCpuSliceState.ClockInvalid, progressOk ? processed : 0, cpuObserved, charged: null);
            if (!progressOk) return Stop(PassiveCpuSliceState.InvalidProgress, cpu: cpuObserved, wall: elapsed.Ticks, charged: null);
            if (cpuObserved is not long cpu) return Stop(PassiveCpuSliceState.MeterUnavailable, processed, wall: elapsed.Ticks, charged: null);
            long wall = elapsed.Ticks;
            // Report thread CPU separately. Charge wall too, including scheduler delay /
            // accounting quantization; neither number is a whole-system measurement.
            long charge = Math.Max(MinimumChargeTicks, Math.Max(cpu, wall));
            budget = Math.Max(0, budget - charge);
            if (charge > slice) return Stop(PassiveCpuSliceState.Overrun, processed, cpu, wall, charge);
            long cost = (charge + processed - 1) / processed;
            unitEstimate = Math.Min(SliceMaximumTicks, Math.Max(MinimumChargeTicks, Math.Max(cost * 2, unitEstimate - unitEstimate / 8)));
            hasEstimate = true;
            if (cancellationToken.IsCancellationRequested)
            { budget = 0; return Receipt(status = PassiveCpuSliceState.Cancelled, processed, cpu, wall, charge); }
            if (Revoked) return Defer(processed, cpu, wall, charge);
            if (left == 0) return Receipt(status = PassiveCpuSliceState.Completed, processed, cpu, wall, charge);
            if (!Fresh(end)) { budget = 0; return Receipt(status = PassiveCpuSliceState.Stale, processed, cpu, wall, charge); }
            return Receipt(status = PassiveCpuSliceState.Progress, processed, cpu, wall, charge);
        }
        finally { Leave(); }
    }

    private PassiveCpuThreadReading? ReadMeter()
    {
        try { return meter.ReadCurrent(); } catch { return null; }
    }

    private PassiveCpuSliceReceipt Stop(PassiveCpuSliceState reason, int units = 0,
        long? cpu = null, long? wall = null, long? charged = 0)
    {
        stopped = true; budget = 0; return Receipt(status = reason, units, cpu, wall, charged);
    }
}
