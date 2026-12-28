using System.Buffers.Binary;
using System.Text;
using Opti.Workflow.Adaptive.EcoQos;

namespace Opti.Tests;

public sealed class WindowsJournalCustodyReviewTests
{
    private static readonly WindowsJournalFileIdentity Root = new(7, new(1, 2));
    private static readonly WindowsJournalFileIdentity Parent = new(7, new(3, 4));
    private static readonly WindowsJournalFileIdentity File1 = new(7, new(5, 6));
    private static readonly WindowsJournalFileIdentity File2 = new(7, new(5, 7));
    private static WindowsJournalRootObservation RootFacts => new(Root, Root, Parent, Parent, WindowsJournalRootFacts.Required);
    private static WindowsJournalLeaf Key1 => new(WindowsJournalLeafKind.Record, 1, EcoQosJournalPhase.Intent);
    private const string Name1 = "lease-01-intent.bin";
    private const string Name2 = "lease-01-applied.bin";

    // Deliberate independent layout: WDK / MS-FSCC fixed fields, not using parser offsets.
    private static byte[] Row(string name, WindowsJournalFileId id, uint attrs = 0x20, long length = 189, bool packed = false)
    {
        byte[] utf16 = Encoding.Unicode.GetBytes(name);
        int exact = 88 + utf16.Length;
        byte[] buffer = new byte[packed ? (exact + 7) & ~7 : exact];
        using var s = new MemoryStream(buffer);
        using var w = new BinaryWriter(s);
        w.Write(0u); w.Write(0u); // next, index
        w.Write(11L); w.Write(12L); w.Write(13L); w.Write(14L); // time fields
        w.Write(length); w.Write(length == 0 ? 0L : 4096L);
        w.Write(attrs); w.Write((uint)utf16.Length); w.Write(0u); w.Write(0u); // EA, reparse tag
        w.Write(id.Low); w.Write(id.High); w.Write(utf16);
        return buffer;
    }

    private static WindowsJournalDirectoryPage End() => new(unchecked((int)0x80000006), []);
    private static WindowsJournalDirectoryPage[] Pages(params byte[][] rows) =>
        [.. rows.Select(row => new WindowsJournalDirectoryPage(0, row)), End()];
    private static WindowsJournalReadObservation ReadRecord(EcoQosJournalRecord record, WindowsJournalFileIdentity file, byte[]? bytes = null)
    {
        var before = new WindowsJournalHandleObservation(file, Root, 0x20, 0, 1, false, false, 189, 11, 13, 14,
            WindowsJournalLeafFacts.Required);
        return new(new(WindowsJournalLeafKind.Record, record.Slot, record.Phase), before, before,
            bytes ?? EcoQosJournalCodec.Encode(record));
    }
    private static EcoQosJournalRecord IntentRecord() => new(1, EcoQosLeaseJournalTests.Intent(), EcoQosJournalPhase.Intent);
    private static void AssertUnsafe(WindowsJournalReviewResult review)
    {
        Assert.Equal(WindowsJournalReviewStatus.UnsafeOrIncomplete, review.Status);
        Assert.Null(review.CanonicalRecordCount);
        Assert.False(review.CanPublish);
    }

    [Fact]
    public void EmptyAndExactCanonicalInventoriesNeverBecomeDurableOrGrantWriteAuthority()
    {
        var empty = WindowsJournalCustodyReview.Review(RootFacts, Pages(), Pages(), []);
        Assert.Equal(WindowsJournalReviewStatus.CanonicalInventoryOnlyDurabilityUnverified, empty.Status);
        Assert.Equal(0, empty.CanonicalRecordCount);
        Assert.False(empty.CanPublish);

        var rows = Pages(Row(".", Root.FileId, 0x10, 0), Row("..", default, 0x10, 0), Row(Name1, File1.FileId));
        var review = WindowsJournalCustodyReview.Review(RootFacts, rows, rows, [ReadRecord(IntentRecord(), File1)]);
        Assert.Equal(WindowsJournalReviewStatus.CanonicalInventoryOnlyDurabilityUnverified, review.Status);
        Assert.Equal(1, review.CanonicalRecordCount);
        Assert.False(review.CanPublish);
        Assert.Null(WindowsJournalCustodyReview.CreateProductionDirectory());
        Assert.False(EcoQosTrialAvailability.ProductAvailable);
    }

    [Fact]
    public void DirectoryPagesUseExactExtentAndIgnoreOnlyActualAlignmentPadding()
    {
        var first = Row(Name1, File1.FileId, packed: true);
        BinaryPrimitives.WriteUInt32LittleEndian(first, (uint)first.Length);
        first[^1] = 0xEE; // ignored padding, not the name
        var second = Row(Name2, File2.FileId);
        byte[] packed = [.. first, .. second];
        var parsed = Assert.IsType<Dictionary<WindowsJournalLeaf, WindowsJournalDirectoryEntry>>(
            WindowsJournalDirectoryAbi.ReadInventory(Pages(packed)));
        Assert.Equal(2, parsed.Count);
        Assert.Equal(File1.FileId, parsed[Key1].FileId);

        var record = IntentRecord();
        var result = WindowsJournalCustodyReview.Review(RootFacts, Pages(packed), Pages(second, Row(Name1, File1.FileId)),
            [ReadRecord(record, File1), ReadRecord(record with { Phase = EcoQosJournalPhase.Applied }, File2)]);
        Assert.Equal(2, result.CanonicalRecordCount); // scan page boundaries/order may differ
        Assert.False(result.CanPublish);
    }

    [Theory]
    [InlineData("LEASE-01-intent.bin")]
    [InlineData("lease-1-intent.bin")]
    [InlineData("lease-09-intent.bin")]
    [InlineData("lease-01-other.bin")]
    [InlineData("lease-01-intent.bin.pending")]
    [InlineData("lease-01-intent.bin ")]
    [InlineData("lease-01-intent.bin:extra")]
    [InlineData("foreign.bin")]
    [InlineData("lease-01-intent.bin\0")]
    [InlineData("lease-01-intent.bin/")]
    public void UnknownNoncanonicalAndStagingNamesRejectedNotSilentlySkipped(string name)
    {
        var rows = Pages(Row(name, File1.FileId));
        Assert.Null(WindowsJournalDirectoryAbi.ReadInventory(rows));
        AssertUnsafe(WindowsJournalCustodyReview.Review(RootFacts, rows, rows, []));
    }

    [Theory]
    [InlineData(0u)] // unsupported/unknown
    [InlineData(0x10u)] // directory at record name
    [InlineData(0x420u)] // reparse
    [InlineData(0x1020u)] // offline
    [InlineData(0x120u)] // temporary
    [InlineData(0x220u)] // sparse
    [InlineData(0x820u)] // compressed
    [InlineData(0x40000020u)] // unknown bit
    public void UnapprovedRecordAttributesRejected(uint attrs) =>
        Assert.Null(WindowsJournalDirectoryAbi.ReadInventory(Pages(Row(Name1, File1.FileId, attrs))));

    [Theory]
    [InlineData("odd-name-bytes")]
    [InlineData("oversized-name")]
    [InlineData("zero-name")]
    [InlineData("truncated")]
    [InlineData("excess-tail")]
    [InlineData("unaligned-next")]
    [InlineData("out-of-page-next")]
    [InlineData("empty-success")]
    [InlineData("reparse-tag")]
    [InlineData("extended-attributes")]
    [InlineData("negative-length")]
    [InlineData("wrong-length")]
    [InlineData("zero-id")]
    [InlineData("duplicate-id")]
    [InlineData("duplicate-leaf")]
    [InlineData("missing-end")]
    [InlineData("error-end")]
    [InlineData("end-data")]
    [InlineData("partial-status")]
    public void BoundedExactDirectoryParserRefusesPartialMalformedAndDuplicateResults(string fault)
    {
        byte[] row = Row(Name1, File1.FileId);
        var pages = Pages(row);
        void Set(uint n, int offset) => BinaryPrimitives.WriteUInt32LittleEndian(row.AsSpan(offset), n);
        switch (fault)
        {
            case "odd-name-bytes": Set(3, 60); break;
            case "oversized-name": Set(uint.MaxValue, 60); break;
            case "zero-name": Set(0, 60); break;
            case "truncated": pages = Pages(row[..^1]); break;
            case "excess-tail": pages = Pages([.. row, .. new byte[16]]); break;
            case "unaligned-next": Set(101, 0); break;
            case "out-of-page-next": Set(512, 0); break;
            case "empty-success": pages = Pages(Array.Empty<byte>()); break;
            case "reparse-tag": Set(0xA000000Cu, 68); break;
            case "extended-attributes": Set(8, 64); break;
            case "negative-length": BinaryPrimitives.WriteInt64LittleEndian(row.AsSpan(40), -1); break;
            case "wrong-length": BinaryPrimitives.WriteInt64LittleEndian(row.AsSpan(40), 190); break;
            case "zero-id": row.AsSpan(72, 16).Clear(); break;
            case "duplicate-id": pages = Pages(row, Row(Name2, File1.FileId)); break;
            case "duplicate-leaf": pages = Pages(row, Row(Name1, File2.FileId)); break;
            case "missing-end": pages = [pages[0]]; break;
            case "error-end": pages[1] = new(unchecked((int)0xC0000022), []); break;
            case "end-data": pages[1] = new(unchecked((int)0x80000006), [1]); break;
            case "partial-status": pages[0] = new(unchecked((int)0x80000005), row); break;
        }
        Assert.Null(WindowsJournalDirectoryAbi.ReadInventory(pages));
    }

    [Fact]
    public void ExactSlotAndPhaseCapAndPageCap()
    {
        var rows = new List<byte[]>();
        for (int slot = 1; slot <= 8; slot++)
            foreach (var phase in Enum.GetValues<EcoQosJournalPhase>())
                rows.Add(Row(EcoQosLeaseJournal.Leaf(slot, phase), new((ulong)(20 + rows.Count), 1)));
        rows.Add(Row(".", Root.FileId, 0x10, 0));
        rows.Add(Row("..", Parent.FileId, 0x10, 0));
        Assert.Equal(34, WindowsJournalDirectoryAbi.ReadInventory(Pages(rows.ToArray()))!.Count);
        rows.Add(Row(Name1, File2.FileId));
        Assert.Null(WindowsJournalDirectoryAbi.ReadInventory(Pages(rows.ToArray())));
        Assert.Null(WindowsJournalDirectoryAbi.ReadInventory(Pages(new byte[16 * 1024 + 1])));
    }

    [Theory]
    [InlineData("root-owner")]
    [InlineData("unknown-root-fact")]
    [InlineData("root-volume")]
    [InlineData("root-replaced")]
    [InlineData("parent-replaced")]
    [InlineData("ancestor")]
    [InlineData("owner-lock")]
    [InlineData("scan")]
    [InlineData("held-read")]
    [InlineData("foreign-dot")]
    [InlineData("foreign-parent-dot")]
    [InlineData("root-as-leaf")]
    [InlineData("unstable-scan")]
    public void RequiredRootAndUnfilteredBracketReceiptsCannotBeInferred(string fault)
    {
        var root = RootFacts;
        var before = Pages(Row(Name1, File1.FileId));
        var after = before;
        var reads = new[] { ReadRecord(IntentRecord(), File1) };
        switch (fault)
        {
            case "root-owner": root = root with { Facts = root.Facts & ~WindowsJournalRootFacts.OwnerAndRestrictedDaclVerified }; break;
            case "unknown-root-fact": root = root with { Facts = root.Facts | (WindowsJournalRootFacts)256 }; break;
            case "root-volume": root = root with { ParentBefore = Parent with { VolumeSerial = 8 }, ParentAfter = Parent with { VolumeSerial = 8 } }; break;
            case "root-replaced": root = root with { DirectoryAfter = File2 }; break;
            case "parent-replaced": root = root with { ParentAfter = File2 }; break;
            case "ancestor": root = root with { Facts = root.Facts & ~WindowsJournalRootFacts.AllAncestorsHeldNoReparse }; break;
            case "owner-lock": root = root with { Facts = root.Facts & ~WindowsJournalRootFacts.CooperativeExclusiveOwnerLockHeld }; break;
            case "scan": root = root with { Facts = root.Facts & ~WindowsJournalRootFacts.UnfilteredRestartScans }; break;
            case "held-read": root = root with { Facts = root.Facts & ~WindowsJournalRootFacts.AllRecordHandlesHeldWithoutShareWriteOrDelete }; break;
            case "foreign-dot": before = after = Pages(Row(".", File2.FileId, 0x10, 0), Row(Name1, File1.FileId)); break;
            case "foreign-parent-dot": before = after = Pages(Row("..", File2.FileId, 0x10, 0), Row(Name1, File1.FileId)); break;
            case "root-as-leaf": before = after = Pages(Row(Name1, Root.FileId)); reads = [ReadRecord(IntentRecord(), Root)]; break;
            case "unstable-scan": after = Pages(Row(Name1, File2.FileId)); break;
        }
        AssertUnsafe(WindowsJournalCustodyReview.Review(root, before, after, reads));
    }

    [Theory]
    [InlineData("hardlink")]
    [InlineData("unknown-links")]
    [InlineData("reparse")]
    [InlineData("foreign-volume")]
    [InlineData("foreign-parent")]
    [InlineData("foreign-owner")]
    [InlineData("unknown-streams")]
    [InlineData("unknown-fact")]
    [InlineData("changed-held-id")]
    [InlineData("changed-bracket")]
    [InlineData("deletion")]
    [InlineData("directory")]
    [InlineData("mismatch-size")]
    [InlineData("missing-read")]
    [InlineData("duplicate-read")]
    [InlineData("corrupt-record")]
    [InlineData("truncated-record")]
    [InlineData("wrong-slot")]
    [InlineData("wrong-phase")]
    public void EveryRecordMustMatchExactHeldIdentityNormalFileCustodyAndCanonicalBytes(string fault)
    {
        var record = IntentRecord();
        var read = ReadRecord(record, File1);
        var both = read.Before;
        WindowsJournalReadObservation[]? reads = [read];
        switch (fault)
        {
            case "hardlink": both = both with { LinkCount = 2 }; break;
            case "unknown-links": both = both with { LinkCount = 0 }; break;
            case "reparse": both = both with { ReparseTag = 0xA000000Cu }; break;
            case "foreign-volume": both = both with { Identity = File1 with { VolumeSerial = 8 } }; break;
            case "foreign-parent": both = both with { Parent = Parent }; break;
            case "foreign-owner": both = both with { Facts = both.Facts & ~WindowsJournalLeafFacts.CurrentOwnerRestrictedDacl }; break;
            case "unknown-streams": both = both with { Facts = both.Facts & ~WindowsJournalLeafFacts.UnnamedOrdinaryDataStreamOnly }; break;
            case "unknown-fact": both = both with { Facts = both.Facts | (WindowsJournalLeafFacts)16 }; break;
            case "deletion": both = both with { DeletePending = true }; break;
            case "directory": both = both with { IsDirectory = true }; break;
            case "mismatch-size": both = both with { Length = 190 }; break;
            case "missing-read": reads = []; break;
            case "duplicate-read": reads = [read, read]; break;
            case "changed-held-id": reads = [read with { After = both with { Identity = File2 } }]; break;
            case "changed-bracket": reads = [read with { After = both with { ChangeTime = 15 } }]; break;
            case "corrupt-record": read.Bytes[20] ^= 1; break;
            case "truncated-record": reads = [read with { Bytes = read.Bytes[..^1] }]; break;
            case "wrong-slot": reads = [read with { Bytes = EcoQosJournalCodec.Encode(record with { Slot = 2 }) }]; break;
            case "wrong-phase": reads = [read with { Bytes = EcoQosJournalCodec.Encode(record with { Phase = EcoQosJournalPhase.Applied }) }]; break;
        }
        if (both != read.Before) reads = [read with { Before = both, After = both }];
        var pages = Pages(Row(Name1, File1.FileId));
        AssertUnsafe(WindowsJournalCustodyReview.Review(RootFacts, pages, pages, reads));
    }

    [Fact]
    public void RenameIsExactFixedLeafSameDirectoryX64NoReplaceWithNoNativeSubmission()
    {
        for (int slot = 1; slot <= 8; slot++)
            foreach (var phase in Enum.GetValues<EcoQosJournalPhase>())
            {
                string expected = EcoQosLeaseJournal.Leaf(slot, phase);
                byte[] actual = Assert.IsType<byte[]>(WindowsJournalDirectoryAbi.BuildNoReplaceRenameBuffer(slot, phase));
                Assert.Equal(24 + expected.Length * 2, actual.Length); // native sizeof + variable filename bytes
                Assert.All(actual[..16], b => Assert.Equal(0, b)); // replace=false, null handle, padding
                Assert.Equal((uint)(expected.Length * 2), BinaryPrimitives.ReadUInt32LittleEndian(actual.AsSpan(16)));
                Assert.Equal(expected, Encoding.Unicode.GetString(actual.AsSpan(20, expected.Length * 2)));
                Assert.All(actual[(20 + expected.Length * 2)..], b => Assert.Equal(0, b));
            }
        Assert.Null(WindowsJournalDirectoryAbi.BuildNoReplaceRenameBuffer(0, EcoQosJournalPhase.Intent));
        Assert.Null(WindowsJournalDirectoryAbi.BuildNoReplaceRenameBuffer(9, EcoQosJournalPhase.Intent));
        Assert.Null(WindowsJournalDirectoryAbi.BuildNoReplaceRenameBuffer(1, (EcoQosJournalPhase)255));
    }
}
