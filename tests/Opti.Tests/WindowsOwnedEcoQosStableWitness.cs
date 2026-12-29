using System.Collections.ObjectModel;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Opti.Workflow.Adaptive.EcoQos;
using NativeIdentity = Opti.Tests.WindowsEcoQosHeldPathFixture.FileIdentity;
using Metadata = Opti.Tests.WindowsEcoQosHeldPathFixture.Metadata;
using Stage = Opti.Tests.OwnedEcoQosDiagStage;
using Check = Opti.Tests.OwnedEcoQosDiagCheck;

namespace Opti.Tests;

internal enum StableOwnedWitnessStatus { Refused, StableCurrentBytes }
internal enum StableOwnedWitnessFreshness { Unknown, CrossViewMatched, CrossViewTimestampFreshnessUnknown }
internal enum StableOwnedWitnessRefusal
{
    None, Unavailable, RootUnconfirmed, RecordSet, InventoryIncomplete, DirectoryDrift, DirectoryBinding,
    HeldMetadataUnconfirmed, HeldMetadataDrift, AclUnconfirmed, ExpectedBytesMismatch, PriorSealDrift, ObservationFailed
}

// Only fixed bounded result fields; no identities, paths, timestamps, bytes or hashes are exported.
internal sealed record StableOwnedWitnessReceipt(StableOwnedWitnessStatus Status, StableOwnedWitnessFreshness Freshness,
    StableOwnedWitnessRefusal Refusal, int? RecordCount = null, bool? LastWriteMatches = null, bool? ChangeMatches = null,
    uint? ComparisonMask = null)
{
    // Even exact observations do not prove durable namespace publication or grant write authority.
    internal bool CanPublish => false;
    internal bool NamespaceCrashDurabilityProved => false;
}

internal sealed record StableOwnedWitnessPoint(Metadata? Metadata, bool? AclConfirmed)
{
    public override string ToString() => "Private held-file witness point";
}
internal sealed record StableOwnedWitnessRead(WindowsJournalLeaf Leaf, NativeIdentity OpenedIdentity, byte[] OwnedBytes,
    Metadata? PublicationMetadata, IReadOnlyList<StableOwnedWitnessPoint>? Points, byte[]? FirstBytes, byte[]? SecondBytes)
{
    public override string ToString() => "Private held-file witness read";
}

// Each accepted record has an immutable independent held and listing seal, plus the exact expected
// digest. A later differing observation cannot be silently rebased, even if it might be catch-up.
internal sealed class StableOwnedWitnessSeal(Metadata held, WindowsJournalDirectoryEntry listed, byte[] digest)
{
    private readonly byte[] _digest = digest.ToArray();
    internal bool Matches(Metadata actual, WindowsJournalDirectoryEntry entry, byte[] expectedDigest) =>
        held == actual && listed == entry && CryptographicOperations.FixedTimeEquals(_digest, expectedDigest);
    public override string ToString() => "Private stable held-file witness seal";
}

/// <summary>Test-only, pure assessment of one fixture's already completed observations. The two
/// directories must originate from the existing complete strict class-60 decoder, not a guessed
/// pathname list. The four points are on the same held file: before first read, between reads,
/// after second read, and after the second full inventory. Boolean ACL/roots facts are not native
/// proof by themselves. This result cannot publish a journal or enable any process action.</summary>
internal static class WindowsOwnedEcoQosStableWitness
{
    // Deliberately unavailable, including for the old exact hosted composition. A future journal-only
    // experiment must separately review and wire the native observation path; no implicit flag.
    internal static bool NativeObservationEnabled => false;
    private const uint LastWriteBit = (uint)OwnedEcoQosJournalWitnessMismatch.DirectoryLastWriteTime;
    private const uint ChangeBit = (uint)OwnedEcoQosJournalWitnessMismatch.DirectoryChangeTime;
    private const uint TimeBits = LastWriteBit | ChangeBit;
    internal static StableOwnedWitnessReceipt Refuse(StableOwnedWitnessRefusal why) =>
        new(StableOwnedWitnessStatus.Refused, StableOwnedWitnessFreshness.Unknown, why);

    internal static StableOwnedWitnessReceipt Assess(bool rootsConfirmed, NativeIdentity root, NativeIdentity parent,
        IReadOnlyList<EcoQosStoredRecord>? expected,
        IReadOnlyDictionary<WindowsJournalLeaf, WindowsJournalDirectoryEntry>? before,
        IReadOnlyDictionary<WindowsJournalLeaf, WindowsJournalDirectoryEntry>? after,
        IReadOnlyList<StableOwnedWitnessRead>? reads,
        IReadOnlyDictionary<WindowsJournalLeaf, StableOwnedWitnessSeal>? prior,
        out IReadOnlyDictionary<WindowsJournalLeaf, StableOwnedWitnessSeal>? seals)
    {
        seals = null;
        if (!rootsConfirmed || !root.Known || !parent.Known || root == parent || root.Volume != parent.Volume)
            return Refuse(StableOwnedWitnessRefusal.RootUnconfirmed);
        if (expected is not { Count: >= 1 and <= 4 } || reads is null || reads.Count != expected.Count ||
            prior is { Count: > 4 }) return Refuse(StableOwnedWitnessRefusal.RecordSet);
        if (before is null || after is null || before.Count > 6 || after.Count > 6)
            return Refuse(StableOwnedWitnessRefusal.InventoryIncomplete);
        // Exact full retained same-view tuple (includes all three non-access timestamps); do not
        // accept a changed listing merely because the same handle still reads our bytes.
        if (before.Count != after.Count || before.Any(p => !after.TryGetValue(p.Key, out var value) || value != p.Value))
            return Refuse(StableOwnedWitnessRefusal.DirectoryDrift);
        var rootId = new WindowsJournalFileId(root.Low, root.High);
        var parentId = new WindowsJournalFileId(parent.Low, parent.High);
        HashSet<WindowsJournalFileId> listedIds = [];
        int listedRecords = 0;
        foreach (var (leaf, entry) in before)
        {
            if (entry is null || leaf != entry.Leaf || entry.Length < 0 || entry.CreationTime < 0 ||
                entry.LastWriteTime < 0 || entry.ChangeTime < 0) return Refuse(StableOwnedWitnessRefusal.DirectoryBinding);
            if (leaf.Kind == WindowsJournalLeafKind.Record)
            {
                if (leaf.Slot != 1 || !Enum.IsDefined(leaf.Phase) || !entry.FileId.IsKnown ||
                    entry.FileId == rootId || entry.FileId == parentId || !listedIds.Add(entry.FileId) ||
                    !WindowsJournalDirectoryAbi.IsOrdinaryFile(entry.Attributes))
                    return Refuse(StableOwnedWitnessRefusal.DirectoryBinding);
                listedRecords++;
            }
            else if (leaf.Slot != 0 || leaf.Phase != 0 || entry.Attributes is not (0x10 or 0x30) ||
                (leaf.Kind switch
                {
                    WindowsJournalLeafKind.Self => entry.FileId != rootId,
                    // The decoded parent-dot ID may be zero on the documented implementation.
                    WindowsJournalLeafKind.Parent => entry.FileId.IsKnown && entry.FileId != parentId,
                    _ => true
                })) return Refuse(StableOwnedWitnessRefusal.DirectoryBinding);
        }
        if (listedRecords != expected.Count) return Refuse(StableOwnedWitnessRefusal.RecordSet);

        Dictionary<WindowsJournalLeaf, StableOwnedWitnessSeal> next = [];
        uint comparisonMask = 0;
        for (int i = 0; i < expected.Count; i++)
        {
            var row = expected[i]; var read = reads[i];
            if (row is null || read is null || row.Slot != 1 || !Enum.IsDefined(row.Phase) ||
                EcoQosJournalCodec.Decode(row.Bytes) is not { } decoded || decoded.Slot != row.Slot || decoded.Phase != row.Phase)
                return Refuse(StableOwnedWitnessRefusal.RecordSet);
            var leaf = new WindowsJournalLeaf(WindowsJournalLeafKind.Record, row.Slot, row.Phase);
            if (read.Leaf != leaf || next.ContainsKey(leaf) || !before.TryGetValue(leaf, out var entry))
                return Refuse(StableOwnedWitnessRefusal.RecordSet);
            if (read.Points is not { Count: 4 } points || points[0]?.Metadata is not { } held ||
                !held.Ordinary || held.Directory || held.Identity.Volume != root.Volume || held.Identity == root ||
                held.Identity == parent || held.Identity != read.OpenedIdentity || held.Length != row.Bytes.Length ||
                held.Created <= 0 || held.Written <= 0 || held.Changed <= 0)
                return Refuse(StableOwnedWitnessRefusal.HeldMetadataUnconfirmed);
            if (read.PublicationMetadata is not { } publication)
                return Refuse(StableOwnedWitnessRefusal.HeldMetadataUnconfirmed);
            if (held != publication) return Refuse(StableOwnedWitnessRefusal.HeldMetadataDrift);
            foreach (var point in points)
            {
                if (point?.Metadata is not { } observed) return Refuse(StableOwnedWitnessRefusal.HeldMetadataUnconfirmed);
                if (observed != held) return Refuse(StableOwnedWitnessRefusal.HeldMetadataDrift);
                if (point.AclConfirmed != true) return Refuse(StableOwnedWitnessRefusal.AclUnconfirmed);
            }
            // Unknown timestamp evidence is not a measured mismatch. No mask until complete,
            // stable same-held points, exact bytes and prior seals have been checked.
            if (entry.CreationTime <= 0 || entry.LastWriteTime <= 0 || entry.ChangeTime <= 0)
                return Refuse(StableOwnedWitnessRefusal.DirectoryBinding);
            if (read.OwnedBytes is not { Length: EcoQosJournalCodec.RecordBytes } ||
                read.FirstBytes is not { Length: EcoQosJournalCodec.RecordBytes } first ||
                read.SecondBytes is not { Length: EcoQosJournalCodec.RecordBytes } second ||
                !CryptographicOperations.FixedTimeEquals(row.Bytes, read.OwnedBytes) ||
                !CryptographicOperations.FixedTimeEquals(row.Bytes, first) ||
                !CryptographicOperations.FixedTimeEquals(row.Bytes, second))
                return Refuse(StableOwnedWitnessRefusal.ExpectedBytesMismatch);
            byte[] digest = SHA256.HashData(row.Bytes);
            if (!CryptographicOperations.FixedTimeEquals(digest, SHA256.HashData(first)) ||
                !CryptographicOperations.FixedTimeEquals(digest, SHA256.HashData(second)))
                return Refuse(StableOwnedWitnessRefusal.ExpectedBytesMismatch);
            if (prior is not null && prior.TryGetValue(leaf, out var sealedRecord) &&
                (sealedRecord is null || !sealedRecord.Matches(held, entry, digest)))
                return Refuse(StableOwnedWitnessRefusal.PriorSealDrift);
            // Reuse the same 13 value-only comparisons as the original strict witness. The
            // decoder still refuses malformed/incorrect-width native listings before this method;
            // if both stable values exist, any exact cross-view non-time mismatch is a refusal.
            uint observedMask = (uint)OwnedEcoQosJournalWitnessComparison.Compare(held, row.Bytes.Length,
                root, parent, read.OpenedIdentity, entry);
            if ((observedMask & ~OwnedEcoQosJournalWitnessComparison.KnownMask) != 0)
                return Refuse(StableOwnedWitnessRefusal.DirectoryBinding);
            comparisonMask |= observedMask;
            next.Add(leaf, new(held, entry, digest));
        }
        if (prior is not null && prior.Keys.Any(key => !next.ContainsKey(key))) return Refuse(StableOwnedWitnessRefusal.PriorSealDrift);
        // A mask is a comparison of the complete verified set, not a partial report from an
        // earlier row if some later observation or prior seal could not be established.
        if ((comparisonMask & ~TimeBits) != 0)
            return new(StableOwnedWitnessStatus.Refused, StableOwnedWitnessFreshness.Unknown,
                StableOwnedWitnessRefusal.DirectoryBinding, ComparisonMask: comparisonMask);
        seals = new ReadOnlyDictionary<WindowsJournalLeaf, StableOwnedWitnessSeal>(next);
        return new(StableOwnedWitnessStatus.StableCurrentBytes,
            comparisonMask == 0 ? StableOwnedWitnessFreshness.CrossViewMatched : StableOwnedWitnessFreshness.CrossViewTimestampFreshnessUnknown,
            StableOwnedWitnessRefusal.None, expected.Count, (comparisonMask & LastWriteBit) == 0,
            (comparisonMask & ChangeBit) == 0, comparisonMask);
    }
}

// Dormant engineering adapter: NO call from TryPublish, ReadAll, the existing hosted composition,
// CLI or production. This only reuses already owned fixture handles. It does not create, publish,
// close/reopen, change timestamps, set policy or modify the synthetic journal. The existing
// diagnostics and ownership checks are reused unchanged.
internal sealed partial class WindowsOwnedEcoQosJournalFixture
{
    private IReadOnlyDictionary<WindowsJournalLeaf, StableOwnedWitnessSeal>? _stableWitnessSeals;
    private bool _stableWitnessRefused;

    private StableOwnedWitnessReceipt AssessOwnedStableWitness(IReadOnlyList<EcoQosStoredRecord> expected,
        IReadOnlyDictionary<WindowsJournalLeaf, Metadata> published)
    {
        if (_stableChild ? !WindowsOwnedEcoQosStableChildFixtureGate.Authorized :
            !WindowsOwnedEcoQosStableWitness.NativeObservationEnabled || !WindowsOwnedEcoQosJournalWitnessGate.Authorized)
            return WindowsOwnedEcoQosStableWitness.Refuse(StableOwnedWitnessRefusal.Unavailable);
        lock (_sync)
        {
            if (_closed || _poisoned || _stableWitnessRefused)
                return WindowsOwnedEcoQosStableWitness.Refuse(StableOwnedWitnessRefusal.Unavailable);
            StableOwnedWitnessReceipt Fail(StableOwnedWitnessRefusal why)
            { _stableWitnessRefused = true; return WindowsOwnedEcoQosStableWitness.Refuse(why); }
            try
            {
                if (expected is not { Count: >= 1 and <= 4 } || expected.Count != _files.Count || published.Count != expected.Count)
                    return Fail(StableOwnedWitnessRefusal.RecordSet);
                HashSet<WindowsJournalLeaf> seen = [];
                foreach (var row in expected)
                {
                    if (row is null || row.Slot != 1 || !Enum.IsDefined(row.Phase) ||
                        EcoQosJournalCodec.Decode(row.Bytes) is not { } decoded || decoded.Slot != row.Slot || decoded.Phase != row.Phase ||
                        !_files.TryGetValue(row.Phase, out var owned) || !CryptographicOperations.FixedTimeEquals(row.Bytes, owned.Bytes))
                        return Fail(StableOwnedWitnessRefusal.RecordSet);
                    var leaf = new WindowsJournalLeaf(WindowsJournalLeafKind.Record, row.Slot, row.Phase);
                    if (!seen.Add(leaf) || !published.TryGetValue(leaf, out var meta) || meta.Identity != owned.Identity ||
                        !ValidRecord(meta, row.Bytes.Length)) return Fail(StableOwnedWitnessRefusal.HeldMetadataUnconfirmed);
                }
                VerifyRoot();
                if (Inventory() is not { } before) return Fail(StableOwnedWitnessRefusal.InventoryIncomplete);
                VerifyRoot();
                List<StableOwnedWitnessRead> reads = [];
                List<(HeldRecord Record, SafeFileHandle Handle, string Path)> acquired = [];
                StableOwnedWitnessPoint Point(SafeFileHandle handle, string path) => new(
                    WindowsEcoQosHeldPathFixture.Inspect(handle, path, _diag, Stage.Journal), PrivateSecurity(handle, _owner, false, _diag));
                foreach (var row in expected)
                {
                    if (row is null || row.Slot != 1 || row.Bytes is not { Length: EcoQosJournalCodec.RecordBytes } ||
                        !Enum.IsDefined(row.Phase) || !_files.TryGetValue(row.Phase, out var owned))
                        return Fail(StableOwnedWitnessRefusal.RecordSet);
                    // Never acquire by name: both reads and all metadata/ACL observations use this
                    // exact retained SafeFileHandle from the original exclusive create.
                    string path = Path.Combine(RootPath, EcoQosLeaseJournal.Leaf(row.Slot, row.Phase));
                    var handle = owned.Stream.SafeFileHandle;
                    var leaf = new WindowsJournalLeaf(WindowsJournalLeafKind.Record, row.Slot, row.Phase);
                    var publication = published[leaf];
                    var a = Point(handle, path);
                    if (a.AclConfirmed != true) return Fail(StableOwnedWitnessRefusal.AclUnconfirmed);
                    if (a.Metadata != publication) return Fail(StableOwnedWitnessRefusal.HeldMetadataDrift);
                    byte[] first = new byte[EcoQosJournalCodec.RecordBytes];
                    WindowsEcoQosHeldPathFixture.ReadExact(handle, first, _diag, Stage.Journal, Check.FileRead);
                    var b = Point(handle, path);
                    if (b.AclConfirmed != true) return Fail(StableOwnedWitnessRefusal.AclUnconfirmed);
                    if (b.Metadata != publication) return Fail(StableOwnedWitnessRefusal.HeldMetadataDrift);
                    if (!CryptographicOperations.FixedTimeEquals(row.Bytes, first)) return Fail(StableOwnedWitnessRefusal.ExpectedBytesMismatch);
                    byte[] second = new byte[EcoQosJournalCodec.RecordBytes];
                    WindowsEcoQosHeldPathFixture.ReadExact(handle, second, _diag, Stage.Journal, Check.FileRead);
                    var c = Point(handle, path);
                    if (c.AclConfirmed != true) return Fail(StableOwnedWitnessRefusal.AclUnconfirmed);
                    if (c.Metadata != publication) return Fail(StableOwnedWitnessRefusal.HeldMetadataDrift);
                    if (!CryptographicOperations.FixedTimeEquals(row.Bytes, second)) return Fail(StableOwnedWitnessRefusal.ExpectedBytesMismatch);
                    acquired.Add((owned, handle, path));
                    reads.Add(new(leaf, owned.Identity, owned.Bytes, publication, [a, b, c], first, second));
                }
                VerifyRoot();
                if (Inventory() is not { } after) return Fail(StableOwnedWitnessRefusal.InventoryIncomplete);
                VerifyRoot();
                for (int i = 0; i < acquired.Count; i++)
                {
                    var (owned, handle, path) = acquired[i];
                    if (!ReferenceEquals(handle, owned.Stream.SafeFileHandle)) return Fail(StableOwnedWitnessRefusal.HeldMetadataUnconfirmed);
                    reads[i] = reads[i] with { Points = [.. reads[i].Points!, Point(handle, path)] };
                }
                VerifyRoot();
                var receipt = WindowsOwnedEcoQosStableWitness.Assess(true, _rootId, _anchor.DirectoryIdentity,
                    expected, before, after, reads, _stableWitnessSeals, out var seals);
                if (receipt.Status != StableOwnedWitnessStatus.StableCurrentBytes || seals is null)
                { _stableWitnessRefused = true; return receipt; }
                _stableWitnessSeals = seals; // only the private observation seal; no journal receipt
                return receipt;
            }
            catch (Exception ex) when (OrdinaryFailure(ex)) { return Fail(StableOwnedWitnessRefusal.ObservationFailed); }
        }
    }
}
