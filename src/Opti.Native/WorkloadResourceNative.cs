using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Opti.Native;

/// <summary>Optional consented Brain follow-up provider. No startup or ordinary monitoring invocation,
/// user setting changes, persistent service, or native work on non-Windows; one short read-only sampling lease.</summary>
public static class WorkloadResourceNative
{
    private static int _busy;

    public static Task<WorkloadResourceEvidence> ReadWindowAsync(int osBuild, int osRevision, CancellationToken token = default)
    {
        if (token.IsCancellationRequested)
            return Task.FromResult(WorkloadResourceEvidence.Empty(WorkloadResourceState.Cancelled));
        if (!OperatingSystem.IsWindows())
            return Task.FromResult(WorkloadResourceEvidence.Empty(WorkloadResourceState.Unavailable));
        var shared = ProcessResourceObservationLease.Shared.TryAcquire();
        if (shared is null) return Task.FromResult(WorkloadResourceEvidence.Empty(WorkloadResourceState.Busy));
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        { shared.Dispose(); return Task.FromResult(WorkloadResourceEvidence.Empty(WorkloadResourceState.Busy)); }
        try
        {
        return Task.Run(async () =>
        {
            try
            {
                if (!OperatingSystem.IsWindows()) return WorkloadResourceEvidence.Empty(WorkloadResourceState.Unavailable);
                return await WorkloadResourceCollector.ReadAsync(ProcessMemoryNative.CreateWorkloadSource(osBuild, osRevision),
                    TimeProvider.System, (duration, ct) => Task.Delay(duration, ct), token).ConfigureAwait(false);
            }
            catch (Exception ex) when (WorkloadResourceCollector.SourceError(ex))
            { return WorkloadResourceEvidence.Empty(WorkloadResourceState.Unavailable); }
            finally { Volatile.Write(ref _busy, 0); shared.Dispose(); }
        });
        }
        catch { Volatile.Write(ref _busy, 0); shared.Dispose(); throw; }
    }
}

// Shares the already reviewed Toolhelp, read-only handle, EX/EX2 sentinel and ABI implementation.
// No additional process inspection rights or new registry, module, title, path or command line reads.
public static partial class ProcessMemoryNative
{
    [SupportedOSPlatform("windows")]
    internal static IWorkloadResourceSource CreateWorkloadSource(int osBuild, int osRevision) =>
        new WorkloadSource(Environment.OSVersion.Version.Build == osBuild && SupportsPrivateWorkingSet(osBuild, osRevision));

    [SupportedOSPlatform("windows")]
    private sealed class WorkloadSource(bool allowEx2) : IWorkloadResourceSource
    {
        public WorkloadEnumeration Enumerate(long beforeEnumerationFileTime, Func<bool> stop)
        {
            WorkloadEnumeration Failed() => new(false, false, false, beforeEnumerationFileTime, []);
            if (stop()) return new(false, false, true, beforeEnumerationFileTime, []);
            using var snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
            if (snapshot.IsInvalid) return Failed();
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>(), ExeFile = "" };
            if (!Process32FirstW(snapshot, ref entry)) return Failed();
            var seen = new HashSet<int>();
            var duplicated = new HashSet<int>();
            var candidates = new List<WorkloadCandidate>();
            bool complete = true, limited = false;
            int visited = 0;
            while (true)
            {
                if (visited++ >= WorkloadResourceCollector.MaximumSnapshotEntries || stop()) { limited = true; break; }
                if (entry.ProcessId > 0 && entry.ProcessId <= int.MaxValue)
                {
                    int pid = (int)entry.ProcessId;
                    if (!seen.Add(pid)) duplicated.Add(pid);
                    var name = entry.ExeFile;
                    if (string.IsNullOrWhiteSpace(name) || name.Length > 260 || name.Any(char.IsControl) ||
                        name.Contains('/') || name.Contains('\\')) complete = false;
                    else if (WorkloadResourceCollector.ClassifyBasename(name) is { } kind)
                        candidates.Add(new(pid, kind));
                }
                else if (entry.ProcessId != 0) complete = false;
                // The raw entry and basename are never returned or retained as diagnostic data.
                if (!Process32NextW(snapshot, ref entry))
                {
                    if (Marshal.GetLastWin32Error() != NoMoreFiles) complete = false;
                    break;
                }
            }
            return new(true, complete && !limited && duplicated.Count == 0, limited, beforeEnumerationFileTime,
                Array.AsReadOnly(candidates.Select(c => c with { Ambiguous = duplicated.Contains(c.Pid) }).ToArray()));
        }

        public int? ReadLogicalProcessorCount()
        {
            // ALL_PROCESSOR_GROUPS, not the current process's affinity/job restriction. The denominator
            // describes logical CPU time capacity, not cycles, core performance or utilization frequency.
            uint active = GetActiveProcessorCount(ushort.MaxValue);
            return active is > 0 and <= WorkloadResourceCollector.MaximumLogicalProcessors ? (int)active : null;
        }

        public WorkloadOpened Open(int pid)
        {
            var handle = OpenProcess(QueryLimited | Synchronize, false, pid);
            if (!handle.IsInvalid) return new(new WorkloadHandle(handle, pid, allowEx2), WorkloadPairOutcome.Paired);
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            return new(null, error == 5 ? WorkloadPairOutcome.AccessDenied : WorkloadPairOutcome.Unavailable);
        }
    }

    [SupportedOSPlatform("windows")]
    private sealed class WorkloadHandle(SafeProcessHandle handle, int pid, bool allowEx2) : IWorkloadResourceHandle
    {
        public WorkloadIdentity ReadIdentity()
        {
            if (handle.IsInvalid) return new(null, WorkloadPairOutcome.Unavailable);
            uint wait = WaitForSingleObject(handle, 0);
            if (wait != WaitTimeout)
                return new(null, wait == 0 ? WorkloadPairOutcome.Exited : WorkloadPairOutcome.Unavailable);
            if (GetProcessId(handle) != pid) return new(null, WorkloadPairOutcome.LifetimeChangedOrNew);
            if (!GetProcessTimes(handle, out long born, out _, out _, out _) || born <= 0)
                return new(null, WorkloadPairOutcome.Unavailable);
            wait = WaitForSingleObject(handle, 0);
            return wait == WaitTimeout ? new(new(pid, born), WorkloadPairOutcome.Paired) :
                new(null, wait == 0 ? WorkloadPairOutcome.Exited : WorkloadPairOutcome.Unavailable);
        }

        public WorkloadResourceClass? ReadClass()
        {
            // Recheck the bounded basename while the same held process handle is proven live before and
            // after this separate lookup. Never store the arbitrary name or query MainModule/title/path.
            using var process = Process.GetProcessById(pid);
            var name = process.ProcessName;
            return name is { Length: > 0 and <= 16 }
                ? WorkloadResourceCollector.ClassifyBasename(name + ".exe") : null;
        }

        public WorkloadCounters ReadCounters()
        {
            WorkloadCpuTimes? cpu = GetProcessTimes(handle, out _, out _, out long kernel, out long user)
                && kernel >= 0 && user >= 0 ? new(kernel, user) : null;
            var raw = new NativeIoCounters { ReadTransferCount = ulong.MaxValue, WriteTransferCount = ulong.MaxValue, OtherTransferCount = ulong.MaxValue };
            static ulong? Known(ulong value) => value == ulong.MaxValue ? null : value;
            WorkloadIo? io = GetProcessIoCounters(handle, ref raw)
                ? new(Known(raw.ReadTransferCount), Known(raw.WriteTransferCount), Known(raw.OtherTransferCount)) : null;
            return new(cpu, io, ReadCountersOnHandle(handle, allowEx2));
        }
        public void Dispose() => handle.Dispose();
    }

    // https://learn.microsoft.com/windows/win32/api/winnt/ns-winnt-io_counters
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeIoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount,
            ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    // https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-getprocessiocounters
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(SafeProcessHandle process, ref NativeIoCounters counters);

    // https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-getactiveprocessorcount
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint GetActiveProcessorCount(ushort groupNumber);
}
