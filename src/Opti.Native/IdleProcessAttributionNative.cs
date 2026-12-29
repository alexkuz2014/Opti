using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Opti.Native;

/// <summary>Separate bounded optional idle process-counter provider. One actual worker lease until cleanup;
/// caller must not run this alongside the separate known-cohort measurement on the same Brain attempt.</summary>
public static class IdleProcessAttributionNative
{
    private static int _busy;
    /// <summary>Observe actual worker cleanup, including a late native read after caller cancellation/timeout.
    /// A timeout/cancellation throws and never clears busy. Caller must prevent new idle admission while
    /// waiting and while a conflicting cohort/measurement owns the product operation.</summary>
    public static async Task WaitUntilIdleAsync(CancellationToken token)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(7));
        while(Volatile.Read(ref _busy)!=0)
            await Task.Delay(TimeSpan.FromMilliseconds(100),limit.Token).ConfigureAwait(false);
        limit.Token.ThrowIfCancellationRequested();
    }
    public static Task<IdleProcessAttributionEvidence> ReadWindowAsync(int osBuild,int osRevision,CancellationToken token=default)
    {
        if(token.IsCancellationRequested)return Task.FromResult(IdleProcessAttributionEvidence.Empty(WorkloadResourceState.Cancelled));
        if(!OperatingSystem.IsWindows()||RuntimeInformation.ProcessArchitecture!=Architecture.X64)return Task.FromResult(IdleProcessAttributionEvidence.Empty(WorkloadResourceState.Unavailable));
        var shared = ProcessResourceObservationLease.Shared.TryAcquire();
        if (shared is null) return Task.FromResult(IdleProcessAttributionEvidence.Empty(WorkloadResourceState.Busy));
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        { shared.Dispose(); return Task.FromResult(IdleProcessAttributionEvidence.Empty(WorkloadResourceState.Busy)); }
        try
        {
        return Task.Run(async()=>
        {
            try
            {
                if(!OperatingSystem.IsWindows())return IdleProcessAttributionEvidence.Empty(WorkloadResourceState.Unavailable);
                return await IdleProcessAttributionCollector.ReadAsync(ProcessMemoryNative.CreateIdleProcessSource(osBuild,osRevision),TimeProvider.System,(duration,ct)=>Task.Delay(duration,ct),token).ConfigureAwait(false);
            }
            catch(Exception ex)when(WorkloadResourceCollector.SourceError(ex)){return IdleProcessAttributionEvidence.Empty(WorkloadResourceState.Unavailable);}
            finally { Volatile.Write(ref _busy, 0); shared.Dispose(); }
        });
        }
        catch { Volatile.Write(ref _busy, 0); shared.Dispose(); throw; }
    }
}

// Reuse existing reviewed Toolhelp, read-only handle, creation-time, CPU/IO and EX/EX2 implementation.
// This separate path queries one bounded executable path using the *same held handle* only. No path opens,
// command line, contents, module inspection, signer lookup, network, process write or reopen.
public static partial class ProcessMemoryNative
{
    [SupportedOSPlatform("windows")]
    internal static IIdleProcessSource CreateIdleProcessSource(int osBuild,int osRevision)=>new IdleSource(Environment.OSVersion.Version.Build==osBuild&&SupportsPrivateWorkingSet(osBuild,osRevision));

    [SupportedOSPlatform("windows")]
    private sealed class IdleSource(bool allowEx2):IIdleProcessSource
    {
        private readonly string _windows=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        private readonly string _programFiles=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        private readonly string _programFilesX86=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        private readonly string? _userTemp=LocalTempRoot();
        private static string? LocalTempRoot()=>Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is {Length:>0} local?local.TrimEnd('\\')+"\\Temp":null;
        public IdleProcessEnumeration Enumerate(long beforeEnumerationFileTime,Func<bool> stop)
        {
            if(stop())return new(false,false,true,beforeEnumerationFileTime,[]);
            using var snapshot=CreateToolhelp32Snapshot(SnapshotProcesses,0);
            if(snapshot.IsInvalid)return new(false,false,false,beforeEnumerationFileTime,[]);
            var entry=new ProcessEntry{Size=(uint)Marshal.SizeOf<ProcessEntry>(),ExeFile=""};
            if(!Process32FirstW(snapshot,ref entry))return new(false,false,false,beforeEnumerationFileTime,[]);
            var candidates=new List<IdleProcessCandidate>();bool complete=true,limited=false;int visited=0;
            while(true)
            {
                if(visited++>=IdleProcessAttributionCollector.MaximumSnapshotEntries||stop()){limited=true;break;}
                if(entry.ProcessId>0&&entry.ProcessId<=int.MaxValue)candidates.Add(new((int)entry.ProcessId,IdleProcessImageHints.SafeBasename(entry.ExeFile)));
                else if(entry.ProcessId!=0)complete=false;
                if(!Process32NextW(snapshot,ref entry)){if(Marshal.GetLastWin32Error()!=NoMoreFiles)complete=false;break;}
            }
            return new(true,complete&&!limited,limited,beforeEnumerationFileTime,Array.AsReadOnly(candidates.ToArray()));
        }
        public int? ReadLogicalProcessorCount()
        {
            uint count=GetActiveProcessorCount(ushort.MaxValue);
            return count is >0 and <=IdleProcessAttributionCollector.MaximumLogicalProcessors?(int)count:null;
        }
        public IdleProcessOpened Open(int pid)
        {
            var handle=OpenProcess(QueryLimited|Synchronize,false,pid);
            if(!handle.IsInvalid)return new(new IdleHandle(handle,pid,allowEx2,_windows,_programFiles,_programFilesX86,_userTemp),WorkloadPairOutcome.Paired);
            int error=Marshal.GetLastWin32Error();handle.Dispose();return new(null,error==5?WorkloadPairOutcome.AccessDenied:WorkloadPairOutcome.Unavailable);
        }
    }
    [SupportedOSPlatform("windows")]
    private sealed class IdleHandle(SafeProcessHandle handle,int pid,bool allowEx2,string windows,string programFiles,string programFilesX86,string? userTemp):IIdleProcessReadHandle
    {
        public WorkloadIdentity ReadIdentity()
        {
            if(handle.IsInvalid||handle.IsClosed)return new(null,WorkloadPairOutcome.Unavailable);
            uint wait=WaitForSingleObject(handle,0);
            if(wait!=WaitTimeout)return new(null,wait==0?WorkloadPairOutcome.Exited:WorkloadPairOutcome.Unavailable);
            if(GetProcessId(handle)!=pid)return new(null,WorkloadPairOutcome.LifetimeChangedOrNew);
            if(!GetProcessTimes(handle,out long born,out _,out _,out _)||born<=0)return new(null,WorkloadPairOutcome.Unavailable);
            wait=WaitForSingleObject(handle,0);
            return wait==WaitTimeout?new(new(pid,born),WorkloadPairOutcome.Paired):new(null,wait==0?WorkloadPairOutcome.Exited:WorkloadPairOutcome.Unavailable);
        }
        public IdleProcessImageHint? ReadImageHint()
        {
            var path=new StringBuilder(4096);uint length=(uint)path.Capacity;
            if(!QueryFullProcessImageNameForIdleW(handle,0,path,ref length)||length==0||length>=(uint)path.Capacity)return null;
            // No path persists in the handle, source record, projection, log or report.
            var text=path.ToString();
            return text.Length==(int)length?IdleProcessImageHints.FromPath(text,windows,programFiles,programFilesX86,userTemp):null;
        }
        public WorkloadCounters ReadCounters()
        {
            WorkloadCpuTimes? cpu=GetProcessTimes(handle,out _,out _,out long kernel,out long user)&&kernel>=0&&user>=0?new(kernel,user):null;
            var raw=new NativeIoCounters{ReadTransferCount=ulong.MaxValue,WriteTransferCount=ulong.MaxValue,OtherTransferCount=ulong.MaxValue};
            static ulong? Known(ulong value)=>value==ulong.MaxValue?null:value;
            WorkloadIo? io=GetProcessIoCounters(handle,ref raw)?new(Known(raw.ReadTransferCount),Known(raw.WriteTransferCount),null):null;
            return new(cpu,io,ReadCountersOnHandle(handle,allowEx2));
        }
        public void Dispose()=>handle.Dispose();
    }
    // Query only through the already-held read handle. No trust/installation claim from path text.
    [DllImport("kernel32.dll",EntryPoint="QueryFullProcessImageNameW",ExactSpelling=true,CharSet=CharSet.Unicode,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameForIdleW(SafeProcessHandle process,uint flags,StringBuilder name,ref uint length);
}
