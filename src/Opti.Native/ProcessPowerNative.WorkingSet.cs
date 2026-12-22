using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Opti.Native;

public static partial class ProcessPowerNative
{
    private const uint SetWorkingSetQuota = 0x0100;

    // Read-only previews never request quota access. Only the exact, still eligible target gets it.
    public static IWorkingSetTrimTarget? OpenWorkingSetTrim(BackgroundFocusProcess expected, bool write)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || !expected.IsValid ||
            !IsBackgroundWindow(expected.Window, expected.ProcessId) || !CandidatePids().Contains(expected.ProcessId))
            return null;
        using var self = OpenFocusProcess(QueryLimited, false, Environment.ProcessId);
        if (!TryReadOwner(self, out var owner)) return null;
        using var query = OpenFocusProcess(QueryLimited | Synchronize, false, expected.ProcessId);
        if (!Eligible(query, owner, expected)) return null;
        var handle = OpenFocusProcess(QueryLimited | Synchronize | (write ? SetWorkingSetQuota : 0), false,
            expected.ProcessId);
        try
        {
            if (!Eligible(handle, owner, expected)) return null;
            var target = new CheckedWorkingSetTarget(handle, owner, expected, write);
            handle = null!;
            return target;
        }
        finally { handle?.Dispose(); }
    }

    private static bool Eligible(SafeProcessHandle handle, BackgroundFocusOwner owner, BackgroundFocusProcess identity) =>
        Inspect(handle, owner, identity.Window) == identity && IsBackgroundWindow(identity.Window, identity.ProcessId) &&
        ReadEfficiency(handle) == BackgroundEfficiency.SystemManaged;

    private sealed class CheckedWorkingSetTarget(SafeProcessHandle handle, BackgroundFocusOwner owner,
        BackgroundFocusProcess identity, bool write) : IWorkingSetTrimTarget
    {
        public BackgroundFocusProcess Identity { get; } = identity;
        private bool _attempted;
        public long? ReadWorkingSetBytes()
        {
            if (!Eligible(handle, owner, Identity)) return null;
            uint size = (uint)Marshal.SizeOf<WorkingSetCounters>();
            var counters = new WorkingSetCounters { Bytes = size };
            if (!GetWorkingSetCounters(handle, ref counters, size) || counters.WorkingSetSize > long.MaxValue ||
                !Eligible(handle, owner, Identity)) return null;
            return (long)counters.WorkingSetSize;
        }

        public WorkingSetRequestOutcome RequestTrim()
        {
            if (!write || _attempted || !Eligible(handle, owner, Identity))
                return WorkingSetRequestOutcome.Refused;
            _attempted = true;
            return EmptyTargetWorkingSet(handle) ? WorkingSetRequestOutcome.Accepted : WorkingSetRequestOutcome.Unconfirmed;
        }

        public void Dispose() => handle.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WorkingSetCounters
    {
        public uint Bytes, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage;
    }

    [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo", SetLastError = true)]
    private static extern bool GetWorkingSetCounters(SafeProcessHandle process, ref WorkingSetCounters counters, uint bytes);

    [DllImport("kernel32.dll", EntryPoint = "K32EmptyWorkingSet", SetLastError = true)]
    private static extern bool EmptyTargetWorkingSet(SafeProcessHandle process);
}
