using Opti.Workflow.Adaptive.EcoQos;
using NativeIdentity = Opti.Tests.WindowsEcoQosHeldPathFixture.FileIdentity;
using Metadata = Opti.Tests.WindowsEcoQosHeldPathFixture.Metadata;
using Mismatch = Opti.Tests.OwnedEcoQosJournalWitnessMismatch;
using Stage = Opti.Tests.OwnedEcoQosDiagStage;
using Check = Opti.Tests.OwnedEcoQosDiagCheck;
using Kind = Opti.Tests.OwnedEcoQosDiagKind;

// Entirely synthetic data-only metadata; constructor/properties never invoke Windows.
#pragma warning disable CA1416
namespace Opti.Tests;

public sealed class OwnedEcoQosJournalWitnessComparisonTests
{
    private static readonly NativeIdentity Root = new(7, 1, 2);
    private static readonly NativeIdentity Parent = new(7, 3, 4);
    private static readonly NativeIdentity Retained = new(7, 5, 6);
    private static Metadata Normal => new(Retained, 0x20, 0, 1, false, false, 189, 11, 12, 13);
    private static WindowsJournalDirectoryEntry Entry(Metadata meta) =>
        new(new WindowsJournalLeaf(WindowsJournalLeafKind.Record, 1, EcoQosJournalPhase.Intent),
            new(meta.Identity.Low, meta.Identity.High), meta.Attributes, meta.Length, meta.Created, meta.Written, meta.Changed);

    [Fact]
    public void FullyMatchingExistingWitnessRemainsAcceptedAndZeroIsNotAFailureCode()
    {
        Assert.Equal(Mismatch.None, OwnedEcoQosJournalWitnessComparison.Compare(Normal, 189, Root, Parent, Retained, Entry(Normal)));
        Assert.False(OwnedEcoQosJournalWitnessComparison.IsFailureMask(0));
        Assert.False(EcoQosTrialAvailability.ProductAvailable);
    }

    [Theory]
    [InlineData(0x0001)]
    [InlineData(0x0002)]
    [InlineData(0x0004)]
    [InlineData(0x0008)]
    [InlineData(0x0010)]
    [InlineData(0x0020)]
    [InlineData(0x0040)]
    [InlineData(0x0080)]
    [InlineData(0x0100)]
    [InlineData(0x0200)]
    [InlineData(0x0400)]
    [InlineData(0x0800)]
    [InlineData(0x1000)]
    public void EachExactOriginalConjunctHasItsOwnIndependentBit(int bit)
    {
        var meta = Normal;
        var retained = Retained;
        var entry = Entry(meta);
        switch (bit)
        {
            case 0x0001: meta = meta with { Links = 2 }; break;
            case 0x0002:
                meta = meta with { Directory = true, Attributes = 0x10 };
                entry = Entry(meta);
                Assert.True(meta.Ordinary); // isolates directory from nonordinary
                break;
            case 0x0004: meta = meta with { Length = 190 }; entry = Entry(meta); break;
            case 0x0008: meta = meta with { Identity = new(8, 5, 6) }; retained = meta.Identity; entry = Entry(meta); break;
            case 0x0010: meta = meta with { Identity = Root }; retained = meta.Identity; entry = Entry(meta); break;
            case 0x0020: meta = meta with { Identity = Parent }; retained = meta.Identity; entry = Entry(meta); break;
            case 0x0040: retained = new(7, 8, 9); break;
            case 0x0080: entry = entry with { FileId = new(8, 9) }; break;
            case 0x0100: entry = entry with { Attributes = 0x80 }; break;
            case 0x0200: entry = entry with { Length = 190 }; break;
            case 0x0400: entry = entry with { CreationTime = 21 }; break;
            case 0x0800: entry = entry with { LastWriteTime = 22 }; break;
            case 0x1000: entry = entry with { ChangeTime = 23 }; break;
        }
        var actual = OwnedEcoQosJournalWitnessComparison.Compare(meta, 189, Root, Parent, retained, entry);
        Assert.Equal((uint)bit, (uint)actual);
        Assert.True(OwnedEcoQosJournalWitnessComparison.IsFailureMask((uint)actual));
    }

    [Fact]
    public void MultipleComparisonsReportAllBitsWithoutMakingAnyCausalClaim()
    {
        var meta = Normal with { Links = 2, Length = 190, Identity = new(8, 99, 101) };
        var entry = Entry(Normal) with { Attributes = 0x80, CreationTime = 21, LastWriteTime = 22, ChangeTime = 23 };
        var actual = OwnedEcoQosJournalWitnessComparison.Compare(meta, 189, Root, Parent, Retained, entry);
        Assert.Equal(Mismatch.HeldNotOrdinary | Mismatch.HeldRecordLength | Mismatch.HeldRootVolume |
            Mismatch.HeldRetainedIdentity | Mismatch.DirectoryFileId | Mismatch.DirectoryAttributes | Mismatch.DirectoryLength |
            Mismatch.DirectoryCreationTime | Mismatch.DirectoryLastWriteTime | Mismatch.DirectoryChangeTime, actual);
    }

    [Fact]
    public void AllOldTermsStillRequiredAcrossBoundedSyntheticCombinations()
    {
        var rng = new Random(92017);
        for (int i = 0; i < 2048; i++)
        {
            bool directory = rng.Next(4) == 1;
            var id = rng.Next(5) switch
            {
                0 => Root, 1 => Parent, 2 => new NativeIdentity(8, 5, 6), _ => Retained
            };
            var meta = Normal with { Identity = id, Directory = directory, Links = (uint)rng.Next(1, 3),
                Attributes = (uint)(directory ? 0x10 : 0x20), Length = rng.Next(4) == 1 ? 190 : 189 };
            if (rng.Next(4) == 1) meta = meta with { ReparseTag = 123 };
            var retained = rng.Next(4) == 1 ? id : Retained;
            var entry = Entry(meta);
            if (rng.Next(4) == 1) entry = entry with { FileId = new(99, 100) };
            if (rng.Next(4) == 1) entry = entry with { Attributes = 0x80 };
            if (rng.Next(4) == 1) entry = entry with { Length = 191 };
            if (rng.Next(4) == 1) entry = entry with { CreationTime = 211 };
            if (rng.Next(4) == 1) entry = entry with { LastWriteTime = 222 };
            if (rng.Next(4) == 1) entry = entry with { ChangeTime = 233 };
            // The exact pre-diagnostic guard, independent of the comparator.
            bool original = meta.Ordinary && !meta.Directory && meta.Length == 189 &&
                meta.Identity.Volume == Root.Volume && meta.Identity != Root && meta.Identity != Parent &&
                meta.Identity == retained && entry.FileId == new WindowsJournalFileId(meta.Identity.Low, meta.Identity.High) &&
                entry.Attributes == meta.Attributes && entry.Length == meta.Length && entry.CreationTime == meta.Created &&
                entry.LastWriteTime == meta.Written && entry.ChangeTime == meta.Changed;
            Assert.Equal(original, OwnedEcoQosJournalWitnessComparison.Compare(meta, 189, Root, Parent, retained, entry) == Mismatch.None);
        }
    }

    [Fact]
    public void SameFailedComparisonsProduceSameClosedTokenForDifferentIdentityAndTimeValues()
    {
        var first = Normal;
        var secondId = new NativeIdentity(7, 88888888888, 99999999999);
        var second = first with { Identity = secondId, Written = 111222333444, Changed = 555666777888 };
        var firstEntry = Entry(first) with { FileId = new(222333444555, 333444555666), LastWriteTime = 987654321 };
        var secondEntry = Entry(second) with { FileId = new(444555666777, 555666777888), LastWriteTime = 123456789 };
        var a = new OwnedEcoQosFixtureDiagnostics();
        var b = new OwnedEcoQosFixtureDiagnostics();
        a.Fail(Stage.Journal, Check.FileMetadataWitnessComparison, Kind.Value,
            (uint)OwnedEcoQosJournalWitnessComparison.Compare(first, 189, Root, Parent, Retained, firstEntry));
        b.Fail(Stage.Journal, Check.FileMetadataWitnessComparison, Kind.Value,
            (uint)OwnedEcoQosJournalWitnessComparison.Compare(second, 189, Root, Parent, secondId, secondEntry));
        Assert.Equal("Journal.FileMetadataWitnessComparison.Value.00000880.u.u", a.FirstFailureToken);
        Assert.Equal(a.FirstFailureToken, b.FirstFailureToken);
        Assert.Equal("none", a.CleanupFailureToken);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(0x2000u)]
    [InlineData(0x2001u)]
    [InlineData(0xFFFFFFFFu)]
    public void RejectsZeroUnknownAndOutOfMaskCodes(uint mask)
    {
        var d = new OwnedEcoQosFixtureDiagnostics();
        Assert.Throws<ArgumentException>(() => d.Fail(Stage.Journal, Check.FileMetadataWitnessComparison, Kind.Value, mask));
        Assert.Equal("none", d.FirstFailureToken);
    }

    [Fact]
    public void OnlyExactStageKindAndBoundedNonzeroMaskAreAccepted()
    {
        var d = new OwnedEcoQosFixtureDiagnostics();
        Assert.Throws<ArgumentException>(() => d.Fail(Stage.Child, Check.FileMetadataWitnessComparison, Kind.Value, 1));
        Assert.Throws<ArgumentException>(() => d.Fail(Stage.Journal, Check.FileMetadataWitnessComparison));
        Assert.Throws<ArgumentException>(() => d.Fail(Stage.Journal, Check.FileMetadataWitnessComparison, Kind.NtStatus, 1));
        Assert.Throws<ArgumentException>(() => d.Fail(Stage.Journal, Check.FileMetadataWitnessComparison, Kind.Value, 1, 0, 0));
        Assert.False(d.Fail(Stage.Journal, Check.FileMetadataWitnessComparison, Kind.Value, OwnedEcoQosJournalWitnessComparison.KnownMask));
        Assert.Equal("Journal.FileMetadataWitnessComparison.Value.00001fff.u.u", d.FirstFailureToken);
        // Existing FileMetadata remains the general check used by the other original stages.
        var old = new OwnedEcoQosFixtureDiagnostics();
        old.Fail(Stage.Journal, Check.FileMetadata);
        Assert.Equal("Journal.FileMetadata.Check.u.u.u", old.FirstFailureToken);
    }
}
#pragma warning restore CA1416
