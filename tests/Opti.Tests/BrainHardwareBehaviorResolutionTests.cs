using Opti.Core.Profile;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Tests;

public sealed class BrainHardwareBehaviorResolutionTests
{
    private static readonly DateTimeOffset End=new(2031,3,5,10,0,0,TimeSpan.Zero);
    private static readonly DateTimeOffset Requested=End.AddSeconds(35),Started=Requested.AddSeconds(1),Finished=Requested.AddSeconds(2),Completed=Requested.AddSeconds(3);
    private const long GiB=1L<<30;
    private static MonitoringResult Window()=>new(MonitoringDuration.Minutes5,End.AddMinutes(-5),End,TimeSpan.FromMinutes(5),
        TimeSpan.FromSeconds(5),60,60,0,false,Enum.GetValues<MonitoringMetric>().Select(m=>new MonitoringMetricSummary(m,
            MonitoringAvailability.Available,60,0,0,0,0,0,0,100)).ToArray());
    private static HardwareDiskBehavior Disk(HardwareDiskHealth? health=HardwareDiskHealth.Healthy,int temperature=48,int limit=70,int wear=0)=>
        new(1,DiskMediaType.Ssd,HardwareDiskBus.Nvme,health,[HardwareDiskOperation.Ok],HardwareSnapshotCoverage.Available,temperature,limit,wear);
    private static HardwareBehaviorSnapshot Snapshot(HardwareDiskBehavior? disk=null)=>new(Started,Finished,
        HardwareSnapshotCoverage.Available,[new(1,5200,4000)],HardwareSnapshotCoverage.Available,[disk??Disk()],
        HardwareSnapshotCoverage.Available,new(32*GiB,0,20*GiB,40*GiB),HardwareSnapshotCoverage.Available,new(true,true,0),
        HardwareSnapshotCoverage.Available,45);
    private static BrainHardwareBehaviorResolution Capture(HardwareBehaviorSnapshot? source,MonitoringResult? window=null)=>
        BrainHardwareBehaviorResolution.Capture(source,window??Window(),Requested,Completed);
    [Fact]
    public void FreshExactSnapshotPreservesFactsButNoCauseOrCardOnNormalStorage()
    {
        var w=Window();var result=Capture(Snapshot(),w);
        Assert.Equal(BrainHardwareBehaviorResolution.Quality.Accepted,result.State);Assert.True(result.Matches(w));Assert.False(result.Matches(w with {}));
        Assert.Null(result.CompactCard());Assert.False(result.CanEstablishCause);Assert.False(result.CanClaimPerformanceEffect);Assert.False(result.HasNativeFrameEvidence);
        var lines=string.Join("\n",result.DetailLines());
        Assert.Contains("5200 МГц",lines);Assert.Contains("4000 МГц",lines);Assert.Contains("SMBIOS/WMI",lines);
        Assert.Contains("доступно 0 ГиБ",lines);Assert.Contains("20 ГиБ из лимита 40 ГиБ",lines);
        Assert.Contains("заряд 0 %",lines);Assert.Contains("45 °C",lines);Assert.Contains("компонент неизвестен",lines);
        Assert.Contains("температура/мощность GPU",lines);Assert.Contains("снимок",lines);
    }
    [Theory]
    [InlineData(HardwareDiskHealth.Warning,48,70,0,"Проверить накопитель")]
    [InlineData(HardwareDiskHealth.Unhealthy,85,70,110,"Проверить накопитель")]
    [InlineData(HardwareDiskHealth.Healthy,80,70,0,"Проверить охлаждение накопителя")]
    [InlineData(HardwareDiskHealth.Healthy,48,70,100,"Проверить износ накопителя")]
    public void OnlyPositiveStorageCuesProducePracticalCard(HardwareDiskHealth health,int temp,int limit,int wear,string title)
    {
        var card=Capture(Snapshot(Disk(health,temp,limit,wear))).CompactCard();Assert.NotNull(card);Assert.Equal(title,card.Title);
        Assert.Contains("№1",card.Observed);
    }
    [Fact]
    public void PartialAndMissingSourceNeverInventsClaim()
    {
        var uncertain=Disk() with { ReliabilityCoverage=HardwareSnapshotCoverage.Unavailable,TemperatureC=null,ReportedTemperatureLimitC=null,WearPercent=null };
        var source=Snapshot(uncertain) with {DiskCoverage=HardwareSnapshotCoverage.Partial,CpuCoverage=HardwareSnapshotCoverage.Unavailable,CpuClocks=null,
            MemoryCoverage=HardwareSnapshotCoverage.Unavailable,Memory=null,PowerCoverage=HardwareSnapshotCoverage.Unavailable,Power=null,AcpiCoverage=HardwareSnapshotCoverage.Unavailable,WarmestAcpiZoneC=null};
        var result=Capture(source);Assert.Equal(BrainHardwareBehaviorResolution.Quality.Partial,result.State);Assert.Null(result.CompactCard());
        Assert.Contains("данных нет",string.Join("\n",result.DetailLines()));
        Assert.Equal(BrainHardwareBehaviorResolution.Quality.Unavailable,Capture(null).State);
    }
    [Theory]
    [InlineData("wrong-ordinal")][InlineData("impossible-ram")][InlineData("wrong-disk-coverage")][InlineData("invalid-wear")]
    [InlineData("unknown-battery-with-charge")][InlineData("forged-acpi")][InlineData("cpu-overlimit")][InlineData("duplicate-disk")]
    [InlineData("stale-source")][InlineData("future-source")]
    public void ContradictoryOrOutOfScopeSnapshotIsRejected(string scenario)
    {
        var s=Snapshot();s=scenario switch
        {
            "wrong-ordinal"=>s with {CpuClocks=[new(2,5000,4000)]},
            "impossible-ram"=>s with {Memory=new(1,2,20,40)},
            "wrong-disk-coverage"=>s with {Disks=[Disk() with {ReliabilityCoverage=HardwareSnapshotCoverage.Unavailable}]},
            "invalid-wear"=>s with {Disks=[Disk(wear:256)]},
            "unknown-battery-with-charge"=>s with {Power=new(true,null,10)},
            "forged-acpi"=>s with {AcpiCoverage=HardwareSnapshotCoverage.Unavailable,WarmestAcpiZoneC=95},
            "cpu-overlimit"=>s with {CpuClocks=Enumerable.Range(1,9).Select(i=>new HardwareCpuClock(i,100,100)).ToArray()},
            "duplicate-disk"=>s with {Disks=[Disk(),Disk()]},
            "stale-source"=>s with {StartedUtc=Requested.AddTicks(-1)},
            "future-source"=>s with {EndedUtc=Completed.AddTicks(1)},
            _=>s
        };
        var result=Capture(s);Assert.Equal(BrainHardwareBehaviorResolution.Quality.Rejected,result.State);Assert.Null(result.Snapshot);Assert.Null(result.CompactCard());
    }
    [Fact]
    public void UncorrectedCountsAreFrozenCumulativeFactsNotActionOrCrossSnapshotEvidence()
    {
        var s=Snapshot() with {Disks=[Disk() with {UncorrectedErrors=new(HardwareSnapshotCoverage.Partial,(ulong)long.MaxValue+1,null)}]};
        var result=Capture(s);Assert.NotNull(result.Snapshot);Assert.Null(result.CompactCard());Assert.False(result.CanEstablishCause);
        var row=Assert.Single(result.Snapshot!.Disks!).UncorrectedErrors!;Assert.Equal((ulong)long.MaxValue+1,row.Reads);Assert.Null(row.Writes);
        var lines=string.Join("\n",result.DetailLines());Assert.Contains("9223372036854775808",lines);Assert.Contains("запись нет данных",lines);Assert.Contains("Между снимками устройство не сопоставлено",lines);
        foreach(var bad in new[]{new HardwareDiskUncorrectedErrors(HardwareSnapshotCoverage.Available,1,null),
            new HardwareDiskUncorrectedErrors(HardwareSnapshotCoverage.Unavailable,1,1),new HardwareDiskUncorrectedErrors(HardwareSnapshotCoverage.Available,ulong.MaxValue,1)})
            Assert.Equal(BrainHardwareBehaviorResolution.Quality.Rejected,Capture(s with {Disks=[Disk() with {UncorrectedErrors=bad}]}).State);
    }
    [Fact]
    public void ClockBudgetAndWindowLedgerAreIndependentPrerequisites()
    {
        var w=Window();var s=Snapshot();
        Assert.Equal(BrainHardwareBehaviorResolution.Quality.Rejected,Capture(s,w with {Cancelled=true}).State);
        Assert.Equal(BrainHardwareBehaviorResolution.Quality.Rejected,Capture(s,w with {AttemptedSamples=59}).State);
        Assert.Equal(BrainHardwareBehaviorResolution.Quality.ClockUncertain,BrainHardwareBehaviorResolution.Capture(s,w,Requested,Completed,clockUncertain:true).State);
        Assert.Equal(BrainHardwareBehaviorResolution.Quality.BudgetExceeded,BrainHardwareBehaviorResolution.Capture(s,w,Requested,Completed,timedOut:true).State);
        Assert.Equal(BrainHardwareBehaviorResolution.Quality.Rejected,BrainHardwareBehaviorResolution.Capture(s,w,Requested,Requested.AddSeconds(16)).State);
    }
    [Fact]
    public void SnapshotListsAreFrozenAtCaptureAndCannotAcquireNewWarning()
    {
        var ops=new[]{HardwareDiskOperation.Ok};var list=new[]{Disk() with {OperationalStatus=ops}};
        var source=Snapshot() with {Disks=list};var result=Capture(source);
        ops[0]=HardwareDiskOperation.PredictiveFailure;list[0]=Disk(HardwareDiskHealth.Unhealthy);
        Assert.Null(result.CompactCard());Assert.Equal(HardwareDiskOperation.Ok,Assert.Single(result.Snapshot!.Disks![0].OperationalStatus!));
        Assert.Equal(HardwareDiskHealth.Healthy,result.Snapshot.Disks[0].Health);
    }
}
