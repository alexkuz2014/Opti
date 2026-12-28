using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Opti.Workflow.Adaptive.EcoQos;
using NativeIdentity = Opti.Tests.WindowsEcoQosHeldPathFixture.FileIdentity;
using Metadata = Opti.Tests.WindowsEcoQosHeldPathFixture.Metadata;

namespace Opti.Tests;

/// <summary>One actual owned Windows byte witness, ONLY for the opt-in hosted synthetic trial.
/// The existing synthetic in-memory journal supplies controller authority; actual files demonstrate
/// exclusive create, Flush(true), no-replace same-directory publication and exact readback, not
/// namespace crash durability. Memory custody stays explicitly synthetic. No auto-delete/reuse,
/// no user-selected paths, no production adapter, no overwrite or alternate storage fallback.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsOwnedEcoQosJournalFixture : IEcoQosJournalDirectory, IDisposable
{
    private readonly object _sync = new();
    private readonly EcoQosMemoryJournalFixture _memory = new();
    private readonly WindowsEcoQosHeldPathFixture _anchor;
    private readonly SafeFileHandle _directory;
    private readonly NativeIdentity _rootId;
    private readonly SecurityIdentifier _owner;
    private readonly string _name;
    private readonly Dictionary<EcoQosJournalPhase, HeldRecord> _files = [];
    private bool _poisoned, _closed;
    internal int ActualWriteReadbacks { get; private set; }
    internal int ActualFileCount { get { lock (_sync) return _files.Count; } }
    internal bool NamespaceCrashDurabilityProved => false;
    private sealed record HeldRecord(FileStream Stream, NativeIdentity Identity, byte[] Bytes);

    private WindowsOwnedEcoQosJournalFixture(WindowsEcoQosHeldPathFixture anchor, SafeFileHandle directory,
        NativeIdentity id, string name, SecurityIdentifier owner)
        => (_anchor, _directory, _rootId, _name, _owner) = (anchor, directory, id, name, owner);
    private string RootPath => Path.Combine(_anchor.DirectoryPath, _name);

    internal static WindowsOwnedEcoQosJournalFixture CreateAuthorized()
    {
        if (!WindowsOwnedEcoQosFixtureGate.Authorized) throw new IOException("Owned journal fixture not authorized.");
        var anchor = WindowsEcoQosHeldPathFixture.OpenRunnerTemp();
        SafeFileHandle? directory = null;
        WindowsOwnedEcoQosJournalFixture? result = null;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            SecurityIdentifier owner = identity.User ?? throw new IOException("Fixture owner unavailable.");
            // One fresh exclusive random child; no adopting existing directories or path fallback.
            string name = "Opti.EcoQos.fixture-" + Guid.NewGuid().ToString("N");
            anchor.Verify();
            directory = CreateRelative(anchor.DirectoryHandle, name, owner, isDirectory: true);
            var meta = WindowsEcoQosHeldPathFixture.Inspect(directory, Path.Combine(anchor.DirectoryPath, name));
            if (!meta.Ordinary || !meta.Directory || meta.Identity.Volume != anchor.DirectoryIdentity.Volume ||
                !PrivateSecurity(directory, owner, true)) throw new IOException("Fixture root custody unavailable.");
            result = new(anchor, directory, meta.Identity, name, owner);
            anchor = null!; directory = null;
            if (result.ReadAll() is not { Count: 0 }) throw new IOException("Fixture empty directory unavailable.");
            return result;
        }
        catch { result?.Dispose(); throw; }
        finally { directory?.Dispose(); anchor?.Dispose(); }
    }

    // The local synthetic journal's authority must never be confused with real Windows durability.
    public EcoQosJournalCustody Custody => EcoQosJournalCustody.SyntheticMemoryFixture;
    public IReadOnlyList<EcoQosStoredRecord>? ReadAll()
    {
        lock (_sync)
        {
            if (_poisoned || _closed) return null;
            try
            {
                var rows = _memory.ReadAll();
                if (rows is null || rows.Count != _files.Count || !VerifyActual(rows)) { _poisoned = true; return null; }
                return rows;
            }
            catch (Exception ex) when (OrdinaryFailure(ex)) { _poisoned = true; return null; }
        }
    }

    public bool TryPublish(int slot, EcoQosJournalPhase phase, ReadOnlyMemory<byte> record)
    {
        lock (_sync)
        {
            if (_closed || _poisoned || slot != 1 || !Enum.IsDefined(phase) ||
                record.Length != EcoQosJournalCodec.RecordBytes || _files.ContainsKey(phase) ||
                EcoQosJournalCodec.Decode(record.ToArray()) is not { Slot: 1 } decoded || decoded.Phase != phase ||
                ReadAll() is null) return false;
            SafeFileHandle? file = null; FileStream? stream = null;
            try
            {
                VerifyRoot();
                byte[] bytes = record.ToArray();
                string leaf = EcoQosLeaseJournal.Leaf(slot, phase), stage = leaf + ".pending";
                file = CreateRelative(_directory, stage, _owner, isDirectory: false);
                var before = WindowsEcoQosHeldPathFixture.Inspect(file, Path.Combine(RootPath, stage));
                if (!ValidRecord(before, 0) || !PrivateSecurity(file, _owner, false)) throw new IOException("Fixture file custody unavailable.");
                VerifyRoot();
                stream = new FileStream(file, FileAccess.ReadWrite, bufferSize: 1, isAsync: false); file = null;
                stream.Write(bytes); stream.Flush(flushToDisk: true);
                var actual = WindowsEcoQosHeldPathFixture.Inspect(stream.SafeFileHandle, Path.Combine(RootPath, stage));
                if (!ValidRecord(actual, bytes.Length) || actual.Identity != before.Identity || !PrivateSecurity(stream.SafeFileHandle, _owner, false))
                    throw new IOException("Fixture staging identity unavailable.");
                VerifyRoot();
                var rename = WindowsJournalDirectoryAbi.BuildNoReplaceRenameBuffer(slot, phase) ??
                    throw new IOException("Fixture rename unavailable.");
                // No-replace FILE_RENAME_INFORMATION, exact same directory, only the held freshly
                // created file. Source DELETE right is required by rename; no deletion API is used.
                if (NtSetInformationFile(stream.SafeFileHandle, out var io, rename, (uint)rename.Length, 10) != 0 || io.Status != 0)
                    throw new IOException("Fixture namespace publication unavailable.");
                var published = WindowsEcoQosHeldPathFixture.Inspect(stream.SafeFileHandle, Path.Combine(RootPath, leaf));
                if (!ValidRecord(published, bytes.Length) || published.Identity != before.Identity ||
                    !PrivateSecurity(stream.SafeFileHandle, _owner, false)) throw new IOException("Fixture publication identity unavailable.");
                byte[] read = new byte[bytes.Length];
                WindowsEcoQosHeldPathFixture.ReadExact(stream.SafeFileHandle, read);
                if (!CryptographicOperations.FixedTimeEquals(read, bytes)) throw new IOException("Fixture readback unavailable.");
                _files.Add(phase, new(stream, published.Identity, bytes)); stream = null;
                // The physical witness must agree *before* the synthetic receipt can be produced.
                var expected = _memory.ReadAll()!.Append(new EcoQosStoredRecord(slot, phase, bytes)).ToArray();
                if (!VerifyActual(expected) || !_memory.TryPublish(slot, phase, bytes) || ReadAll() is null)
                    throw new IOException("Fixture synthetic receipt unavailable.");
                ActualWriteReadbacks++;
                return true;
            }
            catch (Exception ex) when (OrdinaryFailure(ex))
            {
                _poisoned = true;
                return false; // never retry, adopt or delete even an uncertain stage/record
            }
            finally { stream?.Dispose(); file?.Dispose(); }
        }
    }

    internal bool VerifyActualBytes() => ReadAll() is { } rows && rows.Count == ActualFileCount &&
        rows.Count == ActualWriteReadbacks;

    private bool ValidRecord(Metadata meta, int length) =>
        meta.Ordinary && !meta.Directory && meta.Length == length && meta.Identity.Volume == _rootId.Volume &&
        meta.Identity != _rootId && meta.Identity != _anchor.DirectoryIdentity;

    private void VerifyRoot()
    {
        _anchor.Verify();
        var meta = WindowsEcoQosHeldPathFixture.Inspect(_directory, RootPath);
        if (!meta.Ordinary || !meta.Directory || meta.Identity != _rootId || !PrivateSecurity(_directory, _owner, true))
            throw new IOException("Fixture root identity changed.");
    }

    private bool VerifyActual(IReadOnlyList<EcoQosStoredRecord> rows)
    {
        VerifyRoot();
        if (rows.Count != _files.Count || rows.Count > 4 || Inventory() is not { } before) return false;
        int n = 0;
        foreach (var row in rows)
        {
            var key = new WindowsJournalLeaf(WindowsJournalLeafKind.Record, row.Slot, row.Phase);
            if (row.Slot != 1 || row.Bytes.Length != EcoQosJournalCodec.RecordBytes || !_files.TryGetValue(row.Phase, out var held) ||
                !before.TryGetValue(key, out var entry)) return false;
            string path = Path.Combine(RootPath, EcoQosLeaseJournal.Leaf(row.Slot, row.Phase));
            var meta = WindowsEcoQosHeldPathFixture.Inspect(held.Stream.SafeFileHandle, path);
            if (!ValidRecord(meta, row.Bytes.Length) || meta.Identity != held.Identity ||
                entry.FileId != new WindowsJournalFileId(meta.Identity.Low, meta.Identity.High) ||
                entry.Attributes != meta.Attributes || entry.Length != meta.Length ||
                entry.CreationTime != meta.Created || entry.LastWriteTime != meta.Written || entry.ChangeTime != meta.Changed ||
                !PrivateSecurity(held.Stream.SafeFileHandle, _owner, false)) return false;
            byte[] bytes = new byte[row.Bytes.Length];
            WindowsEcoQosHeldPathFixture.ReadExact(held.Stream.SafeFileHandle, bytes);
            if (!CryptographicOperations.FixedTimeEquals(bytes, row.Bytes) ||
                !CryptographicOperations.FixedTimeEquals(bytes, held.Bytes) ||
                WindowsEcoQosHeldPathFixture.Inspect(held.Stream.SafeFileHandle, path) != meta) return false;
            n++;
        }
        VerifyRoot();
        if (n != before.Values.Count(e => e.Leaf.Kind == WindowsJournalLeafKind.Record) ||
            Inventory() is not { } after || after.Count != before.Count ||
            before.Any(p => !after.TryGetValue(p.Key, out var value) || value != p.Value)) return false;
        VerifyRoot();
        return true;
    }

    private Dictionary<WindowsJournalLeaf, WindowsJournalDirectoryEntry>? Inventory()
    {
        List<WindowsJournalDirectoryPage> pages = [];
        for (int i = 0; i < 7; i++) // 4 records + at most 2 dots + explicit end
        {
            byte[] buffer = new byte[4096];
            int status = NtQueryDirectoryFile(_directory, 0, 0, 0, out var io, buffer, (uint)buffer.Length,
                60, false, 0, i == 0); // FileIdExtdDirectoryInformation, unfiltered
            if (io.Information > (nuint)buffer.Length) return null;
            pages.Add(new(status, buffer[..(int)io.Information]));
            if (status == WindowsJournalDirectoryAbi.StatusNoMoreFiles)
            {
                var decoded = WindowsJournalDirectoryAbi.ReadInventory(pages);
                if (decoded is null || decoded.Count > 6) return null;
                foreach (var entry in decoded.Values)
                {
                    if (entry.Leaf.Kind == WindowsJournalLeafKind.Self &&
                        entry.FileId != new WindowsJournalFileId(_rootId.Low, _rootId.High)) return null;
                    if (entry.Leaf.Kind == WindowsJournalLeafKind.Parent && entry.FileId.IsKnown &&
                        entry.FileId != new WindowsJournalFileId(_anchor.DirectoryIdentity.Low, _anchor.DirectoryIdentity.High)) return null;
                }
                return decoded;
            }
            if (status != 0 || io.Status != 0 || io.Information == 0) return null;
        }
        return null;
    }

    private static SafeFileHandle CreateRelative(SafeFileHandle parent, string leaf, SecurityIdentifier owner, bool isDirectory)
    {
        if (leaf.Length is < 1 or > 80 || leaf is "." or ".." || leaf.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-')))
            throw new IOException("Fixture leaf unavailable.");
        nint text = Marshal.StringToHGlobalUni(leaf), name = 0, security = 0;
        bool retained = false;
        try
        {
            // New object only: exact protected owner+SYSTEM ACL, no modification of existing ACL.
            string flags = isDirectory ? "OICI" : "";
            string sddl = $"O:{owner.Value}D:P(A;{flags};FA;;;{owner.Value})(A;{flags};FA;;;SY)";
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out security, out _) || security == 0)
                throw new IOException("Fixture private ACL unavailable.");
            var unicode = new UnicodeString { Length = checked((ushort)(leaf.Length * 2)), MaximumLength = checked((ushort)(leaf.Length * 2 + 2)), Buffer = text };
            name = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>()); Marshal.StructureToPtr(unicode, name, false);
            parent.DangerousAddRef(ref retained);
            var attrs = new ObjectAttributes { Length = Marshal.SizeOf<ObjectAttributes>(), RootDirectory = parent.DangerousGetHandle(), ObjectName = name,
                Attributes = 0x40 | 0x1000, SecurityDescriptor = security }; // OBJ_CASE_INSENSITIVE | OBJ_DONT_REPARSE
            // FILE_CREATE (2) fails if the name exists. Normal user-mode synchronous access only.
            uint access = isDirectory ? 0x001200A3u : 0xC0110000u; // directory list/add/traverse, or GENERIC_READ/WRITE + DELETE (rename) + SYNCHRONIZE on our fresh file only
            int status = NtCreateFile(out var file, access, ref attrs, out var io, 0, 0x80, isDirectory ? 3u : 1u,
                2, 0x20 | (isDirectory ? 1u : 0x40u), 0, 0);
            if (status != 0 || io.Status != 0 || io.Information != 2 || file is null || file.IsInvalid)
            { file?.Dispose(); throw new IOException("Fixture exclusive creation unavailable."); }
            return file;
        }
        finally
        {
            if (retained) parent.DangerousRelease();
            if (security != 0) _ = LocalFree(security);
            if (name != 0) Marshal.FreeHGlobal(name);
            Marshal.FreeHGlobal(text);
        }
    }

    private static bool PrivateSecurity(SafeFileHandle handle, SecurityIdentifier owner, bool directory)
    {
        nint descriptor = 0;
        try
        {
            if (GetSecurityInfo(handle, 1, 5, out _, out _, out _, out _, out descriptor) != 0 || descriptor == 0) return false;
            uint size = GetSecurityDescriptorLength(descriptor);
            if (size is < 20 or > 4096) return false;
            byte[] bytes = new byte[size]; Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            var sd = new RawSecurityDescriptor(bytes, 0);
            if (sd.Owner != owner || !sd.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent) ||
                !sd.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected) || sd.DiscretionaryAcl is not { Count: 2 } acl) return false;
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            AceFlags expected = directory ? AceFlags.ContainerInherit | AceFlags.ObjectInherit : AceFlags.None;
            bool user = false, sys = false;
            foreach (GenericAce ace in acl)
            {
                if (ace is not CommonAce common || common.IsCallback || common.AceQualifier != AceQualifier.AccessAllowed ||
                    common.AceFlags != expected || common.AccessMask != 0x001F01FF) return false;
                if (common.SecurityIdentifier == owner && !user) user = true;
                else if (common.SecurityIdentifier == system && !sys) sys = true;
                else return false;
            }
            return user && sys;
        }
        finally { if (descriptor != 0) _ = LocalFree(descriptor); }
    }

    private static bool OrdinaryFailure(Exception ex) => ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException);
    public void Dispose()
    {
        lock (_sync)
        {
            if (_closed) return; _closed = true;
            foreach (var record in _files.Values) record.Stream.Dispose();
            _directory.Dispose(); _anchor.Dispose();
            // Disposable hosted runner owns cleanup; never delete, truncate or recurse in this fixture.
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct UnicodeString { public ushort Length, MaximumLength; public nint Buffer; }
    [StructLayout(LayoutKind.Sequential)] private struct ObjectAttributes { public int Length; public nint RootDirectory, ObjectName; public uint Attributes; public nint SecurityDescriptor, SecurityQualityOfService; }
    [StructLayout(LayoutKind.Sequential)] private struct IoStatusBlock { public nint Status; public nuint Information; }
    [DllImport("ntdll.dll", ExactSpelling = true)] private static extern int NtCreateFile(out SafeFileHandle file, uint access, ref ObjectAttributes attrs, out IoStatusBlock io, nint allocation, uint fileAttrs, uint share, uint disposition, uint options, nint ea, uint eaLength);
    [DllImport("ntdll.dll", ExactSpelling = true)] private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatusBlock io, byte[] info, uint length, int kind);
    [DllImport("ntdll.dll", ExactSpelling = true)] private static extern int NtQueryDirectoryFile(SafeFileHandle dir, nint evt, nint routine, nint context, out IoStatusBlock io, [Out]byte[] buffer, uint length, int kind, [MarshalAs(UnmanagedType.U1)]bool single, nint name, [MarshalAs(UnmanagedType.U1)]bool restart);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out nint descriptor, out uint size);
    [DllImport("advapi32.dll", ExactSpelling = true)] private static extern uint GetSecurityInfo(SafeFileHandle file, int type, uint info, out nint owner, out nint group, out nint dacl, out nint sacl, out nint descriptor);
    [DllImport("advapi32.dll", ExactSpelling = true)] private static extern uint GetSecurityDescriptorLength(nint descriptor);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern nint LocalFree(nint memory);
}
