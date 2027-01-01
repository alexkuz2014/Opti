using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Opti.Native;

/// <summary>System counters from a single read. Physical and commit counts are independent.</summary>
public readonly record struct MemoryPerformanceReading(
    long? PhysicalTotalBytes, long? PhysicalAvailableBytes, long? CommitTotalBytes, long? CommitLimitBytes)
{
    public long? CommitPeakBytes { get; init; }
    public long? SystemCacheBytes { get; init; }
    public long? KernelPagedBytes { get; init; }
    public long? KernelNonpagedBytes { get; init; }
}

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
            ? DecodePages(data.PageSize, data.PhysicalTotal, data.PhysicalAvailable, data.CommitTotal, data.CommitLimit,
                data.CommitPeak, data.SystemCache, data.KernelPaged, data.KernelNonpaged)
            : null;

    internal static MemoryPerformanceReading? DecodePages(ulong pageSize, ulong physicalTotal, ulong physicalAvailable,
        ulong commitTotal, ulong commitLimit, ulong? commitPeak = null, ulong? systemCache = null,
        ulong? kernelPaged = null, ulong? kernelNonpaged = null)
    {
        if (pageSize == 0 || pageSize > (ulong)long.MaxValue) return null;
        long? Bytes(ulong pages) => pages <= (ulong)long.MaxValue / pageSize ? (long)(pages * pageSize) : null;
        var physical = physicalTotal > 0 ? Bytes(physicalTotal) : null;
        var available = physical.HasValue && physicalAvailable <= physicalTotal ? Bytes(physicalAvailable) : null;
        var limit = commitLimit > 0 ? Bytes(commitLimit) : null;
        var committed = limit.HasValue && commitTotal <= commitLimit ? Bytes(commitTotal) : null;
        // PERFORMANCE_INFORMATION: commit peak is since last reboot; it may exceed the current
        // soft limit. SystemCache includes standby + system working set, so it overlaps
        // PhysicalAvailable. Do not add these fields or treat the cache/pools as reclaimable.
        // https://learn.microsoft.com/windows/win32/api/psapi/ns-psapi-performance_information
        const long max = 16L * 1024 * 1024 * 1024 * 1024;
        long? Optional(ulong? pages) => pages is ulong n && Bytes(n) is long bytes && bytes <= max ? bytes : null;
        var peak = Optional(commitPeak);
        var cache = Optional(systemCache);
        var nonpaged = Optional(kernelNonpaged);
        return physical.HasValue || committed.HasValue
            ? new(physical, available, committed, committed.HasValue ? limit : null)
            {
                CommitPeakBytes = committed.HasValue && peak >= committed ? peak : null,
                SystemCacheBytes = physical.HasValue && cache <= physical ? cache : null,
                KernelPagedBytes = Optional(kernelPaged),
                KernelNonpagedBytes = physical.HasValue && nonpaged <= physical ? nonpaged : null,
            }
            : null;
    }
}
