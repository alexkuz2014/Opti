using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Opti.Workflow.Adaptive.EcoQos;

namespace Opti.Tests;

/// <summary>Test-only ordinary Linux x64 filesystem proof inside a fresh owner-private directory.
/// No arbitrary path input, no deletion or production Windows custody claim. The in-memory identity
/// register belongs to this held fixture, so a new journal object can reread bytes but this does not
/// authenticate an arbitrary directory after an actual process/reboot. Nothing outside own fixture
/// is read for content or changed. Unsupported syscalls/filesystems refuse; no fallback.</summary>
internal sealed class EcoQosOwnedLinuxJournalFixture : IEcoQosJournalDirectory, IDisposable
{
    private const int ReadOnly = 0, ReadWrite = 2, CreateFlag = 0x40, Exclusive = 0x80,
        DirectoryOnly = 0x10000, NoFollow = 0x20000, CloseOnExec = 0x80000;
    private const int AtCurrentWorkingDirectory = -100, AtSymlinkNoFollow = 0x100, AtEmptyPath = 0x1000;
    private const uint BasicStats = 0x7ff, RequiredStats = 0x30f, RenameNoReplace = 1;
    private const int LockExclusive = 2, LockNonBlocking = 4;
    private const uint FileMode = 0x180, DirectoryMode = 0x1c0; // 0600/0700
    private const int Missing = 2;
    private const string FixedJournalDirectory = "Opti.EcoQos-lease-v1";
    private readonly object _sync = new();
    private readonly string _parentPath, _journalPath;
    private readonly SafeFileHandle _parent, _directory;
    private readonly FileIdentity _parentId, _directoryId;
    private readonly uint _owner;
    private readonly Dictionary<string, FileIdentity> _owned = new(StringComparer.Ordinal);
    private bool _disposed;

    internal static bool Supported => OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64;
    public EcoQosJournalCustody Custody => _disposed ? EcoQosJournalCustody.Unavailable : EcoQosJournalCustody.OwnedLinuxDirectoryFixture;

    private EcoQosOwnedLinuxJournalFixture(string parentPath, SafeFileHandle parent, SafeFileHandle directory, FileIdentity parentId, FileIdentity directoryId, uint owner)
    {
        _parentPath = parentPath; _journalPath = Path.Combine(parentPath, FixedJournalDirectory);
        _parent = parent; _directory = directory; _parentId = parentId; _directoryId = directoryId; _owner = owner;
    }

    internal static EcoQosOwnedLinuxJournalFixture Create()
    {
        if (!Supported) throw new PlatformNotSupportedException("Owned journal byte fixture is Linux x64 only.");
        var root = System.IO.Directory.CreateTempSubdirectory("opti-ecoqos-journal-").FullName;
        SafeFileHandle? parent = null, child = null;
        try
        {
            uint owner = GetEffectiveUserId();
            // CreateTempSubdirectory is exclusive; ordinary owner-only permissions must be observed,
            // not loosened by chmod. All later create/read/publish operations are held-relative.
            parent = OpenHandle(Open(root, ReadOnly | DirectoryOnly | NoFollow | CloseOnExec, 0));
            var p = DirectoryIdentity(parent, owner);
            if (PathIdentity(root, owner, directory: true) != p || !LocalFileSystem(parent)) throw Failure();
            if (MakeDirectoryAt(Fd(parent), FixedJournalDirectory, DirectoryMode) != 0) throw Failure();
            child = OpenHandle(OpenAt(Fd(parent), FixedJournalDirectory, ReadOnly | DirectoryOnly | NoFollow | CloseOnExec, 0));
            var c = DirectoryIdentity(child, owner);
            if (!SameDevice(p, c) || !LocalFileSystem(child) || Lock(Fd(child), LockExclusive | LockNonBlocking) != 0 ||
                Sync(Fd(child)) != 0 || Sync(Fd(parent)) != 0) throw Failure();
            var fixture = new EcoQosOwnedLinuxJournalFixture(root, parent, child, p, c, owner);
            if (!fixture.ValidScope()) throw Failure();
            parent = null; child = null;
            return fixture;
        }
        finally { child?.Dispose(); parent?.Dispose(); }
    }

    public IReadOnlyList<EcoQosStoredRecord>? ReadAll()
    {
        lock (_sync)
        {
            try
            {
                if (!ValidScope()) return null;
                // Bounded directory name-only inventory; no recursive walk, opening foreign objects,
                // or reading their contents. All actual file opens are held-relative NOFOLLOW.
                var names = System.IO.Directory.EnumerateFileSystemEntries(_journalPath).Take(EcoQosLeaseJournal.MaximumRecords + 1)
                    .Select(Path.GetFileName).ToArray();
                if (names.Length != _owned.Count || names.Length > EcoQosLeaseJournal.MaximumRecords || !ValidScope()) return null;
                List<EcoQosStoredRecord> result = [];
                foreach (var name in names)
                {
                    if (name is null || !_owned.TryGetValue(name, out var identity) || !TryLeaf(name, out int slot, out var phase)) return null;
                    var data = ReadOne(name, identity);
                    if (data is null) return null;
                    result.Add(new(slot, phase, data));
                }
                return ValidScope() ? result.AsReadOnly() : null;
            }
            catch (Exception ex) when (FileFailure(ex)) { return null; }
        }
    }

    public bool TryPublish(int slot, EcoQosJournalPhase phase, ReadOnlyMemory<byte> record)
    {
        lock (_sync)
        {
            try
            {
                if (record.Length != EcoQosJournalCodec.RecordBytes || ReadAll() is null || !ValidScope()) return false;
                string final = EcoQosLeaseJournal.Leaf(slot, phase), stage = final + ".pending";
                if (_owned.ContainsKey(final) || !MissingLeaf(final) || !MissingLeaf(stage)) return false;
                using var handle = OpenHandle(OpenAt(Fd(_directory), stage, ReadWrite | CreateFlag | Exclusive | NoFollow | CloseOnExec, FileMode));
                var id = RegularIdentity(handle, _owner, 0);
                if (!SameDevice(id, _directoryId) || NameIdentity(stage, 0) != id || !ValidScope()) return false;
                // Keep the original file descriptor through the no-replace publication; no path write.
                using var stream = new FileStream(handle, FileAccess.ReadWrite);
                stream.Write(record.Span); stream.Flush(flushToDisk: true); stream.Position = 0;
                byte[] readback = new byte[record.Length]; stream.ReadExactly(readback);
                if (!readback.AsSpan().SequenceEqual(record.Span) || stream.Length != record.Length ||
                    RegularIdentity(handle, _owner, record.Length) != id || NameIdentity(stage, record.Length) != id || !ValidScope()) return false;
                if (RenameAt2(Fd(_directory), stage, Fd(_directory), final, RenameNoReplace) != 0 || Sync(Fd(_directory)) != 0 ||
                    RegularIdentity(handle, _owner, record.Length) != id || NameIdentity(final, record.Length) != id || !MissingLeaf(stage) || !ValidScope()) return false;
                _owned.Add(final, id);
                return ReadOne(final, id) is { } bytes && bytes.AsSpan().SequenceEqual(record.Span) && ReadAll() is not null;
            }
            catch (Exception ex) when (FileFailure(ex)) { return false; } // leave any uncertain stage; never retry or delete
        }
    }

    // Deliberate synthetic fault injection on own held fixture only. No path argument and no external target.
    internal void TamperOwnedIntentByte()
    {
        lock (_sync)
        {
            string name = EcoQosLeaseJournal.Leaf(1, EcoQosJournalPhase.Intent);
            if (!ValidScope() || !_owned.TryGetValue(name, out var id)) throw Failure();
            using var handle = OpenHandle(OpenAt(Fd(_directory), name, ReadWrite | NoFollow | CloseOnExec, 0));
            if (RegularIdentity(handle, _owner, EcoQosJournalCodec.RecordBytes) != id || NameIdentity(name, EcoQosJournalCodec.RecordBytes) != id) throw Failure();
            using var stream = new FileStream(handle, FileAccess.ReadWrite);
            int first = stream.ReadByte(); if (first < 0) throw Failure();
            stream.Position = 0; stream.WriteByte((byte)(first ^ 1)); stream.Flush(true);
        }
    }
    internal void InjectForeignFixedRecord(byte[] bytes, bool stage = false)
    {
        lock (_sync)
        {
            string leaf = EcoQosLeaseJournal.Leaf(1, EcoQosJournalPhase.Intent) + (stage ? ".pending" : "");
            if (!ValidScope() || bytes.Length != EcoQosJournalCodec.RecordBytes || !MissingLeaf(leaf)) throw Failure();
            using var handle = OpenHandle(OpenAt(Fd(_directory), leaf, ReadWrite | CreateFlag | Exclusive | NoFollow | CloseOnExec, FileMode));
            var id = RegularIdentity(handle, _owner, 0);
            if (!SameDevice(id, _directoryId) || NameIdentity(leaf, 0) != id) throw Failure();
            using var stream = new FileStream(handle, FileAccess.Write); stream.Write(bytes); stream.Flush(true);
            if (RegularIdentity(handle, _owner, bytes.Length) != id || NameIdentity(leaf, bytes.Length) != id || Sync(Fd(_directory)) != 0) throw Failure();
            // Intentionally not registered: valid-looking foreign bytes have no custody proof.
        }
    }
    internal void InjectOwnHardlink()
    {
        lock (_sync)
        {
            string existing = EcoQosLeaseJournal.Leaf(1, EcoQosJournalPhase.Intent), other = EcoQosLeaseJournal.Leaf(1, EcoQosJournalPhase.Applied);
            if (!ValidScope() || !_owned.TryGetValue(existing, out var id) || NameIdentity(existing, EcoQosJournalCodec.RecordBytes) != id || !MissingLeaf(other) ||
                LinkAt(Fd(_directory), existing, Fd(_directory), other, 0) != 0 || Sync(Fd(_directory)) != 0) throw Failure();
            // Both are our synthetic fixture objects; verify real same inode/device and link count of two.
            if (StatX(Fd(_directory), existing, AtSymlinkNoFollow, BasicStats, out var a) != 0 ||
                StatX(Fd(_directory), other, AtSymlinkNoFollow, BasicStats, out var b) != 0 ||
                !Known(a) || !Known(b) || a.Links != 2 || b.Links != 2 || Identity(a) != id || Identity(b) != id) throw Failure();
        }
    }
    internal void InjectOwnSymlink()
    {
        lock (_sync)
        {
            string existing = EcoQosLeaseJournal.Leaf(1, EcoQosJournalPhase.Intent), other = EcoQosLeaseJournal.Leaf(1, EcoQosJournalPhase.Applied);
            if (!ValidScope() || !_owned.TryGetValue(existing, out var id) || NameIdentity(existing, EcoQosJournalCodec.RecordBytes) != id || !MissingLeaf(other) ||
                SymLinkAt(existing, Fd(_directory), other) != 0 || Sync(Fd(_directory)) != 0) throw Failure();
            if (StatX(Fd(_directory), other, AtSymlinkNoFollow, BasicStats, out var status) != 0 || !Known(status) || (status.Mode & 0xf000) != 0xa000 || status.Uid != _owner) throw Failure();
        }
    }
    internal bool ExclusiveCooperativeLockHeld()
    {
        lock (_sync)
        {
            if (!ValidScope()) return false;
            using var another = OpenHandle(OpenAt(Fd(_parent), FixedJournalDirectory, ReadOnly | DirectoryOnly | NoFollow | CloseOnExec, 0));
            return DirectoryIdentity(another, _owner) == _directoryId && Lock(Fd(another), LockExclusive | LockNonBlocking) != 0 && Marshal.GetLastPInvokeError() == 11;
        }
    }

    private byte[]? ReadOne(string name, FileIdentity expected)
    {
        if (!ValidScope() || NameIdentity(name, EcoQosJournalCodec.RecordBytes) != expected) return null;
        using var handle = OpenHandle(OpenAt(Fd(_directory), name, ReadOnly | NoFollow | CloseOnExec, 0));
        if (RegularIdentity(handle, _owner, EcoQosJournalCodec.RecordBytes) != expected) return null;
        using var stream = new FileStream(handle, FileAccess.Read);
        byte[] data = new byte[EcoQosJournalCodec.RecordBytes]; stream.ReadExactly(data);
        return stream.ReadByte() == -1 && RegularIdentity(handle, _owner, data.Length) == expected &&
            NameIdentity(name, data.Length) == expected && ValidScope() ? data : null;
    }
    private bool ValidScope() => !_disposed && DirectoryIdentity(_parent, _owner) == _parentId && DirectoryIdentity(_directory, _owner) == _directoryId &&
        PathIdentity(_parentPath, _owner, directory: true) == _parentId && PathIdentity(_journalPath, _owner, directory: true) == _directoryId &&
        StatX(Fd(_parent), FixedJournalDirectory, AtSymlinkNoFollow, BasicStats, out var d) == 0 && ValidDirectory(d, _owner) && Identity(d) == _directoryId;
    private bool MissingLeaf(string leaf) => StatX(Fd(_directory), leaf, AtSymlinkNoFollow, BasicStats, out _) != 0 && Marshal.GetLastPInvokeError() == Missing;
    private FileIdentity NameIdentity(string leaf, int bytes) => StatX(Fd(_directory), leaf, AtSymlinkNoFollow, BasicStats, out var s) == 0 && ValidFile(s, _owner, bytes) ? Identity(s) : throw Failure();
    private static FileIdentity PathIdentity(string path, uint owner, bool directory) => StatX(AtCurrentWorkingDirectory, path, AtSymlinkNoFollow, BasicStats, out var s) == 0 && directory && ValidDirectory(s, owner) ? Identity(s) : throw Failure();
    private static FileIdentity DirectoryIdentity(SafeFileHandle h, uint owner) => StatX(Fd(h), "", AtEmptyPath | AtSymlinkNoFollow, BasicStats, out var s) == 0 && ValidDirectory(s, owner) ? Identity(s) : throw Failure();
    private static FileIdentity RegularIdentity(SafeFileHandle h, uint owner, int bytes) => StatX(Fd(h), "", AtEmptyPath | AtSymlinkNoFollow, BasicStats, out var s) == 0 && ValidFile(s, owner, bytes) ? Identity(s) : throw Failure();
    private static bool Known(StatXInfo s) => (s.Mask & RequiredStats) == RequiredStats && s.Inode != 0;
    private static bool ValidDirectory(StatXInfo s, uint owner) => Known(s) && s.Uid == owner && s.Links > 0 && (s.Mode & 0xf000) == 0x4000 && (s.Mode & 0xfff) == DirectoryMode;
    private static bool ValidFile(StatXInfo s, uint owner, int bytes) => Known(s) && s.Uid == owner && s.Links == 1 && (s.Mode & 0xf000) == 0x8000 && (s.Mode & 0xfff) == FileMode && s.Size == (ulong)bytes;
    private static bool SameDevice(FileIdentity a, FileIdentity b) => a.DevMajor == b.DevMajor && a.DevMinor == b.DevMinor;
    private static FileIdentity Identity(StatXInfo s) => new(s.DevMajor, s.DevMinor, s.Inode, s.Uid);
    private static bool LocalFileSystem(SafeFileHandle handle) => FileSystemStats(Fd(handle), out var s) == 0 && s.Type is 0xef53 or 0x58465342 or 0x9123683e;
    private static bool TryLeaf(string name, out int slot, out EcoQosJournalPhase phase)
    {
        for (slot = 1; slot <= EcoQosLeaseJournal.MaximumLeases; slot++)
            foreach (var p in Enum.GetValues<EcoQosJournalPhase>()) if (EcoQosLeaseJournal.Leaf(slot, p) == name) { phase = p; return true; }
        slot = 0; phase = default; return false;
    }
    private readonly record struct FileIdentity(uint DevMajor, uint DevMinor, ulong Inode, uint Uid);
    private static SafeFileHandle OpenHandle(int fd) => fd < 0 ? throw Failure() : new SafeFileHandle((IntPtr)fd, ownsHandle: true);
    private static int Fd(SafeFileHandle handle) => handle.IsClosed || handle.IsInvalid ? throw Failure() : checked((int)handle.DangerousGetHandle());
    private static IOException Failure() => new("Owned Linux journal fixture custody or publication not confirmed.");
    private static bool FileFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or EntryPointNotFoundException or DllNotFoundException;
    public void Dispose() { lock (_sync) { _disposed = true; _directory.Dispose(); _parent.Dispose(); } } // no deletion, only closes owned handles

    // Stable Linux x64 statx layout (documented u32/u64 offsets); no platform-general struct guess.
    [StructLayout(LayoutKind.Explicit, Size = 256)] private struct StatXInfo
    {
        [FieldOffset(0)] internal uint Mask; [FieldOffset(16)] internal uint Links; [FieldOffset(20)] internal uint Uid;
        [FieldOffset(28)] internal ushort Mode; [FieldOffset(32)] internal ulong Inode; [FieldOffset(40)] internal ulong Size;
        [FieldOffset(136)] internal uint DevMajor; [FieldOffset(140)] internal uint DevMinor;
    }
    [StructLayout(LayoutKind.Explicit, Size = 128)] private struct StatFsInfo { [FieldOffset(0)] internal long Type; }
    [DllImport("libc", EntryPoint = "open", SetLastError = true)] private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mode);
    [DllImport("libc", EntryPoint = "openat", SetLastError = true)] private static extern int OpenAt(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags, uint mode);
    [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)] private static extern int MakeDirectoryAt(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, uint mode);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)] private static extern int StatX(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags, uint mask, out StatXInfo info);
    [DllImport("libc", EntryPoint = "fstatfs", SetLastError = true)] private static extern int FileSystemStats(int fd, out StatFsInfo info);
    [DllImport("libc", EntryPoint = "geteuid")] private static extern uint GetEffectiveUserId();
    [DllImport("libc", EntryPoint = "flock", SetLastError = true)] private static extern int Lock(int fd, int operation);
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)] private static extern int Sync(int fd);
    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)] private static extern int RenameAt2(int oldDir, [MarshalAs(UnmanagedType.LPUTF8Str)] string oldName, int newDir, [MarshalAs(UnmanagedType.LPUTF8Str)] string newName, uint flags);
    [DllImport("libc", EntryPoint = "linkat", SetLastError = true)] private static extern int LinkAt(int oldDir, [MarshalAs(UnmanagedType.LPUTF8Str)] string oldName, int newDir, [MarshalAs(UnmanagedType.LPUTF8Str)] string newName, int flags);
    [DllImport("libc", EntryPoint = "symlinkat", SetLastError = true)] private static extern int SymLinkAt([MarshalAs(UnmanagedType.LPUTF8Str)] string target, int newDir, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
}
