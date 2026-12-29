using System.Globalization;
using System.Runtime.InteropServices;
using Opti.Workflow.Adaptive.EcoQos;

namespace Opti.Tests;

// Closed engineering vocabulary only. Never accept arbitrary text, exceptions, identities, paths,
// owner/token/account values, contents or names. Native return statuses are kept separately from
// IO_STATUS_BLOCK details (the latter are only populated when documented output was successful).
internal enum OwnedEcoQosDiagStage { Gate, Path, Image, Journal, Acl, Directory, Child, Apply, Restore, Cleanup }
internal enum OwnedEcoQosDiagCheck
{
    Gate, PathShape, PathCanonical, DriveType, AncestorOpen, AncestorMetadata, AncestorIdentity, VolumeInfo, Ntfs,
    HandleClosed, HandleFlags, HandleInherited, FileId, FileIdUnknown, AttributeTag, StandardInfo, BasicInfo,
    MetadataShape, FinalPathApi, FinalPathShape, FinalPathMatch, ImageOpen, ImageMetadata, ImageRead, ImageDigest,
    JournalOwner, RootMetadata, RootIdentity, EmptyJournal, JournalRead, JournalCount, JournalPolicy,
    RelativeName, AclConvert, RelativeCreate, RelativeCreateIo, RelativeCreateInformation,
    AclQuery, AclSize, AclDecode, AclOwner, AclPresent, AclProtected, AclCount, AclAce, AclPrincipals,
    DirectoryQuery, DirectoryExtent, DirectoryIo, DirectoryEnd, DirectoryAbi, DirectoryDots, DirectoryMatch,
    FileMetadata, FileWrite, FileFlush, FileRead, FileReadback, FileRename, FileRenameIo, JournalWitness, JournalMemory,
    ParentPid, ParentBirth, ParentSession, ParentAccount, JobCreate, JobLimits, AttributeSize, AttributeInit,
    AttributeUpdate, StartupAbi, ProcessCreate, ChildHandle, ChildPid, ChildBirth, ChildLifetime, ChildJob,
    ChildWait, ChildSession, ChildToken, ChildAccount, ChildImage, ChildContext, PowerRead, PowerTuple,
    TransitionState, PowerWrite, Terminate, ExitWait, ExitCode, Managed, FileMetadataWitnessComparison
}
internal enum OwnedEcoQosDiagKind { Check, Win32, NtStatus, Win32Status, Wait, Value, Managed }
internal enum OwnedEcoQosDiagCounter
{
    Ancestors, AclQueries, RelativeCreates, ScanCalls, ScanPages, ScanBytes, NativeReads, NativeApply, NativeRestore, NativeRetire
}
internal enum OwnedEcoQosDiagFact { AclOwner, AclPresent, AclProtected, AclShape, ScanEnd, ScanAbi, ImageDigest, Ntfs, ChildCreated, ChildIdentity }

internal sealed class OwnedEcoQosFixtureDiagnostics
{
    private readonly object _sync = new();
    private sealed record Failure(OwnedEcoQosDiagStage Stage, OwnedEcoQosDiagCheck Check, OwnedEcoQosDiagKind Kind,
        uint? Code, uint? IoStatus, ulong? IoInformation)
    {
        private static string Hex(uint? value) => value?.ToString("x8", CultureInfo.InvariantCulture) ?? "u";
        internal string Token => $"{Stage}.{Check}.{Kind}.{Hex(Code)}.{Hex(IoStatus)}." +
            (IoInformation is { } info ? info > 65536 ? "over" : info.ToString(CultureInfo.InvariantCulture) : "u");
    }
    private Failure? _first, _cleanup;
    private int _cleanupDepth;
    private readonly int[] _counts = new int[10];
    private readonly bool?[] _facts = new bool?[10];
    private int? _aclAceCount;
    private EcoQosPowerTuple? _power;

    internal string FirstFailureToken { get { lock (_sync) return _first?.Token ?? "none"; } }
    internal string CleanupFailureToken { get { lock (_sync) return _cleanup?.Token ?? "none"; } }
    internal string ProgressToken
    {
        get
        {
            lock (_sync)
            {
                string C(OwnedEcoQosDiagCounter counter) => _counts[(int)counter] > Cap(counter) ? "over" : _counts[(int)counter].ToString(CultureInfo.InvariantCulture);
                string F(OwnedEcoQosDiagFact fact) => _facts[(int)fact] is { } v ? v ? "1" : "0" : "u";
                string A() => _aclAceCount is { } n ? n > 32 ? "over" : n.ToString(CultureInfo.InvariantCulture) : "u";
                string P() => _power is { } p ? $"{p.Version:x8}-{p.ControlMask:x8}-{p.StateMask:x8}" : "u";
                return string.Join(",", C(OwnedEcoQosDiagCounter.Ancestors), C(OwnedEcoQosDiagCounter.AclQueries),
                    F(OwnedEcoQosDiagFact.AclOwner), F(OwnedEcoQosDiagFact.AclPresent), F(OwnedEcoQosDiagFact.AclProtected), A(), F(OwnedEcoQosDiagFact.AclShape),
                    C(OwnedEcoQosDiagCounter.RelativeCreates), C(OwnedEcoQosDiagCounter.ScanCalls), C(OwnedEcoQosDiagCounter.ScanPages), C(OwnedEcoQosDiagCounter.ScanBytes),
                    F(OwnedEcoQosDiagFact.ScanEnd), F(OwnedEcoQosDiagFact.ScanAbi), C(OwnedEcoQosDiagCounter.NativeReads), C(OwnedEcoQosDiagCounter.NativeApply),
                    C(OwnedEcoQosDiagCounter.NativeRestore), C(OwnedEcoQosDiagCounter.NativeRetire), F(OwnedEcoQosDiagFact.ImageDigest),
                    F(OwnedEcoQosDiagFact.Ntfs), F(OwnedEcoQosDiagFact.ChildCreated), F(OwnedEcoQosDiagFact.ChildIdentity), P());
            }
        }
    }

    internal bool Fail(OwnedEcoQosDiagStage stage, OwnedEcoQosDiagCheck check, OwnedEcoQosDiagKind kind = OwnedEcoQosDiagKind.Check,
        uint? code = null, uint? ioStatus = null, ulong? ioInformation = null)
    {
        // No unknown enum or misleading code shape can enter a receipt. A native status can
        // supply IO output only if status is success; failure may leave that buffer undefined.
        if (!Enum.IsDefined(stage) || !Enum.IsDefined(check) || !Enum.IsDefined(kind) ||
            (kind is OwnedEcoQosDiagKind.Check or OwnedEcoQosDiagKind.Managed) != (code is null) ||
            (ioStatus is not null || ioInformation is not null) && (kind != OwnedEcoQosDiagKind.NtStatus || code != 0) ||
            check == OwnedEcoQosDiagCheck.FileMetadataWitnessComparison &&
                (stage != OwnedEcoQosDiagStage.Journal || kind != OwnedEcoQosDiagKind.Value ||
                    code is not { } mask || !OwnedEcoQosJournalWitnessComparison.IsFailureMask(mask)))
            throw new ArgumentException("Invalid fixture diagnostic shape.");
        lock (_sync)
        {
            var failure = new Failure(stage, check, kind, code, ioStatus, ioInformation);
            if (_cleanupDepth != 0) _cleanup ??= failure;
            else _first ??= failure;
        }
        return false;
    }

    // Call these directly adjacent to a documented SetLastError Win32 P/Invoke; no other call
    // or managed interop is performed before the cached last-error value is captured.
    internal bool Win32(bool success, OwnedEcoQosDiagStage stage, OwnedEcoQosDiagCheck check) =>
        success || Fail(stage, check, OwnedEcoQosDiagKind.Win32, unchecked((uint)Marshal.GetLastWin32Error()));
    internal IOException CheckError(OwnedEcoQosDiagStage stage, OwnedEcoQosDiagCheck check)
    {
        Fail(stage, check);
        return new IOException("Owned EcoQoS fixture check failed.");
    }

    internal void Count(OwnedEcoQosDiagCounter counter, int amount = 1)
    {
        if (!Enum.IsDefined(counter) || amount < 0) throw new ArgumentOutOfRangeException();
        lock (_sync) _counts[(int)counter] = (int)Math.Min(Cap(counter) + 1L, (long)_counts[(int)counter] + amount);
    }
    private static int Cap(OwnedEcoQosDiagCounter counter) => counter switch
        {
            OwnedEcoQosDiagCounter.Ancestors => 1024,
            OwnedEcoQosDiagCounter.RelativeCreates => 5,
            OwnedEcoQosDiagCounter.ScanBytes => 16_777_216,
            OwnedEcoQosDiagCounter.NativeApply or OwnedEcoQosDiagCounter.NativeRestore or OwnedEcoQosDiagCounter.NativeRetire => 1,
            _ => 4096,
        };
    internal void Fact(OwnedEcoQosDiagFact fact, bool? value)
    {
        if (!Enum.IsDefined(fact)) throw new ArgumentOutOfRangeException();
        lock (_sync) { if (_cleanupDepth == 0) _facts[(int)fact] = value; }
    }
    internal void AclAceCount(int? count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException();
        lock (_sync) { if (_cleanupDepth == 0) _aclAceCount = count is { } n ? Math.Min(n, 33) : null; }
    }
    internal void Power(EcoQosPowerTuple actual) { lock (_sync) { if (_cleanupDepth == 0) _power = actual; } }

    internal IDisposable CleanupScope()
    {
        lock (_sync) _cleanupDepth++;
        return new CleanupLease(this);
    }
    private sealed class CleanupLease(OwnedEcoQosFixtureDiagnostics sink) : IDisposable
    {
        private bool _closed;
        public void Dispose()
        {
            lock (sink._sync)
            {
                if (_closed) return; _closed = true; sink._cleanupDepth--;
            }
        }
    }
}
