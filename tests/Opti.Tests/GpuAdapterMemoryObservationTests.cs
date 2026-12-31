using System.Runtime.InteropServices;
using System.Text.Json;
using Opti.Native;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

// The native observation service owns one process-wide lease. Its lifetime fixture must
// not contend for scheduler slots with unrelated long-running test collections.
[CollectionDefinition("GpuAdapterMemoryLifetimeLane", DisableParallelization = true)]
public sealed class GpuAdapterMemoryLifetimeLane { }

[Collection("GpuAdapterMemoryLifetimeLane")]
public sealed class GpuAdapterMemoryObservationTests
{
    private static readonly DateTimeOffset Now = new(2031, 2, 1, 14, 0, 0, TimeSpan.Zero);
    private const ulong PrivateLocalKey = 0x1122334455667788;
    private const long GiB = 1024L * 1024 * 1024;
    private static GpuMemorySegmentReading Valid(long committed, long resident) => new(GpuResourceAvailability.Available, committed, resident);
    private sealed class Adapter(ulong lifetime, GpuResourceVendor vendor, bool integrated, uint physicalCount = 1) : IGpuMemoryAdapter
    {
        internal GpuResourceValue<bool> Hardware = GpuResourceValue<bool>.Valid(true);
        internal GpuResourceValue<ulong> Lifetime = GpuResourceValue<ulong>.Valid(lifetime);
        internal GpuResourceValue<uint> Count = GpuResourceValue<uint>.Valid(physicalCount);
        internal Func<uint, bool, GpuMemorySegmentReading> Read = (index, shared) => shared
            ? Valid((index + 1) * GiB, index * GiB) : Valid((index + 3) * GiB, (index + 2) * GiB);
        internal readonly List<(uint Physical,bool Shared)> Calls = [];
        internal Func<GpuMemoryCapacityReading?> CapacityRead = () => null;
        internal int CapacityCalls;
        public GpuMemoryCapacityReading? ReadCapacity() { CapacityCalls++; return CapacityRead(); }
        public bool IsCurrent { get; set; } = true;
        public bool Disposed { get; private set; }
        public GpuResourceValue<bool> ReadIsHardware() => Hardware;
        public GpuResourceValue<ulong> ReadLifetimeKey() => Lifetime;
        public GpuResourceValue<uint> ReadPhysicalCount() => Count;
        public GpuResourceValue<GpuResourceVendor> ReadVendor() => GpuResourceValue<GpuResourceVendor>.Valid(vendor);
        public GpuResourceValue<bool> ReadIsIntegrated() => GpuResourceValue<bool>.Valid(integrated);
        public GpuMemorySegmentReading ReadSegment(uint physicalIndex, bool shared) { Calls.Add((physicalIndex, shared)); return Read(physicalIndex, shared); }
        public void Dispose() => Disposed = true;
    }
    private sealed class Session(params Adapter?[] adapters) : IGpuMemorySession
    {
        public bool IsCurrent { get; set; } = true;
        public uint LogicalCount { get; set; } = (uint)adapters.Length;
        public int Opens { get; private set; }
        public IGpuMemoryAdapter? Open(uint index) { Opens++; return adapters[index]; }
        public void Dispose() { }
        public GpuAdapterMemoryObservation Collect(Action? check = null) => GpuAdapterMemoryCollector.Collect(this, check ?? (() => { }), () => Now);
    }

    [Fact]
    public void HybridAndLinkedAdaptersHaveIndependentDedicatedSharedPhysicalRowsWithoutIdentifiers()
    {
        var amd = new Adapter(PrivateLocalKey, GpuResourceVendor.Amd, true);
        var nvidia = new Adapter(PrivateLocalKey+1, GpuResourceVendor.Nvidia, false, 2);
        var software = new Adapter(PrivateLocalKey+2, GpuResourceVendor.Unknown, false) { Hardware = GpuResourceValue<bool>.Valid(false) };
        var result = new Session(amd, nvidia, software).Collect();
        Assert.Equal(GpuResourceAvailability.Available, result.Availability);
        Assert.Equal(Now, result.CapturedAtUtc);
        Assert.Equal(new GpuAdapterMemoryCoverage(3, 2, 1, 0, 3, 3, 3), result.Coverage);
        Assert.Equal(new[] { (1,1,GpuResourceVendor.Amd,true), (2,1,GpuResourceVendor.Nvidia,false), (2,2,GpuResourceVendor.Nvidia,false) },
            result.Rows.Select(r => (r.LogicalOrdinal,r.PhysicalOrdinal,r.LogicalVendor,r.LogicalIntegrated!.Value)));
        Assert.Equal(3*GiB, result.Rows[0].Dedicated.CommittedBytes);
        Assert.Equal(2*GiB, result.Rows[0].Dedicated.ResidentBytes);
        Assert.Equal(GiB, result.Rows[0].Shared.CommittedBytes);
        Assert.Equal(0L, result.Rows[0].Shared.ResidentBytes); // actual successful zero, not missing
        Assert.Equal(4*GiB, result.Rows[2].Dedicated.CommittedBytes);
        Assert.Equal(new[] {(0u,false),(0u,true)}, amd.Calls);
        Assert.Equal(new[] {(0u,false),(0u,true),(1u,false),(1u,true)}, nvidia.Calls);
        Assert.Empty(software.Calls);
        Assert.True(amd.Disposed && nvidia.Disposed && software.Disposed);
        Assert.False(result.HasTargetAssociation || result.HasNativeFrameEvidence);
        Assert.Equal(GpuResourceAvailability.Unavailable,result.GpuUtilizationAvailability);
        Assert.Null(result.GpuUtilizationPercent);
        string json=JsonSerializer.Serialize(result);
        Assert.DoesNotContain(PrivateLocalKey.ToString(),json);
        Assert.DoesNotContain("Luid",json,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Lifetime",json,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Pid",json,StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExactSinglePhysicalCapacityIsReadWithinHeldLifetimeAndNeverDivided()
    {
        var single = new Adapter(PrivateLocalKey, GpuResourceVendor.Nvidia, false)
            { CapacityRead = () => new(12*GiB, 0, 16*GiB) };
        var linked = new Adapter(PrivateLocalKey+1, GpuResourceVendor.Amd, false, 2)
            { CapacityRead = () => throw new InvalidOperationException("Linked capacity not queried") };
        var snapshot = new Session(single,linked).Collect();
        Assert.Equal(1,single.CapacityCalls); Assert.Equal(0,linked.CapacityCalls);
        Assert.Equal(new GpuMemoryCapacityReading(12*GiB,0,16*GiB),snapshot.Rows[0].Capacity);
        Assert.All(snapshot.Rows.Skip(1),r=>Assert.Null(r.Capacity));
        Assert.Null(GpuAdapterMemoryCollector.DecodeCapacity(GpuResourceValue<ulong>.Valid(ulong.MaxValue)));
        Assert.Null(GpuAdapterMemoryCollector.DecodeCapacity(GpuResourceValue<ulong>.Missing(GpuResourceAvailability.Unavailable)));
        Assert.Equal(0,GpuAdapterMemoryCollector.DecodeCapacity(GpuResourceValue<ulong>.Valid(0)));
        Assert.Equal(12*GiB,GpuAdapterMemoryCollector.DecodeCapacity(GpuResourceValue<ulong>.Valid((ulong)(12*GiB))));
        var stale = new Adapter(PrivateLocalKey+2,GpuResourceVendor.Nvidia,false);
        stale.CapacityRead = () => { stale.IsCurrent=false; return new(8*GiB,0,16*GiB); };
        Assert.Empty(new Session(stale).Collect().Rows);
        var invalid = new Adapter(PrivateLocalKey+3,GpuResourceVendor.Nvidia,false)
            { CapacityRead = () => new(-1,0,long.MaxValue) };
        Assert.Equal(new GpuMemoryCapacityReading(null,0,null),Assert.Single(new Session(invalid).Collect().Rows).Capacity);
    }

    [Fact]
    public void MissingPhysicalCountIsNotAssumedSingleAndMissingSegmentsRemainNull()
    {
        var absentCount = new Adapter(1,GpuResourceVendor.Nvidia,false) { Count = GpuResourceValue<uint>.Missing(GpuResourceAvailability.Unavailable) };
        var partial = new Adapter(2,GpuResourceVendor.Amd,true) { Read = (physical, shared) => shared ? new(GpuResourceAvailability.Unavailable) : Valid(11,7) };
        var unknownHardware = new Adapter(3,GpuResourceVendor.Unknown,false) { Hardware = GpuResourceValue<bool>.Missing(GpuResourceAvailability.Unknown) };
        var result = new Session(absentCount,partial,unknownHardware,null).Collect();
        Assert.Equal(GpuResourceAvailability.Partial,result.Availability);
        Assert.Equal(GpuResourceReason.IncompleteAdapterEnumeration,result.Reason);
        Assert.Equal(new GpuAdapterMemoryCoverage(4,2,0,3,1,1,0),result.Coverage);
        var row=Assert.Single(result.Rows);
        Assert.Equal(2,row.LogicalOrdinal);
        Assert.Null(row.Shared.CommittedBytes);Assert.Null(row.Shared.ResidentBytes);
        Assert.Empty(absentCount.Calls);Assert.Empty(unknownHardware.Calls);
    }

    [Theory]
    [InlineData(GpuResourceAvailability.Unavailable)]
    [InlineData(GpuResourceAvailability.Unknown)]
    [InlineData(GpuResourceAvailability.Failed)]
    public void EntirelyUnavailableOrFailedSegmentsRetainCoverageAndNoNumbers(GpuResourceAvailability state)
    {
        var a=new Adapter(1,GpuResourceVendor.Nvidia,false) {Read=(_,_)=>new(state)};
        var result=new Session(a).Collect();
        Assert.Equal(state,result.Availability);
        Assert.Equal(GpuResourceReason.SegmentQueriesUnavailable,result.Reason);
        Assert.Equal(new GpuAdapterMemoryCoverage(1,1,0,0,1,0,0),result.Coverage);
        var row=Assert.Single(result.Rows);Assert.Null(row.Dedicated.ResidentBytes);Assert.Null(row.Shared.CommittedBytes);
        Assert.Null(result.GpuUtilizationPercent);
    }

    [Fact]
    public void ExactNativeSuccessMayBeZeroButMissingOrUnwrittenValueNeverBecomesZero()
    {
        var zero=GpuAdapterMemoryCollector.DecodeMemory(GpuResourceAvailability.Available,0,0);
        Assert.Equal(0L,zero.CommittedBytes);Assert.Equal(0L,zero.ResidentBytes);
        foreach (var bad in new[] {
            GpuAdapterMemoryCollector.DecodeMemory(GpuResourceAvailability.Available,ulong.MaxValue,1),
            GpuAdapterMemoryCollector.DecodeMemory(GpuResourceAvailability.Available,1,GpuAdapterMemoryCollector.MaximumMemoryBytes+1),
            GpuAdapterMemoryCollector.DecodeMemory(GpuResourceAvailability.Unknown,0,0),
            GpuAdapterMemoryCollector.DecodeMemory(GpuResourceAvailability.Unavailable,0,0),
        }) {Assert.Null(bad.CommittedBytes);Assert.Null(bad.ResidentBytes);}
        var malformed=new Adapter(1,GpuResourceVendor.Nvidia,false){Read=(_,_)=>new(GpuResourceAvailability.Available,null,0)};
        var result=new Session(malformed).Collect();
        Assert.Equal(GpuResourceAvailability.Unknown,result.Availability);Assert.Equal(0,result.Coverage!.ValidDedicated);
        // Independent source values are not forced to obey an invented capacity/budget ratio.
        var independent=GpuAdapterMemoryCollector.DecodeMemory(GpuResourceAvailability.Available,20,30);
        Assert.Equal(20L,independent.CommittedBytes);Assert.Equal(30L,independent.ResidentBytes);
    }

    [Fact]
    public void BoundsDuplicateAndStaleListNeverYieldPartialMisleadingSnapshot()
    {
        var tooManyLogical=new Session(){LogicalCount=9};
        Assert.Equal(GpuResourceReason.BoundsExceeded,tooManyLogical.Collect().Reason);Assert.Equal(0,tooManyLogical.Opens);
        var excessive=new Adapter(1,GpuResourceVendor.Nvidia,false,9);
        var excessiveResult=new Session(excessive).Collect();Assert.Equal(GpuResourceReason.BoundsExceeded,excessiveResult.Reason);Assert.Empty(excessive.Calls);
        var duplicate=new Session(new Adapter(7,GpuResourceVendor.Nvidia,false),new Adapter(7,GpuResourceVendor.Amd,true));
        var duplicateResult=duplicate.Collect();Assert.Equal(GpuResourceReason.TopologyChanged,duplicateResult.Reason);Assert.Empty(duplicateResult.Rows);
        var a=new Adapter(8,GpuResourceVendor.Amd,true);
        var stale=new Session(a);a.Read=(_,_)=>{stale.IsCurrent=false;return Valid(10,9);};
        var staleResult=stale.Collect();Assert.Equal(GpuResourceReason.TopologyChanged,staleResult.Reason);Assert.Empty(staleResult.Rows);Assert.True(a.Disposed);
        var noHardware=new Session(new Adapter(1,GpuResourceVendor.Unknown,false){Hardware=GpuResourceValue<bool>.Valid(false)}).Collect();
        Assert.Equal(GpuResourceReason.NoCompatibleHardware,noHardware.Reason);Assert.Empty(noHardware.Rows);
        var budget=new Adapter(9,GpuResourceVendor.Nvidia,false);
        var elapsed=new Session(budget).Collect(()=>{if(budget.Calls.Count>0)throw new GpuMemoryBudgetElapsed();});
        Assert.Equal(GpuResourceReason.BudgetElapsed,elapsed.Reason);Assert.Empty(elapsed.Rows);Assert.True(budget.Disposed);
    }

    [Fact]
    public void CurrentMemoryAbiAndMissingPlatformRemainReadOnly()
    {
#pragma warning disable CA1416 // managed struct layout/constant assertions only; no native method is invoked here
        Assert.Equal(8,Marshal.SizeOf<WindowsGpuAdapterMemoryNative.NativeAbi.MemoryInput>());
        Assert.Equal(16,Marshal.SizeOf<WindowsGpuAdapterMemoryNative.NativeAbi.MemoryOutput>());
        Assert.Equal(8,Marshal.OffsetOf<WindowsGpuAdapterMemoryNative.NativeAbi.MemoryOutput>("Resident").ToInt32());
        Assert.Equal(16,Marshal.SizeOf<WindowsGpuAdapterMemoryNative.NativeAbi.HardwareId>());
        Assert.Equal(20,Marshal.SizeOf<WindowsGpuAdapterMemoryNative.NativeAbi.HardwareIdParts>());
        Assert.Equal(2u,WindowsGpuAdapterMemoryNative.NativeAbi.AdapterMemoryUsageBytes);
        Assert.Equal(7u,(uint)WindowsGpuAdapterMemoryNative.NativeAbi.Property.DedicatedAdapterMemory);
        Assert.Equal(8u,(uint)WindowsGpuAdapterMemoryNative.NativeAbi.Property.DedicatedSystemMemory);
        Assert.Equal(9u,(uint)WindowsGpuAdapterMemoryNative.NativeAbi.Property.SharedSystemMemory);
#pragma warning restore CA1416
        // No real native access in ordinary tests on Windows or Linux.
        if (!OperatingSystem.IsWindows()) Assert.Equal(GpuResourceAvailability.Unavailable,WindowsGpuAdapterMemoryNative.Read().Availability);
    }

    [Fact]
    public async Task TimeoutKeepsActualAcquisitionOwnershipAndDiscardsLateValueUntilWorkerRetires()
    {
        using var release=new ManualResetEventSlim(false);var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls=0;
        var first=new WindowsGpuResourceObservationService(_=>{Interlocked.Increment(ref calls);entered.TrySetResult();release.Wait();return GpuAdapterMemoryObservation.Unavailable(GpuResourceReason.NoCompatibleHardware);},TimeSpan.FromMilliseconds(60));
        var next=new WindowsGpuResourceObservationService(_=>{Interlocked.Increment(ref calls);return GpuAdapterMemoryObservation.Unavailable(GpuResourceReason.ApiUnavailable);},TimeSpan.FromSeconds(10));
        var pending=first.ReadAsync();
        try
        {
            // This watchdog bounds test infrastructure scheduling, not the actual 60 ms
            // observer budget above. A leaked shared lease is still an immediate failure.
            if (pending.IsCompletedSuccessfully)
                Assert.NotEqual(GpuResourceReason.Busy, pending.Result.Reason);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(GpuResourceReason.BudgetElapsed,(await pending).Reason);
            Assert.Equal(GpuResourceReason.Busy,(await next.ReadAsync()).Reason);
            Assert.Equal(1,Volatile.Read(ref calls));
        }
        finally { release.Set(); }
        GpuAdapterMemoryObservation? accepted=null;
        var retirementWatchdog = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            accepted=await next.ReadAsync();if(accepted.Reason!=GpuResourceReason.Busy)break;await Task.Delay(10);
        } while (retirementWatchdog.Elapsed < TimeSpan.FromSeconds(15));
        Assert.Equal(GpuResourceReason.ApiUnavailable,accepted!.Reason);
        Assert.Equal(2,Volatile.Read(ref calls));
    }
}
