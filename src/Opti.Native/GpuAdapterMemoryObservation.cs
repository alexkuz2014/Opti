namespace Opti.Native;

public enum GpuResourceAvailability { Available, Partial, Unavailable, Unknown, Failed }
public enum GpuResourceReason { None, PlatformUnavailable, ApiUnavailable, Busy, BudgetElapsed, EnumerationFailed,
    TopologyChanged, BoundsExceeded, NoCompatibleHardware, IncompleteAdapterEnumeration, SegmentQueriesUnavailable }
public enum GpuResourceVendor { Unknown, Amd, Nvidia, Intel, Other }

/// <summary>Adapter-wide accounting from DXCore; neither a target process's VRAM nor a memory budget.</summary>
public sealed record GpuMemorySegmentReading
{
    internal GpuMemorySegmentReading(GpuResourceAvailability availability, long? committed = null, long? resident = null)
        => (Availability, CommittedBytes, ResidentBytes) = (availability, committed, resident);
    public GpuResourceAvailability Availability { get; }
    public long? CommittedBytes { get; }
    public long? ResidentBytes { get; }
}

/// <summary>Ordinals local to this one observation. The vendor/integrated fields describe the *logical*
/// adapter; neither an index nor vendor is the active game/renderer, Task Manager GPU number, or stable ID.</summary>
// These are capacity properties of the same logical adapter, not memory allowances for any process.
// A null field is unconfirmed; a successful zero is preserved (including dedicated system memory).
public sealed record GpuMemoryCapacityReading(long? DedicatedAdapterBytes, long? DedicatedSystemBytes, long? SharedSystemLimitBytes);

public sealed record GpuAdapterMemoryRow(int LogicalOrdinal, int PhysicalOrdinal, GpuResourceVendor LogicalVendor,
    bool? LogicalIntegrated, GpuMemorySegmentReading Dedicated, GpuMemorySegmentReading Shared)
{
    // Only attached for one physical adapter under the held logical adapter. Never divide linked capacity.
    public GpuMemoryCapacityReading? Capacity { get; init; }
}

/// <summary>Coverage is limited to the DXCore D3D12 graphics-compatible adapter list (not all installed GPUs).
/// Physical count is known only for the hardware logical adapters whose count was successfully read.
/// Unresolved logical includes the subset of confirmed hardware with unreadable identity/count.</summary>
public sealed record GpuAdapterMemoryCoverage(int EnumeratedLogical, int ConfirmedHardwareLogical, int ExcludedSoftwareLogical,
    int UnresolvedLogical, int EnumeratedPhysical, int ValidDedicated, int ValidShared);

public sealed class GpuAdapterMemoryObservation
{
    internal GpuAdapterMemoryObservation(GpuResourceAvailability availability, GpuResourceReason reason,
        DateTimeOffset? capturedAtUtc, GpuAdapterMemoryCoverage? coverage, IReadOnlyList<GpuAdapterMemoryRow> rows)
        => (Availability, Reason, CapturedAtUtc, Coverage, Rows) = (availability, reason, capturedAtUtc, coverage, Array.AsReadOnly(rows.ToArray()));
    public GpuResourceAvailability Availability { get; }
    public GpuResourceReason Reason { get; }
    public DateTimeOffset? CapturedAtUtc { get; }
    public GpuAdapterMemoryCoverage? Coverage { get; }
    public IReadOnlyList<GpuAdapterMemoryRow> Rows { get; }
    public bool HasTargetAssociation => false;
    public bool HasNativeFrameEvidence => false;
    // There is no verified time-series/denominator for GPU engine occupancy in this source.
    public GpuResourceAvailability GpuUtilizationAvailability => GpuResourceAvailability.Unavailable;
    public double? GpuUtilizationPercent => null;
    public static GpuAdapterMemoryObservation Unavailable(GpuResourceReason reason) => new(GpuResourceAvailability.Unavailable, reason, null, null, []);
    public static GpuAdapterMemoryObservation Unknown(GpuResourceReason reason) => new(GpuResourceAvailability.Unknown, reason, null, null, []);
    public static GpuAdapterMemoryObservation Failed() => new(GpuResourceAvailability.Failed, GpuResourceReason.EnumerationFailed, null, null, []);
}

internal readonly record struct GpuResourceValue<T>(GpuResourceAvailability Availability, T? Value) where T : struct
{
    public bool HasValue => Availability == GpuResourceAvailability.Available && Value.HasValue;
    public static GpuResourceValue<T> Valid(T value) => new(GpuResourceAvailability.Available, value);
    public static GpuResourceValue<T> Missing(GpuResourceAvailability availability) => new(availability, null);
}

// Closed read-only adapter boundary. The lifetime key stays in the acquisition scope only.
internal interface IGpuMemoryAdapter : IDisposable
{
    bool IsCurrent { get; }
    GpuResourceValue<bool> ReadIsHardware();
    GpuResourceValue<ulong> ReadLifetimeKey();
    GpuResourceValue<uint> ReadPhysicalCount();
    GpuResourceValue<GpuResourceVendor> ReadVendor();
    GpuResourceValue<bool> ReadIsIntegrated();
    GpuMemorySegmentReading ReadSegment(uint physicalIndex, bool shared);
    GpuMemoryCapacityReading? ReadCapacity() => null;
}
internal interface IGpuMemorySession : IDisposable
{
    bool IsCurrent { get; }
    uint LogicalCount { get; }
    IGpuMemoryAdapter? Open(uint index);
}

internal sealed class GpuMemoryTopologyChanged : Exception { }
internal sealed class GpuMemoryBudgetElapsed : Exception { }

/// <summary>Single bounded adapter-wide snapshot, no fabricated fallback or aggregation of unrelated adapters.</summary>
internal static class GpuAdapterMemoryCollector
{
    internal const int MaximumLogical = 8, MaximumPhysical = 16, MaximumPhysicalPerLogical = 8;
    internal const ulong MaximumMemoryBytes = 16UL * 1024 * 1024 * 1024 * 1024; // reject impossible/unwritten values, not capacity estimates
    internal static GpuMemorySegmentReading DecodeMemory(GpuResourceAvailability status, ulong committed, ulong resident)
    {
        if (status != GpuResourceAvailability.Available) return new(status is GpuResourceAvailability.Partial ? GpuResourceAvailability.Unknown : status);
        if (committed > MaximumMemoryBytes || resident > MaximumMemoryBytes) return new(GpuResourceAvailability.Unknown);
        // Independent source values; no presumed relation to each other, capacity, per-process budget or effect.
        return new(GpuResourceAvailability.Available, (long)committed, (long)resident);
    }

    internal static long? DecodeCapacity(GpuResourceValue<ulong> source) =>
        source.HasValue && source.Value is <= MaximumMemoryBytes ? (long)source.Value.Value : null;

    private static GpuMemoryCapacityReading? NormalizeCapacity(GpuMemoryCapacityReading? capacity)
    {
        if (capacity is null) return null;
        static long? Valid(long? bytes) => bytes is >= 0 and <= (long)MaximumMemoryBytes ? bytes : null;
        return new(Valid(capacity.DedicatedAdapterBytes), Valid(capacity.DedicatedSystemBytes), Valid(capacity.SharedSystemLimitBytes));
    }

    private static GpuMemorySegmentReading Normalize(GpuMemorySegmentReading? segment)
    {
        if (segment is null || !Enum.IsDefined(segment.Availability) || segment.Availability == GpuResourceAvailability.Partial)
            return new(GpuResourceAvailability.Unknown);
        if (segment.Availability != GpuResourceAvailability.Available) return new(segment.Availability);
        return segment.CommittedBytes is long committed && segment.ResidentBytes is long resident && committed >= 0 && resident >= 0
            ? DecodeMemory(GpuResourceAvailability.Available, (ulong)committed, (ulong)resident) : new(GpuResourceAvailability.Unknown);
    }

    internal static GpuAdapterMemoryObservation Collect(IGpuMemorySession session, Action checkBudget, Func<DateTimeOffset> utcNow)
    {
        try
        {
            void Check(IGpuMemoryAdapter? adapter = null)
            {
                checkBudget();
                if (!session.IsCurrent || adapter is not null && !adapter.IsCurrent) throw new GpuMemoryTopologyChanged();
                checkBudget();
            }
            Check();
            var logical = session.LogicalCount;
            Check();
            if (logical > MaximumLogical) return GpuAdapterMemoryObservation.Unknown(GpuResourceReason.BoundsExceeded);
            var hardware = 0; var software = 0; var unresolved = 0;
            var rows = new List<GpuAdapterMemoryRow>(MaximumPhysical);
            var seen = new HashSet<ulong>();
            for (uint i = 0; i < logical; i++)
            {
                Check();
                using var adapter = session.Open(i);
                Check(adapter);
                if (adapter is null) { unresolved++; continue; }
                var isHardware = adapter.ReadIsHardware(); Check(adapter);
                if (!isHardware.HasValue) { unresolved++; continue; }
                if (isHardware.Value == false) { software++; continue; }
                hardware++;
                var key = adapter.ReadLifetimeKey(); Check(adapter);
                if (!key.HasValue || key.Value == 0) { unresolved++; continue; }
                if (!seen.Add(key.Value!.Value)) return GpuAdapterMemoryObservation.Unknown(GpuResourceReason.TopologyChanged);
                var count = adapter.ReadPhysicalCount(); Check(adapter);
                if (!count.HasValue || count.Value == 0) { unresolved++; continue; }
                if (count.Value > MaximumPhysicalPerLogical || count.Value > MaximumPhysical - rows.Count)
                    return GpuAdapterMemoryObservation.Unknown(GpuResourceReason.BoundsExceeded);
                var vendor = adapter.ReadVendor(); Check(adapter);
                var integrated = adapter.ReadIsIntegrated(); Check(adapter);
                for (uint physical = 0; physical < count.Value; physical++)
                {
                    var dedicated = Normalize(adapter.ReadSegment(physical, shared: false)); Check(adapter);
                    var shared = Normalize(adapter.ReadSegment(physical, shared: true)); Check(adapter);
                    var capacity = count.Value == 1 ? NormalizeCapacity(adapter.ReadCapacity()) : null;
                    Check(adapter);
                    rows.Add(new((int)i + 1, (int)physical + 1,
                        vendor.HasValue && Enum.IsDefined(vendor.Value!.Value) ? vendor.Value.Value : GpuResourceVendor.Unknown,
                        integrated.HasValue ? integrated.Value : null, dedicated, shared) { Capacity = capacity });
                }
            }
            Check();
            var validDedicated = rows.Count(r => r.Dedicated.Availability == GpuResourceAvailability.Available);
            var validShared = rows.Count(r => r.Shared.Availability == GpuResourceAvailability.Available);
            var coverage = new GpuAdapterMemoryCoverage((int)logical, hardware, software, unresolved, rows.Count, validDedicated, validShared);
            var valid = validDedicated + validShared;
            GpuResourceAvailability availability;
            GpuResourceReason reason;
            if (valid > 0)
            {
                availability = unresolved == 0 && valid == rows.Count * 2 ? GpuResourceAvailability.Available : GpuResourceAvailability.Partial;
                reason = availability == GpuResourceAvailability.Available ? GpuResourceReason.None : unresolved > 0
                    ? GpuResourceReason.IncompleteAdapterEnumeration : GpuResourceReason.SegmentQueriesUnavailable;
            }
            else if (hardware == 0 && unresolved == 0)
                (availability, reason) = (GpuResourceAvailability.Unavailable, GpuResourceReason.NoCompatibleHardware);
            else if (unresolved > 0)
                (availability, reason) = (GpuResourceAvailability.Unknown, GpuResourceReason.IncompleteAdapterEnumeration);
            else
            {
                var states = rows.SelectMany(r => new[] { r.Dedicated.Availability, r.Shared.Availability }).ToArray();
                availability = states.Contains(GpuResourceAvailability.Failed) ? GpuResourceAvailability.Failed :
                    states.Contains(GpuResourceAvailability.Unknown) ? GpuResourceAvailability.Unknown : GpuResourceAvailability.Unavailable;
                reason = GpuResourceReason.SegmentQueriesUnavailable;
            }
            return new(availability, reason, utcNow().ToUniversalTime(), coverage, rows);
        }
        catch (GpuMemoryTopologyChanged) { return GpuAdapterMemoryObservation.Unknown(GpuResourceReason.TopologyChanged); }
        catch (GpuMemoryBudgetElapsed) { return GpuAdapterMemoryObservation.Unknown(GpuResourceReason.BudgetElapsed); }
    }
}
