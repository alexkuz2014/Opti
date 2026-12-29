using System.Text.Json;
using Opti.Native;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Tests;

public sealed class BrainIdleProcessResolutionTests
{
    private static readonly DateTimeOffset End=new(2031,3,5,10,0,0,TimeSpan.Zero);
    private static readonly DateTimeOffset Request=End.AddSeconds(35),Started=Request.AddSeconds(1),Finished=Started.AddSeconds(3),Completed=Finished.AddSeconds(1);
    private const long MiB=1024L*1024;
    private static MonitoringMetricSummary Row(MonitoringMetric m,double value,int valid=60)=>new(m,valid==60?MonitoringAvailability.Available:MonitoringAvailability.Partial,valid,0,60-valid,0,value,value,value,100d*valid/60);
    private static MonitoringResult Window(bool pressure=true,bool cpu=true,bool memory=true,bool disk=true)=>new(MonitoringDuration.Minutes5,End.AddMinutes(-5),End,TimeSpan.FromMinutes(5),TimeSpan.FromSeconds(5),60,60,0,false,
        Enum.GetValues<MonitoringMetric>().Select(m=>m==MonitoringMetric.GpuUtilizationPercent?new(m,MonitoringAvailability.Unavailable,0,60,0,0,null,null,null,0):Row(m,m switch
        {
            MonitoringMetric.CpuPercent=>pressure&&cpu?94:20,MonitoringMetric.MemoryUsedPercent=>pressure&&memory?90:50,MonitoringMetric.CommitUsedPercent=>pressure&&memory?92:55,
            MonitoringMetric.DiskQueueLength=>pressure&&disk?5:0,MonitoringMetric.DiskReadOperationsPerSecond=>pressure&&disk?5:0,MonitoringMetric.DiskAverageReadLatencyMilliseconds=>pressure&&disk?25:0,_=>0,
        })).ToArray());
    private static IdleProcessCoverage CompleteCoverage()=>new(4,4,4,4,4,4,4,4,4,Enum.GetValues<WorkloadPairOutcome>().Select(o=>new WorkloadResourcePairCount(o,o==WorkloadPairOutcome.Paired?4:0)).ToArray());
    private static IdleProcessAttributionRow Row(string? name="private-helper.exe",IdleProcessRoleHint role=IdleProcessRoleHint.Unknown)=>new(1,name,role,IdleProcessPathCategory.UserTempText,IdleProcessSignerCategory.Unknown,2000,12.5,new(500*MiB,512*MiB),new(250*MiB,256*MiB),30*MiB,40*MiB,1,1,1,1);
    private static IdleProcessAttributionEvidence Source(IdleProcessCoverage? coverage=null,IReadOnlyList<IdleProcessAttributionRow>? rows=null,
        DateTimeOffset? started=null,DateTimeOffset? finished=null,double elapsed=3000,WorkloadResourceState state=WorkloadResourceState.CompleteInitialCohort,bool enumerationComplete=true,bool limit=false,int? logical=4)
        =>new(state,started??Started,finished??Finished,elapsed,enumerationComplete,limit,logical,coverage??CompleteCoverage(),rows??[Row()]);
    private static BrainIdleProcessResolution? Capture(IdleProcessAttributionEvidence? e=null,MonitoringResult? window=null,ReliabilityResult? reliability=null,DateTimeOffset? request=null,DateTimeOffset? completed=null,bool timedOut=false,bool clockUncertain=false)
        =>BrainIdleProcessResolution.Capture(e??Source(),window??Window(),request??Request,completed??Completed,reliability,timedOut,clockUncertain);

    [Fact]
    public void ActualRelevantPressuresExposeFourTypedLocalCards_DefaultRedactedAndNoActionAuthority()
    {
        var window=Window();var resolution=Assert.IsType<BrainIdleProcessResolution>(Capture(window:window));
        Assert.True(resolution.Matches(window));Assert.False(resolution.Matches(window with{}));
        Assert.True(resolution.SeparateFromSystemWindow);Assert.False(resolution.CanAuthorizeProcessAction||resolution.CauseEstablished||resolution.PhysicalDiskAttribution);
        var cards=resolution.CategorizedCards(true);Assert.Equal(4,cards.Count);Assert.Equal(4,cards.Select(c=>c.Category).Distinct().Count());
        foreach(var c in cards){Assert.Contains("private-helper.exe",c.Card.Observed);Assert.Contains("4/4",c.Card.Observed);Assert.Contains("Отдельный замер после системного окна",c.Card.Observed);Assert.Contains("не доказанная причина",c.Card.Tradeoff);}
        Assert.Contains("private commit (не физическая RAM)",cards.Single(c=>c.Category==BrainIdleProcessResolution.PressureCategory.Commit).Card.Observed);
        Assert.Contains("не конкретный SSD",cards.Single(c=>c.Category==BrainIdleProcessResolution.PressureCategory.Transfer).Card.Observed);
        Assert.DoesNotContain("private-helper.exe",JsonSerializer.Serialize(resolution.Cards()));Assert.DoesNotContain("private-helper.exe",JsonSerializer.Serialize(resolution));
    }

    [Fact]
    public void QuietWindowNoAdvice_OnlyActualRelevantCpu_ProtectedRoleNotTaskTermination()
    {
        Assert.False(BrainIdleProcessResolution.NeedsFollowup(Window(pressure:false),null,Completed));
        Assert.Null(Capture(window:Window(pressure:false)));
        var result=Assert.IsType<BrainIdleProcessResolution>(Capture(Source(rows:[Row("rustdesk.exe",IdleProcessRoleHint.RustDeskNameMatch)]),Window(memory:false,disk:false)));
        var card=Assert.Single(result.CategorizedCards(true));Assert.Equal(BrainIdleProcessResolution.PressureCategory.Cpu,card.Category);
        Assert.Contains("rustdesk.exe",card.Card.Observed);Assert.Contains("не разрывая",card.Card.NextTest);Assert.Contains("Не отключайте удалённое",card.Card.Tradeoff);
        Assert.DoesNotContain("RustDesk",Assert.Single(result.Cards()).NextTest);
    }

    private sealed class IdleClock:TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        public override long GetTimestamp()=>_ticks;
        public override DateTimeOffset GetUtcNow()=>End.AddMinutes(-5).AddTicks(_ticks);
        internal Task Delay(TimeSpan span,CancellationToken token){token.ThrowIfCancellationRequested();_ticks+=span.Ticks;return Task.CompletedTask;}
    }
    [Fact]
    public async Task SustainedCpu60DuringVerifiedInputIdleQualifiesWithoutOrdinary85PercentThreshold()
    {
        async Task<MonitoringResult> Run(IdleInputReading input)
        {
            var clock=new IdleClock();
            return await new MonitoringRunner(clock,clock.Delay).RunAsync(MonitoringDuration.Minutes5,()=>
            {
                var sample=MonitoringSample.Unknown();sample.InputActivity=input;sample.PowerSource=PowerSourceReading.Ac;
                sample[MonitoringMetric.CpuPercent]=MetricReading.Valid(60);
                sample[MonitoringMetric.MemoryUsedPercent]=MetricReading.Valid(50);
                sample[MonitoringMetric.CommitUsedPercent]=MetricReading.Valid(50);
                sample[MonitoringMetric.DiskQueueLength]=MetricReading.Valid(0);
                sample[MonitoringMetric.DiskReadOperationsPerSecond]=MetricReading.Valid(0);
                sample[MonitoringMetric.DiskWriteOperationsPerSecond]=MetricReading.Valid(0);
                sample[MonitoringMetric.DiskAverageReadLatencyMilliseconds]=MetricReading.Valid(0);
                sample[MonitoringMetric.DiskAverageWriteLatencyMilliseconds]=MetricReading.Valid(0);
                return Task.FromResult(sample);
            },null,default);
        }
        var w=await Run(IdleInputReading.Idle);
        Assert.True(IdleHardwareTrendEvidence.Assess(w,Completed).HasSustainedIdleHighCpu);
        Assert.DoesNotContain(DiagnosticDecisionEngine.Evaluate(new(w,null,null,Completed)).NextSteps,s=>s.Step==DiagnosticDecisionStep.CheckCpuAndBackground);
        Assert.True(BrainIdleProcessResolution.NeedsFollowup(w,null,Completed));
        var resolution=Assert.IsType<BrainIdleProcessResolution>(Capture(window:w));
        var card=Assert.Single(resolution.CategorizedCards());Assert.Equal(BrainIdleProcessResolution.PressureCategory.Cpu,card.Category);
        Assert.Contains("отсутствии недавнего локального ввода Windows",card.Card.Observed);Assert.Contains("не подтверждает простой приложений",card.Card.Observed);
        var unknown=await Run(IdleInputReading.Unknown);
        Assert.False(BrainIdleProcessResolution.NeedsFollowup(unknown,null,Completed));Assert.Null(Capture(window:unknown));
    }

    [Fact]
    public void UnsafeOrMismatchedLocalNameAnonymousAndNoRoleAdvice()
    {
        foreach(var bad in new []{Row(@"C:\Users\private\rustdesk.exe",IdleProcessRoleHint.RustDeskNameMatch),Row("not-rustdesk.exe",IdleProcessRoleHint.RustDeskNameMatch)})
        {
            var result=Assert.IsType<BrainIdleProcessResolution>(Capture(Source(rows:[bad]),Window(memory:false,disk:false)));
            var card=Assert.Single(result.Cards(true));Assert.DoesNotContain("rustdesk.exe",card.Observed);Assert.DoesNotContain("private",card.Observed);Assert.DoesNotContain("RustDesk",card.NextTest);
        }
        var maintenance=Assert.IsType<BrainIdleProcessResolution>(Capture(Source(rows:[Row("msmpeng.exe",IdleProcessRoleHint.WindowsSecurityNameMatch)]),Window(memory:false,disk:false)));
        Assert.Contains("Не отключайте службу, защиту",Assert.Single(maintenance.Cards(true)).Tradeoff);
    }

    [Fact]
    public void PartialAndMissingMetricsSayNoCoverageNeverZeroOrGlobalRanking()
    {
        var c=new IdleProcessCoverage(5,2,1,0,0,0,0,0,0,Enum.GetValues<WorkloadPairOutcome>().Select(o=>new WorkloadResourcePairCount(o,o switch{WorkloadPairOutcome.Paired=>1,WorkloadPairOutcome.AccessDenied=>1,WorkloadPairOutcome.LimitSkipped=>3,_=>0})).ToArray());
        var result=Assert.IsType<BrainIdleProcessResolution>(Capture(Source(c,[],state:WorkloadResourceState.Partial,limit:true)));
        foreach(var card in result.Cards())
        {Assert.Contains("Нет подтверждённых показаний",card.Observed);Assert.Contains("это не нули",card.Observed);Assert.Contains("0/5",card.Observed);Assert.Contains("обход ограничен",card.Observed);}
    }

    [Theory]
    [InlineData("before-request")][InlineData("after-completed")][InlineData("late-request")][InlineData("elapsed")][InlineData("timeout")][InlineData("clock")][InlineData("cancelled-window")][InlineData("coverage-sum")][InlineData("both-transfer")][InlineData("rank-gap")][InlineData("zero-rank")][InlineData("pair-span")][InlineData("forged-ordinal")][InlineData("nonfinite")][InlineData("positive-no-rank")]
    public void RejectsMismatchedWindowMalformedCoverageAndRanks(string issue)
    {
        var coverage=CompleteCoverage();var row=Row();var window=Window();var source=Source();DateTimeOffset req=Request;bool timeout=false,clock=false;
        switch(issue)
        {
            case "before-request":source=Source(started:Request.AddMilliseconds(-1));break;
            case "after-completed":source=Source(finished:Completed.AddMilliseconds(1));break;
            case "late-request":req=End.AddMinutes(3);break;
            case "elapsed":source=Source(elapsed:7001);break;
            case "timeout":timeout=true;break;
            case "clock":clock=true;break;
            case "cancelled-window":window=window with{Cancelled=true};break;
            case "coverage-sum":source=Source(coverage with{InitialCandidates=5});break;
            case "both-transfer":source=Source(coverage with{BothTransferCovered=0});break;
            case "rank-gap":source=Source(rows:[row with{CpuRank=2}]);break;
            case "zero-rank":source=Source(rows:[row with{CpuCapacityPercent=0}]);break;
            case "pair-span":source=Source(rows:[row with{PairedMilliseconds=7000}]);break;
            case "forged-ordinal":source=Source(rows:[row with{Ordinal=2}]);break;
            case "nonfinite":source=Source(rows:[row with{CpuCapacityPercent=double.NaN}]);break;
            case "positive-no-rank":source=Source(rows:[row with{CpuRank=null}]);break;
        }
        Assert.Null(Capture(source,window,request:req,timedOut:timeout,clockUncertain:clock));
    }

    [Fact]
    public void StabilityEvidenceSuppressesProcessBlame()
    {
        var window=Window();var reliability=new ReliabilityResult(End,window.StartedUtc,End,Enum.GetValues<ReliabilitySource>().Select(s=>new ReliabilitySourceSummary(s,ReliabilityQueryState.CompleteRetained,s==ReliabilitySource.Hardware?[new(17,1,1,1,End.AddSeconds(-1))]:[])).ToArray());
        Assert.Null(Capture(window:window,reliability:reliability));
    }
    private static ReliabilityResult EmptyReliability(MonitoringResult window)
        => new(window.EndedUtc,window.StartedUtc,window.EndedUtc,Enum.GetValues<ReliabilitySource>()
            .Select(s=>new ReliabilitySourceSummary(s,ReliabilityQueryState.CompleteRetained,[])).ToList());

    private static BrainObservationResult OneWindow(MonitoringResult window)
        => new(BrainObservationReason.QualifiedSystemEvidence,1,TimeSpan.FromMinutes(5),window,[],false,
            window.StartedUtc,window.EndedUtc);

    [Fact]
    public void ProcessReceiptAttachesOnlyToExactFinalAndReliabilityReference()
    {
        var final=Window();var reliability=EmptyReliability(final);
        var observation=OneWindow(final);
        var report=Assert.IsType<BrainMonitoringReport>(BrainMonitoringReport.Capture(observation,null,final,reliability,Completed));
        Assert.Equal(BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds,report.Quality);
        var exact=Assert.IsType<BrainIdleProcessResolution>(Capture(window:final,reliability:reliability));
        var equalButDifferent=Assert.IsType<BrainIdleProcessResolution>(Capture(window:final,reliability:reliability with{}));
        var absent=Assert.IsType<BrainIdleProcessResolution>(Capture(window:final));
        Assert.True(exact.Matches(final,reliability));
        Assert.False(equalButDifferent.Matches(final,reliability));
        Assert.False(absent.Matches(final,reliability));
        Assert.Same(report,report.WithIdleProcesses(equalButDifferent));
        Assert.Same(report,report.WithIdleProcesses(absent));
        Assert.Null(report.IdleProcesses);
        var accepted=report.WithIdleProcesses(exact);
        Assert.NotSame(report,accepted);Assert.Same(exact,accepted.IdleProcesses);
        Assert.Same(accepted,accepted.WithIdleProcesses(equalButDifferent));
        Assert.Same(accepted,accepted.WithIdleProcesses(absent));
        Assert.Null(accepted.DiscardIdleProcesses().IdleProcesses);
    }

    [Fact]
    public void EarlierStabilityCueRefusesEvenProjectionThatMatchesSameMutableReliabilityReference()
    {
        var final=Window();
        var prior=Window() with{StartedUtc=final.StartedUtc.AddMinutes(-5),EndedUtc=final.StartedUtc};
        var observation=new BrainObservationResult(BrainObservationReason.BudgetReached,2,TimeSpan.FromMinutes(10),
            final,[prior],true,prior.StartedUtc,final.EndedUtc);
        var reliability=EmptyReliability(final);
        // Initial local projection accepts the same object with no stability records. Then an
        // earlier retained clue is present in that object's mutable backing list when the report
        // is independently accepted. Reference matching alone must not grant attachment.
        var projection=Assert.IsType<BrainIdleProcessResolution>(Capture(window:final,reliability:reliability));
        var rows=Assert.IsType<List<ReliabilitySourceSummary>>(reliability.Sources);
        int hardware=rows.FindIndex(row=>row.Source==ReliabilitySource.Hardware);
        var latest=final.StartedUtc.AddMinutes(-1);
        rows[hardware]=new(ReliabilitySource.Hardware,ReliabilityQueryState.CompleteRetained,[new(17,1,1,0,latest)]);
        var whole=new ReliabilityResult(final.EndedUtc,prior.StartedUtc,final.EndedUtc,
            rows.Select(row=>row.Source==ReliabilitySource.Hardware
                ? row with{Events=[new(17,1,1,1,latest)]} : row).ToArray());
        var summary=BrainReliabilitySummary.Project(observation,new(reliability,whole),Completed);
        Assert.Equal(BrainReliabilityCoverage.CompleteRetained,summary.Coverage);
        Assert.True(summary.HasEarlierStabilityCue);
        var report=Assert.IsType<BrainMonitoringReport>(BrainMonitoringReport.Capture(observation,summary,final,reliability,Completed));
        Assert.Equal(BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds,report.Quality);
        Assert.Contains(report.RetainedEvents!.Earlier!,row=>row.Source==ReliabilitySource.Hardware&&row.EarlierRecords==1);
        Assert.True(projection.Matches(final,reliability));
        Assert.Null(Capture(window:final,reliability:reliability)); // fresh evaluation also refuses
        Assert.Same(report,report.WithIdleProcesses(projection));
        Assert.Null(report.IdleProcesses);
    }

}
