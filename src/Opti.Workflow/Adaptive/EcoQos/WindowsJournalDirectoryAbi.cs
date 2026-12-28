using System.Buffers.Binary;
using System.Text;

namespace Opti.Workflow.Adaptive.EcoQos;

// Only the existing fixed journal vocabulary may cross this boundary. No pathname or raw
// unrecognized directory name is retained. These identifiers are transient local metadata.
internal enum WindowsJournalLeafKind { Record, Self, Parent }
internal readonly record struct WindowsJournalLeaf(WindowsJournalLeafKind Kind, int Slot = 0, EcoQosJournalPhase Phase = 0)
{
    internal static WindowsJournalLeaf? Parse(string name)
    {
        if (name == ".") return new(WindowsJournalLeafKind.Self);
        if (name == "..") return new(WindowsJournalLeafKind.Parent);
        for (int slot = 1; slot <= EcoQosLeaseJournal.MaximumLeases; slot++)
            foreach (var phase in Enum.GetValues<EcoQosJournalPhase>())
                if (string.Equals(name, EcoQosLeaseJournal.Leaf(slot, phase), StringComparison.Ordinal))
                    return new(WindowsJournalLeafKind.Record, slot, phase);
        return null;
    }
}

internal readonly record struct WindowsJournalFileId(ulong Low, ulong High)
{
    internal bool IsKnown => (Low | High) != 0;
    public override string ToString() => "Private file identity";
}
internal readonly record struct WindowsJournalFileIdentity(ulong VolumeSerial, WindowsJournalFileId FileId)
{
    internal bool IsKnown => VolumeSerial != 0 && FileId.IsKnown;
    public override string ToString() => "Private volume/file identity";
}

internal sealed record WindowsJournalDirectoryEntry(
    WindowsJournalLeaf Leaf, WindowsJournalFileId FileId, uint Attributes, long Length,
    long CreationTime, long LastWriteTime, long ChangeTime)
{
    public override string ToString() => "Private journal directory entry";
}
/// <summary>One already returned user-mode NtQueryDirectoryFile result. Data must contain exactly
/// IO_STATUS_BLOCK.Information returned bytes, not the allocated buffer or an inferred extent.</summary>
internal sealed record WindowsJournalDirectoryPage(int NtStatus, byte[] Data)
{
    public override string ToString() => "Private journal directory page";
}

/// <summary>Pure Windows x64 WDK buffer prerequisites. No native calls, handles, paths or writes.
/// Neither a valid buffer nor FILE_RENAME_INFORMATION implies ownership or durable publication.</summary>
internal static class WindowsJournalDirectoryAbi
{
    internal const int DirectoryHeaderBytes = 88; // FIELD_OFFSET(..., FileName)
    internal const int RenameHeaderBytesX64 = 20;
    internal const int RenameStructBytesX64 = 24;
    internal const int StatusSuccess = 0;
    internal const int StatusNoMoreFiles = unchecked((int)0x80000006);
    internal const uint AttributeDirectory = 0x10;
    internal const uint AttributeArchive = 0x20;
    internal const uint AttributeNormal = 0x80;
    internal const int MaxEntries = EcoQosLeaseJournal.MaximumRecords + 2;
    internal const int MaxPages = MaxEntries + 1; // one entry per page, plus explicit end
    internal const int MaxPageBytes = 16 * 1024;
    private const int MaxLeafBytes = 64;

    internal static bool IsOrdinaryFile(uint attributes) =>
        attributes is AttributeArchive or AttributeNormal;
    private static bool IsOrdinaryDirectory(uint attributes) =>
        attributes == AttributeDirectory || attributes == (AttributeDirectory | AttributeArchive);

    // Every page must be successful and complete; STATUS_SUCCESS with zero bytes does not
    // prove the end of enumeration. Require an explicit unfiltered end-of-scan receipt.
    internal static Dictionary<WindowsJournalLeaf, WindowsJournalDirectoryEntry>? ReadInventory(
        IReadOnlyList<WindowsJournalDirectoryPage>? pages)
    {
        if (pages is null || pages.Count is < 1 or > MaxPages) return null;
        int count = pages.Count;
        Dictionary<WindowsJournalLeaf, WindowsJournalDirectoryEntry> entries = [];
        HashSet<WindowsJournalFileId> recordIds = [];
        for (int i = 0; i < count; i++)
        {
            if (pages[i] is not { Data: { } data } page) return null;
            if (i == count - 1)
            {
                if (page.NtStatus != StatusNoMoreFiles || data.Length != 0 || count != pages.Count) return null;
                return entries;
            }
            if (page.NtStatus != StatusSuccess || data.Length is < DirectoryHeaderBytes or > MaxPageBytes ||
                !ReadPage(data, entries, recordIds)) return null;
        }
        return null;
    }

    private static bool ReadPage(ReadOnlySpan<byte> data, Dictionary<WindowsJournalLeaf, WindowsJournalDirectoryEntry> entries,
        HashSet<WindowsJournalFileId> recordIds)
    {
        int position = 0;
        while (position < data.Length)
        {
            if (entries.Count >= MaxEntries || data.Length - position < DirectoryHeaderBytes) return false;
            var row = data[position..];
            uint next = BinaryPrimitives.ReadUInt32LittleEndian(row);
            uint nameBytes = BinaryPrimitives.ReadUInt32LittleEndian(row[60..]);
            if (nameBytes is 0 or > MaxLeafBytes || (nameBytes & 1) != 0) return false;
            int required = DirectoryHeaderBytes + (int)nameBytes;
            int aligned = (required + 7) & ~7;
            // MS-FSCC permits alignment padding; do not interpret it as content or require
            // zero-filled bytes. This restricted reader accepts only the minimal alignment.
            if (row.Length < required || (next == 0 ? row.Length != required && row.Length != aligned :
                next != (uint)aligned || row.Length - aligned < DirectoryHeaderBytes)) return false;
            var leaf = WindowsJournalLeaf.Parse(Encoding.Unicode.GetString(row.Slice(DirectoryHeaderBytes, (int)nameBytes)));
            if (leaf is not { } key || entries.ContainsKey(key)) return false;
            uint attributes = BinaryPrimitives.ReadUInt32LittleEndian(row[56..]);
            uint ea = BinaryPrimitives.ReadUInt32LittleEndian(row[64..]);
            uint reparseTag = BinaryPrimitives.ReadUInt32LittleEndian(row[68..]);
            var id = new WindowsJournalFileId(BinaryPrimitives.ReadUInt64LittleEndian(row[72..]),
                BinaryPrimitives.ReadUInt64LittleEndian(row[80..]));
            long length = BinaryPrimitives.ReadInt64LittleEndian(row[40..]);
            long allocation = BinaryPrimitives.ReadInt64LittleEndian(row[48..]);
            long created = BinaryPrimitives.ReadInt64LittleEndian(row[8..]);
            long accessed = BinaryPrimitives.ReadInt64LittleEndian(row[16..]);
            long written = BinaryPrimitives.ReadInt64LittleEndian(row[24..]);
            long changed = BinaryPrimitives.ReadInt64LittleEndian(row[32..]);
            if (reparseTag != 0 || ea != 0 || length < 0 || allocation < 0 ||
                created < 0 || accessed < 0 || written < 0 || changed < 0) return false;
            if (key.Kind == WindowsJournalLeafKind.Record)
            {
                if (!IsOrdinaryFile(attributes) || length != EcoQosJournalCodec.RecordBytes ||
                    !id.IsKnown || !recordIds.Add(id) || recordIds.Count > EcoQosLeaseJournal.MaximumRecords) return false;
            }
            else if (!IsOrdinaryDirectory(attributes)) return false;
            entries.Add(key, new(key, id, attributes, length, created, written, changed));
            if (next == 0) return true;
            position += (int)next;
        }
        return false;
    }

    // FILE_RENAME_INFORMATION on x64, information class FileRenameInformation (10).
    // Only a fixed destination leaf in the existing directory; RootDirectory=NULL,
    // ReplaceIfExists=FALSE and no alternative rename flags. Source must later be a held,
    // independently owned staging file. Caller still needs normal rename rights; no native
    // submission, replacement, deletion, or namespace durability claim is made here.
    internal static byte[]? BuildNoReplaceRenameBuffer(int slot, EcoQosJournalPhase phase)
    {
        if (slot is < 1 or > EcoQosLeaseJournal.MaximumLeases || !Enum.IsDefined(phase)) return null;
        byte[] name = Encoding.Unicode.GetBytes(EcoQosLeaseJournal.Leaf(slot, phase));
        var buffer = new byte[RenameStructBytesX64 + name.Length];
        // BOOLEAN at 0 and HANDLE at 8 remain zero, including reserved padding.
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(16), (uint)name.Length);
        name.CopyTo(buffer, RenameHeaderBytesX64);
        return buffer;
    }
}
