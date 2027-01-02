using Opti.Core.Profile;
using Opti.Core.Findings;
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
        var result=Capture(s);Assert.NotNull(result.Snapshot);Assert.Equal(Severity.Important,result.CompactCard()!.DisplaySeverity);Assert.False(result.CanEstablishCause);Assert.False(result.CanAuthorizeAction);
        var row=Assert.Single(result.Snapshot!.Disks!).UncorrectedErrors!;Assert.Equal((ulong)long.MaxValue+1,row.Reads);Assert.Null(row.Writes);
        var lines=string.Join("\n",result.DetailLines());Assert.Contains("9223372036854775808",lines);Assert.Contains("запись нет данных",lines);Assert.Contains("Между снимками устройство не сопоставлено",lines);
        foreach(var bad in new[]{new HardwareDiskUncorrectedErrors(HardwareSnapshotCoverage.Available,1,null),
            new HardwareDiskUncorrectedErrors(HardwareSnapshotCoverage.Unavailable,1,1),new HardwareDiskUncorrectedErrors(HardwareSnapshotCoverage.Available,ulong.MaxValue,1)})
            Assert.Equal(BrainHardwareBehaviorResolution.Quality.Rejected,Capture(s with {Disks=[Disk() with {UncorrectedErrors=bad}]}).State);
    }
    [Theory]
    [InlineData(HardwareDiskOperation.PredictiveFailure,Severity.Critical)]
    [InlineData(HardwareDiskOperation.NonRecoverableError,Severity.Critical)]
    [InlineData(HardwareDiskOperation.FailedMedia,Severity.Critical)]
    [InlineData(HardwareDiskOperation.Error,Severity.Important)]
    [InlineData(HardwareDiskOperation.Degraded,Severity.Important)]
    [InlineData(HardwareDiskOperation.NoContact,Severity.Important)]
    [InlineData(HardwareDiskOperation.LostCommunication,Severity.Important)]
    public void ExplicitProviderOperatingStatusIsNotMaskedByHealthySummary(HardwareDiskOperation op,Severity severity)
    {
        var result=Capture(Snapshot(Disk() with {OperationalStatus=[HardwareDiskOperation.Ok,op]}));
        var card=Assert.IsType<PracticalResolutionCard>(result.CompactCard());
        Assert.Equal(severity,card.DisplaySeverity);Assert.Contains("Windows:",card.BriefObserved);
        Assert.Contains("другом физическом",card.NextTest);
        Assert.False(result.CanAuthorizeAction);Assert.False(result.CanEstablishCause);
        Assert.DoesNotContain("DisplaySeverity",System.Text.Json.JsonSerializer.Serialize(card));
    }

    [Theory]
    [InlineData(89,DiskMediaType.Ssd,HardwareDiskBus.Nvme,false)]
    [InlineData(90,DiskMediaType.Ssd,HardwareDiskBus.Sata,true)]
    [InlineData(99,DiskMediaType.Ssd,HardwareDiskBus.Nvme,true)]
    [InlineData(100,DiskMediaType.Unknown,HardwareDiskBus.Nvme,true)]
    [InlineData(105,DiskMediaType.Ssd,HardwareDiskBus.Nvme,true)]
    [InlineData(255,DiskMediaType.Ssd,HardwareDiskBus.Nvme,true)]
    [InlineData(100,DiskMediaType.Hdd,HardwareDiskBus.Nvme,false)]
    [InlineData(100,DiskMediaType.Unknown,HardwareDiskBus.Sata,false)]
    [InlineData(100,DiskMediaType.Ssd,HardwareDiskBus.Virtual,false)]
    public void WearIsAmberEstimateOnlyOnQualifiedSolidStateMedia(int percent,DiskMediaType media,HardwareDiskBus bus,bool expected)
    {
        var snapshot=Snapshot(Disk(wear:percent) with {MediaType=media,Bus=bus});
        if(media==DiskMediaType.Unknown)snapshot=snapshot with {DiskCoverage=HardwareSnapshotCoverage.Partial};
        var result=Capture(snapshot);
        var card=result.CompactCard();Assert.Equal(expected,card is not null);
        if(card is not null)
        {
            Assert.Equal(Severity.Important,card.DisplaySeverity);Assert.Contains("Износ:",card.BriefObserved);
            Assert.Contains("не процент свободного места",card.CheckResult);Assert.False(result.CanAuthorizeAction);
        }
    }

    [Fact]
    public void CriticalOtherDiskOutranksWarningAndWearWhilePreservingExactOrdinal()
    {
        var source=Snapshot() with {Disks=[Disk(HardwareDiskHealth.Warning),Disk(wear:110) with {Ordinal=2},
            Disk() with {Ordinal=3,OperationalStatus=[HardwareDiskOperation.FailedMedia]}]};
        var card=Assert.IsType<PracticalResolutionCard>(Capture(source).CompactCard());
        Assert.Equal(Severity.Critical,card.DisplaySeverity);Assert.Contains("№3",card.Observed);
        Assert.DoesNotContain("№1",card.Observed);Assert.DoesNotContain("№2",card.Observed);
    }

    [Fact]
    public void ZeroUnknownOrInvalidCountersAndUnknownStatusCannotBecomeWarning()
    {
        var unknown=Disk() with {Health=null,OperationalStatus=[HardwareDiskOperation.Unknown],
            ReliabilityCoverage=HardwareSnapshotCoverage.Unavailable,TemperatureC=null,ReportedTemperatureLimitC=null,WearPercent=null,
            UncorrectedErrors=new(HardwareSnapshotCoverage.Partial,0,null)};
        var snapshot=Snapshot(unknown) with {DiskCoverage=HardwareSnapshotCoverage.Partial};
        Assert.Null(Capture(snapshot).CompactCard());
        Assert.Equal(BrainHardwareBehaviorResolution.Quality.Partial,Capture(snapshot).State);
        var invalid=snapshot with {Disks=[unknown with {UncorrectedErrors=new(HardwareSnapshotCoverage.Unavailable,1,null)}]};
        Assert.Equal(BrainHardwareBehaviorResolution.Quality.Rejected,Capture(invalid).State);
        Assert.Null(Capture(invalid).CompactCard());
    }

    [Theory]
    [InlineData(0,false)]
    [InlineData(10000,false)]
    [InlineData(10001,true)]
    public void ReportedLatencyMaximaOnlyAboveDocumentedThresholdAndNeverCritical(int ms,bool warning)
    {
        var disk=Disk();
        var source=Snapshot(disk with {LatencyMaxima=new(HardwareSnapshotCoverage.Partial,(ulong)ms,null,0)});
        var accepted=Capture(source);
        Assert.Equal(BrainHardwareBehaviorResolution.Quality.Accepted,accepted.State);
        Assert.Equal(warning,accepted.CompactCard() is not null);
        Assert.Equal((ulong)ms,accepted.Snapshot!.Disks![0].LatencyMaxima!.ReadMs);
        Assert.Contains("запись нет данных",string.Join("\n",accepted.DetailLines()));
        Assert.Contains("сброс 0 мс",string.Join("\n",accepted.DetailLines()));
        if(warning)
        {
            var card=accepted.CompactCard()!;
            Assert.Equal(Severity.Important,card.DisplaySeverity);
            Assert.Contains("не доказывает текущие задержки игры",card.CheckResult);
            Assert.Contains("не сбрасывал",card.Tradeoff);
        }
        Assert.False(accepted.CanAuthorizeAction);Assert.False(accepted.CanEstablishCause);
        var critical=Capture(Snapshot(disk with {Health=HardwareDiskHealth.Unhealthy,LatencyMaxima=new(HardwareSnapshotCoverage.Partial,10001,null,null)}));
        Assert.Equal(Severity.Critical,critical.CompactCard()!.DisplaySeverity);
    }

    [Fact]
    public void LatencyCoverageContradictionsOrOverboundValuesRejected()
    {
        foreach(var maxima in new[]{new HardwareDiskLatencyMaxima(HardwareSnapshotCoverage.Available,10001,null,null),
            new HardwareDiskLatencyMaxima(HardwareSnapshotCoverage.Unavailable,10001,null,null),
            new HardwareDiskLatencyMaxima(HardwareSnapshotCoverage.Partial,ulong.MaxValue,null,null)})
            Assert.Equal(BrainHardwareBehaviorResolution.Quality.Rejected,Capture(Snapshot(Disk() with {LatencyMaxima=maxima})).State);
    }
    [Fact]
    public void TemperatureAtProviderLimitIsAmberNotThrottling()
    {
        Assert.Null(Capture(Snapshot(Disk(temperature:69,limit:70))).CompactCard());
        var result=Capture(Snapshot(Disk(temperature:70,limit:70)));
        var card=Assert.IsType<PracticalResolutionCard>(result.CompactCard());
        Assert.Equal(Severity.Important,card.DisplaySeverity);Assert.Contains("не исторический максимум или доказанный троттлинг",card.CheckResult);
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
