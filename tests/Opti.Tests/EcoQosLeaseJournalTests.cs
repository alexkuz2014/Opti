using System.Security.Cryptography;
using Opti.Core.Stutter;
using Opti.Native;
using Opti.Workflow.Adaptive.EcoQos;
using Xunit.Abstractions;

namespace Opti.Tests;

public sealed class EcoQosLeaseJournalTests(ITestOutputHelper output)
{
    internal static EcoQosLeaseIntent Intent() => new(Guid.NewGuid(), new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 7),
        new ReplayProcessIdentity(991011, 123456), new(BackgroundFocusApp.Paint, 991012, 234567, 7),
        new DateTimeOffset(2026, 12, 28, 8, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 28, 8, 0, 30, TimeSpan.Zero), 11);
    private static EcoQosJournalRecord Begin(EcoQosLeaseJournal journal, EcoQosLeaseIntent? intent = null) => Assert.IsType<EcoQosJournalRecord>(journal.TryBegin(intent ?? Intent()));
    private static EcoQosJournalRecord Advance(EcoQosLeaseJournal journal, EcoQosJournalRecord prior, EcoQosJournalPhase phase, EcoQosRetirement retirement = EcoQosRetirement.None) =>
        Assert.IsType<EcoQosJournalRecord>(journal.TryAdvance(prior, phase, retirement));

    [Fact]
    public void StrictFixedWidthCodecRejectsCorruptTruncatedUnknownAndInconsistentRows()
    {
        var entry = new EcoQosJournalRecord(1, Intent(), EcoQosJournalPhase.Intent);
        var bytes = EcoQosJournalCodec.Encode(entry);
        Assert.Equal(EcoQosJournalCodec.RecordBytes, bytes.Length);
        Assert.Equal(entry, EcoQosJournalCodec.Decode(bytes));
        Assert.Null(EcoQosJournalCodec.Decode(bytes[..^1]));
        Assert.Null(EcoQosJournalCodec.Decode([.. bytes, 0]));
        var damaged = bytes.ToArray(); damaged[30] ^= 1;
        Assert.Null(EcoQosJournalCodec.Decode(damaged));
        // Even a recalculated digest cannot turn unknown enum/reserved/policy into a valid typed row.
        foreach (int offset in new[] { 9, 10, 11, bytes.Length - 33 })
        {
            damaged = bytes.ToArray(); damaged[offset] ^= 0x80;
            SHA256.HashData(damaged.AsSpan(0, damaged.Length - 32)).CopyTo(damaged.AsSpan(damaged.Length - 32));
            Assert.Null(EcoQosJournalCodec.Decode(damaged));
        }
        Assert.Throws<ArgumentException>(() => EcoQosJournalCodec.Encode(entry with { Intent = entry.Intent with { DeadlineUtc = entry.Intent.StartedUtc.AddSeconds(61) } }));
        Assert.Throws<ArgumentException>(() => EcoQosJournalCodec.Encode(entry with { Intent = entry.Intent with { Owner = entry.Intent.Owner with { Owner = Guid.Empty } } }));
    }

    [Fact]
    public void FixedPhaseSequenceOnePendingAtMostEightRetained_NoReuseOrDeletion()
    {
        var disk = new EcoQosMemoryJournalFixture(); var j = new EcoQosLeaseJournal(disk);
        var firstIntent = Intent(); var entry = Begin(j, firstIntent);
        Assert.Null(j.TryBegin(Intent()));
        Assert.Null(j.TryAdvance(entry, EcoQosJournalPhase.RestoreIntent));
        Assert.Null(j.TryAdvance(entry, EcoQosJournalPhase.Retired, EcoQosRetirement.Restored));
        entry = Advance(j, entry, EcoQosJournalPhase.Applied);
        Assert.Null(j.TryAdvance(entry, EcoQosJournalPhase.Retired, EcoQosRetirement.Restored));
        entry = Advance(j, entry, EcoQosJournalPhase.RestoreIntent);
        entry = Advance(j, entry, EcoQosJournalPhase.Retired, EcoQosRetirement.Restored);
        Assert.Equal(EcoQosJournalStatus.Available, j.Read().Status);
        Assert.Null(j.TryBegin(firstIntent));
        for (int i = 2; i <= EcoQosLeaseJournal.MaximumLeases; i++)
        {
            entry = Begin(j); Assert.Equal(i, entry.Slot);
            Advance(j, entry, EcoQosJournalPhase.Retired, EcoQosRetirement.NoWriteOriginalVerified);
        }
        Assert.Equal(EcoQosJournalStatus.CapacityReached, j.Read().Status);
        Assert.Null(j.TryBegin(Intent()));
        Assert.Equal(4 + 2 * (EcoQosLeaseJournal.MaximumLeases - 1), disk.ReadAll()!.Count);
    }

    [Fact]
    public void ConcurrentReserveOfSameFixedSlotHasOnlyOneWinner()
    {
        var disk = new EcoQosMemoryJournalFixture(); var a = new EcoQosLeaseJournal(disk); var b = new EcoQosLeaseJournal(disk);
        EcoQosJournalRecord? first = null, second = null;
        Parallel.Invoke(() => first = a.TryBegin(Intent()), () => second = b.TryBegin(Intent()));
        Assert.True((first is null) ^ (second is null));
        Assert.Equal(EcoQosJournalStatus.Pending, a.Read().Status);
        Assert.Single(disk.ReadAll()!);
    }

    [Fact]
    public void OrphanForeignIdentityAndSecondPendingFailClosed()
    {
        var disk = new EcoQosMemoryJournalFixture(); var j = new EcoQosLeaseJournal(disk);
        var entry = Begin(j); var foreign = new EcoQosJournalRecord(2, Intent(), EcoQosJournalPhase.Intent);
        disk.Inject(new(2, EcoQosJournalPhase.Intent, EcoQosJournalCodec.Encode(foreign)));
        Assert.Equal(EcoQosJournalStatus.Unverified, j.Read().Status); Assert.Null(j.TryAdvance(entry, EcoQosJournalPhase.Applied));
        var other = new EcoQosMemoryJournalFixture(); var j2 = new EcoQosLeaseJournal(other);
        other.Inject(new(1, EcoQosJournalPhase.Applied, EcoQosJournalCodec.Encode(entry with { Phase = EcoQosJournalPhase.Applied })));
        Assert.Equal(EcoQosJournalStatus.Unverified, j2.Read().Status);
        Assert.Null(j2.TryBegin(Intent()));
    }

    [Fact]
    public void LinuxOwnedDirectoryPublishesActualFlushedAtomicNoReplaceBytesAndReopensJournalObject()
    {
        if (!EcoQosOwnedLinuxJournalFixture.Supported) { output.WriteLine("OPTI_ECOQOS_LINUX_OWNED_FILE_FIXTURE_NOT_APPLICABLE"); return; }
        using var disk = EcoQosOwnedLinuxJournalFixture.Create();
        Assert.True(disk.ExclusiveCooperativeLockHeld());
        var j = new EcoQosLeaseJournal(disk); var entry = Begin(j);
        Assert.Equal(entry, new EcoQosLeaseJournal(disk).Read().Latest);
        var before = Assert.Single(disk.ReadAll()!).Bytes;
        Assert.False(disk.TryPublish(entry.Slot, EcoQosJournalPhase.Intent, EcoQosJournalCodec.Encode(entry with { Intent = Intent() })));
        Assert.Equal(before, Assert.Single(disk.ReadAll()!).Bytes);
        entry = Advance(j, entry, EcoQosJournalPhase.Applied);
        entry = Advance(j, entry, EcoQosJournalPhase.RestoreIntent);
        entry = Advance(j, entry, EcoQosJournalPhase.Retired, EcoQosRetirement.Restored);
        var reopened = new EcoQosLeaseJournal(disk).Read();
        Assert.Equal(entry, reopened.Latest); Assert.Equal(EcoQosJournalStatus.Available, reopened.Status);
        Assert.Equal(4, disk.ReadAll()!.Count);
        output.WriteLine("OPTI_ECOQOS_LINUX_OWNED_FILE_FSYNC_NOREPLACE_READBACK_POSITIVE");
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("stage")]
    [InlineData("hardlink")]
    [InlineData("symlink")]
    [InlineData("tamper")]
    public void LinuxOwnedDirectoryRefusesForeignPartialLinkedOrCorruptRecords(string fault)
    {
        if (!EcoQosOwnedLinuxJournalFixture.Supported) { output.WriteLine("OPTI_ECOQOS_LINUX_OWNED_FILE_FIXTURE_NOT_APPLICABLE"); return; }
        using var disk = EcoQosOwnedLinuxJournalFixture.Create();
        var j = new EcoQosLeaseJournal(disk);
        if (fault is "foreign" or "stage")
            disk.InjectForeignFixedRecord(EcoQosJournalCodec.Encode(new(1, Intent(), EcoQosJournalPhase.Intent)), stage: fault == "stage");
        else
        {
            Begin(j);
            if (fault == "hardlink") disk.InjectOwnHardlink();
            if (fault == "symlink") disk.InjectOwnSymlink();
            if (fault == "tamper") disk.TamperOwnedIntentByte();
        }
        Assert.Equal(EcoQosJournalStatus.Unverified, new EcoQosLeaseJournal(disk).Read().Status);
        Assert.Null(j.TryBegin(Intent()));
    }
}
