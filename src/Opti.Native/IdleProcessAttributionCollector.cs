namespace Opti.Native;

/// <summary>Separate bounded, read-only paired process attribution for explicit idle analysis. No known-cohort changes.</summary>
internal static class IdleProcessAttributionCollector
{
    internal const int MaximumSnapshotEntries=4096,MaximumHandles=128,TopPerMetric=3,MaximumRows=12,MaximumLogicalProcessors=4096;
    private static readonly TimeSpan PhaseBudget=TimeSpan.FromSeconds(2),Separation=TimeSpan.FromSeconds(2),
        OverallBudget=TimeSpan.FromSeconds(7),MaximumReadSkew=TimeSpan.FromMilliseconds(100);
    private sealed record Sample(WorkloadLifetime Lifetime,long Timestamp,WorkloadCounters Counters,IdleProcessImageHint? Image);
    private sealed class Pair(IdleProcessCandidate candidate,int order)
    {
        public IdleProcessCandidate Candidate{get;}=candidate;
        public int Order{get;}=order;
        public IIdleProcessReadHandle? Handle;
        public WorkloadPairOutcome Outcome=WorkloadPairOutcome.LimitSkipped;
        public Sample? First,Last;
        public double? PairedMs;
        public void Release(){var handle=Handle;Handle=null;handle?.Dispose();}
    }
    private sealed record Ranked(int Order,string? SafeName,IdleProcessRoleHint Role,IdleProcessPathCategory Path,double PairedMs,
        double? Cpu,IdleProcessMemoryPair? Commit,IdleProcessMemoryPair? Resident,long? Read,long? Write)
    {
        public long? Transfers=>Read is long r&&Write is long w?r+w:null;
        public override string ToString()=>"Private ranked observation";
    }

    internal static async Task<IdleProcessAttributionEvidence> ReadAsync(IIdleProcessSource source,TimeProvider clock,
        Func<TimeSpan,CancellationToken,Task> delay,CancellationToken token)
    {
        var pairs=new List<Pair>();
        try
        {
            token.ThrowIfCancellationRequested();
            var startUtc=clock.GetUtcNow();var start=clock.GetTimestamp();
            bool Expired(long at,TimeSpan limit){var elapsed=clock.GetElapsedTime(at);return elapsed<TimeSpan.Zero||elapsed>=limit;}
            bool Stop(long phase)=>token.IsCancellationRequested||Expired(phase,PhaseBudget)||Expired(start,OverallBudget);
            if(startUtc.Year is <2000 or >2100||clock.TimestampFrequency<=0)return Empty(WorkloadResourceState.ClockUncertain);
            var enumeration=source.Enumerate(startUtc.ToFileTime(),()=>Stop(start));
            token.ThrowIfCancellationRequested();
            if(!enumeration.Succeeded)return Empty(enumeration.LimitReached?WorkloadResourceState.BudgetExceeded:WorkloadResourceState.Unavailable);
            if(Expired(start,OverallBudget))return Empty(WorkloadResourceState.BudgetExceeded);
            if(enumeration.BeforeEnumerationFileTime!=startUtc.ToFileTime()||enumeration.Candidates is not {Count:<=MaximumSnapshotEntries} all||
                all.Any(c=>c is null||c.Pid<=0))return Empty(WorkloadResourceState.Unavailable);
            int order=0;
            foreach(var group in all.GroupBy(c=>c.Pid))
            {
                var c=group.First(); var pair=new Pair(c with {SafeSnapshotBasename=IdleProcessImageHints.SafeBasename(c.SafeSnapshotBasename),Ambiguous=c.Ambiguous||group.Count()!=1},order++);
                if(pair.Candidate.Ambiguous)pair.Outcome=WorkloadPairOutcome.AmbiguousClass;
                pairs.Add(pair);
            }
            bool enumerationComplete=enumeration.Complete&&!enumeration.LimitReached&&!pairs.Any(p=>p.Candidate.Ambiguous);
            bool limit=enumeration.LimitReached;
            int? logicalStart=Logical(source);
            // Interleave contextual names and other candidates; this is a bounded sample, not a global ranking.
            var known=new Queue<Pair>(pairs.Where(p=>!p.Candidate.Ambiguous&&IdleProcessImageHints.Role(p.Candidate.SafeSnapshotBasename)!=IdleProcessRoleHint.Unknown));
            var other=new Queue<Pair>(pairs.Where(p=>!p.Candidate.Ambiguous&&IdleProcessImageHints.Role(p.Candidate.SafeSnapshotBasename)==IdleProcessRoleHint.Unknown));
            int attempts=0;
            while((known.Count>0||other.Count>0)&&attempts<MaximumHandles&&!Stop(start))
            {
                var queue=(attempts%2==0&&known.Count>0)||other.Count==0?known:other;
                var pair=queue.Dequeue();token.ThrowIfCancellationRequested();attempts++;
                try
                {
                    var opened=source.Open(pair.Candidate.Pid);pair.Handle=opened.Handle;
                    if(pair.Handle is null){pair.Outcome=Failure(opened.Failure);continue;}
                    (pair.First,pair.Outcome)=Capture(pair,clock,enumeration.BeforeEnumerationFileTime,token);
                    if(pair.First is null)pair.Release();
                }
                catch(Exception ex) when(WorkloadResourceCollector.SourceError(ex))
                {pair.Release();pair.Outcome=ex is UnauthorizedAccessException?WorkloadPairOutcome.AccessDenied:WorkloadPairOutcome.Unavailable;}
            }
            if(known.Count>0||other.Count>0)limit=true;
            if(pairs.Any(p=>p.First is not null))
            {
                token.ThrowIfCancellationRequested();if(Expired(start,OverallBudget))return Empty(WorkloadResourceState.BudgetExceeded);
                await delay(Separation,token).ConfigureAwait(false);token.ThrowIfCancellationRequested();var phase=clock.GetTimestamp();
                foreach(var pair in pairs.Where(p=>p.First is not null))
                {
                    token.ThrowIfCancellationRequested();
                    if(Stop(phase)){pair.Outcome=WorkloadPairOutcome.LimitSkipped;limit=true;pair.Release();continue;}
                    try
                    {
                        (pair.Last,pair.Outcome)=Capture(pair,clock,enumeration.BeforeEnumerationFileTime,token);
                        if(pair.Last is { } last&&pair.First is { } first)
                        {
                            var span=clock.GetElapsedTime(first.Timestamp,last.Timestamp);
                            if(span<TimeSpan.FromMilliseconds(1500)||span>TimeSpan.FromSeconds(6)){pair.Last=null;pair.Outcome=WorkloadPairOutcome.TimingUncertain;}
                            else{pair.PairedMs=span.TotalMilliseconds;pair.Outcome=WorkloadPairOutcome.Paired;}
                        }
                    }
                    catch(Exception ex) when(WorkloadResourceCollector.SourceError(ex))
                    {pair.Last=null;pair.Outcome=ex is UnauthorizedAccessException?WorkloadPairOutcome.AccessDenied:WorkloadPairOutcome.Unavailable;}
                    finally{pair.Release();}
                }
            }
            token.ThrowIfCancellationRequested();if(Expired(start,OverallBudget))return Empty(WorkloadResourceState.BudgetExceeded);
            int? logicalEnd=Logical(source),logical=logicalStart is not null&&logicalStart==logicalEnd?logicalStart:null;
            token.ThrowIfCancellationRequested();
            var elapsed=clock.GetElapsedTime(start);var end=clock.GetUtcNow();
            if(elapsed<TimeSpan.Zero||end<startUtc||end.Year is <2000 or >2100||(end-startUtc-elapsed).Duration()>TimeSpan.FromSeconds(1))return Empty(WorkloadResourceState.ClockUncertain);
            if(elapsed>OverallBudget)return Empty(WorkloadResourceState.BudgetExceeded);
            var ranked=pairs.Where(p=>p.Outcome==WorkloadPairOutcome.Paired&&p.First is not null&&p.Last is not null&&p.PairedMs is >0).Select(p=>Project(p,logical)).ToArray();
            var coverage=new IdleProcessCoverage(pairs.Count,attempts,ranked.Length,ranked.Count(p=>p.Cpu.HasValue),ranked.Count(p=>p.Commit is not null),ranked.Count(p=>p.Resident is not null),
                ranked.Count(p=>p.Read.HasValue),ranked.Count(p=>p.Write.HasValue),ranked.Count(p=>p.Transfers.HasValue),Array.AsReadOnly(Enum.GetValues<WorkloadPairOutcome>().Select(o=>new WorkloadResourcePairCount(o,pairs.Count(p=>p.Outcome==o))).ToArray()));
            bool complete=enumerationComplete&&!limit&&ranked.Length==pairs.Count&&coverage.CpuCovered==pairs.Count&&coverage.PrivateCommitCovered==pairs.Count&&coverage.PrivateResidentCovered==pairs.Count&&coverage.BothTransferCovered==pairs.Count;
            token.ThrowIfCancellationRequested();
            return new(complete?WorkloadResourceState.CompleteInitialCohort:WorkloadResourceState.Partial,startUtc.ToUniversalTime(),end.ToUniversalTime(),Math.Round(elapsed.TotalMilliseconds,3),enumerationComplete,limit,logical,coverage,Top(ranked));
        }
        catch(OperationCanceledException)when(token.IsCancellationRequested){return Empty(WorkloadResourceState.Cancelled);}
        catch(Exception ex)when(WorkloadResourceCollector.SourceError(ex)){return Empty(WorkloadResourceState.Unavailable);}
        finally{foreach(var p in pairs)try{p.Release();}catch(Exception ex)when(WorkloadResourceCollector.SourceError(ex)){}}
    }
    private static IdleProcessAttributionEvidence Empty(WorkloadResourceState state)=>IdleProcessAttributionEvidence.Empty(state);
    private static int? Logical(IIdleProcessSource source)
    {try{return source.ReadLogicalProcessorCount() is int n&&n is >0 and <=MaximumLogicalProcessors?n:null;}catch(Exception ex)when(WorkloadResourceCollector.SourceError(ex)){return null;}}
    private static WorkloadPairOutcome Failure(WorkloadPairOutcome failure)=>failure is WorkloadPairOutcome.AccessDenied or WorkloadPairOutcome.Exited or WorkloadPairOutcome.LifetimeChangedOrNew or WorkloadPairOutcome.AmbiguousClass or WorkloadPairOutcome.TimingUncertain?failure:WorkloadPairOutcome.Unavailable;
    private static IdleProcessImageHint? Hint(IIdleProcessReadHandle handle)
    {
        try
        {
            var image=handle.ReadImageHint();
            return image is { } i&&IdleProcessImageHints.SafeBasename(i.SafeBasename) is { } safe&&Enum.IsDefined(i.PathCategory)?new(safe,i.PathCategory):null;
        }
        catch(Exception ex)when(WorkloadResourceCollector.SourceError(ex)){return null;}
    }
    private static bool SameHint(IdleProcessImageHint? a,IdleProcessImageHint? b)=>a is not null&&b is not null&&a.PathCategory==b.PathCategory&&string.Equals(a.SafeBasename,b.SafeBasename,StringComparison.OrdinalIgnoreCase);
    private static (Sample?,WorkloadPairOutcome) Capture(Pair pair,TimeProvider clock,long beforeEnumeration,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();var handle=pair.Handle!;
        var identity=handle.ReadIdentity();
        if(identity.Lifetime is not { } life)return(null,Failure(identity.Failure));
        if(life.Pid!=pair.Candidate.Pid||life.CreatedFileTime<=0||life.CreatedFileTime>beforeEnumeration||pair.First is { } first&&first.Lifetime!=life)return(null,WorkloadPairOutcome.LifetimeChangedOrNew);
        var image=Hint(handle);token.ThrowIfCancellationRequested();var at=clock.GetTimestamp();var counters=handle.ReadCounters();
        token.ThrowIfCancellationRequested();var after=clock.GetTimestamp();var verified=handle.ReadIdentity();
        if(verified.Lifetime is not { } final)return(null,Failure(verified.Failure));if(final!=life)return(null,WorkloadPairOutcome.LifetimeChangedOrNew);
        var afterImage=Hint(handle);var end=handle.ReadIdentity();
        if(end.Lifetime is not { } finalAgain)return(null,Failure(end.Failure));if(finalAgain!=life)return(null,WorkloadPairOutcome.LifetimeChangedOrNew);
        var skew=clock.GetElapsedTime(at,after);if(after<at||skew<TimeSpan.Zero||skew>MaximumReadSkew)return(null,WorkloadPairOutcome.TimingUncertain);
        var accepted=SameHint(image,afterImage)&&string.Equals(image!.SafeBasename,pair.Candidate.SafeSnapshotBasename,StringComparison.OrdinalIgnoreCase)?image:null;
        return(new(life,checked(at+checked(after-at)/2),counters,accepted),WorkloadPairOutcome.Paired);
    }
    private static Ranked Project(Pair p,int? logical)
    {
        var a=p.First!;var b=p.Last!;double ms=p.PairedMs!.Value;
        var name=SameHint(a.Image,b.Image)?b.Image!.SafeBasename:null;
        double? cpu=null;
        if(logical is int n&&a.Counters.Cpu is { } ac&&b.Counters.Cpu is { } bc&&ac.Kernel100Ns>=0&&ac.User100Ns>=0&&bc.Kernel100Ns>=ac.Kernel100Ns&&bc.User100Ns>=ac.User100Ns&&bc.Kernel100Ns!=long.MaxValue&&bc.User100Ns!=long.MaxValue)
        {double percent=100d*((double)(bc.Kernel100Ns-ac.Kernel100Ns)+(bc.User100Ns-ac.User100Ns))/(ms*10_000d*n);if(double.IsFinite(percent)&&percent is >=0 and <=100)cpu=Math.Round(percent,6);}
        IdleProcessMemoryPair? Memory(Func<ProcessMemoryCounters,long?> value)=>a.Counters.Memory is { } am&&b.Counters.Memory is { } bm&&ProcessMemoryNative.Validate(am) is { } av&&ProcessMemoryNative.Validate(bm) is { } bv&&value(av) is long f&&value(bv) is long l?new(f,l):null;
        long? Transfer(Func<WorkloadIo,ulong?> value)=>a.Counters.Io is { } ai&&b.Counters.Io is { } bi&&value(ai) is ulong f&&value(bi) is ulong l&&f!=ulong.MaxValue&&l!=ulong.MaxValue&&l>=f&&l-f<=(ulong)ProcessMemoryNative.MaximumPerProcessBytes?(long)(l-f):null;
        return new(p.Order,name,IdleProcessImageHints.Role(name),name is null?IdleProcessPathCategory.Unknown:b.Image!.PathCategory,ms,cpu,Memory(m=>m.PrivateCommitBytes),Memory(m=>m.PrivateResidentBytes),Transfer(io=>io.Read),Transfer(io=>io.Write));
    }
    private static IReadOnlyList<IdleProcessAttributionRow> Top(Ranked[] rows)
    {
        Dictionary<int,int> Ranks(Func<Ranked,double?> metric)=>rows.Where(r=>metric(r) is >0).OrderByDescending(r=>metric(r)).ThenBy(r=>r.Order).Take(TopPerMetric).Select((r,i)=>(r.Order,Rank:i+1)).ToDictionary(x=>x.Order,x=>x.Rank);
        var cpu=Ranks(r=>r.Cpu);var commit=Ranks(r=>r.Commit?.LastBytes);var resident=Ranks(r=>r.Resident?.LastBytes);var transfer=Ranks(r=>r.Transfers);
        int? Rank(Dictionary<int,int> map,int order)=>map.TryGetValue(order,out int rank)?rank:null;
        var selected=rows.Where(r=>cpu.ContainsKey(r.Order)||commit.ContainsKey(r.Order)||resident.ContainsKey(r.Order)||transfer.ContainsKey(r.Order)).OrderBy(r=>Math.Min(Math.Min(Rank(cpu,r.Order)??int.MaxValue,Rank(commit,r.Order)??int.MaxValue),Math.Min(Rank(resident,r.Order)??int.MaxValue,Rank(transfer,r.Order)??int.MaxValue))).ThenBy(r=>r.Order).Take(MaximumRows).ToArray();
        return Array.AsReadOnly(selected.Select((r,i)=>new IdleProcessAttributionRow(i+1,r.SafeName,r.Role,r.Path,IdleProcessSignerCategory.Unknown,r.PairedMs,r.Cpu,r.Commit,r.Resident,r.Read,r.Write,Rank(cpu,r.Order),Rank(commit,r.Order),Rank(resident,r.Order),Rank(transfer,r.Order))).ToArray());
    }
}
