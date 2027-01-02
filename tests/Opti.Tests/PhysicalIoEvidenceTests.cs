using System.Buffers.Binary;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class PhysicalIoEvidenceTests
{
    private static byte[] Wire(params (uint Disk, long Offset, long Length)[] extents)
    {
        var b = new byte[8 + 24 * extents.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)extents.Length);
        b.AsSpan(4, 4).Fill(0xAB); // layout padding is not a semantic field
        for (int i = 0; i < extents.Length; i++)
        {
            var s = b.AsSpan(8 + 24 * i, 24);
            BinaryPrimitives.WriteUInt32LittleEndian(s, extents[i].Disk);
            s[4..8].Fill(0xCD);
            BinaryPrimitives.WriteInt64LittleEndian(s[8..], extents[i].Offset);
            BinaryPrimitives.WriteInt64LittleEndian(s[16..], extents[i].Length);
        }
        return b;
    }

    [Fact]
    public void VolumeExtentsDiskZeroMultipleAndOrderAreValidButNotComponentIdentity()
    {
        var a = PhysicalIoVolumeExtents.Parse(Wire((0, 0, 20), (3, 10, 4), (0, 20, 2)), true)!;
        var b = PhysicalIoVolumeExtents.Parse(Wire((0, 20, 2), (0, 0, 20), (3, 10, 4)), true)!;
        Assert.True(a.SameTopology(b));
        object owner = new(), volume = new(), generation = new();
        var bracket = new PhysicalIoExtentBracket(owner, volume, generation, a, 10, 100);
        var summary = bracket.Complete(owner, volume, generation, b, 11, 100)!;
        Assert.Equal(2, summary.OsVisibleDisks);
        Assert.Equal(3, summary.Extents);
        Assert.False(summary.NativeProviderQualified);
        Assert.False(summary.CanClaimPhysicalComponent);
        Assert.False(summary.CanAttributeProcessIo);
        Assert.Null(bracket.Complete(owner, volume, generation, b, 12, 100));
    }

    [Fact]
    public void VolumeParserRejectsPartialOversizedOverflowAndOverlap()
    {
        var bytes = Wire((0, 0, 20));
        Assert.Null(PhysicalIoVolumeExtents.Parse(bytes, false));
        Assert.Null(PhysicalIoVolumeExtents.Parse(bytes[..^1], true));
        Assert.Null(PhysicalIoVolumeExtents.Parse([.. bytes, 0], true));
        foreach (var bad in new[] { Wire(), Wire((uint.MaxValue, 0, 1)), Wire((1, -1, 1)),
            Wire((1, 0, 0)), Wire((1, 0, -1)), Wire((1, long.MaxValue, 1)),
            Wire((1, 0, 10), (1, 0, 10)), Wire((1, 0, 10), (1, 9, 1)),
            Wire(Enumerable.Range(0, 33).Select(i => ((uint)i, 0L, 1L)).ToArray()) })
            Assert.Null(PhysicalIoVolumeExtents.Parse(bad, true));
    }

    [Fact]
    public void TopologyOrExactOwnerGenerationTimingChangeConsumesBracket()
    {
        var a = PhysicalIoVolumeExtents.Parse(Wire((0, 0, 20)), true)!;
        var changed = PhysicalIoVolumeExtents.Parse(Wire((0, 0, 21)), true)!;
        object owner = new(), volume = new(), generation = new();
        foreach (var trial in new (object Owner, object Volume, object Generation, PhysicalIoVolumeExtents? After, long End, long Frequency)[]
        { (new(), volume, generation, a, 11, 100), (owner, new(), generation, a, 11, 100),
          (owner, volume, new(), a, 11, 100), (owner, volume, generation, changed, 11, 100),
          (owner, volume, generation, null, 11, 100), (owner, volume, generation, a, 9, 100),
          (owner, volume, generation, a, 211, 100), (owner, volume, generation, a, 11, 101) })
        {
            var b = new PhysicalIoExtentBracket(owner, volume, generation, a, 10, 100);
            Assert.Null(b.Complete(trial.Owner, trial.Volume, trial.Generation, trial.After, trial.End, trial.Frequency));
            Assert.Null(b.Complete(owner, volume, generation, a, 12, 100));
        }
    }

    private static PhysicalIoInstanceReading Row(string key, double? reads = 2, double? writes = 4,
        double? readMs = 7, double? writeMs = 13, double? queue = 0, bool valid = true)
        => new(key, reads, writes, readMs, writeMs, queue, valid);

    [Fact]
    public void InstanceRowsJoinExactKeyNotOrderAndKeepIdleLatencyUnknown()
    {
        object owner = new(), query = new();
        var first = new[] { Row("7 displayed volume"), Row("3 other") };
        var b = new PhysicalIoInstanceBracket(owner, query, first, 100, 100);
        var r = b.Complete(owner, query, [Row("3 other", reads: 0, readMs: 99),
            Row("7 displayed volume", writes: null, writeMs: 90)], 600, 100)!;
        Assert.Equal(2, r.ProviderInstances.Count);
        Assert.Equal(1, r.ProviderInstances[0].Ordinal);
        Assert.Equal(0d, r.ProviderInstances[0].ReadOpsPerSecond);
        Assert.Null(r.ProviderInstances[0].ActiveReadMilliseconds);
        Assert.Equal(13d, r.ProviderInstances[0].ActiveWriteMilliseconds);
        Assert.Equal(0d, r.ProviderInstances[0].AverageQueueLength);
        Assert.Equal(7d, r.ProviderInstances[1].ActiveReadMilliseconds);
        Assert.Null(r.ProviderInstances[1].ActiveWriteMilliseconds);
        Assert.False(r.NativeProviderQualified);
        Assert.False(r.CanMapToOsDisk);
        Assert.False(r.CanClaimPhysicalComponent);
        Assert.False(r.CanAttributeProcessIo);
        Assert.False(r.CanClaimStutterCause);
        Assert.Null(b.Complete(owner, query, first, 601, 100));
    }

    [Fact]
    public void UnknownNonfiniteNegativeCounterNeverBecomesMeasuredZero()
    {
        object owner = new(), query = new();
        var b = new PhysicalIoInstanceBracket(owner, query, [Row("local")], 1, 100);
        var r = Assert.Single(b.Complete(owner, query, [Row("local", reads: double.NaN, writes: 1,
            readMs: 5, writeMs: double.PositiveInfinity, queue: -1)], 10, 100)!.ProviderInstances);
        Assert.Null(r.ReadOpsPerSecond);
        Assert.Null(r.ActiveReadMilliseconds);
        Assert.Equal(1d, r.WriteOpsPerSecond);
        Assert.Null(r.ActiveWriteMilliseconds);
        Assert.Null(r.AverageQueueLength);
    }

    [Fact]
    public void InstanceSetAggregateDuplicateIndexedOrStatusChangeFailsClosed()
    {
        object owner = new(), query = new();
        var valid = new[] { Row("a"), Row("b") };
        foreach (var rows in new PhysicalIoInstanceReading[][] { [], [Row("_Total"), Row("b")],
            [Row("_TOTAL"), Row("b")], [Row("a"), Row("A")], [Row("a"), Row("a#1")],
            [Row("a"), Row("b", valid: false)], [Row("a"), Row("b\n")], [Row("a"), Row("B")],
            [Row("a"), Row("c")], [Row("a")], [Row("a"), Row("b"), Row("c")],
            Enumerable.Range(0, 33).Select(i => Row(i.ToString())).ToArray() })
        {
            Assert.Null(new PhysicalIoInstanceBracket(owner, query, valid, 1, 100).Complete(owner, query, rows, 10, 100));
            Assert.Null(new PhysicalIoInstanceBracket(owner, query, rows, 1, 100).Complete(owner, query, valid, 10, 100));
        }
    }

    [Fact]
    public void InstanceQueryOwnerClockMustRemainSameAndNoReplay()
    {
        object owner = new(), query = new(); var row = new[] { Row("a") };
        foreach (var trial in new (object Owner, object Query, long End, long Frequency)[]
        { (new(), query, 10, 100), (owner, new(), 10, 100), (owner, query, 0, 100),
          (owner, query, 1502, 100), (owner, query, 10, 99) })
        {
            var b = new PhysicalIoInstanceBracket(owner, query, row, 1, 100);
            Assert.Null(b.Complete(trial.Owner, trial.Query, row, trial.End, trial.Frequency));
            Assert.Null(b.Complete(owner, query, row, 10, 100));
        }
    }
}
