using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace Opti.Native;

[Flags]
public enum CpuSetFlags : byte
{
    None = 0, Parked = 1, Allocated = 2, AllocatedToTarget = 4, Realtime = 8,
}

/// <summary>Индексы логического процессора, ядра и NUMA-узла относятся к его группе.</summary>
public sealed record CpuSetEntry(uint Id, ushort Group, byte LogicalIndex, byte CoreIndex, byte NumaNode,
    byte EfficiencyClass, CpuSetFlags Flags)
{
    // Не используем занятые, припаркованные, realtime или неизвестные наборы. Права на резервацию
    // не выводим из расположения ядра и не меняем её, даже если набор принадлежит приложению.
    public bool CanSelect => Flags == CpuSetFlags.None;

    // Group-relative index from Windows, not a physical CCD, cache size or V-Cache label.
    public byte LastLevelCacheIndex { get; init; }
}

public sealed record CpuSetClass(byte EfficiencyClass, int LogicalProcessors, int Cores, int AvailableLogicalProcessors);
public sealed record CpuSetCacheDomain(byte Index, int LogicalProcessors, int Cores, int AvailableLogicalProcessors);
public sealed record CpuSetGroup(ushort Group, int LogicalProcessors, int Cores, ImmutableArray<CpuSetClass> Classes)
{
    public ImmutableArray<CpuSetCacheDomain> CacheDomains { get; init; } = [];
}

public sealed class CpuSetTopology
{
    public ImmutableArray<CpuSetEntry> Entries { get; }
    public ImmutableArray<CpuSetGroup> Groups { get; }
    public int LogicalProcessors => Entries.Length;
    public int Cores => Groups.Sum(g => g.Cores);

    internal CpuSetTopology(ImmutableArray<CpuSetEntry> entries)
    {
        Entries = entries;
        Groups = entries.GroupBy(e => e.Group).Select(g => new CpuSetGroup(g.Key, g.Count(),
            g.Select(e => e.CoreIndex).Distinct().Count(),
            g.GroupBy(e => e.EfficiencyClass).OrderBy(cls => cls.Key)
                .Select(cls => new CpuSetClass(cls.Key, cls.Count(), cls.Select(e => e.CoreIndex).Distinct().Count(),
                    cls.Count(e => e.CanSelect))).ToImmutableArray())
            {
                CacheDomains = g.GroupBy(e => e.LastLevelCacheIndex).OrderBy(cache => cache.Key)
                    .Select(cache => new CpuSetCacheDomain(cache.Key, cache.Count(),
                        cache.Select(e => e.CoreIndex).Distinct().Count(), cache.Count(e => e.CanSelect)))
                    .ToImmutableArray()
            }).ToImmutableArray();
    }
}

/// <summary>
/// Read-only Windows CPU Set topology. No affinity, reservations, or process defaults are changed.
/// https://learn.microsoft.com/windows/win32/api/winnt/ns-winnt-system_cpu_set_information
/// </summary>
public static class CpuSetTopologyNative
{
    private const int HeaderSize = 8, SetRecordSize = 32, MaxBytes = 1 << 20, MaxGroups = 64;
    private const int InsufficientBuffer = 122;
    private const uint CpuSetInformation = 0;

    /// <summary>Unknown/inconsistent readings are null, not a zero-core CPU or a guessed efficiency class.</summary>
    public static CpuSetTopology? Read()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10) || !Environment.Is64BitProcess) return null;
        try
        {
            var counts = ActiveCounts();
            if (counts is null || GetSystemCpuSetInformation(null, 0, out uint wanted, IntPtr.Zero, 0) ||
                Marshal.GetLastPInvokeError() != InsufficientBuffer || wanted is < SetRecordSize or > MaxBytes)
                return null;

            byte[] data = new byte[wanted];
            if (!GetSystemCpuSetInformation(data, wanted, out uint written, IntPtr.Zero, 0) || written > wanted)
                return null;
            var after = ActiveCounts();
            return after is not null && counts.AsSpan().SequenceEqual(after)
                ? Decode(data.AsSpan(0, (int)written), counts) : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static uint[]? ActiveCounts()
    {
        ushort groups = GetActiveProcessorGroupCount();
        if (groups is 0 or > MaxGroups) return null;
        var counts = new uint[groups];
        for (ushort group = 0; group < groups; ++group)
        {
            uint count = GetActiveProcessorCount(group);
            if (count is 0 or > 64) return null;
            counts[group] = count;
        }
        return GetActiveProcessorGroupCount() == groups ? counts : null;
    }

    /// <summary>Decode the versioned Windows ABI and check coverage against independent active processor counts.</summary>
    public static CpuSetTopology? Decode(ReadOnlySpan<byte> data, ReadOnlySpan<uint> activePerGroup)
    {
        if (data.Length is < SetRecordSize or > MaxBytes || activePerGroup.Length is 0 or > MaxGroups) return null;
        foreach (uint count in activePerGroup)
            if (count is 0 or > 64) return null;

        var remaining = activePerGroup.ToArray();
        var ids = new HashSet<uint>();
        var logical = new HashSet<(ushort, byte)>();
        var cores = new Dictionary<(ushort, byte), (byte EfficiencyClass, byte NumaNode, byte LastLevelCacheIndex)>();
        var entries = new List<CpuSetEntry>();
        while (!data.IsEmpty)
        {
            if (data.Length < HeaderSize) return null;
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data);
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            if (size < HeaderSize || size > (uint)data.Length) return null;
            if (type == CpuSetInformation)
            {
                if (size < SetRecordSize) return null;
                uint id = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
                ushort group = BinaryPrimitives.ReadUInt16LittleEndian(data[12..]);
                byte index = data[14], core = data[15], cache = data[16], node = data[17], cls = data[18];
                if (group >= remaining.Length || index >= 64 || remaining[group] == 0 ||
                    !ids.Add(id) || !logical.Add((group, index))) return null;

                // SMT siblings report one shared group-relative cache index. Reject contradictions.
                var identity = (cls, node, cache);
                if (cores.TryGetValue((group, core), out var prior) && prior != identity) return null;
                cores[(group, core)] = identity;
                --remaining[group];
                entries.Add(new(id, group, index, core, node, cls, (CpuSetFlags)data[19])
                    { LastLevelCacheIndex = cache });
            }
            data = data[(int)size..];
        }

        return remaining.All(n => n == 0)
            ? new CpuSetTopology(entries.OrderBy(e => e.Group).ThenBy(e => e.LogicalIndex).ToImmutableArray())
            : null;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemCpuSetInformation([Out] byte[]? information, uint length,
        out uint returnedLength, IntPtr process, uint flags);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern ushort GetActiveProcessorGroupCount();
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetActiveProcessorCount(ushort group);
}
