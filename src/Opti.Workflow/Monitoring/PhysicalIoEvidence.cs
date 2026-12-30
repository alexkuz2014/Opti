using System.Buffers.Binary;

namespace Opti.Workflow.Monitoring;

// Source-only qualification contract. Not wired to the Windows monitoring provider.
// A DISK_EXTENT identifies an OS-visible disk, not a physical storage component.
internal readonly record struct PhysicalIoExtent(uint DiskNumber, long Offset, long Length);

internal sealed class PhysicalIoVolumeExtents
{
    internal const int MaximumExtents = 32;
    private readonly PhysicalIoExtent[] _extents;
    private PhysicalIoVolumeExtents(PhysicalIoExtent[] extents) => _extents = extents;
    internal int OsDiskCount => _extents.Select(e => e.DiskNumber).Distinct().Count();
    internal int ExtentCount => _extents.Length;

    // Expected x64 SDK layout; actual native ABI remains unqualified. Never consume a partial
    // ERROR_MORE_DATA reply. The caller passes only actual bytes returned and explicit success.
    internal static PhysicalIoVolumeExtents? Parse(ReadOnlySpan<byte> returned, bool successful)
    {
        const int header = 8, stride = 24;
        if (!successful || returned.Length < header) return null;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(returned);
        if (count is 0 or > MaximumExtents || returned.Length != header + stride * (int)count) return null;
        var extents = new PhysicalIoExtent[(int)count];
        for (int i = 0; i < extents.Length; i++)
        {
            var bytes = returned.Slice(header + stride * i, stride);
            uint disk = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            long offset = BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]);
            long length = BinaryPrimitives.ReadInt64LittleEndian(bytes[16..]);
            if (disk == uint.MaxValue || offset < 0 || length <= 0 || offset > long.MaxValue - length) return null;
            extents[i] = new(disk, offset, length);
        }
        extents = extents.OrderBy(e => e.DiskNumber).ThenBy(e => e.Offset).ThenBy(e => e.Length).ToArray();
        for (int i = 1; i < extents.Length; i++)
        {
            var a = extents[i - 1]; var b = extents[i];
            if (a.DiskNumber == b.DiskNumber && a.Offset + a.Length > b.Offset) return null;
        }
        return new(extents);
    }

    internal bool SameTopology(PhysicalIoVolumeExtents other) => _extents.SequenceEqual(other._extents);
}

// The object tokens represent exact held lifetime/generation in a future qualified adapter,
// not a disk number, path, serial or caller-reacquired handle. This pure comparison cannot
// establish native custody; even equal topology at two points cannot rule out ABA between them.
internal sealed class PhysicalIoExtentBracket
{
    private readonly object _owner, _volumeLifetime, _generation;
    private readonly PhysicalIoVolumeExtents _before;
    private readonly long _started, _frequency;
    private bool _spent;

    internal PhysicalIoExtentBracket(object owner, object volumeLifetime, object generation,
        PhysicalIoVolumeExtents before, long started, long frequency)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        _volumeLifetime = volumeLifetime ?? throw new ArgumentNullException(nameof(volumeLifetime));
        _generation = generation ?? throw new ArgumentNullException(nameof(generation));
        _before = before ?? throw new ArgumentNullException(nameof(before));
        _started = started; _frequency = frequency;
    }

    internal PhysicalIoExtentSummary? Complete(object owner, object volumeLifetime, object generation,
        PhysicalIoVolumeExtents? after, long ended, long frequency)
    {
        // Single caller-owned sequential contract: consume before validating, no replay.
        if (_spent) return null;
        _spent = true;
        if (!ReferenceEquals(_owner, owner) || !ReferenceEquals(_volumeLifetime, volumeLifetime) ||
            !ReferenceEquals(_generation, generation) || after is null || !_before.SameTopology(after) ||
            !PhysicalIoTime.Bounded(_started, ended, _frequency, frequency, 2)) return null;
        return new(after.OsDiskCount, after.ExtentCount);
    }
}

internal sealed record PhysicalIoExtentSummary(int OsVisibleDisks, int Extents)
{
    internal bool NativeProviderQualified => false;
    internal bool CanClaimPhysicalComponent => false;
    internal bool CanAttributeProcessIo => false;
}

internal static class PhysicalIoTime
{
    internal static bool Bounded(long started, long ended, long originalFrequency, long frequency, int seconds)
        => originalFrequency > 0 && originalFrequency == frequency && ended > started &&
            ((decimal)ended - started) <= (decimal)frequency * seconds;
}

// All six fields come from the SAME provider instance/collection, never from independent
// aggregated counters. Invalid/missing fields are null (not zero); CStatus qualification is
// the responsibility of a future native adapter. Provider keys remain local and unexported.
internal sealed record PhysicalIoInstanceReading(string InstanceKey, double? ReadOpsPerSecond,
    double? WriteOpsPerSecond, double? AverageReadMilliseconds, double? AverageWriteMilliseconds,
    double? AverageQueueLength, bool StatusQualified);

internal sealed record PhysicalIoAnonymousReading(int Ordinal, double? ReadOpsPerSecond,
    double? WriteOpsPerSecond, double? ActiveReadMilliseconds, double? ActiveWriteMilliseconds,
    double? AverageQueueLength);

internal sealed record PhysicalIoInstanceSummary(IReadOnlyList<PhysicalIoAnonymousReading> ProviderInstances)
{
    internal bool NativeProviderQualified => false;
    internal bool CanMapToOsDisk => false;
    internal bool CanClaimPhysicalComponent => false;
    internal bool CanAttributeProcessIo => false;
    internal bool CanClaimStutterCause => false;
}

// One disposable comparison for two consecutive complete collections in the same existing
// query. No actual query, scheduler or global counter enabling. Two collections qualify
// the interval contract, not native provenance. Keys are not parsed as drive numbers.
internal sealed class PhysicalIoInstanceBracket
{
    internal const int MaximumInstances = 32;
    private readonly object _owner, _queryGeneration;
    private readonly string[]? _firstKeys;
    private readonly long _started, _frequency;
    private bool _spent;

    internal PhysicalIoInstanceBracket(object owner, object queryGeneration,
        IReadOnlyList<PhysicalIoInstanceReading> first, long started, long frequency)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        _queryGeneration = queryGeneration ?? throw new ArgumentNullException(nameof(queryGeneration));
        _firstKeys = QualifiedKeys(first);
        _started = started; _frequency = frequency;
    }

    internal PhysicalIoInstanceSummary? Complete(object owner, object queryGeneration,
        IReadOnlyList<PhysicalIoInstanceReading> second, long ended, long frequency)
    {
        if (_spent) return null;
        _spent = true;
        if (!ReferenceEquals(_owner, owner) || !ReferenceEquals(_queryGeneration, queryGeneration) ||
            _firstKeys is null || !PhysicalIoTime.Bounded(_started, ended, _frequency, frequency, 15)) return null;
        var keys = QualifiedKeys(second);
        if (keys is null || !_firstKeys.SequenceEqual(keys, StringComparer.Ordinal)) return null;
        var rows = second.OrderBy(r => r.InstanceKey, StringComparer.Ordinal).Select((r, i) =>
        {
            double? ro = Valid(r.ReadOpsPerSecond), wo = Valid(r.WriteOpsPerSecond);
            return new PhysicalIoAnonymousReading(i + 1, ro, wo,
                ro > 0 ? Valid(r.AverageReadMilliseconds) : null,
                wo > 0 ? Valid(r.AverageWriteMilliseconds) : null, Valid(r.AverageQueueLength));
        }).ToArray();
        return new(Array.AsReadOnly(rows));
    }

    private static double? Valid(double? value) => value is double d && double.IsFinite(d) && d >= 0 ? d : null;

    private static string[]? QualifiedKeys(IReadOnlyList<PhysicalIoInstanceReading> rows)
    {
        if (rows is null || rows.Count is 0 or > MaximumInstances) return null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (row is null || !row.StatusQualified || string.IsNullOrWhiteSpace(row.InstanceKey) ||
                row.InstanceKey.Length > 256 || row.InstanceKey.Any(char.IsControl) ||
                row.InstanceKey != row.InstanceKey.Trim() || row.InstanceKey.Equals("_Total", StringComparison.OrdinalIgnoreCase) ||
                // An indexed duplicate display key is not a verified disk identity.
                row.InstanceKey.Contains('#') || !seen.Add(row.InstanceKey)) return null;
        }
        return seen.OrderBy(k => k, StringComparer.Ordinal).ToArray();
    }
}
