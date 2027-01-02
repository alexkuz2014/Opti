using System.Management;
using System.Runtime.Versioning;
using Opti.Core.Profile;
using Opti.Native;

namespace Opti.Analysis.Collectors;

/// <summary>One read-only local acquisition. The caller must bound the wait and retain worker ownership
/// through actual completion; Windows provider timeouts cannot guarantee interruptibility.</summary>
public static class WindowsHardwareBehaviorSnapshot
{
    internal const int MaximumCpuRows=8, MaximumDiskRows=16;
    private const string StorageNamespace=@"root\Microsoft\Windows\Storage";
    internal sealed record CpuInput(string? LocalId,long? Current,long? Maximum);
    internal sealed record DiskReliabilityInput(string? LocalId,long? Temperature,long? TemperatureLimit,long? Wear,
        ulong? ReadErrorsUncorrected=null,ulong? WriteErrorsUncorrected=null,
        ulong? ReadLatencyMax=null,ulong? WriteLatencyMax=null,ulong? FlushLatencyMax=null);
    internal sealed record DiskInput(string? LocalId,long? Media,long? Bus,long? Health,ushort[]? Operational,
        HardwareSnapshotCoverage RelationCoverage,IReadOnlyList<DiskReliabilityInput>? Related);

    [SupportedOSPlatform("windows")]
    public static HardwareBehaviorSnapshot Read(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var start=DateTimeOffset.UtcNow;
        var cpu=Try(()=>ReadCpus(token));
        token.ThrowIfCancellationRequested();
        var disk=Try(()=>ReadDisks(token));
        token.ThrowIfCancellationRequested();
        var memory=Try(()=>ProjectMemory(MemoryNative.ReadPerformance()));
        token.ThrowIfCancellationRequested();
        var power=Try(()=>
        {
            var status=PowerNative.GetStatus(out bool absent,out bool present);
            return ProjectPower(status.OnAc,status.Percent,absent,present);
        });
        token.ThrowIfCancellationRequested();
        var thermal=Try(()=>ReadAcpi(token));
        token.ThrowIfCancellationRequested();
        return new(start,DateTimeOffset.UtcNow,cpu.State,cpu.Data,disk.State,disk.Data,memory.State,memory.Data,
            power.State,power.Data,thermal.State,thermal.Data?.ReportedAcpiZoneC());
    }

    private static (HardwareSnapshotCoverage State,T? Data) Try<T>(Func<(HardwareSnapshotCoverage State,T? Data)> read) where T:class
    {
        try { return read(); }
        catch(OperationCanceledException) { throw; }
        catch(Exception) { return (HardwareSnapshotCoverage.Failed,null); }
    }
    private static bool ValidId(string? id)=>!string.IsNullOrWhiteSpace(id)&&id.Length<=256;
    private static bool Unique(IEnumerable<string?> ids)=>ids.All(ValidId)&&ids.Distinct(StringComparer.OrdinalIgnoreCase).Count()==ids.Count();
    private static int? Number(long? value,int min,int max)=>value is long n&&n>=min&&n<=max?(int)n:null;
    private static long? Bytes(long? value,long min,long max)=>value is long n&&n>=min&&n<=max?n:null;
    private static HardwareSnapshotCoverage Cover(int valid,int possible)=>valid==0?HardwareSnapshotCoverage.Unavailable:
        valid==possible?HardwareSnapshotCoverage.Available:HardwareSnapshotCoverage.Partial;

    internal static (HardwareSnapshotCoverage State,IReadOnlyList<HardwareCpuClock>? Data) ProjectCpu(IReadOnlyList<CpuInput> rows)
    {
        if(rows.Count>MaximumCpuRows)return(HardwareSnapshotCoverage.LimitReached,null);
        if(rows.Count==0)return(HardwareSnapshotCoverage.Unavailable,null);
        if(!Unique(rows.Select(r=>r.LocalId)))return(HardwareSnapshotCoverage.Failed,null);
        var projected=rows.Select((r,i)=>new HardwareCpuClock(i+1,Number(r.Current,1,100_000),Number(r.Maximum,1,100_000))).ToArray();
        // Current may exceed reported maximum; independent SMBIOS fields, no ratio or throttle inference.
        int valid=projected.Sum(r=>(r.ReportedCurrentMhz.HasValue?1:0)+(r.ReportedMaximumMhz.HasValue?1:0));
        return(Cover(valid,projected.Length*2),Array.AsReadOnly(projected));
    }

    // The documented CIM fields are UInt64. Preserve real zero and values above Int64;
    // reject an ambiguous max sentinel or any provider type not verified as UInt64.
    internal static ulong? NormalizeUncorrectedErrorCounter(object? value)=>value is ulong n&&n!=ulong.MaxValue?n:null;

    // MSFT_StorageReliabilityCounter defines these three fields as UInt64 milliseconds;
    // reject unsupported provider shapes and implausible durations, retain reported zero.
    internal static ulong? NormalizeLatencyMaximum(object? value)=>value is ulong n&&n<=HardwareDiskLatencyMaxima.MaximumAcceptedMilliseconds?n:null;

    internal static (HardwareSnapshotCoverage State,IReadOnlyList<HardwareDiskBehavior>? Data) ProjectDisk(IReadOnlyList<DiskInput> rows)
    {
        if(rows.Count>MaximumDiskRows)return(HardwareSnapshotCoverage.LimitReached,null);
        if(rows.Count==0)return(HardwareSnapshotCoverage.Unavailable,null);
        if(!Unique(rows.Select(r=>r.LocalId)))return(HardwareSnapshotCoverage.Failed,null);
        var result=new List<HardwareDiskBehavior>(rows.Count);
        foreach(var r in rows)
        {
            var media=r.Media switch {3=>DiskMediaType.Hdd,4=>DiskMediaType.Ssd,_=>DiskMediaType.Unknown};
            var bus=r.Bus switch {7=>HardwareDiskBus.Usb,10=>HardwareDiskBus.Sas,11=>HardwareDiskBus.Sata,15=>HardwareDiskBus.Virtual,17=>HardwareDiskBus.Nvme,_=>HardwareDiskBus.Unknown};
            HardwareDiskHealth? health=r.Health switch {0=>HardwareDiskHealth.Healthy,1=>HardwareDiskHealth.Warning,2=>HardwareDiskHealth.Unhealthy,_=>null};
            IReadOnlyList<HardwareDiskOperation>? operational=r.Operational is {Length:>0 and <=16} values?
                Array.AsReadOnly(values.Select(v=>v switch {2=>HardwareDiskOperation.Ok,3=>HardwareDiskOperation.Degraded,5=>HardwareDiskOperation.PredictiveFailure,
                    6=>HardwareDiskOperation.Error,7=>HardwareDiskOperation.NonRecoverableError,12=>HardwareDiskOperation.NoContact,
                    13=>HardwareDiskOperation.LostCommunication,0xD004=>HardwareDiskOperation.FailedMedia,_=>HardwareDiskOperation.Unknown}).ToArray()):null;
            var coverage=r.RelationCoverage is HardwareSnapshotCoverage.Available?HardwareSnapshotCoverage.Failed:r.RelationCoverage;
            int? temp=null,limit=null,wear=null;
            ulong? reads=null,writes=null,readMax=null,writeMax=null,flushMax=null; var errorCoverage=coverage; var latencyCoverage=coverage;
            // Exactly one result from the documented physical-disk association, with matching same local DeviceId.
            if(r.RelationCoverage==HardwareSnapshotCoverage.Available&&r.Related is [{ } related]&&ValidId(related.LocalId)&&
                string.Equals(r.LocalId,related.LocalId,StringComparison.OrdinalIgnoreCase))
            {
                temp=Number(related.Temperature,1,119);limit=Number(related.TemperatureLimit,1,119);wear=Number(related.Wear,0,byte.MaxValue);
                coverage=Cover((temp.HasValue?1:0)+(limit.HasValue?1:0)+(wear.HasValue?1:0),3);
                reads=NormalizeUncorrectedErrorCounter(related.ReadErrorsUncorrected);
                writes=NormalizeUncorrectedErrorCounter(related.WriteErrorsUncorrected);
                errorCoverage=Cover((reads.HasValue?1:0)+(writes.HasValue?1:0),2);
                readMax=NormalizeLatencyMaximum(related.ReadLatencyMax);
                writeMax=NormalizeLatencyMaximum(related.WriteLatencyMax);
                flushMax=NormalizeLatencyMaximum(related.FlushLatencyMax);
                latencyCoverage=Cover((readMax.HasValue?1:0)+(writeMax.HasValue?1:0)+(flushMax.HasValue?1:0),3);
            }
            result.Add(new(result.Count+1,media,bus,health,operational,coverage,temp,limit,wear,new(errorCoverage,reads,writes),new(latencyCoverage,readMax,writeMax,flushMax)));
        }
        int validRows=result.Count(r=>r.MediaType!=DiskMediaType.Unknown||r.Bus!=HardwareDiskBus.Unknown||r.Health is not null||
            r.OperationalStatus?.Any(x=>x!=HardwareDiskOperation.Unknown)==true||r.ReliabilityCoverage is HardwareSnapshotCoverage.Available or HardwareSnapshotCoverage.Partial||
            r.UncorrectedErrors?.Coverage is HardwareSnapshotCoverage.Available or HardwareSnapshotCoverage.Partial||
            r.LatencyMaxima?.Coverage is HardwareSnapshotCoverage.Available or HardwareSnapshotCoverage.Partial);
        bool full=result.All(r=>r.MediaType!=DiskMediaType.Unknown&&r.Bus!=HardwareDiskBus.Unknown&&r.Health is not null&&
            r.OperationalStatus is {Count:>0}&&r.OperationalStatus.All(x=>x!=HardwareDiskOperation.Unknown)&&r.ReliabilityCoverage==HardwareSnapshotCoverage.Available);
        return(validRows==0?HardwareSnapshotCoverage.Unavailable:full?HardwareSnapshotCoverage.Available:HardwareSnapshotCoverage.Partial,result.AsReadOnly());
    }

    internal static (HardwareSnapshotCoverage State,HardwareMemoryBehavior? Data) ProjectMemory(MemoryPerformanceReading? raw)
    {
        if(raw is not { } m)return(HardwareSnapshotCoverage.Unavailable,null);
        const long max=16L*1024*1024*1024*1024;
        var physical=Bytes(m.PhysicalTotalBytes,1,max);var available=physical is long p?Bytes(m.PhysicalAvailableBytes,0,p):null;
        var commitLimit=Bytes(m.CommitLimitBytes,1,max);var commit=commitLimit is long c?Bytes(m.CommitTotalBytes,0,c):null;
        int valid=new[]{physical,available,commit,commitLimit}.Count(x=>x.HasValue);
        return(Cover(valid,4),new(physical,available,commit,commitLimit));
    }
    internal static (HardwareSnapshotCoverage State,HardwarePowerBehavior? Data) ProjectPower(bool? ac,int? percent,bool absent,bool present)
    {
        bool? battery=absent==present?null:present;
        int? charge=battery==true&&percent is >=0 and <=100?percent:null;
        int possible=battery==false?2:3;
        return(Cover((ac.HasValue?1:0)+(battery.HasValue?1:0)+(charge.HasValue?1:0),possible),new(ac,battery,charge));
    }

    [SupportedOSPlatform("windows")]
    private static ManagementObjectSearcher Query(string scope,string text)=>new(new ManagementScope(scope),new ObjectQuery(text),
        new System.Management.EnumerationOptions{Timeout=TimeSpan.FromSeconds(4),ReturnImmediately=true});
    [SupportedOSPlatform("windows")]
    private static (HardwareSnapshotCoverage State,IReadOnlyList<HardwareCpuClock>? Data) ReadCpus(CancellationToken token)
    {
        using var search=Query(@"root\cimv2","SELECT DeviceID,CurrentClockSpeed,MaxClockSpeed FROM Win32_Processor");
        using var collection=search.Get();var rows=new List<CpuInput>();
        foreach(ManagementObject row in collection)
        {
            using(row){token.ThrowIfCancellationRequested();rows.Add(new(row.Str("DeviceID"),row.Long("CurrentClockSpeed"),row.Long("MaxClockSpeed")));}
            if(rows.Count>MaximumCpuRows)break;
        }
        return ProjectCpu(rows);
    }
    [SupportedOSPlatform("windows")]
    private static (HardwareSnapshotCoverage State,IReadOnlyList<HardwareDiskBehavior>? Data) ReadDisks(CancellationToken token)
    {
        using var search=Query(StorageNamespace,"SELECT DeviceId,MediaType,BusType,HealthStatus,OperationalStatus FROM MSFT_PhysicalDisk");
        using var collection=search.Get();var rows=new List<DiskInput>();
        foreach(ManagementObject row in collection)
        {
            using(row)
            {
                token.ThrowIfCancellationRequested();
                if(rows.Count==MaximumDiskRows)return(HardwareSnapshotCoverage.LimitReached,null);
                var id=row.Str("DeviceId");
                // Only an exact local provider association. No WQL interpolation of raw identifiers,
                // no model/prefix matching, separate global list, subprocess, or unbounded enumeration.
                var (state,related)=ValidId(id)?ReadRelation(row,token):(HardwareSnapshotCoverage.Failed,null);
                rows.Add(new(id,row.Long("MediaType"),row.Long("BusType"),row.Long("HealthStatus"),row["OperationalStatus"] as ushort[],state,related));
            }
        }
        return ProjectDisk(rows);
    }
    [SupportedOSPlatform("windows")]
    private static ulong? ReadUncorrectedErrorProperty(ManagementObject counter,string property)
    {
        try{return NormalizeUncorrectedErrorCounter(counter[property]);}
        catch(ManagementException){return null;}
        catch(ArgumentException){return null;}
        catch(System.Runtime.InteropServices.COMException){return null;}
    }
    [SupportedOSPlatform("windows")]
    private static ulong? ReadLatencyProperty(ManagementObject counter,string property)
    {
        try{return NormalizeLatencyMaximum(counter[property]);}
        catch(ManagementException){return null;}
        catch(ArgumentException){return null;}
        catch(InvalidOperationException){return null;}
        catch(NotSupportedException){return null;}
        catch(UnauthorizedAccessException){return null;}
        catch(System.Runtime.InteropServices.COMException){return null;}
    }
    [SupportedOSPlatform("windows")]
    private static (HardwareSnapshotCoverage State,IReadOnlyList<DiskReliabilityInput>? Data) ReadRelation(ManagementObject disk,CancellationToken token)
    {
        try
        {
            using var related=disk.GetRelated("MSFT_StorageReliabilityCounter","MSFT_PhysicalDiskToStorageReliabilityCounter",null,null,
                "StorageReliabilityCounter","PhysicalDisk",false,new System.Management.EnumerationOptions{Timeout=TimeSpan.FromSeconds(4),ReturnImmediately=true});
            var rows=new List<DiskReliabilityInput>();
            foreach(ManagementObject counter in related)
            {
                using(counter)
                {
                    token.ThrowIfCancellationRequested();
                    if(rows.Count==1)return(HardwareSnapshotCoverage.Failed,null); // ambiguous relation
                    rows.Add(new(counter.Str("DeviceId"),counter.Long("Temperature"),counter.Long("TemperatureMax"),counter.Long("Wear"),
                        ReadUncorrectedErrorProperty(counter,"ReadErrorsUncorrected"),ReadUncorrectedErrorProperty(counter,"WriteErrorsUncorrected"),
                        ReadLatencyProperty(counter,"ReadLatencyMax"),ReadLatencyProperty(counter,"WriteLatencyMax"),ReadLatencyProperty(counter,"FlushLatencyMax")));
                }
            }
            return(rows.Count==1?HardwareSnapshotCoverage.Available:HardwareSnapshotCoverage.Unavailable,rows.AsReadOnly());
        }
        catch(OperationCanceledException){throw;}
        catch(Exception){return(HardwareSnapshotCoverage.Failed,null);}
    }
    [SupportedOSPlatform("windows")]
    private static (HardwareSnapshotCoverage State,ThermalInfo? Data) ReadAcpi(CancellationToken token)
    {
        using var search=Query(@"root\WMI","SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
        using var collection=search.Get();var rows=new List<long?>();
        foreach(ManagementObject row in collection)
        {
            using(row){token.ThrowIfCancellationRequested();rows.Add(row.Long("CurrentTemperature"));}
            if(rows.Count>ThermalInfo.MaximumAcpiZoneRows)return(HardwareSnapshotCoverage.LimitReached,null);
        }
        var projected=ThermalInfo.FromAcpiDeciKelvin(rows);
        var covered=rows.Count(raw=>raw is >0 && raw.Value/10.0-273.15 is >0 and <120);
        return(Cover(covered,rows.Count),projected);
    }
}
