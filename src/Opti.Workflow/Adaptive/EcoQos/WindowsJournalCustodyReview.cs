namespace Opti.Workflow.Adaptive.EcoQos;

[Flags]
internal enum WindowsJournalRootFacts
{
    None = 0,
    WindowsX64LocalFixedNtfs = 1,
    CurrentAccountLocalAppDataKnownFolder = 2,
    FixedOwnedDirectoryHeldRelative = 4,
    AllAncestorsHeldNoReparse = 8,
    OwnerAndRestrictedDaclVerified = 16,
    CooperativeExclusiveOwnerLockHeld = 32,
    UnfilteredRestartScans = 64,
    AllRecordHandlesHeldWithoutShareWriteOrDelete = 128,
    Required = WindowsX64LocalFixedNtfs | CurrentAccountLocalAppDataKnownFolder | FixedOwnedDirectoryHeldRelative |
        AllAncestorsHeldNoReparse | OwnerAndRestrictedDaclVerified | CooperativeExclusiveOwnerLockHeld |
        UnfilteredRestartScans | AllRecordHandlesHeldWithoutShareWriteOrDelete
}
internal sealed record WindowsJournalRootObservation(
    WindowsJournalFileIdentity DirectoryBefore, WindowsJournalFileIdentity DirectoryAfter,
    WindowsJournalFileIdentity ParentBefore, WindowsJournalFileIdentity ParentAfter, WindowsJournalRootFacts Facts)
{
    public override string ToString() => "Private journal root observation";
}
[Flags]
internal enum WindowsJournalLeafFacts
{
    None = 0,
    ExactHeldRelativeLeaf = 1,
    CurrentOwnerRestrictedDacl = 2,
    UnnamedOrdinaryDataStreamOnly = 4,
    SameHeldHandleBracket = 8,
    Required = ExactHeldRelativeLeaf | CurrentOwnerRestrictedDacl | UnnamedOrdinaryDataStreamOnly | SameHeldHandleBracket
}
internal sealed record WindowsJournalHandleObservation(
    WindowsJournalFileIdentity Identity, WindowsJournalFileIdentity Parent,
    uint Attributes, uint ReparseTag, uint LinkCount, bool DeletePending, bool IsDirectory, long Length,
    long CreationTime, long LastWriteTime, long ChangeTime, WindowsJournalLeafFacts Facts)
{
    public override string ToString() => "Private held-file observation";
}
internal sealed record WindowsJournalReadObservation(
    WindowsJournalLeaf Leaf, WindowsJournalHandleObservation Before, WindowsJournalHandleObservation After, byte[] Bytes)
{
    public override string ToString() => "Private journal read observation";
}
internal enum WindowsJournalReviewStatus { UnsafeOrIncomplete, CanonicalInventoryOnlyDurabilityUnverified }
internal sealed record WindowsJournalReviewResult(WindowsJournalReviewStatus Status, int? CanonicalRecordCount = null)
{
    // This prerequisite cannot become a journal receipt, even with entirely matching observations.
    internal bool CanPublish => false;
}

/// <summary>Pure validation of a future trusted local provider's bracketed observations.
/// The facts are assertions for this validation, not acquired Windows evidence. No caller assertion
/// can promote storage to durable custody. No journal contents, paths or raw identifiers leave this
/// result; the existing journal still owns lifecycle/phase validation when durable storage exists.</summary>
internal static class WindowsJournalCustodyReview
{
    // Deliberately unavailable until a supported held-relative Windows namespace durability
    // sequence and actual scoped native custody have been independently established.
    internal static IEcoQosJournalDirectory? CreateProductionDirectory() => null;

    internal static WindowsJournalReviewResult Review(
        WindowsJournalRootObservation? root,
        IReadOnlyList<WindowsJournalDirectoryPage>? before,
        IReadOnlyList<WindowsJournalDirectoryPage>? after,
        IReadOnlyList<WindowsJournalReadObservation>? records)
    {
        if (root is null || root.Facts != WindowsJournalRootFacts.Required ||
            !root.DirectoryBefore.IsKnown || !root.ParentBefore.IsKnown ||
            root.DirectoryBefore != root.DirectoryAfter || root.ParentBefore != root.ParentAfter ||
            root.DirectoryBefore == root.ParentBefore ||
            root.DirectoryBefore.VolumeSerial != root.ParentBefore.VolumeSerial ||
            records is null || records.Count is < 0 or > EcoQosLeaseJournal.MaximumRecords) return Unsafe();
        if (WindowsJournalDirectoryAbi.ReadInventory(before) is not { } first ||
            WindowsJournalDirectoryAbi.ReadInventory(after) is not { } last ||
            first.Count != last.Count || first.Any(pair => !last.TryGetValue(pair.Key, out var value) || pair.Value != value))
            return Unsafe();

        foreach (var entry in first.Values)
        {
            if (entry.Leaf.Kind == WindowsJournalLeafKind.Self && entry.FileId != root.DirectoryBefore.FileId ||
                entry.Leaf.Kind == WindowsJournalLeafKind.Parent && entry.FileId.IsKnown && entry.FileId != root.ParentBefore.FileId)
                return Unsafe();
            if (entry.Leaf.Kind == WindowsJournalLeafKind.Record &&
                (entry.FileId == root.DirectoryBefore.FileId || entry.FileId == root.ParentBefore.FileId))
                return Unsafe();
        }

        int count = records.Count;
        if (count != first.Values.Count(e => e.Leaf.Kind == WindowsJournalLeafKind.Record)) return Unsafe();
        HashSet<WindowsJournalLeaf> seen = [];
        for (int i = 0; i < count; i++)
        {
            if (records[i] is not { Before: { } pre, After: { } post, Bytes: { Length: EcoQosJournalCodec.RecordBytes } bytes } read ||
                read.Leaf.Kind != WindowsJournalLeafKind.Record || !seen.Add(read.Leaf) ||
                !first.TryGetValue(read.Leaf, out var entry) || pre != post ||
                !Matches(pre, root.DirectoryBefore, entry)) return Unsafe();
            // The existing strict binary format verifies corruption, not authenticity.
            if (EcoQosJournalCodec.Decode(bytes) is not { } decoded ||
                decoded.Slot != read.Leaf.Slot || decoded.Phase != read.Leaf.Phase) return Unsafe();
        }
        if (count != records.Count) return Unsafe();
        return new(WindowsJournalReviewStatus.CanonicalInventoryOnlyDurabilityUnverified, count);
    }

    private static bool Matches(WindowsJournalHandleObservation file, WindowsJournalFileIdentity parent,
        WindowsJournalDirectoryEntry entry) =>
        file.Facts == WindowsJournalLeafFacts.Required && file.Identity.IsKnown &&
        file.Identity == new WindowsJournalFileIdentity(parent.VolumeSerial, entry.FileId) && file.Parent == parent &&
        !file.IsDirectory && !file.DeletePending && file.LinkCount == 1 && file.ReparseTag == 0 &&
        WindowsJournalDirectoryAbi.IsOrdinaryFile(file.Attributes) && file.Attributes == entry.Attributes &&
        file.Length == entry.Length && file.CreationTime == entry.CreationTime &&
        file.LastWriteTime == entry.LastWriteTime && file.ChangeTime == entry.ChangeTime;

    private static WindowsJournalReviewResult Unsafe() => new(WindowsJournalReviewStatus.UnsafeOrIncomplete);
}
