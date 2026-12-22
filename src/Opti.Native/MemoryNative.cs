using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Opti.Native;

/// <summary>System counters from a single read. Physical and commit counts are independent.</summary>
public readonly record struct MemoryPerformanceReading(
    long? PhysicalTotalBytes, long? PhysicalAvailableBytes, long? CommitTotalBytes, long? CommitLimitBytes);

public static class MemoryNative
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        public uint Size;
        public nuint CommitTotal, CommitLimit, CommitPeak;
        public nuint PhysicalTotal, PhysicalAvailable, SystemCache;
        public nuint KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetPerformanceInfo(out PerformanceInformation data, uint size);

    /// <summary>Read-only system totals. No process access or privilege changes.</summary>
    [SupportedOSPlatform("windows")]
    public static MemoryPerformanceReading? ReadPerformance() =>
        K32GetPerformanceInfo(out var data, (uint)Marshal.SizeOf<PerformanceInformation>())
            ? DecodePages(data.PageSize, data.PhysicalTotal, data.PhysicalAvailable, data.CommitTotal, data.CommitLimit)
            : null;

    internal static MemoryPerformanceReading? DecodePages(ulong pageSize, ulong physicalTotal, ulong physicalAvailable,
        ulong commitTotal, ulong commitLimit)
    {
        if (pageSize == 0 || pageSize > (ulong)long.MaxValue) return null;
        long? Bytes(ulong pages) => pages <= (ulong)long.MaxValue / pageSize ? (long)(pages * pageSize) : null;
        var physical = physicalTotal > 0 ? Bytes(physicalTotal) : null;
        var available = physical.HasValue && physicalAvailable <= physicalTotal ? Bytes(physicalAvailable) : null;
        var limit = commitLimit > 0 ? Bytes(commitLimit) : null;
        var committed = limit.HasValue && commitTotal <= commitLimit ? Bytes(commitTotal) : null;
        // SystemCache is not standby size. PhysicalAvailable already includes standby pages.
        return physical.HasValue || committed.HasValue
            ? new(physical, available, committed, committed.HasValue ? limit : null)
            : null;
    }
}
