using System.Text.Json;
using Opti.Analysis.Collectors;
using Opti.Core.Profile;
using Opti.Native;
using Opti.Workflow.Monitoring;
using static Opti.Analysis.Collectors.WindowsHardwareBehaviorSnapshot;

namespace Opti.Tests;

public sealed class HardwareBehaviorSnapshotTests
{
    [Fact]
    public void CpuReportsEachUniqueSocketWithoutInferringBoostOrThrottle()
    {
        var result=ProjectCpu([new("private-cpu-a",5200,4000),new("private-cpu-b",0,3600)]);
        Assert.Equal(HardwareSnapshotCoverage.Partial,result.State);
        Assert.Equal(5200,result.Data![0].ReportedCurrentMhz);Assert.Equal(4000,result.Data[0].ReportedMaximumMhz);
        Assert.Null(result.Data[1].ReportedCurrentMhz);Assert.Equal(3600,result.Data[1].ReportedMaximumMhz);
        Assert.DoesNotContain("private-cpu",JsonSerializer.Serialize(result.Data));
        Assert.Equal(HardwareSnapshotCoverage.Failed,ProjectCpu([new("A",100,100),new("a",100,100)]).State);
        Assert.Equal(HardwareSnapshotCoverage.LimitReached,ProjectCpu(Enumerable.Range(0,9).Select(i=>new CpuInput(i.ToString(),100,100)).ToArray()).State);
    }

    private static DiskInput Disk(string id,IReadOnlyList<DiskReliabilityInput>? related,HardwareSnapshotCoverage state=HardwareSnapshotCoverage.Available)=>
        new(id,4,17,0,[2],state,related);
    [Fact]
    public void DiskReportsOnlyExactSingleRelatedCounterAndNeverRawIdsOrHistoricalPeak()
    {
        var result=ProjectDisk([Disk("private-A",[new("private-A",48,70,0)]),Disk("private-B",[new("private-B",62,80,113)])]);
        Assert.Equal(HardwareSnapshotCoverage.Available,result.State);
        var a=result.Data![0];var b=result.Data[1];
        Assert.Equal(DiskMediaType.Ssd,a.MediaType);Assert.Equal(HardwareDiskBus.Nvme,a.Bus);Assert.Equal(HardwareDiskHealth.Healthy,a.Health);
        Assert.Equal(HardwareDiskOperation.Ok,Assert.Single(a.OperationalStatus!));
        Assert.Equal(48,a.TemperatureC);Assert.Equal(70,a.ReportedTemperatureLimitC);Assert.Equal(0,a.WearPercent);
        Assert.Equal(113,b.WearPercent);Assert.DoesNotContain("private-",JsonSerializer.Serialize(result.Data));
    }
    [Fact]
    public void UnknownOrAmbiguousCounterNeverBorrowsAnotherDiskValues()
    {
        var mixed=ProjectDisk([Disk("A",[new("B",90,91,99)]),Disk("B",[new("B",20,80,1),new("B",90,90,90)]),
            Disk("C",null,HardwareSnapshotCoverage.Unavailable),Disk("D",[new("D",0,255,255)])]);
        Assert.Equal(HardwareSnapshotCoverage.Partial,mixed.State);
        Assert.All(mixed.Data!.Take(3),x=>{Assert.Null(x.TemperatureC);Assert.Null(x.ReportedTemperatureLimitC);Assert.Null(x.WearPercent);});
        Assert.Equal(HardwareSnapshotCoverage.Failed,mixed.Data[0].ReliabilityCoverage);
        Assert.Equal(HardwareSnapshotCoverage.Unavailable,mixed.Data[2].ReliabilityCoverage);
        Assert.Null(mixed.Data[3].TemperatureC);Assert.Null(mixed.Data[3].ReportedTemperatureLimitC);Assert.Equal(255,mixed.Data[3].WearPercent);
        Assert.Equal(HardwareSnapshotCoverage.Failed,ProjectDisk([Disk("A",null),Disk("a",null)]).State);
        Assert.Equal(HardwareSnapshotCoverage.LimitReached,ProjectDisk(Enumerable.Range(0,17).Select(i=>Disk(i.ToString(),null)).ToArray()).State);
    }
    [Theory]
    [InlineData(5,HardwareDiskOperation.PredictiveFailure)]
    [InlineData(7,HardwareDiskOperation.NonRecoverableError)]
    [InlineData(0xD004,HardwareDiskOperation.FailedMedia)]
    [InlineData(0xD007,HardwareDiskOperation.Unknown)]
    public void ExactProviderOperationalStatusCodesRemainTyped(int code,HardwareDiskOperation expected)
    {
        var r=ProjectDisk([Disk("private-A",[new("private-A",48,70,0)]) with {Operational=[(ushort)code]}]);
        Assert.Equal(expected,Assert.Single(Assert.Single(r.Data!).OperationalStatus!));
        Assert.DoesNotContain("private-A",JsonSerializer.Serialize(r.Data));
    }
    [Fact]
    public void UncorrectedCounterUsesUInt64WithoutSignedTruncationOrSentinel()
    {
        Assert.Equal(0UL,NormalizeUncorrectedErrorCounter(0UL));
        Assert.Equal((ulong)long.MaxValue+1,NormalizeUncorrectedErrorCounter((ulong)long.MaxValue+1));
        Assert.Null(NormalizeUncorrectedErrorCounter(ulong.MaxValue));Assert.Null(NormalizeUncorrectedErrorCounter(-1L));
        Assert.Null(NormalizeUncorrectedErrorCounter("0"));Assert.Null(NormalizeUncorrectedErrorCounter(null));
        var r=ProjectDisk([Disk("private-A",[new("private-A",48,70,0,0,(ulong)long.MaxValue+1)]),
            Disk("private-B",[new("private-B",48,70,0,null,0)]),Disk("private-C",[new("private-C",48,70,0,ulong.MaxValue,null)])]);
        Assert.Equal(HardwareSnapshotCoverage.Available,r.State); // existing inventory coverage is independent
        var a=r.Data![0].UncorrectedErrors!;var b=r.Data[1].UncorrectedErrors!;var c=r.Data[2].UncorrectedErrors!;
        Assert.Equal(HardwareSnapshotCoverage.Available,a.Coverage);Assert.Equal(0UL,a.Reads);Assert.Equal((ulong)long.MaxValue+1,a.Writes);
        Assert.Equal(HardwareSnapshotCoverage.Partial,b.Coverage);Assert.Null(b.Reads);Assert.Equal(0UL,b.Writes);
        Assert.Equal(HardwareSnapshotCoverage.Unavailable,c.Coverage);Assert.Null(c.Reads);Assert.Null(c.Writes);
        Assert.DoesNotContain("private-",JsonSerializer.Serialize(r.Data));
    }
    [Fact]
    public void UncorrectedErrorsRequireExactAssociationAndCountersAloneArePartialInventory()
    {
        var r=ProjectDisk([Disk("private-A",[new("private-B",48,70,0,9,10)]),
            Disk("private-B",[new("private-B",48,70,0,9,10),new("private-B",48,70,0,11,12)])]);
        Assert.All(r.Data!,x=>{Assert.Equal(HardwareSnapshotCoverage.Failed,x.UncorrectedErrors!.Coverage);Assert.Null(x.UncorrectedErrors.Reads);Assert.Null(x.UncorrectedErrors.Writes);});
        var only=ProjectDisk([new("private-A",null,null,null,null,HardwareSnapshotCoverage.Available,[new("private-A",null,null,null,1,null)])]);
        Assert.Equal(HardwareSnapshotCoverage.Partial,only.State);Assert.Equal(HardwareSnapshotCoverage.Partial,Assert.Single(only.Data!).UncorrectedErrors!.Coverage);
    }
    [Fact]
    public void LatencyMaximaUseStrictUInt64MillisecondsAndExactRelation()
    {
        Assert.Equal(0UL,NormalizeLatencyMaximum(0UL));
        Assert.Equal(10001UL,NormalizeLatencyMaximum(10001UL));
        Assert.Null(NormalizeLatencyMaximum("10001"));
        Assert.Null(NormalizeLatencyMaximum(10001L));
        Assert.Null(NormalizeLatencyMaximum(ulong.MaxValue));
        Assert.Null(NormalizeLatencyMaximum(HardwareDiskLatencyMaxima.MaximumAcceptedMilliseconds+1));
        var r=ProjectDisk([Disk("private-A",[new("private-A",48,70,0,ReadLatencyMax:10001,FlushLatencyMax:0)]),
            Disk("private-B",[new("private-A",48,70,0,ReadLatencyMax:10001)]),
            Disk("private-C",[new("private-C",48,70,0,ReadLatencyMax:ulong.MaxValue)])]);
        Assert.Equal(HardwareSnapshotCoverage.Partial,r.State); // existing inventory still reflects missing relation
        var a=r.Data![0].LatencyMaxima!;var b=r.Data[1].LatencyMaxima!;var c=r.Data[2].LatencyMaxima!;
        Assert.Equal(HardwareSnapshotCoverage.Partial,a.Coverage);Assert.Equal(10001UL,a.ReadMs);Assert.Null(a.WriteMs);Assert.Equal(0UL,a.FlushMs);
        Assert.Equal(HardwareSnapshotCoverage.Failed,b.Coverage);Assert.Null(b.ReadMs);
        Assert.Equal(HardwareSnapshotCoverage.Unavailable,c.Coverage);Assert.Null(c.ReadMs);
        var only=ProjectDisk([new("private-A",null,null,null,null,HardwareSnapshotCoverage.Available,[new("private-A",null,null,null,ReadLatencyMax:10001)])]);
        Assert.Equal(HardwareSnapshotCoverage.Partial,only.State);
        Assert.DoesNotContain("private-",JsonSerializer.Serialize(r.Data));
    }
    [Fact]
    public void MemoryAndPowerPreserveTrueZeroAndMissingReadingsSeparately()
    {
        var memory=ProjectMemory(new MemoryPerformanceReading(1000,0,2000,3000));
        Assert.Equal(HardwareSnapshotCoverage.Available,memory.State);Assert.Equal(0L,memory.Data!.PhysicalAvailableBytes);
        var invalid=ProjectMemory(new MemoryPerformanceReading(1000,1001,5000,3000));
        Assert.Equal(HardwareSnapshotCoverage.Partial,invalid.State);Assert.Null(invalid.Data!.PhysicalAvailableBytes);Assert.Null(invalid.Data.CommitTotalBytes);
        var absent=ProjectPower(true,50,true,false);Assert.Equal(HardwareSnapshotCoverage.Available,absent.State);Assert.False(absent.Data!.BatteryPresentReported);Assert.Null(absent.Data.BatteryChargePercent);
        var unknown=ProjectPower(null,80,false,false);Assert.Equal(HardwareSnapshotCoverage.Unavailable,unknown.State);Assert.Null(unknown.Data!.BatteryChargePercent);
        var empty=ProjectPower(false,0,false,true);Assert.Equal(0,empty.Data!.BatteryChargePercent);
    }
    [Fact]
    public async Task TimeoutDoesNotReleaseHardwareSourceUntilActualWorkerReturns()
    {
        using var release=new ManualResetEventSlim(false);using var started=new ManualResetEventSlim(false);
        var service=new HardwareBehaviorSnapshotService(_=>{started.Set();release.Wait();return Empty(HardwareSnapshotCoverage.Available);},TimeSpan.FromMilliseconds(100));
        try
        {
            var pending=service.ReadAsync();Assert.True(started.Wait(TimeSpan.FromSeconds(4)));
            var timed=await pending;Assert.Equal(HardwareSnapshotCoverage.BudgetElapsed,timed.CpuCoverage);Assert.Null(timed.CpuClocks);
            var second=await service.ReadAsync();Assert.Equal(HardwareSnapshotCoverage.Busy,second.DiskCoverage);
        }
        finally { release.Set(); }
        var next=new HardwareBehaviorSnapshotService(_=>Empty(HardwareSnapshotCoverage.Available),TimeSpan.FromSeconds(2));
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(4));
        HardwareBehaviorSnapshot result;
        do { result=await next.ReadAsync(deadline.Token);if(result.CpuCoverage==HardwareSnapshotCoverage.Busy)await Task.Delay(10,deadline.Token); }
        while(result.CpuCoverage==HardwareSnapshotCoverage.Busy);
        Assert.Equal(HardwareSnapshotCoverage.Available,result.CpuCoverage);
        Assert.Equal(HardwareSnapshotCoverage.Unavailable,result.GpuTemperatureCoverage);Assert.Null(result.GpuPowerWatts);
        Assert.False(result.CanEstablishThrottle);Assert.False(result.CanClaimPerformanceEffect);
    }
    private static HardwareBehaviorSnapshot Empty(HardwareSnapshotCoverage state)=>HardwareBehaviorSnapshot.Unavailable(DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,state);
}
