using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Opti.Workflow.Adaptive.EcoQos;
using NativeIdentity = Opti.Tests.WindowsEcoQosHeldPathFixture.FileIdentity;
using Metadata = Opti.Tests.WindowsEcoQosHeldPathFixture.Metadata;
using Stage = Opti.Tests.OwnedEcoQosDiagStage;
using Check = Opti.Tests.OwnedEcoQosDiagCheck;
using Kind = Opti.Tests.OwnedEcoQosDiagKind;
using Counter = Opti.Tests.OwnedEcoQosDiagCounter;
using Fact = Opti.Tests.OwnedEcoQosDiagFact;

namespace Opti.Tests;

/// <summary>One actual owned Windows byte witness, ONLY for the opt-in hosted synthetic trial.
/// The existing synthetic in-memory journal supplies controller authority; actual files demonstrate
/// exclusive create, Flush(true), no-replace same-directory publication and exact readback, not
/// namespace crash durability. Memory custody stays explicitly synthetic. No auto-delete/reuse,
/// no user-selected paths, no production adapter, no overwrite or alternate storage fallback.</summary>
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsOwnedEcoQosJournalFixture : IEcoQosJournalDirectory, IDisposable
{
    private readonly object _sync = new();
    private readonly OwnedEcoQosFixtureDiagnostics _diag;
    private readonly EcoQosMemoryJournalFixture _memory = new();
    private readonly WindowsEcoQosHeldPathFixture _anchor;
    private readonly SafeFileHandle _directory;
    private readonly NativeIdentity _rootId;
    private readonly SecurityIdentifier _owner;
    private readonly string _name;
    private readonly Dictionary<EcoQosJournalPhase, HeldRecord> _files = [];
    private bool _poisoned, _closed;
    private readonly bool _stableChild;
    private readonly Dictionary<WindowsJournalLeaf, Metadata> _stablePublications = [];
    internal int StableCurrentByteChecks { get; private set; }
    internal uint StableObservedMask { get; private set; }
    internal int ActualWriteReadbacks { get; private set; }
    internal int ActualFileCount { get { lock (_sync) return _files.Count; } }
    internal bool NamespaceCrashDurabilityProved => false;
    private sealed record HeldRecord(FileStream Stream, NativeIdentity Identity, byte[] Bytes);

    private WindowsOwnedEcoQosJournalFixture(WindowsEcoQosHeldPathFixture anchor, SafeFileHandle directory,
        NativeIdentity id, string name, SecurityIdentifier owner, OwnedEcoQosFixtureDiagnostics diag, bool stableChild = false)
        => (_anchor, _directory, _rootId, _name, _owner, _diag, _stableChild) = (anchor, directory, id, name, owner, diag, stableChild);
    private string RootPath => Path.Combine(_anchor.DirectoryPath, _name);

    internal static WindowsOwnedEcoQosJournalFixture CreateAuthorized(OwnedEcoQosFixtureDiagnostics? diagnostics = null, bool stableChild = false)
    {
        var diag = diagnostics ?? new();
        if (!(stableChild ? WindowsOwnedEcoQosStableChildFixtureGate.Authorized : WindowsOwnedEcoQosFixtureGate.Authorized)) throw diag.CheckError(Stage.Gate, Check.Gate);
        WindowsEcoQosHeldPathFixture? anchor = null;
        SafeFileHandle? directory = null;
        WindowsOwnedEcoQosJournalFixture? result = null;
        try
        {
            anchor = WindowsEcoQosHeldPathFixture.OpenRunnerTemp(diag, stableChild);
            using var identity = WindowsIdentity.GetCurrent();
            SecurityIdentifier owner = identity.User ?? throw diag.CheckError(Stage.Journal, Check.JournalOwner);
            // One fresh exclusive random child; no adopting existing directories or path fallback.
            string name = "Opti.EcoQos.fixture-" + Guid.NewGuid().ToString("N");
            anchor.Verify();
            directory = CreateRelative(anchor.DirectoryHandle, name, owner, isDirectory: true, diag);
            var meta = WindowsEcoQosHeldPathFixture.Inspect(directory, Path.Combine(anchor.DirectoryPath, name), diag, Stage.Journal);
            if (!meta.Ordinary || !meta.Directory || meta.Identity.Volume != anchor.DirectoryIdentity.Volume)
                throw diag.CheckError(Stage.Journal, Check.RootMetadata);
            if (!PrivateSecurity(directory, owner, true, diag)) throw new IOException("Fixture root custody unavailable.");
            result = new(anchor, directory, meta.Identity, name, owner, diag, stableChild);
            anchor = null!; directory = null;
            if (result.ReadAll() is not { Count: 0 }) throw diag.CheckError(Stage.Journal, Check.EmptyJournal);
            return result;
        }
        catch { diag.Fail(Stage.Journal, Check.Managed, Kind.Managed); result?.Dispose(); throw; }
        finally
        {
            using var cleanup = diag.CleanupScope();
            try { directory?.Dispose(); anchor?.Dispose(); }
            catch (Exception ex) when (OrdinaryFailure(ex)) { diag.Fail(Stage.Cleanup, Check.Managed, Kind.Managed); throw; }
        }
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
                if (rows is null || rows.Count != _files.Count) { _diag.Fail(Stage.Journal, Check.JournalCount); _poisoned = true; return null; }
                if (!VerifyPhysical(rows)) { _poisoned = true; return null; }
                return rows;
            }
            catch (Exception ex) when (OrdinaryFailure(ex)) { _diag.Fail(Stage.Journal, Check.JournalRead, Kind.Managed); _poisoned = true; return null; }
        }
    }

    public bool TryPublish(int slot, EcoQosJournalPhase phase, ReadOnlyMemory<byte> record)
    {
        lock (_sync)
        {
            if (_stableChild && !WindowsOwnedEcoQosStableChildFixtureGate.Authorized)
                { _poisoned = true; return _diag.Fail(Stage.Gate, Check.Gate); }
            if (_closed || _poisoned || slot != 1 || !Enum.IsDefined(phase) ||
                record.Length != EcoQosJournalCodec.RecordBytes || _files.ContainsKey(phase) ||
                EcoQosJournalCodec.Decode(record.ToArray()) is not { Slot: 1 } decoded || decoded.Phase != phase) return _diag.Fail(Stage.Journal, Check.JournalPolicy);
            if (ReadAll() is null) return false;
            SafeFileHandle? file = null; FileStream? stream = null;
            try
            {
                VerifyRoot();
                byte[] bytes = record.ToArray();
                string leaf = EcoQosLeaseJournal.Leaf(slot, phase), stage = leaf + ".pending";
                file = CreateRelative(_directory, stage, _owner, isDirectory: false, _diag);
                var before = WindowsEcoQosHeldPathFixture.Inspect(file, Path.Combine(RootPath, stage), _diag, Stage.Journal);
                if (!ValidRecord(before, 0)) throw _diag.CheckError(Stage.Journal, Check.FileMetadata);
                if (!PrivateSecurity(file, _owner, false, _diag)) throw new IOException("Fixture file custody unavailable.");
                VerifyRoot();
                stream = new FileStream(file, FileAccess.ReadWrite, bufferSize: 1, isAsync: false); file = null;
                try { stream.Write(bytes); }
                catch (Exception ex) when (OrdinaryFailure(ex)) { _diag.Fail(Stage.Journal, Check.FileWrite, Kind.Managed); throw; }
                try { stream.Flush(flushToDisk: true); }
                catch (Exception ex) when (OrdinaryFailure(ex)) { _diag.Fail(Stage.Journal, Check.FileFlush, Kind.Managed); throw; }
                var actual = WindowsEcoQosHeldPathFixture.Inspect(stream.SafeFileHandle, Path.Combine(RootPath, stage), _diag, Stage.Journal);
                if (!ValidRecord(actual, bytes.Length) || actual.Identity != before.Identity) throw _diag.CheckError(Stage.Journal, Check.FileMetadata);
                if (!PrivateSecurity(stream.SafeFileHandle, _owner, false, _diag)) throw new IOException("Fixture staging identity unavailable.");
                VerifyRoot();
                var rename = WindowsJournalDirectoryAbi.BuildNoReplaceRenameBuffer(slot, phase) ??
                    throw _diag.CheckError(Stage.Journal, Check.FileRename);
                // No-replace FILE_RENAME_INFORMATION, exact same directory, only the held freshly
                // created file. Source DELETE right is required by rename; no deletion API is used.
                int renameStatus = NtSetInformationFile(stream.SafeFileHandle, out var io, rename, (uint)rename.Length, 10);
                if (renameStatus != 0)
                { _diag.Fail(Stage.Journal, Check.FileRename, Kind.NtStatus, unchecked((uint)renameStatus)); throw new IOException("Fixture namespace publication unavailable."); }
                if (io.Status != 0)
                { _diag.Fail(Stage.Journal, Check.FileRenameIo, Kind.NtStatus, 0, unchecked((uint)io.Status.ToInt64()), (ulong)io.Information); throw new IOException("Fixture namespace publication unavailable."); }
                var published = WindowsEcoQosHeldPathFixture.Inspect(stream.SafeFileHandle, Path.Combine(RootPath, leaf), _diag, Stage.Journal);
                if (!ValidRecord(published, bytes.Length) || published.Identity != before.Identity) throw _diag.CheckError(Stage.Journal, Check.FileMetadata);
                if (!PrivateSecurity(stream.SafeFileHandle, _owner, false, _diag)) throw new IOException("Fixture publication identity unavailable.");
                byte[] read = new byte[bytes.Length];
                WindowsEcoQosHeldPathFixture.ReadExact(stream.SafeFileHandle, read, _diag, Stage.Journal, Check.FileRead);
                if (!CryptographicOperations.FixedTimeEquals(read, bytes)) throw _diag.CheckError(Stage.Journal, Check.FileReadback);
                _files.Add(phase, new(stream, published.Identity, bytes)); stream = null;
                if (_stableChild) _stablePublications.Add(new(WindowsJournalLeafKind.Record, slot, phase), published);
                // The physical witness must agree *before* the synthetic receipt can be produced.
                var expected = _memory.ReadAll()!.Append(new EcoQosStoredRecord(slot, phase, bytes)).ToArray();
                if (!VerifyPhysical(expected)) throw new IOException("Fixture synthetic receipt unavailable.");
                if (!_memory.TryPublish(slot, phase, bytes)) throw _diag.CheckError(Stage.Journal, Check.JournalMemory);
                if (ReadAll() is null) throw new IOException("Fixture synthetic receipt unavailable.");
                ActualWriteReadbacks++;
                return true;
            }
            catch (Exception ex) when (OrdinaryFailure(ex))
            {
                _diag.Fail(Stage.Journal, Check.Managed, Kind.Managed);
                _poisoned = true;
                return false; // never retry, adopt or delete even an uncertain stage/record
            }
            finally
            {
                using var cleanup = _diag.CleanupScope();
                try { stream?.Dispose(); file?.Dispose(); }
                catch (Exception ex) when (OrdinaryFailure(ex)) { _diag.Fail(Stage.Cleanup, Check.Managed, Kind.Managed); throw; }
            }
        }
    }

    internal bool VerifyActualBytes() => (ReadAll() is { } rows && rows.Count == ActualFileCount &&
        rows.Count == ActualWriteReadbacks) || _diag.Fail(Stage.Journal, Check.JournalWitness);

    private bool ValidRecord(Metadata meta, int length) =>
        meta.Ordinary && !meta.Directory && meta.Length == length && meta.Identity.Volume == _rootId.Volume &&
        meta.Identity != _rootId && meta.Identity != _anchor.DirectoryIdentity;

    private void VerifyRoot()
    {
        _anchor.Verify();
        var meta = WindowsEcoQosHeldPathFixture.Inspect(_directory, RootPath, _diag, Stage.Journal);
        if (!meta.Ordinary || !meta.Directory || meta.Identity != _rootId) throw _diag.CheckError(Stage.Journal, Check.RootIdentity);
        if (!PrivateSecurity(_directory, _owner, true, _diag)) throw new IOException("Fixture root identity changed.");
    }

    // Keep the original strict verifier as-is, including for the empty preflight. The new
    // path grants only the current held synthetic fixture an in-memory receipt after full
    // stable current-byte assessment and exact immutable post-rename anchors. No fallback.
    private bool VerifyPhysical(IReadOnlyList<EcoQosStoredRecord> rows)
    {
        if (!_stableChild || rows.Count == 0) return VerifyActual(rows);
        if (!WindowsOwnedEcoQosStableChildFixtureGate.Authorized || _stablePublications.Count != rows.Count || StableCurrentByteChecks >= 4096)
            return _diag.Fail(Stage.Journal, Check.JournalWitness);
        var receipt = AssessOwnedStableWitness(rows, _stablePublications);
        if (!StableOwnedChildFixtureAdmission.CanConfirmSyntheticReceipt(receipt, rows.Count, _stableWitnessSeals?.Count ?? 0))
        {
            _stableWitnessRefused = true;
            return receipt.ComparisonMask is { } mask && OwnedEcoQosJournalWitnessComparison.IsFailureMask(mask)
                ? _diag.Fail(Stage.Journal, Check.FileMetadataWitnessComparison, Kind.Value, mask)
                : _diag.Fail(Stage.Journal, Check.JournalWitness);
        }
        StableCurrentByteChecks++;
        StableObservedMask |= receipt.ComparisonMask!.Value;
        return true;
    }

    private bool VerifyActual(IReadOnlyList<EcoQosStoredRecord> rows)
    {
        VerifyRoot();
        if (rows.Count != _files.Count || rows.Count > 4) return _diag.Fail(Stage.Journal, Check.JournalCount);
        if (Inventory() is not { } before) return false;
        int n = 0;
        foreach (var row in rows)
        {
            var key = new WindowsJournalLeaf(WindowsJournalLeafKind.Record, row.Slot, row.Phase);
            if (row.Slot != 1 || row.Bytes.Length != EcoQosJournalCodec.RecordBytes || !_files.TryGetValue(row.Phase, out var held) ||
                !before.TryGetValue(key, out var entry)) return _diag.Fail(Stage.Directory, Check.DirectoryMatch);
            string path = Path.Combine(RootPath, EcoQosLeaseJournal.Leaf(row.Slot, row.Phase));
            var meta = WindowsEcoQosHeldPathFixture.Inspect(held.Stream.SafeFileHandle, path, _diag, Stage.Journal);
            var mismatch = OwnedEcoQosJournalWitnessComparison.Compare(meta, row.Bytes.Length, _rootId,
                _anchor.DirectoryIdentity, held.Identity, entry);
            if (mismatch != OwnedEcoQosJournalWitnessMismatch.None)
                return _diag.Fail(Stage.Journal, Check.FileMetadataWitnessComparison, Kind.Value, (uint)mismatch);
            if (!PrivateSecurity(held.Stream.SafeFileHandle, _owner, false, _diag)) return false;
            byte[] bytes = new byte[row.Bytes.Length];
            WindowsEcoQosHeldPathFixture.ReadExact(held.Stream.SafeFileHandle, bytes, _diag, Stage.Journal, Check.FileRead);
            if (!CryptographicOperations.FixedTimeEquals(bytes, row.Bytes) ||
                !CryptographicOperations.FixedTimeEquals(bytes, held.Bytes) ||
                WindowsEcoQosHeldPathFixture.Inspect(held.Stream.SafeFileHandle, path, _diag, Stage.Journal) != meta)
                return _diag.Fail(Stage.Journal, Check.FileReadback);
            n++;
        }
        VerifyRoot();
        if (n != before.Values.Count(e => e.Leaf.Kind == WindowsJournalLeafKind.Record)) return _diag.Fail(Stage.Directory, Check.DirectoryMatch);
        if (Inventory() is not { } after) return false;
        if (after.Count != before.Count || before.Any(p => !after.TryGetValue(p.Key, out var value) || value != p.Value))
            return _diag.Fail(Stage.Directory, Check.DirectoryMatch);
        VerifyRoot();
        return true;
    }

    private Dictionary<WindowsJournalLeaf, WindowsJournalDirectoryEntry>? Inventory()
    {
        List<WindowsJournalDirectoryPage> pages = [];
        _diag.Fact(Fact.ScanEnd, null); _diag.Fact(Fact.ScanAbi, null);
        for (int i = 0; i < 7; i++) // 4 records + at most 2 dots + explicit end
        {
            byte[] buffer = new byte[4096];
            _diag.Count(Counter.ScanCalls);
            int status = NtQueryDirectoryFile(_directory, 0, 0, 0, out var io, buffer, (uint)buffer.Length,
                60, false, 0, i == 0); // FileIdExtdDirectoryInformation, unfiltered
            if (status == WindowsJournalDirectoryAbi.StatusNoMoreFiles) _diag.Fact(Fact.ScanEnd, true);
            // Preserve the original guards even when the API did not document returned IO fields.
            // Report IO details only for successful outer NTSTATUS (never guess a failed request's output).
            if (io.Information > (nuint)buffer.Length)
            {
                _diag.Fail(Stage.Directory, Check.DirectoryExtent, Kind.NtStatus, unchecked((uint)status),
                    status == 0 ? unchecked((uint)io.Status.ToInt64()) : null, status == 0 ? (ulong)io.Information : null);
                return null;
            }
            pages.Add(new(status, buffer[..(int)io.Information]));
            if (status == 0 && io.Information > 0) { _diag.Count(Counter.ScanPages); _diag.Count(Counter.ScanBytes, (int)io.Information); }
            if (status == WindowsJournalDirectoryAbi.StatusNoMoreFiles)
            {
                var decoded = WindowsJournalDirectoryAbi.ReadInventory(pages);
                bool accepted = decoded is { Count: <= 6 };
                _diag.Fact(Fact.ScanAbi, accepted);
                if (!accepted || decoded is null)
                { _diag.Fail(Stage.Directory, Check.DirectoryAbi, Kind.NtStatus, unchecked((uint)status)); return null; }
                foreach (var entry in decoded.Values)
                {
                    if (entry.Leaf.Kind == WindowsJournalLeafKind.Self &&
                        entry.FileId != new WindowsJournalFileId(_rootId.Low, _rootId.High) ||
                        entry.Leaf.Kind == WindowsJournalLeafKind.Parent && entry.FileId.IsKnown &&
                        entry.FileId != new WindowsJournalFileId(_anchor.DirectoryIdentity.Low, _anchor.DirectoryIdentity.High))
                    { _diag.Fail(Stage.Directory, Check.DirectoryDots); return null; }
                }
                return decoded;
            }
            if (status != 0 || io.Status != 0 || io.Information == 0)
            {
                _diag.Fact(Fact.ScanEnd, false);
                _diag.Fail(Stage.Directory, status == 0 ? Check.DirectoryIo : Check.DirectoryQuery, Kind.NtStatus, unchecked((uint)status),
                    status == 0 ? unchecked((uint)io.Status.ToInt64()) : null, status == 0 ? (ulong)io.Information : null);
                return null;
            }
        }
        _diag.Fact(Fact.ScanEnd, false);
        _diag.Fail(Stage.Directory, Check.DirectoryEnd);
        return null;
    }

    private static SafeFileHandle CreateRelative(SafeFileHandle parent, string leaf, SecurityIdentifier owner, bool isDirectory, OwnedEcoQosFixtureDiagnostics diag)
    {
        if (leaf.Length is < 1 or > 80 || leaf is "." or ".." || leaf.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-')))
            throw diag.CheckError(Stage.Journal, Check.RelativeName);
        nint text = Marshal.StringToHGlobalUni(leaf), name = 0, security = 0;
        bool retained = false;
        try
        {
            // New object only: exact protected owner+SYSTEM ACL, no modification of existing ACL.
            string flags = isDirectory ? "OICI" : "";
            string sddl = $"O:{owner.Value}D:P(A;{flags};FA;;;{owner.Value})(A;{flags};FA;;;SY)";
            if (!diag.Win32(ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out security, out _), Stage.Acl, Check.AclConvert))
                throw new IOException("Fixture private ACL unavailable.");
            if (security == 0) throw diag.CheckError(Stage.Acl, Check.AclConvert);
            var unicode = new UnicodeString { Length = checked((ushort)(leaf.Length * 2)), MaximumLength = checked((ushort)(leaf.Length * 2 + 2)), Buffer = text };
            name = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>()); Marshal.StructureToPtr(unicode, name, false);
            parent.DangerousAddRef(ref retained);
            var attrs = new ObjectAttributes { Length = Marshal.SizeOf<ObjectAttributes>(), RootDirectory = parent.DangerousGetHandle(), ObjectName = name,
                Attributes = 0x40 | 0x1000, SecurityDescriptor = security }; // OBJ_CASE_INSENSITIVE | OBJ_DONT_REPARSE
            // FILE_CREATE (2) fails if the name exists. Normal user-mode synchronous access only.
            uint access = isDirectory ? 0x001200A3u : 0xC0110000u; // directory list/add/traverse, or GENERIC_READ/WRITE + DELETE (rename) + SYNCHRONIZE on our fresh file only
            diag.Count(Counter.RelativeCreates);
            int status = NtCreateFile(out var file, access, ref attrs, out var io, 0, 0x80, isDirectory ? 3u : 1u,
                2, 0x20 | (isDirectory ? 1u : 0x40u), 0, 0);
            if (status != 0 || io.Status != 0 || io.Information != 2 || file is null || file.IsInvalid)
            {
                if (status != 0) diag.Fail(Stage.Journal, Check.RelativeCreate, Kind.NtStatus, unchecked((uint)status));
                else diag.Fail(Stage.Journal, io.Status != 0 ? Check.RelativeCreateIo : Check.RelativeCreateInformation,
                    Kind.NtStatus, 0, unchecked((uint)io.Status.ToInt64()), (ulong)io.Information);
                file?.Dispose(); throw new IOException("Fixture exclusive creation unavailable.");
            }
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

    private static bool PrivateSecurity(SafeFileHandle handle, SecurityIdentifier owner, bool directory, OwnedEcoQosFixtureDiagnostics diag)
    {
        nint descriptor = 0;
        diag.Count(Counter.AclQueries);
        diag.Fact(Fact.AclOwner, null); diag.Fact(Fact.AclPresent, null); diag.Fact(Fact.AclProtected, null);
        diag.Fact(Fact.AclShape, null); diag.AclAceCount(null);
        try
        {
            uint status = GetSecurityInfo(handle, 1, 5, out _, out _, out _, out _, out descriptor);
            if (status != 0) return diag.Fail(Stage.Acl, Check.AclQuery, Kind.Win32Status, status);
            if (descriptor == 0) return diag.Fail(Stage.Acl, Check.AclQuery);
            uint size = GetSecurityDescriptorLength(descriptor);
            if (size is < 20 or > 4096) return diag.Fail(Stage.Acl, Check.AclSize);
            byte[] bytes = new byte[size]; Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            var sd = new RawSecurityDescriptor(bytes, 0);
            bool ownerMatches = sd.Owner == owner;
            bool present = sd.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent);
            bool protectedAcl = sd.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected);
            diag.Fact(Fact.AclOwner, ownerMatches); diag.Fact(Fact.AclPresent, present); diag.Fact(Fact.AclProtected, protectedAcl);
            diag.AclAceCount(sd.DiscretionaryAcl?.Count);
            if (!ownerMatches) return diag.Fail(Stage.Acl, Check.AclOwner);
            if (!present) return diag.Fail(Stage.Acl, Check.AclPresent);
            if (!protectedAcl) return diag.Fail(Stage.Acl, Check.AclProtected);
            if (sd.DiscretionaryAcl is not { Count: 2 } acl) return diag.Fail(Stage.Acl, Check.AclCount);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            AceFlags expected = directory ? AceFlags.ContainerInherit | AceFlags.ObjectInherit : AceFlags.None;
            bool user = false, sys = false;
            foreach (GenericAce ace in acl)
            {
                if (ace is not CommonAce common || common.IsCallback || common.AceQualifier != AceQualifier.AccessAllowed ||
                    common.AceFlags != expected || common.AccessMask != 0x001F01FF)
                { diag.Fact(Fact.AclShape, false); return diag.Fail(Stage.Acl, Check.AclAce); }
                if (common.SecurityIdentifier == owner && !user) user = true;
                else if (common.SecurityIdentifier == system && !sys) sys = true;
                else { diag.Fact(Fact.AclShape, false); return diag.Fail(Stage.Acl, Check.AclPrincipals); }
            }
            bool valid = user && sys;
            diag.Fact(Fact.AclShape, valid);
            return valid || diag.Fail(Stage.Acl, Check.AclPrincipals);
        }
        catch (Exception ex) when (OrdinaryFailure(ex)) { diag.Fail(Stage.Acl, Check.AclDecode, Kind.Managed); throw; }
        finally { if (descriptor != 0) _ = LocalFree(descriptor); }
    }

    private static bool OrdinaryFailure(Exception ex) => ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException);
    public void Dispose()
    {
        lock (_sync)
        {
            if (_closed) return; _closed = true;
            using var cleanup = _diag.CleanupScope();
            try
            {
                foreach (var record in _files.Values) record.Stream.Dispose();
                _directory.Dispose(); _anchor.Dispose();
            }
            catch (Exception ex) when (OrdinaryFailure(ex)) { _diag.Fail(Stage.Cleanup, Check.Managed, Kind.Managed); throw; }
            // Disposable hosted runner owns cleanup; never delete, truncate or recurse in this fixture.
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct UnicodeString { public ushort Length, MaximumLength; public nint Buffer; }
    [StructLayout(LayoutKind.Sequential)] private struct ObjectAttributes { public int Length; public nint RootDirectory, ObjectName; public uint Attributes; public nint SecurityDescriptor, SecurityQualityOfService; }
    [StructLayout(LayoutKind.Sequential)] private struct IoStatusBlock { public nint Status; public nuint Information; }
    [DllImport("ntdll.dll", ExactSpelling = true)] private static extern int NtCreateFile(out SafeFileHandle file, uint access, ref ObjectAttributes attrs, out IoStatusBlock io, nint allocation, uint fileAttrs, uint share, uint disposition, uint options, nint ea, uint eaLength);
    [DllImport("ntdll.dll", ExactSpelling = true)] private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatusBlock io, byte[] info, uint length, int kind);
    [DllImport("ntdll.dll", ExactSpelling = true)] private static extern int NtQueryDirectoryFile(SafeFileHandle dir, nint evt, nint routine, nint context, out IoStatusBlock io, [Out]byte[] buffer, uint length, int kind, [MarshalAs(UnmanagedType.U1)]bool single, nint name, [MarshalAs(UnmanagedType.U1)]bool restart);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out nint descriptor, out uint size);
    [DllImport("advapi32.dll", ExactSpelling = true)] private static extern uint GetSecurityInfo(SafeFileHandle file, int type, uint info, out nint owner, out nint group, out nint dacl, out nint sacl, out nint descriptor);
    [DllImport("advapi32.dll", ExactSpelling = true)] private static extern uint GetSecurityDescriptorLength(nint descriptor);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern nint LocalFree(nint memory);
}
