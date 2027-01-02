namespace Opti.Workflow.Monitoring;

/// <summary>Relative minute buckets of accepted local system polls; no input timestamp, application,
/// path, identity, raw sample, keys or mouse coordinates. Idle is a Windows input indication only.</summary>
public sealed record IdleHardwareCounter(MonitoringMetric Metric,int CoveredSlots,double? Average);
public sealed record IdleHardwareGroup(int Slots,int CoreCoveredSlots,double? CpuAverage,double? RamAverage,double? CommitAverage,
    IReadOnlyList<IdleHardwareCounter> Counters,int AcSlots,int BatterySlots,int UnknownPowerSlots,
    int HighCpuSlots,int DiskPressureSlots,int CommitPressureSlots,int CpuCoveredSlots,int DiskContextCoveredSlots,int CommitCoveredSlots);
public sealed record IdleHardwareMinute(int MinuteIndex,int AttemptedSlots,IdleHardwareGroup Idle,IdleHardwareGroup Active,IdleHardwareGroup Unknown);
public sealed record IdleHardwareTrendSummary(IReadOnlyList<IdleHardwareMinute> Minutes,int LongestIdleRun,
    int LongestIdleHighCpuRun,int LongestIdleDiskPressureRun,int LongestIdleCommitPressureRun)
{
    public int IdleSlots=>Minutes.Sum(m=>m.Idle.Slots);
    public int ActiveSlots=>Minutes.Sum(m=>m.Active.Slots);
    public int UnknownSlots=>Minutes.Sum(m=>m.Unknown.Slots);
}
public enum IdleHardwareTrendCoverage { NotRecorded,Invalid,Partial,Covered }
public sealed class IdleHardwareTrendAssessment
{
    internal IdleHardwareTrendAssessment(IdleHardwareTrendCoverage coverage,IdleHardwareTrendSummary? summary)
        =>(Coverage,Summary)=(coverage,summary);
    public IdleHardwareTrendCoverage Coverage { get; }
    public IdleHardwareTrendSummary? Summary { get; }
    public bool HasSustainedIdleHighCpu=>Qualified(g=>g.CpuCoveredSlots)&&Summary?.LongestIdleHighCpuRun>=IdleHardwareTrendEvidence.MinimumSustainedSlots;
    public bool HasSustainedIdleDiskPressure=>Qualified(g=>g.DiskContextCoveredSlots)&&Summary?.LongestIdleDiskPressureRun>=IdleHardwareTrendEvidence.MinimumSustainedSlots;
    public bool HasSustainedIdleCommitPressure=>Qualified(g=>g.CommitCoveredSlots)&&Summary?.LongestIdleCommitPressureRun>=IdleHardwareTrendEvidence.MinimumSustainedSlots;
    private bool Qualified(Func<IdleHardwareGroup,int> covered)=>Coverage==IdleHardwareTrendCoverage.Covered&&Summary is {IdleSlots:>0} s&&
        s.Minutes.Sum(m=>covered(m.Idle))*100>=s.IdleSlots*80;
    public bool CanAuthorizeAction=>false;
}

/// <summary>Historical aggregate created only from the accepted runner's validated windows.
/// Bind the exact final and existing at-most-three retained prior window objects, not raw samples
/// or a caller-supplied aggregate. Earlier windows are represented by bounded relative buckets only.</summary>
public sealed class BrainIdleHardwareTrendSummary
{
    private readonly MonitoringResult _exactFinal;
    private readonly MonitoringResult[] _exactRetainedPrior;
    private readonly DateTimeOffset _firstStartedUtc,_lastEndedUtc;
    private BrainIdleHardwareTrendSummary(IReadOnlyList<MonitoringResult> windows,IdleHardwareTrendCoverage coverage,IdleHardwareTrendSummary summary)
    {
        (CompletedWindows,Coverage,Summary)=(windows.Count,coverage,summary);
        _exactFinal=windows[^1];_exactRetainedPrior=windows.Take(windows.Count-1).TakeLast(3).ToArray();
        _firstStartedUtc=windows[0].StartedUtc;_lastEndedUtc=_exactFinal.EndedUtc;
    }
    public int CompletedWindows { get; }
    public IdleHardwareTrendCoverage Coverage { get; }
    public IdleHardwareTrendSummary Summary { get; }
    public bool HasSustainedIdleHighCpu=>new IdleHardwareTrendAssessment(Coverage,Summary).HasSustainedIdleHighCpu;
    public bool HasSustainedIdleDiskPressure=>new IdleHardwareTrendAssessment(Coverage,Summary).HasSustainedIdleDiskPressure;
    public bool HasSustainedIdleCommitPressure=>new IdleHardwareTrendAssessment(Coverage,Summary).HasSustainedIdleCommitPressure;
    public bool CanAuthorizeAction=>false;

    internal bool Matches(BrainObservationResult observation,MonitoringResult final,int count) =>
        ReferenceEquals(observation.OverallIdleHardwareTrend,this)&&ReferenceEquals(final,_exactFinal)&&ReferenceEquals(observation.LastWindow,final)&&
        count==CompletedWindows&&observation.CompletedWindows==count&&observation.OverallStartedUtc==_firstStartedUtc&&
        observation.OverallEndedUtc==_lastEndedUtc&&observation.PriorWindows is {} prior&&prior.Count==_exactRetainedPrior.Length&&
        prior.Select((w,i)=>ReferenceEquals(w,_exactRetainedPrior[i])).All(same=>same);

    internal static BrainIdleHardwareTrendSummary? CreateFromAcceptedWindows(IReadOnlyList<MonitoringResult> windows,DateTimeOffset now)
    {
        var five=TimeSpan.FromMinutes(5);
        if(windows.Count is <1 or >12||windows.Any(w=>w is null||w.Cancelled||w.Duration!=MonitoringDuration.Minutes5||
            w.Elapsed<five||w.Elapsed>five.Add(TimeSpan.FromSeconds(5)))||
            windows.Zip(windows.Skip(1)).Any(pair=>pair.First.EndedUtc>pair.Second.StartedUtc)||
            (windows[^1].EndedUtc-windows[0].StartedUtc)>TimeSpan.FromMinutes(60).Add(TimeSpan.FromSeconds(5)))return null;
        var all=windows.Select(w=>IdleHardwareTrendEvidence.Assess(w,now)).ToArray();
        if(all.Any(a=>a.Summary is null))return null;
        var minutes=all.SelectMany(a=>a.Summary!.Minutes).Select((m,i)=>m with{MinuteIndex=i}).ToArray();
        if(minutes.Length>60)return null;
        // Window handoffs are not proven contiguous slots. Never join runs across boundaries.
        return new(windows,all.All(a=>a.Coverage==IdleHardwareTrendCoverage.Covered)?IdleHardwareTrendCoverage.Covered:IdleHardwareTrendCoverage.Partial,
            new(Array.AsReadOnly(minutes),all.Max(a=>a.Summary!.LongestIdleRun),all.Max(a=>a.Summary!.LongestIdleHighCpuRun),
                all.Max(a=>a.Summary!.LongestIdleDiskPressureRun),all.Max(a=>a.Summary!.LongestIdleCommitPressureRun)));
    }
}

internal sealed class IdleHardwareTrendAccumulator
{
    private readonly Bucket[] _minutes;
    private int _previous=-2,_idle,_cpu,_disk,_commit,_maxIdle,_maxCpu,_maxDisk,_maxCommit;
    internal IdleHardwareTrendAccumulator(int expected)=>_minutes=Enumerable.Range(0,expected/12).Select(_=>new Bucket()).ToArray();

    // Inline only the private accumulators; all public snapshots remain immutable copies.
    // A long window owns three groups per minute, including empty groups. Do not allocate
    // a separate heap object for each numeric mean before any accepted sample arrives.
    private struct Mean
    {
        internal int Count;internal double Average;
        internal void Add(double n){Count++;Average+=(n-Average)/Count;}
        internal double? Value=>Count==0?null:Average;
    }
    private sealed class Group
    {
        internal int Slots,Ac,Battery,UnknownPower,HighCpu,Disk,Commit,CpuCovered,DiskCovered,CommitCovered;
        // Mutable value fields (not readonly copies); array index accesses are mutable
        // elements too. Default field/array values are the previous empty means.
        private Mean _cpu,_ram,_commit;
        private readonly Mean[] _optional=new Mean[IdleHardwareTrendEvidence.OptionalMetrics.Length];
        internal void Add(MonitoringSample sample,bool highCpu,bool disk,bool commit,bool cpuCovered,bool diskCovered,bool commitCovered)
        {
            Slots++;
            if(sample.PowerSource==PowerSourceReading.Ac)Ac++;
            else if(sample.PowerSource==PowerSourceReading.Battery)Battery++;
            else UnknownPower++;
            if(highCpu)HighCpu++;if(disk)Disk++;if(commit)Commit++;
            if(cpuCovered)CpuCovered++;if(diskCovered)DiskCovered++;if(commitCovered)CommitCovered++;
            if(Value(sample,MonitoringMetric.CpuPercent) is double c&&Value(sample,MonitoringMetric.MemoryUsedPercent) is double r&&
                Value(sample,MonitoringMetric.CommitUsedPercent) is double k)
            { _cpu.Add(c);_ram.Add(r);_commit.Add(k); }
            for(int i=0;i<_optional.Length;i++)if(Value(sample,IdleHardwareTrendEvidence.OptionalMetrics[i]) is double n)_optional[i].Add(n);
        }
        internal IdleHardwareGroup Snapshot()=>new(Slots,_cpu.Count,_cpu.Value,_ram.Value,_commit.Value,
            Array.AsReadOnly(_optional.Select((m,i)=>new IdleHardwareCounter(IdleHardwareTrendEvidence.OptionalMetrics[i],m.Count,m.Value)).ToArray()),
            Ac,Battery,UnknownPower,HighCpu,Disk,Commit,CpuCovered,DiskCovered,CommitCovered);
    }
    private sealed class Bucket
    {
        internal readonly Group Idle=new(),Active=new(),Unknown=new();
        internal IdleHardwareMinute Snapshot(int i)=>new(i,Idle.Slots+Active.Slots+Unknown.Slots,Idle.Snapshot(),Active.Snapshot(),Unknown.Snapshot());
    }
    private static double? Value(MonitoringSample sample,MonitoringMetric metric)=>
        sample[metric] is {Availability:MonitoringAvailability.Available,Value:double n}&&n<=1e15&&MetricAccumulator.IsValidValue(metric,n)?n:null;
    internal void Record(int slot,MonitoringSample sample)
    {
        if(slot<0||slot>=_minutes.Length*12||slot<=_previous)return;
        var bucket=_minutes[slot/12];
        bool idle=sample.InputActivity==IdleInputReading.Idle;
        var cpuValue=Value(sample,MonitoringMetric.CpuPercent);var commitValue=Value(sample,MonitoringMetric.CommitUsedPercent);
        bool cpu=cpuValue>=IdleHardwareTrendEvidence.HighCpuPercent;
        bool commit=commitValue>=IdleHardwareTrendEvidence.HighCommitPercent;
        var queue=Value(sample,MonitoringMetric.DiskQueueLength);
        var read=Value(sample,MonitoringMetric.DiskReadOperationsPerSecond);var write=Value(sample,MonitoringMetric.DiskWriteOperationsPerSecond);
        var readLatency=Value(sample,MonitoringMetric.DiskAverageReadLatencyMilliseconds);var writeLatency=Value(sample,MonitoringMetric.DiskAverageWriteLatencyMilliseconds);
        bool diskCovered=queue is not null&&read is not null&&write is not null&&(read==0||readLatency is not null)&&(write==0||writeLatency is not null);
        bool disk=diskCovered&&queue>=IdleHardwareTrendEvidence.HighDiskQueue&&
            ((read>0&&readLatency>=IdleHardwareTrendEvidence.HighDiskLatencyMilliseconds)||(write>0&&writeLatency>=IdleHardwareTrendEvidence.HighDiskLatencyMilliseconds));
        (sample.InputActivity switch{IdleInputReading.Idle=>bucket.Idle,IdleInputReading.Active=>bucket.Active,_=>bucket.Unknown}).Add(sample,cpu,disk,commit,
            cpuValue is not null,diskCovered,commitValue is not null);
        if(slot!=_previous+1)_idle=_cpu=_disk=_commit=0;
        _previous=slot;
        _idle=idle?_idle+1:0;_cpu=idle&&cpu?_cpu+1:0;_disk=idle&&disk?_disk+1:0;_commit=idle&&commit?_commit+1:0;
        _maxIdle=Math.Max(_maxIdle,_idle);_maxCpu=Math.Max(_maxCpu,_cpu);_maxDisk=Math.Max(_maxDisk,_disk);_maxCommit=Math.Max(_maxCommit,_commit);
    }
    internal IdleHardwareTrendSummary Snapshot()=>new(Array.AsReadOnly(_minutes.Select((m,i)=>m.Snapshot(i)).ToArray()),
        _maxIdle,_maxCpu,_maxDisk,_maxCommit);
}

public static class IdleHardwareTrendEvidence
{
    public const int MinimumSustainedSlots=3,HighCpuPercent=40,HighCommitPercent=90,HighDiskQueue=1,HighDiskLatencyMilliseconds=20;
    internal static readonly MonitoringMetric[] OptionalMetrics=[MonitoringMetric.MemoryAvailableMiB,MonitoringMetric.DiskQueueLength,
        MonitoringMetric.DiskReadOperationsPerSecond,MonitoringMetric.DiskWriteOperationsPerSecond,
        MonitoringMetric.DiskAverageReadLatencyMilliseconds,MonitoringMetric.DiskAverageWriteLatencyMilliseconds,
        MonitoringMetric.DiskReadBytesPerSecond,MonitoringMetric.DiskWriteBytesPerSecond,
        MonitoringMetric.NetworkReceivedBytesPerSecond,MonitoringMetric.NetworkSentBytesPerSecond];

    public static IdleHardwareTrendAssessment Assess(MonitoringResult observation,DateTimeOffset? checkedThroughUtc=null)
    {
        ArgumentNullException.ThrowIfNull(observation);
        try { return AssessCore(observation,checkedThroughUtc); }
        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException or IndexOutOfRangeException or OverflowException or NullReferenceException)
        {return new(IdleHardwareTrendCoverage.Invalid,null);}
    }
    private static IdleHardwareTrendAssessment AssessCore(MonitoringResult observation,DateTimeOffset? checkedThroughUtc)
    {
        IdleHardwareTrendAssessment Empty(IdleHardwareTrendCoverage state)=>new(state,null);
        if(observation.IdleHardwareTrend is not {} summary)return Empty(IdleHardwareTrendCoverage.NotRecorded);
        var validated=DiagnosticDecisionEngine.ValidatedDetails(observation,null,checkedThroughUtc??observation.EndedUtc);
        if(!validated.LedgerValid||!validated.ClockAligned||summary.Minutes is not {Count:>0 and <=60} minutes||
            minutes.Count!=observation.ExpectedSamples/12)return Empty(IdleHardwareTrendCoverage.Invalid);
        var globals=validated.Metrics.ToDictionary(m=>m.Metric);
        if(globals.Count!=Enum.GetValues<MonitoringMetric>().Length)return Empty(IdleHardwareTrendCoverage.Invalid);
        bool Mean(MonitoringMetric metric,int count,double? avg)
        {
            if(count==0)return avg is null;
            return avg is double n&&double.IsFinite(n)&&n<=1e15&&MetricAccumulator.IsValidValue(metric,n)&&
                globals.TryGetValue(metric,out var global)&&global.ValidSamples>=count&&global.Minimum is double min&&global.Maximum is double max&&
                n>=min-Math.Max(1e-8,Math.Abs(min)*1e-12)&&n<=max+Math.Max(1e-8,Math.Abs(max)*1e-12);
        }
        // The group means partition the actual covered peripheral samples. Threshold counts
        // must also fit the observed sums, not merely a single observed window maximum.
        static double Tolerance(double a,double b)=>Math.Max(1e-8,Math.Max(Math.Abs(a),Math.Abs(b))*1e-10);
        bool FeasibleHigh(MonitoringMetric metric,int count,double? average,int minimumHigh,int maximumHigh,double threshold,bool exactWindow)
        {
            if(count==0)return minimumHigh==0&&maximumHigh==0&&average is null;
            if(average is not double mean||globals[metric] is not {Minimum:double min,Maximum:double max}||
                minimumHigh<0||maximumHigh<minimumHigh||maximumHigh>count)return false;
            if(min>=threshold&&maximumHigh!=count||max<threshold&&minimumHigh!=0)return false;
            if(exactWindow&&(max>=threshold&&maximumHigh==0||min<threshold&&minimumHigh==count))return false;
            // Min/max are global bounds on a subgroup. The nonqualifying side may be
            // exactly the threshold only for the conservative feasibility bound.
            double lower=minimumHigh*Math.Max(threshold,min)+(count-minimumHigh)*min;
            double upper=maximumHigh*max+(count-maximumHigh)*Math.Min(threshold,max);
            double sum=mean*count;
            return sum>=lower-Tolerance(sum,lower)&&sum<=upper+Tolerance(sum,upper);
        }
        int MaximumHigh(IdleHardwareCounter row,double threshold)
        {
            if(row.CoveredSlots==0||row.Average is not double mean||globals[row.Metric] is not {Minimum:double min,Maximum:double max}||
                max<threshold)return 0;
            if(min>=threshold)return row.CoveredSlots;
            double sum=mean*row.CoveredSlots,baseSum=min*row.CoveredSlots;
            double possible=(sum-baseSum+Tolerance(sum,baseSum))/(threshold-min);
            return (int)Math.Clamp(Math.Floor(possible),0,row.CoveredSlots);
        }
        static int PossiblePositive(IdleHardwareCounter row)=>row.Average>0?row.CoveredSlots:0;
        bool Group(IdleHardwareGroup? g)
        {
            if(g is null||g.Slots is <0 or >12||g.CoreCoveredSlots<0||g.CoreCoveredSlots>g.Slots||
                !Mean(MonitoringMetric.CpuPercent,g.CoreCoveredSlots,g.CpuAverage)||
                !Mean(MonitoringMetric.MemoryUsedPercent,g.CoreCoveredSlots,g.RamAverage)||
                !Mean(MonitoringMetric.CommitUsedPercent,g.CoreCoveredSlots,g.CommitAverage)||
                new[]{g.AcSlots,g.BatterySlots,g.UnknownPowerSlots,g.HighCpuSlots,g.DiskPressureSlots,g.CommitPressureSlots,g.CpuCoveredSlots,g.DiskContextCoveredSlots,g.CommitCoveredSlots}.Any(n=>n<0||n>g.Slots)||
                g.AcSlots+g.BatterySlots+g.UnknownPowerSlots!=g.Slots||g.HighCpuSlots>g.CpuCoveredSlots||g.DiskPressureSlots>g.DiskContextCoveredSlots||
                g.CommitPressureSlots>g.CommitCoveredSlots||g.CoreCoveredSlots>Math.Min(g.CpuCoveredSlots,g.CommitCoveredSlots)||g.Counters is not {Count:10})return false;
            for(int i=0;i<OptionalMetrics.Length;i++)
                if(g.Counters[i] is not {} row||row.Metric!=OptionalMetrics[i]||row.CoveredSlots<0||row.CoveredSlots>g.Slots||
                    !Mean(row.Metric,row.CoveredSlots,row.Average))return false;
            int cpuMin=Math.Max(0,g.HighCpuSlots-(g.CpuCoveredSlots-g.CoreCoveredSlots));
            int commitMin=Math.Max(0,g.CommitPressureSlots-(g.CommitCoveredSlots-g.CoreCoveredSlots));
            if(!FeasibleHigh(MonitoringMetric.CpuPercent,g.CoreCoveredSlots,g.CpuAverage,cpuMin,Math.Min(g.HighCpuSlots,g.CoreCoveredSlots),HighCpuPercent,false)||
                !FeasibleHigh(MonitoringMetric.CommitUsedPercent,g.CoreCoveredSlots,g.CommitAverage,commitMin,Math.Min(g.CommitPressureSlots,g.CoreCoveredSlots),HighCommitPercent,false))return false;
            int directional=Math.Min(PossiblePositive(g.Counters[2]),MaximumHigh(g.Counters[4],HighDiskLatencyMilliseconds))+
                Math.Min(PossiblePositive(g.Counters[3]),MaximumHigh(g.Counters[5],HighDiskLatencyMilliseconds));
            return g.DiskContextCoveredSlots<=Math.Min(g.Counters[1].CoveredSlots,Math.Min(g.Counters[2].CoveredSlots,g.Counters[3].CoveredSlots))&&
                g.DiskPressureSlots<=MaximumHigh(g.Counters[1],HighDiskQueue)&&g.DiskPressureSlots<=directional;
        }
        for(int i=0;i<minutes.Count;i++)
        {
            if(minutes[i] is not {} m||m.MinuteIndex!=i||m.AttemptedSlots is <0 or >12||!Group(m.Idle)||!Group(m.Active)||!Group(m.Unknown)||
                m.Idle.Slots+m.Active.Slots+m.Unknown.Slots!=m.AttemptedSlots)return Empty(IdleHardwareTrendCoverage.Invalid);
        }
        var groups=minutes.SelectMany(m=>new[]{m.Idle,m.Active,m.Unknown}).ToArray();
        int attempted=observation.AttemptedSamples,core=groups.Sum(g=>g.CoreCoveredSlots);
        int GlobalCount(MonitoringMetric m)=>globals.GetValueOrDefault(m)?.ValidSamples??0;
        var coreCounts=new[]{GlobalCount(MonitoringMetric.CpuPercent),GlobalCount(MonitoringMetric.MemoryUsedPercent),GlobalCount(MonitoringMetric.CommitUsedPercent)};
        if(minutes.Sum(m=>m.AttemptedSlots)!=attempted||core>coreCounts.Min()||core<Math.Max(0,coreCounts.Sum()-2*attempted)||
            OptionalMetrics.Select((m,i)=>groups.Sum(g=>g.Counters[i].CoveredSlots)!=GlobalCount(m)).Any(x=>x)||
            groups.Sum(g=>g.CpuCoveredSlots)!=coreCounts[0]||groups.Sum(g=>g.CommitCoveredSlots)!=coreCounts[2]||
            groups.Sum(g=>g.HighCpuSlots)>0&&globals.GetValueOrDefault(MonitoringMetric.CpuPercent)?.Maximum<HighCpuPercent||
            groups.Sum(g=>g.CommitPressureSlots)>0&&globals.GetValueOrDefault(MonitoringMetric.CommitUsedPercent)?.Maximum<HighCommitPercent)
            return Empty(IdleHardwareTrendCoverage.Invalid);
        for(int i=0;i<OptionalMetrics.Length;i++)
        {
            var global=globals[OptionalMetrics[i]];
            if(global.ValidSamples==0)continue;
            double grouped=groups.Sum(g=>(g.Counters[i].Average??0)*g.Counters[i].CoveredSlots),whole=global.Average!.Value*global.ValidSamples;
            if(Math.Abs(grouped-whole)>Tolerance(grouped,whole))return Empty(IdleHardwareTrendCoverage.Invalid);
        }
        int highCpu=groups.Sum(g=>g.HighCpuSlots),highCommit=groups.Sum(g=>g.CommitPressureSlots);
        if(!FeasibleHigh(MonitoringMetric.CpuPercent,coreCounts[0],globals[MonitoringMetric.CpuPercent].Average,highCpu,highCpu,HighCpuPercent,true)||
            !FeasibleHigh(MonitoringMetric.CommitUsedPercent,coreCounts[2],globals[MonitoringMetric.CommitUsedPercent].Average,highCommit,highCommit,HighCommitPercent,true))
            return Empty(IdleHardwareTrendCoverage.Invalid);
        if(groups.Sum(g=>g.DiskPressureSlots)>0&&
            (globals[MonitoringMetric.DiskQueueLength].Maximum<HighDiskQueue||
             !((globals[MonitoringMetric.DiskReadOperationsPerSecond].Maximum>0&&globals[MonitoringMetric.DiskAverageReadLatencyMilliseconds].Maximum>=HighDiskLatencyMilliseconds)||
               (globals[MonitoringMetric.DiskWriteOperationsPerSecond].Maximum>0&&globals[MonitoringMetric.DiskAverageWriteLatencyMilliseconds].Maximum>=HighDiskLatencyMilliseconds))))
            return Empty(IdleHardwareTrendCoverage.Invalid);
        if(PowerSourceEvidence.Assess(observation,checkedThroughUtc).Counts is not {} power||
            groups.Sum(g=>g.AcSlots)!=power.AcSamples||groups.Sum(g=>g.BatterySlots)!=power.BatterySamples||
            groups.Sum(g=>g.UnknownPowerSlots)!=power.UnknownSamples)return Empty(IdleHardwareTrendCoverage.Invalid);
        int[] counts=[summary.IdleSlots,minutes.Sum(m=>m.Idle.HighCpuSlots),minutes.Sum(m=>m.Idle.DiskPressureSlots),minutes.Sum(m=>m.Idle.CommitPressureSlots)];
        int[] runs=[summary.LongestIdleRun,summary.LongestIdleHighCpuRun,summary.LongestIdleDiskPressureRun,summary.LongestIdleCommitPressureRun];
        // With only relative buckets retained, a contiguous run may cross a minute
        // boundary, but can span two boundaries only if the middle minute is entirely
        // qualifying. Sparse highs in separate minutes cannot manufacture a long run.
        int RunUpper(Func<IdleHardwareMinute,int> count)
        {
            int suffix=0,upper=0;
            foreach(var minute in minutes)
            {
                int n=count(minute);
                upper=Math.Max(upper,suffix+n);
                suffix=n==12?suffix+n:n;
            }
            return upper;
        }
        int[] uppers=[RunUpper(m=>m.Idle.Slots),RunUpper(m=>m.Idle.HighCpuSlots),RunUpper(m=>m.Idle.DiskPressureSlots),RunUpper(m=>m.Idle.CommitPressureSlots)];
        for(int i=0;i<runs.Length;i++)
            if(runs[i]<0||runs[i]>counts[i]||runs[i]>uppers[i]||runs[i]>runs[0]||runs[i]==0&&counts[i]>0||
                runs[i]<(int)Math.Ceiling(counts[i]/(double)(observation.ExpectedSamples-counts[i]+1)))return Empty(IdleHardwareTrendCoverage.Invalid);
        var requested=TimeSpan.FromMinutes((int)observation.Duration);
        bool covered=!observation.Cancelled&&observation.Elapsed>=requested&&observation.Elapsed<=requested.Add(TimeSpan.FromSeconds(5))&&
            (summary.IdleSlots+summary.ActiveSlots)*100>=observation.ExpectedSamples*80;
        static IdleHardwareGroup Copy(IdleHardwareGroup group)=>group with{Counters=Array.AsReadOnly(group.Counters.ToArray())};
        var detached=summary with{Minutes=Array.AsReadOnly(minutes.Select(m=>m with{Idle=Copy(m.Idle),Active=Copy(m.Active),Unknown=Copy(m.Unknown)}).ToArray())};
        return new(covered?IdleHardwareTrendCoverage.Covered:IdleHardwareTrendCoverage.Partial,detached);
    }

    internal static BrainIdleHardwareTrendSummary? Combine(IReadOnlyList<MonitoringResult> windows,DateTimeOffset now)=>
        BrainIdleHardwareTrendSummary.CreateFromAcceptedWindows(windows,now);
}
