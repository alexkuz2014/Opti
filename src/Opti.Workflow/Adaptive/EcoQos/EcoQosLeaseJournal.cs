using System.Security.Cryptography;
using Opti.Core.Stutter;
using Opti.Native;

namespace Opti.Workflow.Adaptive.EcoQos;

internal enum EcoQosJournalPhase : byte { Intent = 1, Applied = 2, RestoreIntent = 3, Retired = 4 }
internal enum EcoQosRetirement : byte { None, NoWriteOriginalVerified, OriginalObserved, OriginalLifetimeExited, Restored }
internal enum EcoQosJournalStatus { Available, Pending, CapacityReached, Unverified }
internal enum EcoQosJournalCustody { Unavailable, SyntheticMemoryFixture, OwnedLinuxDirectoryFixture }

internal sealed record EcoQosJournalRecord(int Slot, EcoQosLeaseIntent Intent, EcoQosJournalPhase Phase, EcoQosRetirement Retirement = EcoQosRetirement.None)
{
    internal bool IsValid => Slot is >= 1 and <= EcoQosLeaseJournal.MaximumLeases && Intent is { IsValid: true } &&
        Enum.IsDefined(Phase) && Enum.IsDefined(Retirement) && (Phase == EcoQosJournalPhase.Retired ? Retirement != EcoQosRetirement.None : Retirement == EcoQosRetirement.None);
    public override string ToString() => "Private local journal record";
}
internal sealed record EcoQosStoredRecord(int Slot, EcoQosJournalPhase Phase, byte[] Bytes)
{
    public override string ToString() => "Private local journal bytes";
}
internal sealed record EcoQosJournalSnapshot(EcoQosJournalStatus Status, EcoQosJournalRecord? Latest = null, int NextSlot = 0, IReadOnlySet<Guid>? RetainedLeases = null)
{
    internal bool CanStart => Status == EcoQosJournalStatus.Available && NextSlot is >= 1 and <= EcoQosLeaseJournal.MaximumLeases;
    internal bool MayHavePending => Status is EcoQosJournalStatus.Pending or EcoQosJournalStatus.Unverified;
    public override string ToString() => "Private local journal snapshot";
}

/// <summary>Trusted custody port, no arbitrary path input. A complete read must reject unknown names,
/// partial staging, foreign/unowned, symlink/reparse, hardlink, nonlocal, ambiguous identity or unreadable
/// entries. Publish a new fixed slot/phase exclusively, flush the file and durable directory publication,
/// verify exact same object and bytes; no overwrite, deletion, or retry. A false result may have persisted
/// a pending stage or record. Current production Windows custody is unavailable; only explicit fixtures
/// implement this contract. The journal digest detects corruption, not identity or authenticity.</summary>
internal interface IEcoQosJournalDirectory
{
    EcoQosJournalCustody Custody { get; }
    IReadOnlyList<EcoQosStoredRecord>? ReadAll();
    bool TryPublish(int slot, EcoQosJournalPhase phase, ReadOnlyMemory<byte> record);
}

/// <summary>One unresolved lease at most, eight retained leases maximum, append-only fixed phase slots.
/// No automatic deletion, slot reuse, truncation or rollover. Corrupt/incomplete custody blocks all writes.</summary>
internal sealed class EcoQosLeaseJournal(IEcoQosJournalDirectory directory)
{
    internal const int MaximumLeases = 8;
    internal const int MaximumRecords = MaximumLeases * 4;
    private readonly object _sync = new();

    internal static string Leaf(int slot, EcoQosJournalPhase phase)
    {
        if (slot is < 1 or > MaximumLeases || !Enum.IsDefined(phase)) throw new ArgumentOutOfRangeException();
        return "lease-" + slot.ToString("00", System.Globalization.CultureInfo.InvariantCulture) + (phase switch
        {
            EcoQosJournalPhase.Intent => "-intent.bin",
            EcoQosJournalPhase.Applied => "-applied.bin",
            EcoQosJournalPhase.RestoreIntent => "-restore-intent.bin",
            EcoQosJournalPhase.Retired => "-retired.bin",
            _ => throw new ArgumentOutOfRangeException(),
        });
    }

    internal EcoQosJournalSnapshot Read()
    {
        lock (_sync) return ReadLocked();
    }

    private EcoQosJournalSnapshot ReadLocked()
    {
        try
        {
            if (directory.Custody is not (EcoQosJournalCustody.SyntheticMemoryFixture or EcoQosJournalCustody.OwnedLinuxDirectoryFixture) ||
                directory.ReadAll() is not { Count: <= MaximumRecords } rows) return Unverified();
            int count = rows.Count;
            if (count < 0 || count > MaximumRecords) return Unverified();
            if (count == 0) return new(EcoQosJournalStatus.Available, NextSlot: 1, RetainedLeases: new HashSet<Guid>());
            List<EcoQosJournalRecord> decoded = [];
            for (int index = 0; index < count; index++)
            {
                var row = rows[index];
                if (row is null || row.Bytes is not { Length: EcoQosJournalCodec.RecordBytes } ||
                    EcoQosJournalCodec.Decode(row.Bytes) is not { } entry ||
                    entry.Slot != row.Slot || entry.Phase != row.Phase) return Unverified();
                decoded.Add(entry);
            }
            if (rows.Count != count) return Unverified();
            var groups = decoded.GroupBy(r => r.Slot).OrderBy(g => g.Key).ToArray();
            EcoQosJournalRecord? latest = null;
            HashSet<Guid> uniqueLeases = [];
            int expected = 1;
            foreach (var group in groups)
            {
                if (group.Key != expected++ || latest is { Phase: not EcoQosJournalPhase.Retired }) return Unverified();
                var phases = group.OrderBy(r => r.Phase).ToArray();
                if (phases.Length is < 1 or > 4 || phases[0].Phase != EcoQosJournalPhase.Intent ||
                    !uniqueLeases.Add(phases[0].Intent.Lease)) return Unverified();
                latest = phases[0];
                foreach (var phase in phases.Skip(1))
                {
                    if (!CanAdvance(latest, phase)) return Unverified();
                    latest = phase;
                }
            }
            if (latest is null) return Unverified();
            return latest.Phase != EcoQosJournalPhase.Retired ? new(EcoQosJournalStatus.Pending, latest, RetainedLeases: uniqueLeases) :
                latest.Slot == MaximumLeases ? new(EcoQosJournalStatus.CapacityReached, latest, RetainedLeases: uniqueLeases) :
                new(EcoQosJournalStatus.Available, latest, latest.Slot + 1, uniqueLeases);
        }
        catch (Exception ex) when (FileFailure(ex)) { return Unverified(); }
    }

    internal EcoQosJournalRecord? TryBegin(EcoQosLeaseIntent intent)
    {
        lock (_sync)
        {
            if (intent is not { IsValid: true } || ReadLocked() is not { CanStart: true, RetainedLeases: { } used } before || used.Contains(intent.Lease)) return null;
            var next = new EcoQosJournalRecord(before.NextSlot, intent, EcoQosJournalPhase.Intent);
            return PublishAndVerify(next) ? next : null;
        }
    }

    internal EcoQosJournalRecord? TryAdvance(EcoQosJournalRecord expected, EcoQosJournalPhase phase, EcoQosRetirement retirement = EcoQosRetirement.None)
    {
        lock (_sync)
        {
            if (ReadLocked() is not { Status: EcoQosJournalStatus.Pending, Latest: { } latest } || latest != expected) return null;
            var next = expected with { Phase = phase, Retirement = retirement };
            return CanAdvance(expected, next) && PublishAndVerify(next) ? next : null;
        }
    }

    internal bool IsPending(EcoQosJournalRecord record) => Read() is { Status: EcoQosJournalStatus.Pending } snapshot && snapshot.Latest == record;

    private bool PublishAndVerify(EcoQosJournalRecord record)
    {
        try
        {
            if (!record.IsValid || !directory.TryPublish(record.Slot, record.Phase, EcoQosJournalCodec.Encode(record))) return false;
            var after = ReadLocked();
            return after.Latest == record && (record.Phase == EcoQosJournalPhase.Retired
                ? after.Status is EcoQosJournalStatus.Available or EcoQosJournalStatus.CapacityReached
                : after.Status == EcoQosJournalStatus.Pending);
        }
        catch (Exception ex) when (FileFailure(ex)) { return false; }
    }

    private static bool CanAdvance(EcoQosJournalRecord current, EcoQosJournalRecord next)
    {
        if (!current.IsValid || !next.IsValid || current.Slot != next.Slot || current.Intent != next.Intent) return false;
        return (current.Phase, next.Phase, next.Retirement) switch
        {
            (EcoQosJournalPhase.Intent, EcoQosJournalPhase.Applied, EcoQosRetirement.None) => true,
            (EcoQosJournalPhase.Intent, EcoQosJournalPhase.Retired, EcoQosRetirement.NoWriteOriginalVerified or EcoQosRetirement.OriginalLifetimeExited) => true,
            (EcoQosJournalPhase.Applied, EcoQosJournalPhase.RestoreIntent, EcoQosRetirement.None) => true,
            (EcoQosJournalPhase.Applied, EcoQosJournalPhase.Retired, EcoQosRetirement.OriginalObserved or EcoQosRetirement.OriginalLifetimeExited) => true,
            (EcoQosJournalPhase.RestoreIntent, EcoQosJournalPhase.Retired,
                EcoQosRetirement.OriginalObserved or EcoQosRetirement.OriginalLifetimeExited or EcoQosRetirement.Restored) => true,
            _ => false,
        };
    }

    private static EcoQosJournalSnapshot Unverified() => new(EcoQosJournalStatus.Unverified);
    private static bool FileFailure(Exception ex) => ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException);
}

/// <summary>Fixed-width canonical binary record, version/magic, reserved byte, exact enum/shape and
/// SHA-256 integrity check. No JSON, raw strings, paths, commandlines, SIDs or HWND. A digest is not
/// authentication; real file custody must be independently verified before calling this parser.</summary>
internal static class EcoQosJournalCodec
{
    private static ReadOnlySpan<byte> Magic => "OPTEQJ01"u8;
    private const int PayloadBytes = 157;
    internal const int RecordBytes = PayloadBytes + 32;

    internal static byte[] Encode(EcoQosJournalRecord record)
    {
        if (!record.IsValid) throw new ArgumentException("Invalid private trial journal record.");
        using var buffer = new MemoryStream(RecordBytes);
        using (var w = new BinaryWriter(buffer, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            var i = record.Intent;
            w.Write(Magic);
            w.Write((byte)record.Slot); w.Write((byte)record.Phase); w.Write((byte)record.Retirement); w.Write((byte)0);
            w.Write(i.Lease.ToByteArray()); w.Write(i.Owner.Boot.ToByteArray()); w.Write(i.Owner.Owner.ToByteArray());
            w.Write(i.Owner.ControllerSession.ToByteArray()); w.Write(i.Owner.InteractiveSession);
            w.Write(i.Game.Pid); w.Write(i.Game.CreationToken);
            w.Write((byte)i.Target.App); w.Write(i.Target.Pid); w.Write(i.Target.CreatedFileTime); w.Write(i.Target.Session);
            w.Write(i.StartedUtc.UtcDateTime.Ticks); w.Write(i.DeadlineUtc.UtcDateTime.Ticks); w.Write(i.OriginalRevision);
            WriteTuple(w, EcoQosPowerTuple.Original); WriteTuple(w, EcoQosPowerTuple.Applied);
        }
        if (buffer.Length != PayloadBytes) throw new InvalidOperationException("Private trial journal schema length.");
        var payload = buffer.ToArray();
        buffer.Write(SHA256.HashData(payload));
        return buffer.ToArray();
    }

    internal static EcoQosJournalRecord? Decode(byte[] bytes)
    {
        if (bytes is not { Length: RecordBytes } || !bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic) ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes.AsSpan(0, PayloadBytes)), bytes.AsSpan(PayloadBytes))) return null;
        try
        {
            using var stream = new MemoryStream(bytes, 0, PayloadBytes, writable: false);
            using var r = new BinaryReader(stream);
            if (!r.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic)) return null;
            int slot = r.ReadByte(); var phase = (EcoQosJournalPhase)r.ReadByte(); var retirement = (EcoQosRetirement)r.ReadByte();
            if (r.ReadByte() != 0) return null;
            Guid lease = ReadGuid(r); var owner = new EcoQosOwnerScope(ReadGuid(r), ReadGuid(r), ReadGuid(r), r.ReadUInt32());
            var game = new ReplayProcessIdentity(r.ReadInt32(), r.ReadInt64());
            var target = new EcoQosDurableTarget((BackgroundFocusApp)r.ReadByte(), r.ReadInt32(), r.ReadInt64(), r.ReadUInt32());
            var started = new DateTimeOffset(r.ReadInt64(), TimeSpan.Zero); var deadline = new DateTimeOffset(r.ReadInt64(), TimeSpan.Zero);
            long revision = r.ReadInt64();
            if (ReadTuple(r) != EcoQosPowerTuple.Original || ReadTuple(r) != EcoQosPowerTuple.Applied || stream.Position != PayloadBytes) return null;
            var entry = new EcoQosJournalRecord(slot, new(lease, owner, game, target, started, deadline, revision), phase, retirement);
            return entry.IsValid ? entry : null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or OverflowException) { return null; }
    }

    private static Guid ReadGuid(BinaryReader r) => new(r.ReadBytes(16));
    private static void WriteTuple(BinaryWriter w, EcoQosPowerTuple value) { w.Write(value.Version); w.Write(value.ControlMask); w.Write(value.StateMask); }
    private static EcoQosPowerTuple ReadTuple(BinaryReader r) => new(r.ReadUInt32(), r.ReadUInt32(), r.ReadUInt32());
}
