using Opti.Workflow.Adaptive.EcoQos;
using NativeIdentity = Opti.Tests.WindowsEcoQosHeldPathFixture.FileIdentity;
using Metadata = Opti.Tests.WindowsEcoQosHeldPathFixture.Metadata;

namespace Opti.Tests;

// A fixed set of *comparison* results, not native return codes, field values, root cause,
// or new acceptance criteria. More than one mismatch may exist. Preserve every original
// VerifyActual conjunct; no equality is relaxed and no additional native observation occurs.
[Flags]
internal enum OwnedEcoQosJournalWitnessMismatch : uint
{
    None = 0,
    HeldNotOrdinary = 0x0001,
    HeldDirectory = 0x0002,
    HeldRecordLength = 0x0004,
    HeldRootVolume = 0x0008,
    HeldIsRoot = 0x0010,
    HeldIsParent = 0x0020,
    HeldRetainedIdentity = 0x0040,
    DirectoryFileId = 0x0080,
    DirectoryAttributes = 0x0100,
    DirectoryLength = 0x0200,
    DirectoryCreationTime = 0x0400,
    DirectoryLastWriteTime = 0x0800,
    DirectoryChangeTime = 0x1000,
}

internal static class OwnedEcoQosJournalWitnessComparison
{
    internal const uint KnownMask = 0x1FFF;
    internal static bool IsFailureMask(uint mask) => mask != 0 && (mask & ~KnownMask) == 0;

    // These are already acquired immutable value-only observations. The metadata structs are
    // nested in a Windows fixture, but their properties/equality are entirely native-free.
#pragma warning disable CA1416
    internal static OwnedEcoQosJournalWitnessMismatch Compare(Metadata meta, int length,
        NativeIdentity root, NativeIdentity parent, NativeIdentity retained, WindowsJournalDirectoryEntry entry)
    {
        var mismatch = OwnedEcoQosJournalWitnessMismatch.None;
        if (!meta.Ordinary) mismatch |= OwnedEcoQosJournalWitnessMismatch.HeldNotOrdinary;
        if (meta.Directory) mismatch |= OwnedEcoQosJournalWitnessMismatch.HeldDirectory;
        if (meta.Length != length) mismatch |= OwnedEcoQosJournalWitnessMismatch.HeldRecordLength;
        if (meta.Identity.Volume != root.Volume) mismatch |= OwnedEcoQosJournalWitnessMismatch.HeldRootVolume;
        if (meta.Identity == root) mismatch |= OwnedEcoQosJournalWitnessMismatch.HeldIsRoot;
        if (meta.Identity == parent) mismatch |= OwnedEcoQosJournalWitnessMismatch.HeldIsParent;
        if (meta.Identity != retained) mismatch |= OwnedEcoQosJournalWitnessMismatch.HeldRetainedIdentity;
        if (entry.FileId != new WindowsJournalFileId(meta.Identity.Low, meta.Identity.High))
            mismatch |= OwnedEcoQosJournalWitnessMismatch.DirectoryFileId;
        if (entry.Attributes != meta.Attributes) mismatch |= OwnedEcoQosJournalWitnessMismatch.DirectoryAttributes;
        if (entry.Length != meta.Length) mismatch |= OwnedEcoQosJournalWitnessMismatch.DirectoryLength;
        if (entry.CreationTime != meta.Created) mismatch |= OwnedEcoQosJournalWitnessMismatch.DirectoryCreationTime;
        if (entry.LastWriteTime != meta.Written) mismatch |= OwnedEcoQosJournalWitnessMismatch.DirectoryLastWriteTime;
        if (entry.ChangeTime != meta.Changed) mismatch |= OwnedEcoQosJournalWitnessMismatch.DirectoryChangeTime;
        return mismatch;
    }
#pragma warning restore CA1416
}
