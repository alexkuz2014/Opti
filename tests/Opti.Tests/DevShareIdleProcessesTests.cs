using System.Text.Json;
using Opti.Native;
using Opti.Workflow.Dev;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Tests;

public sealed class DevShareIdleProcessesTests
{
    private static readonly DateTimeOffset End=new(2031,3,5,10,0,0,TimeSpan.Zero);
    private static readonly DateTimeOffset Request=End.AddSeconds(35),Started=Request.AddSeconds(1),Finished=Started.AddSeconds(3),Accepted=Finished.AddSeconds(1);
    private const long MiB=1024L*1024;
    private const DevShareSections Selected=DevShareSections.Monitoring|DevShareSections.WorkloadResources;
    private static MonitoringMetricSummary Metric(MonitoringMetric metric,double value)=>
        new(metric,MonitoringAvailability.Available,60,0,0,0,value,value,value,100);
    private static MonitoringResult Window()=>new(MonitoringDuration.Minutes5,End.AddMinutes(-5),End,TimeSpan.FromMinutes(5),TimeSpan.FromSeconds(5),60,60,0,false,
        Enum.GetValues<MonitoringMetric>().Select(m=>m==MonitoringMetric.GpuUtilizationPercent?
            new(m,MonitoringAvailability.Unavailable,0,60,0,0,null,null,null,0):Metric(m,m switch
            {
                MonitoringMetric.CpuPercent=>94,MonitoringMetric.MemoryUsedPercent=>90,MonitoringMetric.CommitUsedPercent=>92,
                MonitoringMetric.DiskQueueLength=>5,MonitoringMetric.DiskReadOperationsPerSecond=>5,MonitoringMetric.DiskAverageReadLatencyMilliseconds=>25,_=>0
            })).ToArray());
    private static ReliabilityResult Reliability(MonitoringResult window)=>new(End,window.StartedUtc,End,
        Enum.GetValues<ReliabilitySource>().Select(s=>new ReliabilitySourceSummary(s,ReliabilityQueryState.CompleteRetained,[])).ToArray());
    private static IReadOnlyList<WorkloadResourcePairCount> Outcomes(int count)=>Enum.GetValues<WorkloadPairOutcome>()
        .Select(o=>new WorkloadResourcePairCount(o,o==WorkloadPairOutcome.Paired?count:0)).ToArray();
    private static IdleProcessCoverage Complete()=>new(4,4,4,4,4,4,4,4,4,Outcomes(4));
    private static IdleProcessAttributionRow Row()=>new(1,"rustdesk.exe",IdleProcessRoleHint.RustDeskNameMatch,
        IdleProcessPathCategory.UserTempText,IdleProcessSignerCategory.Unknown,2000,12.5,new(500*MiB,512*MiB),
        new(250*MiB,256*MiB),30*MiB,40*MiB,1,1,1,1);
    private static IdleProcessAttributionEvidence Source(IdleProcessCoverage? coverage=null,IReadOnlyList<IdleProcessAttributionRow>? rows=null,
        WorkloadResourceState state=WorkloadResourceState.CompleteInitialCohort)=>
        new(state,Started,Finished,3000,true,false,4,coverage??Complete(),rows??[Row()]);
    private static (MonitoringResult Window,ReliabilityResult Reliability,BrainMonitoringReport Report) Prepared(IdleProcessAttributionEvidence? source=null)
    {
        var w=Window();var reliability=Reliability(w);
        var observation=new BrainObservationResult(BrainObservationReason.QualifiedSystemEvidence,1,TimeSpan.FromMinutes(5),
            w,[],false,w.StartedUtc,w.EndedUtc);
        var report=Assert.IsType<BrainMonitoringReport>(BrainMonitoringReport.Capture(observation,null,w,reliability,End));
        var accepted=BrainIdleProcessResolution.Capture(source??Source(),w,Request,Accepted,reliability);
        return (w,reliability,accepted is null?report:report.WithIdleProcesses(accepted));
    }
    private static DevShareReport Build((MonitoringResult Window,ReliabilityResult Reliability,BrainMonitoringReport Report) p,
        DateTimeOffset created,DevShareSections sections=Selected,DevShareStage stage=DevShareStage.MonitoringCompleted)=>
        DevShareReport.Build(null,DevShareBuildIdentity.Unknown,created,sections:sections,stage:stage,
            monitoring:p.Window,reliability:p.Reliability,brain:p.Report);

    [Fact]
    public void SelectedHistoricalProcessFollowupContainsOnlyDetachedAnonymousNumericRows()
    {
        var sourceRows=new[]{Row()};
        var p=Prepared(Source(rows:sourceRows));
        var accepted=Assert.IsType<BrainIdleProcessResolution>(p.Report.IdleProcesses);
        Assert.Equal(Accepted,accepted.AcceptedUtc);
        Assert.Contains("rustdesk.exe",accepted.CategorizedCards(true)[0].Card.Observed);
        // Original source array changes do not replace the validated local resolution.
        sourceRows[0]=Row() with {LocalSafeBasename="PRIVATE_REPLACEMENT.exe",CpuCapacityPercent=99};
        using var dto=JsonDocument.Parse(Build(p,Accepted.AddHours(1)).ToJson());
        var section=dto.RootElement.GetProperty("brainObservation").GetProperty("idleProcesses");
        Assert.Equal(Accepted,section.GetProperty("acceptedUtc").GetDateTimeOffset());
        Assert.Equal("selectedRowsInThisFollowup",section.GetProperty("ordinals").GetString());
        var coverage=section.GetProperty("coverage");
        Assert.Equal(4,coverage.GetProperty("initialCandidates").GetInt32());Assert.Equal(4,coverage.GetProperty("paired").GetInt32());
        var row=section.GetProperty("rows")[0];
        Assert.Equal(1,row.GetProperty("ordinal").GetInt32());Assert.Equal(12.5,row.GetProperty("cpuCapacityPercent").GetDouble());
        Assert.Equal(256*MiB,row.GetProperty("privateResidentLastBytes").GetInt64());
        Assert.Equal(512*MiB,row.GetProperty("privateCommitLastBytes").GetInt64());
        Assert.Equal(30*MiB,row.GetProperty("readTransferBytes").GetInt64());Assert.Equal(40*MiB,row.GetProperty("writeTransferBytes").GetInt64());
        Assert.Equal(1,row.GetProperty("cpuRank").GetInt32());
        Assert.Equal(1,row.GetProperty("residentRank").GetInt32());Assert.Equal(1,row.GetProperty("commitRank").GetInt32());Assert.Equal(1,row.GetProperty("transferRank").GetInt32());
        Assert.True(section.GetProperty("initialCohortOnly").GetBoolean());Assert.True(section.GetProperty("separateFromSystemWindow").GetBoolean());
        foreach(var flag in new[]{"humanPresenceEstablished","processIdentityEstablished","physicalDiskAttribution","networkAttribution","causeEstablished","gameFrameEvidence","actionAuthorized"})
            Assert.False(section.GetProperty(flag).GetBoolean());
        var emitted=section.GetRawText();
        foreach(var forbidden in new[]{"rustdesk","PRIVATE_REPLACEMENT","localSafeBasename","roleHint","pathCategory","userTempText","signer","pid","\"processId\"","filePath","commandLine"})
            Assert.DoesNotContain(forbidden,emitted,StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BothMonitoringAndWorkloadSelectionRequired()
    {
        var p=Prepared();
        foreach(var sections in new[]{DevShareSections.Monitoring,DevShareSections.WorkloadResources,DevShareSections.None})
        {
            using var dto=JsonDocument.Parse(Build(p,Accepted,sections).ToJson());
            if(dto.RootElement.TryGetProperty("brainObservation",out var brain))
                Assert.False(brain.TryGetProperty("idleProcesses",out _));
        }
        using var explicitBoth=JsonDocument.Parse(Build(p,Accepted).ToJson());
        Assert.True(explicitBoth.RootElement.GetProperty("brainObservation").TryGetProperty("idleProcesses",out _));
    }

    [Fact]
    public void WrongReferenceReliabilityOrStageCannotAttachAnonymousRows()
    {
        var p=Prepared();
        foreach(var report in new[]{
            Build((p.Window with{},p.Reliability,p.Report),Accepted),
            Build((p.Window,p.Reliability with{},p.Report),Accepted),
            Build(p,Accepted,stage:DevShareStage.ManualPreview),
            Build(p,End.AddTicks(-1))})
        {
            using var dto=JsonDocument.Parse(report.ToJson());
            Assert.False(dto.RootElement.TryGetProperty("brainObservation",out _));
        }
    }

    [Fact]
    public void SourceEndBeforeActualAcceptanceDoesNotPermitEarlyExport()
    {
        var p=Prepared();
        using var beforeAccepted=JsonDocument.Parse(Build(p,Accepted.AddTicks(-1)).ToJson());
        Assert.False(beforeAccepted.RootElement.GetProperty("brainObservation").TryGetProperty("idleProcesses",out _));
        using var afterAccepted=JsonDocument.Parse(Build(p,Accepted).ToJson());
        Assert.True(afterAccepted.RootElement.GetProperty("brainObservation").TryGetProperty("idleProcesses",out _));
    }

    [Fact]
    public void PartialCoverageDistinguishesZeroFromUnknownWithoutInventingRank()
    {
        var c=new IdleProcessCoverage(1,1,1,1,0,1,0,1,0,Outcomes(1));
        var row=Row() with {CpuCapacityPercent=0,CpuRank=null,PrivateCommit=null,CommitRank=null,
            ReadTransferBytes=null,WriteTransferBytes=0,TransferRank=null};
        var p=Prepared(Source(c,[row],WorkloadResourceState.Partial));
        Assert.NotNull(p.Report.IdleProcesses);
        using var dto=JsonDocument.Parse(Build(p,Accepted).ToJson());
        var section=dto.RootElement.GetProperty("brainObservation").GetProperty("idleProcesses");
        Assert.Equal(0,section.GetProperty("coverage").GetProperty("commitCovered").GetInt32());
        var actual=section.GetProperty("rows")[0];
        Assert.Equal(0d,actual.GetProperty("cpuCapacityPercent").GetDouble());
        Assert.Equal(JsonValueKind.Null,actual.GetProperty("cpuRank").ValueKind);
        Assert.Equal(JsonValueKind.Null,actual.GetProperty("privateCommitLastBytes").ValueKind);
        Assert.Equal(JsonValueKind.Null,actual.GetProperty("readTransferBytes").ValueKind);
        Assert.Equal(0L,actual.GetProperty("writeTransferBytes").GetInt64());
        Assert.Equal(JsonValueKind.Null,actual.GetProperty("transferRank").ValueKind);
    }

    [Fact]
    public void RejectedMalformedProcessReceiptHasNoAnonymousProjection()
    {
        var p=Prepared(Source(rows:[Row() with {CpuCapacityPercent=double.NaN}]));
        Assert.Null(p.Report.IdleProcesses);
        using var dto=JsonDocument.Parse(Build(p,Accepted).ToJson());
        Assert.False(dto.RootElement.GetProperty("brainObservation").TryGetProperty("idleProcesses",out _));
    }
}
