using System.Text.Json;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class IdleHardwareTrendTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        public override long GetTimestamp()=>_ticks;
        public override DateTimeOffset GetUtcNow()=>new DateTimeOffset(2031,3,4,0,0,0,TimeSpan.Zero).AddTicks(_ticks);
        internal Task Delay(TimeSpan span,CancellationToken token){token.ThrowIfCancellationRequested();_ticks+=span.Ticks;return Task.CompletedTask;}
    }
    private static MonitoringSample Sample(IdleInputReading state,bool high=true)
    {
        var s=MonitoringSample.Unknown();s.InputActivity=state;s.PowerSource=PowerSourceReading.Ac;
        s[MonitoringMetric.CpuPercent]=MetricReading.Valid(high?60:5);
        s[MonitoringMetric.MemoryUsedPercent]=MetricReading.Valid(80);
        s[MonitoringMetric.CommitUsedPercent]=MetricReading.Valid(high?95:50);
        s[MonitoringMetric.DiskQueueLength]=MetricReading.Valid(high?2:0);
        s[MonitoringMetric.DiskReadOperationsPerSecond]=MetricReading.Valid(high?5:0);
        s[MonitoringMetric.DiskWriteOperationsPerSecond]=MetricReading.Valid(0);
        s[MonitoringMetric.DiskAverageReadLatencyMilliseconds]=MetricReading.Valid(high?30:0);
        s[MonitoringMetric.NetworkReceivedBytesPerSecond]=MetricReading.Valid(123);
        s[MonitoringMetric.NetworkSentBytesPerSecond]=MetricReading.Valid(456);
        return s;
    }

    [Fact]
    public void InputTrackerRestrictsSessionAndRejectsFutureAndNonmonotonicTicks()
    {
        var tracker=new IdleInputTracker();
        Assert.Equal(IdleInputReading.Unknown,tracker.Observe(false,200_000,200_000,10));
        Assert.Equal(IdleInputReading.Unknown,tracker.Observe(true,200_000,200_000,300_000));
        tracker.Reset();
        Assert.Equal(IdleInputReading.Idle,tracker.Observe(true,200_000,200_000,10));
        Assert.Equal(IdleInputReading.Active,tracker.Observe(true,205_000,205_000,204_000));
        Assert.Equal(IdleInputReading.Unknown,tracker.Observe(true,210_000,210_000,200_000));
        Assert.Equal(IdleInputReading.Unknown,tracker.Observe(true,209_000,209_000,200_000));
    }

    [Fact]
    public void InputTrackerHandlesAnchoredRolloverAndNeverGuessesUnanchoredHistory()
    {
        ulong wrap=IdleInputTracker.Wrap;
        var tracker=new IdleInputTracker();
        Assert.Equal(IdleInputReading.Unknown,tracker.Observe(true,wrap+5000,wrap+5000,100));
        Assert.Equal(IdleInputReading.Active,tracker.Observe(true,wrap+10000,wrap+10000,9000));
        Assert.Equal(IdleInputReading.Active,tracker.Observe(true,wrap+15000,wrap+15000,9000));
        tracker.Reset();
        Assert.Equal(IdleInputReading.Idle,tracker.Observe(true,wrap-5000,wrap-5000,(uint)(wrap-200000)));
        Assert.Equal(IdleInputReading.Idle,tracker.Observe(true,wrap+1000,wrap+1000,(uint)(wrap-200000)));
        Assert.Equal(IdleInputReading.Active,tracker.Observe(true,wrap+6000,wrap+6000,5000));
    }

    [Fact]
    public async Task RunnerGroupsSameAcceptedSlotsAndGapBreaksAllIdleRuns()
    {
        var clock=new Clock();int slot=-1;
        var result=await new MonitoringRunner(clock,clock.Delay).RunAsync(MonitoringDuration.Minutes5,()=>
        {
            slot++;
            if(slot==3)return null;
            return Task.FromResult(Sample(slot<7?IdleInputReading.Idle:IdleInputReading.Active,slot<7));
        },null,default);
        var assessment=IdleHardwareTrendEvidence.Assess(result);
        Assert.Equal(IdleHardwareTrendCoverage.Covered,assessment.Coverage);
        var s=Assert.IsType<IdleHardwareTrendSummary>(assessment.Summary);
        Assert.Equal(6,s.IdleSlots);Assert.Equal(53,s.ActiveSlots);Assert.Equal(0,s.UnknownSlots);
        Assert.Equal(3,s.LongestIdleRun);Assert.Equal(3,s.LongestIdleHighCpuRun);
        Assert.True(assessment.HasSustainedIdleHighCpu&&assessment.HasSustainedIdleDiskPressure&&assessment.HasSustainedIdleCommitPressure);
        Assert.Equal(60d,s.Minutes[0].Idle.CpuAverage);
        Assert.Equal(5d,s.Minutes[0].Active.CpuAverage);
        Assert.False(assessment.CanAuthorizeAction);
        Assert.DoesNotContain("Gpu",JsonSerializer.Serialize(s));
    }

    [Fact]
    public async Task UnknownInputAndMissingRelevantCoverageCannotQualifySustainedLoad()
    {
        var clock=new Clock();int slot=-1;
        var result=await new MonitoringRunner(clock,clock.Delay).RunAsync(MonitoringDuration.Minutes5,()=>
        {
            slot++;
            var s=Sample(slot<30?IdleInputReading.Unknown:IdleInputReading.Idle);
            if(slot>32)s[MonitoringMetric.CpuPercent]=MetricReading.Unknown;
            return Task.FromResult(s);
        },null,default);
        var a=IdleHardwareTrendEvidence.Assess(result);
        Assert.Equal(IdleHardwareTrendCoverage.Partial,a.Coverage);Assert.False(a.HasSustainedIdleHighCpu);
        Assert.Equal(30,a.Summary!.UnknownSlots);
        clock=new();slot=-1;
        result=await new MonitoringRunner(clock,clock.Delay).RunAsync(MonitoringDuration.Minutes5,()=>
        {
            var s=Sample(IdleInputReading.Idle);
            if(++slot>=3)s[MonitoringMetric.CpuPercent]=MetricReading.Unknown;
            return Task.FromResult(s);
        },null,default);
        a=IdleHardwareTrendEvidence.Assess(result);
        Assert.Equal(IdleHardwareTrendCoverage.Covered,a.Coverage);Assert.Equal(3,a.Summary!.LongestIdleHighCpuRun);
        Assert.False(a.HasSustainedIdleHighCpu);
        Assert.True(a.HasSustainedIdleCommitPressure);
    }

    [Fact]
    public async Task DiskLatencyWithoutPositiveOperationsAndUnknownAreNotPressure()
    {
        var clock=new Clock();
        var result=await new MonitoringRunner(clock,clock.Delay).RunAsync(MonitoringDuration.Minutes5,()=>
        {
            var s=Sample(IdleInputReading.Idle);
            s[MonitoringMetric.DiskReadOperationsPerSecond]=MetricReading.Valid(0);
            s[MonitoringMetric.DiskAverageReadLatencyMilliseconds]=MetricReading.Valid(100);
            return Task.FromResult(s);
        },null,default);
        var a=IdleHardwareTrendEvidence.Assess(result);
        Assert.False(a.HasSustainedIdleDiskPressure);
        Assert.Equal(0,a.Summary!.LongestIdleDiskPressureRun);
        Assert.Equal(12,a.Summary.Minutes[0].Idle.DiskContextCoveredSlots);
    }

    [Fact]
    public async Task InvalidOrAbsentReceiptNeverQualifiesAndMinuteRetentionIsBounded()
    {
        var clock=new Clock();
        var result=await new MonitoringRunner(clock,clock.Delay).RunAsync(MonitoringDuration.Minutes60,()=>Task.FromResult(Sample(IdleInputReading.Idle)),null,default);
        var a=IdleHardwareTrendEvidence.Assess(result);
        Assert.Equal(IdleHardwareTrendCoverage.Covered,a.Coverage);
        Assert.Equal(60,a.Summary!.Minutes.Count);Assert.Equal(720,a.Summary.LongestIdleRun);
        Assert.Equal(IdleHardwareTrendCoverage.NotRecorded,IdleHardwareTrendEvidence.Assess(result with{IdleHardwareTrend=null}).Coverage);
        Assert.Equal(IdleHardwareTrendCoverage.Invalid,IdleHardwareTrendEvidence.Assess(result with{IdleHardwareTrend=a.Summary with{LongestIdleRun=721}}).Coverage);
        Assert.Equal(IdleHardwareTrendCoverage.Invalid,IdleHardwareTrendEvidence.Assess(result with{PowerSourceSlots=null}).Coverage);
        var buckets=a.Summary.Minutes.ToArray();
        buckets[0]=buckets[0] with{Idle=buckets[0].Idle with{CpuCoveredSlots=0}};
        Assert.Equal(IdleHardwareTrendCoverage.Invalid,IdleHardwareTrendEvidence.Assess(result with{IdleHardwareTrend=a.Summary with{Minutes=buckets}}).Coverage);
    }

    [Fact]
    public async Task OneHighSpikeCannotBeRelabeledAsSixtyCoveredHighPolls()
    {
        var clock=new Clock();int slot=-1;
        var result=await new MonitoringRunner(clock,clock.Delay).RunAsync(MonitoringDuration.Minutes5,
            ()=>Task.FromResult(Sample(IdleInputReading.Idle,++slot==0)),null,default);
        var actual=IdleHardwareTrendEvidence.Assess(result);
        Assert.Equal(IdleHardwareTrendCoverage.Covered,actual.Coverage);
        Assert.Equal(1,actual.Summary!.LongestIdleHighCpuRun);
        var forged=actual.Summary with {Minutes=actual.Summary.Minutes.Select(m=>m with
            {Idle=m.Idle with {HighCpuSlots=m.Idle.CpuCoveredSlots,CommitPressureSlots=m.Idle.CommitCoveredSlots}}).ToArray(),
            LongestIdleHighCpuRun=60,LongestIdleCommitPressureRun=60};
        Assert.Equal(IdleHardwareTrendCoverage.Invalid,IdleHardwareTrendEvidence.Assess(result with{IdleHardwareTrend=forged}).Coverage);
    }

    [Fact]
    public async Task OptionalSubgroupMeanMustReconcileWithActualWholeCounter()
    {
        var clock=new Clock();int slot=-1;
        var result=await new MonitoringRunner(clock,clock.Delay).RunAsync(MonitoringDuration.Minutes5,()=>
        {
            var s=Sample(++slot%2==0?IdleInputReading.Idle:IdleInputReading.Active,false);
            s[MonitoringMetric.NetworkReceivedBytesPerSecond]=MetricReading.Valid(slot%2==0?100:200);
            return Task.FromResult(s);
        },null,default);
        var actual=IdleHardwareTrendEvidence.Assess(result);
        Assert.Equal(IdleHardwareTrendCoverage.Covered,actual.Coverage);
        var buckets=actual.Summary!.Minutes.ToArray();
        // 200 is a globally observed value and within the extrema, but changing only
        // the idle partition changes its weighted mean from the actual whole sample.
        buckets[0]=buckets[0] with{Idle=buckets[0].Idle with{Counters=buckets[0].Idle.Counters.Select(c=>
            c.Metric==MonitoringMetric.NetworkReceivedBytesPerSecond?c with{Average=200}:c).ToArray()}};
        Assert.Equal(IdleHardwareTrendCoverage.Invalid,IdleHardwareTrendEvidence.Assess(result with{IdleHardwareTrend=actual.Summary with{Minutes=buckets}}).Coverage);
    }

    [Fact]
    public async Task SparseHighPollsInSeparateMinuteBucketsCannotForgeContiguousRun()
    {
        var clock=new Clock();int slot=-1;
        var result=await new MonitoringRunner(clock,clock.Delay).RunAsync(MonitoringDuration.Minutes5,
            ()=>Task.FromResult(Sample(IdleInputReading.Idle,++slot%12==0)),null,default);
        var actual=IdleHardwareTrendEvidence.Assess(result);
        Assert.Equal(IdleHardwareTrendCoverage.Covered,actual.Coverage);
        Assert.Equal(1,actual.Summary!.LongestIdleHighCpuRun);
        Assert.Equal(5,actual.Summary.Minutes.Sum(m=>m.Idle.HighCpuSlots));
        var forged=actual.Summary with{LongestIdleHighCpuRun=3};
        Assert.Equal(IdleHardwareTrendCoverage.Invalid,IdleHardwareTrendEvidence.Assess(result with{IdleHardwareTrend=forged}).Coverage);
    }

    [Fact]
    public async Task DiskPressureCannotBeMovedFromActiveOperationsToIdleLatencyOnlyGroup()
    {
        var clock=new Clock();int slot=-1;
        var result=await new MonitoringRunner(clock,clock.Delay).RunAsync(MonitoringDuration.Minutes5,()=>
        {
            bool idle=++slot%2==0;
            var s=Sample(idle?IdleInputReading.Idle:IdleInputReading.Active,true);
            if(idle)s[MonitoringMetric.DiskReadOperationsPerSecond]=MetricReading.Valid(0);
            return Task.FromResult(s);
        },null,default);
        var actual=IdleHardwareTrendEvidence.Assess(result);
        Assert.Equal(IdleHardwareTrendCoverage.Covered,actual.Coverage);Assert.False(actual.HasSustainedIdleDiskPressure);
        var buckets=actual.Summary!.Minutes.Select(m=>m with {Idle=m.Idle with {DiskPressureSlots=m.Active.DiskPressureSlots},
            Active=m.Active with{DiskPressureSlots=0}}).ToArray();
        var forged=actual.Summary with{Minutes=buckets,LongestIdleDiskPressureRun=3};
        Assert.Equal(IdleHardwareTrendCoverage.Invalid,IdleHardwareTrendEvidence.Assess(result with{IdleHardwareTrend=forged}).Coverage);
    }

    [Fact]
    public async Task CompletedBrainWindowsKeepMinuteBucketsButNeverBridgeHandoffs()
    {
        var clock=new Clock();var windows=new List<MonitoringResult>();
        for(int i=0;i<12;i++)
            windows.Add(await new MonitoringRunner(clock,clock.Delay).RunAsync(MonitoringDuration.Minutes5,()=>Task.FromResult(Sample(IdleInputReading.Idle)),null,default));
        var all=Assert.IsType<BrainIdleHardwareTrendSummary>(IdleHardwareTrendEvidence.Combine(windows,clock.GetUtcNow()));
        Assert.Equal(12,all.CompletedWindows);Assert.Equal(60,all.Summary.Minutes.Count);
        Assert.Equal(60,all.Summary.LongestIdleRun);Assert.Equal(720,all.Summary.IdleSlots);
        Assert.Equal(59,all.Summary.Minutes[^1].MinuteIndex);Assert.False(all.CanAuthorizeAction);
    }
}
