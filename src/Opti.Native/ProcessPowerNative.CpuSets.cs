using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Opti.Native;

public enum CheckedProcessCpuSetState { Unavailable, Eligible, Ineligible, Exited }

public readonly record struct CheckedProcessCpuSetRead(CheckedProcessCpuSetState State,
    BackgroundEfficiency Efficiency = BackgroundEfficiency.Unknown, bool IsBackground = false,
    ulong? ProcessMask = null, ulong? SystemMask = null, ImmutableArray<uint> Defaults = default);

public interface ICheckedProcessCpuSetTarget : IDisposable
{
    CheckedProcessCpuSetRead Read();
    bool TrySetDefaults(ImmutableArray<uint> defaults, CpuSetTopology? reviewedTopology = null);
}

public static partial class ProcessPowerNative
{
    private const uint SetLimitedCpuSetInformation = 0x2000;
    private const int CpuSetBufferTooSmall = 122;
    private const uint MaxProcessCpuSetIds = 4096;

    // CPU Sets are soft process defaults. They do not reserve CPUs, override explicit thread
    // selections, or modify hard affinity. Native entry reads:
    // https://learn.microsoft.com/windows/win32/procthread/cpu-sets
    // https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-getprocessdefaultcpusets
    // https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-setprocessdefaultcpusets
    public static ICheckedProcessCpuSetTarget? OpenBackgroundCpuSets(BackgroundFocusProcess expected, bool forWrite)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || !Environment.Is64BitProcess ||
            !expected.IsValid || !IsBackgroundWindow(expected.Window, expected.ProcessId) ||
            !CandidatePids().Contains(expected.ProcessId)) return null;
        using var self = OpenFocusProcess(QueryLimited, false, Environment.ProcessId);
        if (!TryReadOwner(self, out var owner)) return null;
        var query = OpenFocusProcess(QueryLimited | Synchronize, false, expected.ProcessId);
        try
        {
            if (Inspect(query, owner, expected.Window) != expected ||
                !IsBackgroundWindow(expected.Window, expected.ProcessId)) return null;
            if (!forWrite)
            {
                var target = new CheckedCpuSetTarget(query, owner, expected, false);
                query = null!;
                return target;
            }

            // Never open a write-capable handle if the original process policy is unreadable or explicit.
            var before = ReadCpuSetState(query, owner, expected);
            if (!MayApplyCpuSets(before)) return null;
            var write = OpenFocusProcess(QueryLimited | Synchronize | SetLimitedCpuSetInformation, false, expected.ProcessId);
            try
            {
                if (!MayApplyCpuSets(ReadCpuSetState(write, owner, expected))) return null;
                var target = new CheckedCpuSetTarget(write, owner, expected, true);
                write = null!;
                return target;
            }
            finally { write?.Dispose(); }
        }
        finally { query?.Dispose(); }
    }

    private static bool MayApplyCpuSets(CheckedProcessCpuSetRead reading) =>
        reading is { State: CheckedProcessCpuSetState.Eligible, IsBackground: true,
            Efficiency: BackgroundEfficiency.SystemManaged, ProcessMask: > 0, SystemMask: > 0 } &&
        reading.ProcessMask == reading.SystemMask && !reading.Defaults.IsDefault && reading.Defaults.IsEmpty;

    private static CheckedProcessCpuSetRead ReadCpuSetState(SafeProcessHandle handle, BackgroundFocusOwner owner,
        BackgroundFocusProcess identity)
    {
        if (Lifecycle(handle) is not { } live) return default;
        if (!live) return new(CheckedProcessCpuSetState.Exited);
        if (Inspect(handle, owner, identity.Window) != identity) return new(CheckedProcessCpuSetState.Ineligible);

        var efficiency = ReadEfficiency(handle);
        bool hasMask = GetCpuSetAffinityMask(handle, out nuint targetMask, out nuint systemMask);
        var defaults = ReadCpuSetDefaults(handle);
        bool background = IsBackgroundWindow(identity.Window, identity.ProcessId);
        if (Lifecycle(handle) is not { } stillLive) return default;
        return stillLive
            ? new(CheckedProcessCpuSetState.Eligible, efficiency, background,
                hasMask ? (ulong)targetMask : null, hasMask ? (ulong)systemMask : null, defaults)
            : new(CheckedProcessCpuSetState.Exited);
    }

    private static ImmutableArray<uint> ReadCpuSetDefaults(SafeProcessHandle handle)
    {
        if (GetProcessDefaultCpuSets(handle, null, 0, out uint required))
            return required == 0 ? [] : default;
        if (Marshal.GetLastPInvokeError() != CpuSetBufferTooSmall || required is 0 or > MaxProcessCpuSetIds)
            return default;
        uint[] values = new uint[required];
        return GetProcessDefaultCpuSets(handle, values, required, out uint written) && written == required &&
            values.Distinct().Count() == values.Length ? values.ToImmutableArray() : default;
    }

    private sealed class CheckedCpuSetTarget(SafeProcessHandle handle, BackgroundFocusOwner owner,
        BackgroundFocusProcess identity, bool canWrite) : ICheckedProcessCpuSetTarget
    {
        private bool _applyAttempted, _restoreAttempted;
        private ImmutableArray<uint> _accepted;

        public CheckedProcessCpuSetRead Read() => ReadCpuSetState(handle, owner, identity);

        public bool TrySetDefaults(ImmutableArray<uint> defaults, CpuSetTopology? reviewedTopology = null)
        {
            if (!canWrite || defaults.IsDefault || defaults.Length > 64) return false;
            if (defaults.IsEmpty)
            {
                if (_accepted.IsDefaultOrEmpty || _restoreAttempted) return false;
                var current = Read();
                if (current.State != CheckedProcessCpuSetState.Eligible || current.Defaults.IsDefault ||
                    !current.Defaults.Order().SequenceEqual(_accepted)) return false;
                _restoreAttempted = true;
                return SetProcessDefaultCpuSets(handle, null, 0);
            }

            if (_applyAttempted || reviewedTopology is null || CpuSetTopologyNative.Read() is not { } topology)
                return false;
            var wanted = defaults.Order().ToImmutableArray();
            // Same existing final read, now bound to the exact review rather than just matching IDs.
            // This catches observed drift during writer setup; neither read nor setter is a native CAS.
            if (!MatchesReviewedCpuSetTopology(topology, reviewedTopology, wanted)) return false;
            var entries = topology.Entries;

            ulong activeMask = 0;
            foreach (var e in entries) activeMask |= 1UL << e.LogicalIndex;
            var before = Read();
            if (!MayApplyCpuSets(before) || before.SystemMask != activeMask) return false;

            _applyAttempted = true;
            if (!SetProcessDefaultCpuSets(handle, wanted.ToArray(), (uint)wanted.Length)) return false;
            _accepted = wanted;
            return true;
        }

        public void Dispose() => handle.Dispose();
    }

    // Pure final-writer predicate shared with portable fixtures; no implicit read or write.
    internal static bool MatchesReviewedCpuSetTopology(CpuSetTopology? current, CpuSetTopology? reviewed,
        ImmutableArray<uint> wanted)
    {
        if (current is null || reviewed is null || wanted.IsDefaultOrEmpty || wanted.Length > 64 ||
            current.Groups.Length != 1 || current.Groups[0].Classes.Length < 2 ||
            !current.Entries.SequenceEqual(reviewed.Entries)) return false;
        var entries = current.Entries;
        return entries.GroupBy(e => e.EfficiencyClass).Any(group =>
            group.All(e => e.CanSelect) && group.Select(e => e.CoreIndex).Distinct().Count() >= 2 &&
            entries.Any(e => e.EfficiencyClass != group.Key && e.CanSelect) &&
            group.Select(e => e.Id).Order().SequenceEqual(wanted));
    }

    [DllImport("kernel32.dll", EntryPoint = "GetProcessAffinityMask", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetCpuSetAffinityMask(SafeProcessHandle process, out nuint processMask, out nuint systemMask);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetProcessDefaultCpuSets(SafeProcessHandle process, [Out] uint[]? ids,
        uint capacity, out uint required);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetProcessDefaultCpuSets(SafeProcessHandle process, [In] uint[]? ids, uint count);
}
