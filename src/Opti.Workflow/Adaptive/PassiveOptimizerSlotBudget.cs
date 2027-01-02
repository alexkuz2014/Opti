namespace Opti.Workflow.Adaptive;

/// <summary>Source-only forecast input. The future caller must project an actual accepted
/// monitoring slot in the same live read domain; this value is not a native evidence receipt.</summary>
internal readonly record struct PassiveOptimizerSample(int Sequence, long ObservedAt,
    double? CpuPercent, double? CommitPercent, double? AvailableMiB, double? DiskQueue,
    double? DiskReadOperations, double? DiskWriteOperations, double? ReadLatencyMs, double? WriteLatencyMs);
internal enum PassiveOptimizerOwnWork { ComputeChunk, DiskChunk }
internal enum PassiveOptimizerOutcome { Completed, UnknownOrStale, Warming, PredictedContention, Busy, SlotConsumed, Cancelled, Exceeded, Failed }
internal readonly record struct PassiveOptimizerWorkResult<T>(PassiveOptimizerOutcome Outcome, T? Value, double? ElapsedMilliseconds)
    where T : class;

/// <summary>
/// Forecasts a short admission interval for optional, cooperative OWN work only.
/// No process/setting action, additional telemetry, automatic queue or retry.
/// Not wired to production monitoring; the owner must use the existing QuietOwnWorkBudget
/// foreground/drain guard as well. Cancellation never releases the occupied slot early.
/// Thresholds are conservative experimental heuristics, not hardware diagnosis.
/// </summary>
internal sealed class PassiveOptimizerSlotBudget(TimeProvider clock)
{
    internal static readonly TimeSpan SlotCadence = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan SliceLimit = TimeSpan.FromMilliseconds(250);
    private readonly object sync = new();
    private readonly long frequency=ReadFrequency(clock);
    private bool clockFaulted;
    private long? lastClockRead;
    private int lastGrantedSequence=-1;
    private PassiveOptimizerSample? last;
    private Pressure? previous, slope;
    private Pressure? forecast;
    private int acceptedCompute, acceptedDisk;
    private int highSequence = -1;
    private long? highTimestamp;
    private Lease? active;

    private readonly record struct Pressure(double Cpu, double Commit, double Memory, double Queue, double Latency)
    {
        internal Pressure Difference(Pressure old) => new(Cpu-old.Cpu, Commit-old.Commit,
            Memory-old.Memory, Queue-old.Queue, Latency-old.Latency);
        internal Pressure Smooth(Pressure next) => new((Cpu+next.Cpu)/2, (Commit+next.Commit)/2,
            (Memory+next.Memory)/2, (Queue+next.Queue)/2, (Latency+next.Latency)/2);
        // Only adverse movement predicts extra contention. Available memory has opposite sign.
        internal Pressure Predict(Pressure trend) => new(Cpu+Math.Clamp(trend.Cpu,0,20),
            Commit+Math.Clamp(trend.Commit,0,10), Memory+Math.Clamp(trend.Memory,-512,0),
            Queue+Math.Clamp(trend.Queue,0,3), Latency+Math.Clamp(trend.Latency,0,15));
        internal bool Inside(PassiveOptimizerOwnWork work) => work switch
        {
            PassiveOptimizerOwnWork.ComputeChunk => Cpu <= 65 && Commit <= 80 && Memory >= 1024 && Queue <= 2 && Latency <= 15,
            PassiveOptimizerOwnWork.DiskChunk => Cpu <= 55 && Commit <= 75 && Memory >= 1536 && Queue <= 1 && Latency <= 8,
            _ => false,
        };
    }

    private static bool Range(double? x, double max) => x is double d && double.IsFinite(d) && d >= 0 && d <= max;
    private static double? ActiveLatency(double? operations, double? latency)
    {
        if (!Range(operations, 1_000_000_000)) return null;
        // A real zero-operation slot is not a latency measurement. Only for budget
        // admission may it contribute no active-I/O latency risk, not an exported zero.
        if (operations == 0) return 0;
        return Range(latency, 60000) ? latency : null;
    }
    private static Pressure? ToPressure(PassiveOptimizerSample s)
    {
        if (!Range(s.CpuPercent, 100) || !Range(s.CommitPercent, 100) ||
            !Range(s.AvailableMiB, 100_000_000) || !Range(s.DiskQueue, 1_000_000)) return null;
        var read = ActiveLatency(s.DiskReadOperations, s.ReadLatencyMs);
        var write = ActiveLatency(s.DiskWriteOperations, s.WriteLatencyMs);
        if (read is null || write is null) return null;
        return new(s.CpuPercent!.Value, s.CommitPercent!.Value, s.AvailableMiB!.Value,
            s.DiskQueue!.Value, Math.Max(read.Value, write.Value));
    }

    private static long ReadFrequency(TimeProvider clock)
    { try { return clock.TimestampFrequency; } catch(Exception) { return 0; } }

    // All reads occur under sync. A provider failure/change/regression permanently
    // invalidates this instance's evidence domain; a new owner must start over.
    private bool TryNow(out long now)
    {
        now=0;
        if(clockFaulted || frequency<=0) return false;
        try
        {
            now=clock.GetTimestamp();
            if(clock.TimestampFrequency!=frequency || (lastClockRead is long prior && now<prior))
                throw new InvalidOperationException();
            lastClockRead=now;
            return true;
        }
        catch(Exception)
        {
            clockFaulted=true;
            ResetEvidence();
            return false;
        }
    }
    private void ResetEvidence()
    { last=null; previous=null; slope=null; forecast=null; acceptedCompute=acceptedDisk=0; }

    private double? Seconds(long start,long end)
    {
        if(frequency<=0 || end<start) return null;
        try { return checked(end-start)/(double)frequency; }
        catch(OverflowException) { return null; }
    }

    private bool Fresh(long observed,long now) =>
        Seconds(observed,now) is double age && age<=SlotCadence.TotalSeconds;

    /// <summary>Single owner feeds exact consecutive accepted slots; invalid, missing, replayed,
    /// future or out-of-order input discards accumulated eligibility instead of inferring idle.</summary>
    internal void Observe(PassiveOptimizerSample sample)
    {
        Lease? cancel = null;
        lock(sync)
        {
            bool clockOk=TryNow(out long now);
            bool ordered = clockOk && sample.Sequence >= 0 && sample.Sequence > highSequence &&
                (highTimestamp is not long h || sample.ObservedAt > h) && Fresh(sample.ObservedAt, now);
            if (ordered) { highSequence=sample.Sequence; highTimestamp=sample.ObservedAt; }
            var p = ordered ? ToPressure(sample) : null;
            bool contiguous = last is { } old && sample.Sequence == old.Sequence+1 &&
                Seconds(old.ObservedAt,sample.ObservedAt) is double interval && interval>=4 && interval<=6;
            if (p is null)
            {
                ResetEvidence();
            }
            else
            {
                if (!contiguous) { previous=null; slope=null; acceptedCompute=acceptedDisk=0; }
                var delta = previous is { } prev ? p.Value.Difference(prev) : default;
                slope = slope is { } trend ? trend.Smooth(delta) : delta;
                forecast = p.Value.Predict(slope.Value);
                previous=p; last=sample;
                // Recover slowly from any actual/predicted contention even if a later
                // reading briefly dips. Permission is per owned slot, never a global mode.
                acceptedCompute = forecast.Value.Inside(PassiveOptimizerOwnWork.ComputeChunk) ? Math.Min(3, acceptedCompute+1) : 0;
                acceptedDisk = forecast.Value.Inside(PassiveOptimizerOwnWork.DiskChunk) ? Math.Min(3, acceptedDisk+1) : 0;
            }
            if (active is { } current && Admission(current.Kind,now) != PassiveOptimizerOutcome.Completed)
            {
                current.Revoke();
                cancel=current;
            }
        }
        cancel?.Cancel();
    }

    private PassiveOptimizerOutcome Admission(PassiveOptimizerOwnWork kind,long now)
    {
        if (!Enum.IsDefined(kind)) return PassiveOptimizerOutcome.Failed;
        if (last is not { } s || forecast is not { } p || !Fresh(s.ObservedAt, now)) return PassiveOptimizerOutcome.UnknownOrStale;
        if (!p.Inside(kind)) return PassiveOptimizerOutcome.PredictedContention;
        return (kind==PassiveOptimizerOwnWork.ComputeChunk ? acceptedCompute : acceptedDisk) < 3
            ? PassiveOptimizerOutcome.Warming : PassiveOptimizerOutcome.Completed;
    }

    // Snapshot only: existing QuietOwnWorkBudget still owns foreground admission,
    // lifetime, cancellation and drain. Do not wrap a seconds-long provider in a 250ms slice.
    internal PassiveOptimizerOutcome CanAdmitExistingQuietLease(PassiveOptimizerOwnWork kind)
    {
        lock(sync) return active is not null ? PassiveOptimizerOutcome.Busy : TryNow(out long now)
            ? Admission(kind,now) : PassiveOptimizerOutcome.UnknownOrStale;
    }

    // Historical pure projection: earlier accepted slots can be older than 5s
    // provided the last observation is fresh and the exact slot cadence is continuous.
    // No lease/ticket/authority or persistent state is acquired from a replay.
    internal PassiveOptimizerOutcome CanAdmitExistingQuietLease(PassiveOptimizerOwnWork kind,
        IReadOnlyList<PassiveOptimizerSample> exactLastThree)
    {
        if (!Enum.IsDefined(kind) || exactLastThree is not {Count:3}) return PassiveOptimizerOutcome.UnknownOrStale;
        lock(sync)
        {
            if (active is not null) return PassiveOptimizerOutcome.Busy;
            var latest=exactLastThree[2];
            if (!TryNow(out long now) || !Fresh(latest.ObservedAt,now)) return PassiveOptimizerOutcome.UnknownOrStale;
            Pressure? prior=null, trend=null;
            bool contention=false;
            for(int i=0;i<3;i++)
            {
                var slot=exactLastThree[i];
                if (slot.Sequence<0 || slot.ObservedAt>latest.ObservedAt || ToPressure(slot) is not { } p)
                    return PassiveOptimizerOutcome.UnknownOrStale;
                if(i>0)
                {
                    var previousSlot=exactLastThree[i-1];
                    if (slot.Sequence!=previousSlot.Sequence+1 || Seconds(previousSlot.ObservedAt,slot.ObservedAt)
                        is not double interval || interval<4 || interval>6) return PassiveOptimizerOutcome.UnknownOrStale;
                }
                var delta=prior is { } prev?p.Difference(prev):default;
                trend=trend is { } old?old.Smooth(delta):delta;
                bool inside=p.Predict(trend.Value).Inside(kind);
                if(!inside && i==2) return PassiveOptimizerOutcome.PredictedContention;
                if(!inside) contention=true;
                prior=p;
            }
            return contention?PassiveOptimizerOutcome.Warming:PassiveOptimizerOutcome.Completed;
        }
    }

    private sealed class Lease(PassiveOptimizerOwnWork kind)
    {
        internal PassiveOptimizerOwnWork Kind { get; }=kind;
        internal CancellationTokenSource Stop { get; }=new();
        private int revoked;
        internal bool Revoked => Volatile.Read(ref revoked)!=0;
        internal void Revoke()=>Interlocked.Exchange(ref revoked,1);
        internal void Cancel()
        {
            try { Stop.Cancel(); } catch(ObjectDisposedException) { } catch(AggregateException) { }
        }
    }

    /// <summary>Runs at most one bounded voluntary own chunk. Caller must ensure the callback
    /// actually drains before returning, not merely stop waiting. No late result accepted after
    /// cancellation/revocation/expiry. Explicit user work and mandatory sampling bypass this policy.</summary>
    internal async Task<PassiveOptimizerWorkResult<T>> TryRunAsync<T>(PassiveOptimizerOwnWork kind,
        Func<CancellationToken,Task<T?>> ownChunk, CancellationToken token) where T:class
    {
        if (token.IsCancellationRequested) return new(PassiveOptimizerOutcome.Cancelled,null,null);
        Lease lease;
        long start;
        lock(sync)
        {
            if (active is not null) return new(PassiveOptimizerOutcome.Busy,null,null);
            if(!TryNow(out start)) return new(PassiveOptimizerOutcome.UnknownOrStale,null,null);
            var outcome=Admission(kind,start);
            if (outcome!=PassiveOptimizerOutcome.Completed) return new(outcome,null,null);
            int sequence=last!.Value.Sequence;
            if(sequence<=lastGrantedSequence) return new(PassiveOptimizerOutcome.SlotConsumed,null,null);
            // Reserve exactly one attempt per accepted slot, including setup failure.
            // Never catch up or reissue the same grant after completion/cancellation.
            active=lease=new(kind);
            lastGrantedSequence=sequence;
        }
        CancellationTokenSource? limit=null, linked=null;
        bool ran=false;
        (PassiveOptimizerOutcome Outcome,double? Elapsed) Snapshot()
        {
            // One timestamp establishes both the outcome and its elapsed receipt.
            // Never read clock again after classifying a completed result.
            lock(sync)
            {
                bool cancelled=token.IsCancellationRequested || lease.Revoked || lease.Stop.IsCancellationRequested;
                if(!TryNow(out long now) || Seconds(start,now) is not double seconds)
                    return (cancelled?PassiveOptimizerOutcome.Cancelled:PassiveOptimizerOutcome.UnknownOrStale,null);
                double ms=seconds*1000;
                if(cancelled) return (PassiveOptimizerOutcome.Cancelled,ms);
                if(limit?.IsCancellationRequested==true || ms>SliceLimit.TotalMilliseconds)
                    return (PassiveOptimizerOutcome.Exceeded,ms);
                return (Admission(kind,now)==PassiveOptimizerOutcome.Completed
                    ? PassiveOptimizerOutcome.Completed:PassiveOptimizerOutcome.Cancelled,ms);
            }
        }
        try
        {
            // Provider timer creation and every linked token setup is inside the
            // finally-protected ownership region. Neither failure leaks the lease.
            limit=new CancellationTokenSource(SliceLimit,clock);
            linked=CancellationTokenSource.CreateLinkedTokenSource(token,limit.Token,lease.Stop.Token);
            var before=Snapshot();
            if(before.Outcome!=PassiveOptimizerOutcome.Completed) return new(before.Outcome,null,null);
            ran=true;
            var value=await ownChunk(linked.Token).ConfigureAwait(false);
            var after=Snapshot();
            return after.Outcome!=PassiveOptimizerOutcome.Completed ? new(after.Outcome,null,after.Elapsed)
                : value is null ? new(PassiveOptimizerOutcome.Failed,null,after.Elapsed)
                : new(PassiveOptimizerOutcome.Completed,value,after.Elapsed);
        }
        catch(Exception)
        {
            var state=Snapshot();
            return new(state.Outcome==PassiveOptimizerOutcome.Completed ? PassiveOptimizerOutcome.Failed : state.Outcome,null,ran?state.Elapsed:null);
        }
        finally
        {
            // Actual owned callback has returned (or setup failed). Cleanup of
            // a hostile/failed timer cannot retain the lease indefinitely.
            try { linked?.Dispose(); } catch(Exception) { }
            try { limit?.Dispose(); } catch(Exception) { }
            lock(sync) if(ReferenceEquals(active,lease)) active=null;
            lease.Stop.Dispose();
        }
    }
}
