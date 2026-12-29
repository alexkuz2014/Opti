using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Stage = Opti.Tests.OwnedEcoQosDiagStage;
using Check = Opti.Tests.OwnedEcoQosDiagCheck;
using Kind = Opti.Tests.OwnedEcoQosDiagKind;
using Counter = Opti.Tests.OwnedEcoQosDiagCounter;
using Fact = Opti.Tests.OwnedEcoQosDiagFact;

namespace Opti.Tests;

/// <summary>Test-only normal-access local NTFS anchor. Every fixed drive/path ancestor is held
/// without share-delete, no reparse traversal, no alternate path, no owner/system privilege change.
/// The trusted disposable CI checkout/runner location is a prerequisite, not a local-user facility.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsEcoQosHeldPathFixture : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct FileIdentity(ulong Volume, ulong Low, ulong High)
    {
        internal bool Known => Volume != 0 && (Low | High) != 0;
        public override string ToString() => "Private fixture file identity";
    }
    internal readonly record struct Metadata(FileIdentity Identity, uint Attributes, uint ReparseTag, uint Links,
        bool DeletePending, bool Directory, long Length, long Created, long Written, long Changed)
    {
        internal bool Ordinary => Identity.Known && ReparseTag == 0 && !DeletePending &&
            (Directory ? Attributes is 0x10 or 0x30 : Links == 1 && Attributes is 0x20 or 0x80);
        public override string ToString() => "Private fixture file metadata";
    }
    private sealed record Held(SafeFileHandle Handle, string Path, FileIdentity Identity);
    private readonly List<Held> _directories = [];
    private readonly OwnedEcoQosFixtureDiagnostics _diag;
    private Held? _image;
    private Metadata? _imageMetadata;
    private byte[]? _imageSha;
    internal string DirectoryPath => _directories[^1].Path;
    internal SafeFileHandle DirectoryHandle => _directories[^1].Handle;
    internal FileIdentity DirectoryIdentity => _directories[^1].Identity;
    internal string ImagePath => _image?.Path ?? throw new IOException("Fixture image unavailable.");

    private WindowsEcoQosHeldPathFixture(OwnedEcoQosFixtureDiagnostics diag) => _diag = diag;

    internal static WindowsEcoQosHeldPathFixture OpenImage(OwnedEcoQosFixtureDiagnostics diag, bool stableChild = false)
    {
        var path = OpenDirectory(AppContext.BaseDirectory, diag, stableChild: stableChild);
        try
        {
            string imagePath = Path.Combine(path.DirectoryPath, WindowsOwnedEcoQosFixtureGate.ImageName);
            var image = CreateFileW(imagePath, 0x80000000, 1, 0, 3, 0x00200000, 0); // READ, share-read only; OPEN_EXISTING, OPEN_REPARSE_POINT
            try
            {
                if (!diag.Win32(!image.IsInvalid, Stage.Image, Check.ImageOpen)) throw new IOException("Fixture image unavailable.");
                var metadata = Inspect(image, imagePath, diag, Stage.Image);
                if (!metadata.Ordinary || metadata.Directory || metadata.Identity.Volume != path.DirectoryIdentity.Volume ||
                    metadata.Length is <= 0 or > 2 * 1024 * 1024) throw diag.CheckError(Stage.Image, Check.ImageMetadata);
                byte[] bytes = new byte[(int)metadata.Length];
                ReadExact(image, bytes, diag, Stage.Image, Check.ImageRead);
                var expected = Convert.FromHexString(Environment.GetEnvironmentVariable(stableChild ? WindowsOwnedEcoQosStableChildFixtureGate.ImageSha : WindowsOwnedEcoQosFixtureGate.ImageSha)!);
                bool digestMatch = CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), expected);
                diag.Fact(Fact.ImageDigest, digestMatch);
                if (!digestMatch) throw diag.CheckError(Stage.Image, Check.ImageDigest);
                if (Inspect(image, imagePath, diag, Stage.Image) != metadata) throw diag.CheckError(Stage.Image, Check.ImageMetadata);
                path._image = new(image, imagePath, metadata.Identity);
                path._imageMetadata = metadata; path._imageSha = expected; image = null!;
                path.Verify(); return path;
            }
            finally { image?.Dispose(); }
        }
        catch { diag.Fail(Stage.Image, Check.Managed, Kind.Managed); path.Dispose(); throw; }
    }

    internal static WindowsEcoQosHeldPathFixture OpenRunnerTemp(OwnedEcoQosFixtureDiagnostics diag, bool stableChild = false)
    {
        if (!(stableChild ? WindowsOwnedEcoQosStableChildFixtureGate.Authorized : WindowsOwnedEcoQosFixtureGate.Authorized)) throw diag.CheckError(Stage.Gate, Check.Gate);
        if (Environment.GetEnvironmentVariable("RUNNER_TEMP") is not { Length: > 3 and <= 1024 } path)
            throw diag.CheckError(Stage.Path, Check.PathShape);
        if (Path.TrimEndingDirectorySeparator(path).Length <= 3) throw diag.CheckError(Stage.Path, Check.PathShape);
        return OpenDirectory(path, diag, allowNewPrivateChild: true, stableChild: stableChild);
    }

    // Distinct fixed journal-only admission; never used by OpenImage or the prior child proof.
    // No caller-supplied path. The private common path walker retains all original checks.
    internal static WindowsEcoQosHeldPathFixture OpenJournalWitnessRunnerTemp(OwnedEcoQosFixtureDiagnostics diag)
    {
        if (!WindowsOwnedEcoQosJournalWitnessGate.Authorized) throw diag.CheckError(Stage.Gate, Check.Gate);
        if (Environment.GetEnvironmentVariable("RUNNER_TEMP") is not { Length: > 3 and <= 1024 } path)
            throw diag.CheckError(Stage.Path, Check.PathShape);
        if (Path.TrimEndingDirectorySeparator(path).Length <= 3) throw diag.CheckError(Stage.Path, Check.PathShape);
        return OpenDirectory(path, diag, allowNewPrivateChild: true, journalWitnessOnly: true);
    }

    private static WindowsEcoQosHeldPathFixture OpenDirectory(string untrusted, OwnedEcoQosFixtureDiagnostics diag,
        bool allowNewPrivateChild = false, bool journalWitnessOnly = false, bool stableChild = false)
    {
        if (journalWitnessOnly && stableChild || (journalWitnessOnly
            ? !allowNewPrivateChild || !WindowsOwnedEcoQosJournalWitnessGate.Authorized
            : !(stableChild ? WindowsOwnedEcoQosStableChildFixtureGate.Authorized : WindowsOwnedEcoQosFixtureGate.Authorized)))
            throw diag.CheckError(Stage.Gate, Check.Gate);
        if (untrusted.Length is < 3 or > 1024 ||
            !char.IsAsciiLetter(untrusted[0]) || untrusted[1] != ':' || untrusted[2] != '\\' ||
            untrusted.Contains('/') || untrusted.Contains('\0')) throw diag.CheckError(Stage.Path, Check.PathShape);
        string path = Path.TrimEndingDirectorySeparator(untrusted);
        if (!string.Equals(path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) throw diag.CheckError(Stage.Path, Check.PathCanonical);
        string drive = path[..3];
        uint driveType = GetDriveTypeW(drive);
        if (driveType != 3) // DRIVE_FIXED; this is a returned drive kind, not GetLastError.
        {
            diag.Fail(Stage.Path, Check.DriveType, Kind.Value, driveType);
            throw new IOException("Fixture volume unavailable.");
        }
        var root = new WindowsEcoQosHeldPathFixture(diag);
        try
        {
            root.OpenAncestor(drive);
            var fs = new StringBuilder(32);
            if (!diag.Win32(GetVolumeInformationByHandleW(root.DirectoryHandle, null, 0, out _, out _, out _, fs, (uint)fs.Capacity),
                Stage.Path, Check.VolumeInfo)) throw new IOException("Fixture file system unavailable.");
            bool ntfs = string.Equals(fs.ToString(), "NTFS", StringComparison.Ordinal);
            diag.Fact(Fact.Ntfs, ntfs);
            if (!ntfs) throw diag.CheckError(Stage.Path, Check.Ntfs);
            string current = drive;
            if (path.Length > 3)
                foreach (string part in path[3..].Split('\\'))
                {
                    if (part.Length is < 1 or > 255 || part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.') || part.Contains(':'))
                        throw diag.CheckError(Stage.Path, Check.PathShape);
                    current = Path.Combine(current, part);
                    root.OpenAncestor(current, allowNewPrivateChild && string.Equals(current, path, StringComparison.OrdinalIgnoreCase));
                }
            root.Verify();
            return root;
        }
        catch { diag.Fail(Stage.Path, Check.Managed, Kind.Managed); root.Dispose(); throw; }
    }

    private void OpenAncestor(string path, bool allowNewPrivateChild = false)
    {
        uint access = allowNewPrivateChild ? 0x001200A5u : 0x80u; // final runner root: ordinary list/add-subdirectory/traverse/read-control
        var handle = CreateFileW(path, access, 3, 0, 3, 0x02000000 | 0x00200000, 0); // attributes, read/write shares, no share-delete; directory open, no reparse
        try
        {
            if (!_diag.Win32(!handle.IsInvalid, Stage.Path, Check.AncestorOpen)) throw new IOException("Fixture ancestor unavailable.");
            var meta = Inspect(handle, path, _diag, Stage.Path);
            // Ancestors can have normal inherited DOS attributes. Reparse/offline, identity and
            // path redirection are forbidden; root ACL is not altered or claimed owner-only.
            if (!meta.Directory || meta.DeletePending || meta.ReparseTag != 0 ||
                (meta.Attributes & ~(0x1u | 0x2u | 0x4u | 0x10u | 0x20u | 0x2000u)) != 0 ||
                _directories.Count > 0 && meta.Identity.Volume != _directories[0].Identity.Volume)
                throw _diag.CheckError(Stage.Path, Check.AncestorMetadata);
            _directories.Add(new(handle, path, meta.Identity)); handle = null!; _diag.Count(Counter.Ancestors);
        }
        finally { handle?.Dispose(); }
    }

    internal void Verify()
    {
        foreach (var held in _directories)
        {
            var meta = Inspect(held.Handle, held.Path, _diag, Stage.Path);
            if (!meta.Directory || meta.DeletePending || meta.ReparseTag != 0 ||
                meta.Identity != held.Identity ||
                (meta.Attributes & ~(0x1u | 0x2u | 0x4u | 0x10u | 0x20u | 0x2000u)) != 0)
                throw _diag.CheckError(Stage.Path, Check.AncestorIdentity);
        }
        if (_image is { } image)
        {
            var actual = Inspect(image.Handle, image.Path, _diag, Stage.Image);
            if (!actual.Ordinary || actual.Directory || actual.Identity != image.Identity || actual != _imageMetadata)
                throw _diag.CheckError(Stage.Image, Check.ImageMetadata);
        }
    }

    // Explicit same held bytes immediately before and after the single native creation.
    // No reopening or path substitution. Frequent liveness checks use exact initial metadata.
    internal void VerifyImageBytes()
    {
        Verify();
        if (_image is not { } image || _imageMetadata is not { Length: > 0 and <= 2 * 1024 * 1024 } meta ||
            _imageSha is not { Length: 32 } digest) throw _diag.CheckError(Stage.Image, Check.ImageMetadata);
        byte[] bytes = new byte[(int)meta.Length];
        ReadExact(image.Handle, bytes, _diag, Stage.Image, Check.ImageRead);
        bool match = CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), digest);
        _diag.Fact(Fact.ImageDigest, match);
        if (!match) throw _diag.CheckError(Stage.Image, Check.ImageDigest);
        Verify();
    }

    internal static Metadata Inspect(SafeFileHandle handle, string expectedPath, OwnedEcoQosFixtureDiagnostics diag, Stage stage)
    {
        if (handle.IsClosed || handle.IsInvalid) throw diag.CheckError(stage, Check.HandleClosed);
        if (!diag.Win32(GetHandleInformation(handle, out uint flags), stage, Check.HandleFlags)) throw new IOException("Fixture held identity unavailable.");
        if ((flags & 1) != 0) throw diag.CheckError(stage, Check.HandleInherited);
        if (!diag.Win32(GetFileInformationByHandleEx(handle, 18, out FileIdentity id, 24), stage, Check.FileId)) throw new IOException("Fixture held identity unavailable.");
        if (!id.Known) throw diag.CheckError(stage, Check.FileIdUnknown);
        if (!diag.Win32(GetFileInformationByHandleEx(handle, 9, out AttributeTag tag, 8), stage, Check.AttributeTag) ||
            !diag.Win32(GetFileInformationByHandleEx(handle, 1, out StandardInfo standard, 24), stage, Check.StandardInfo) ||
            !diag.Win32(GetFileInformationByHandleEx(handle, 0, out BasicInfo basic, 40), stage, Check.BasicInfo))
            throw new IOException("Fixture held identity unavailable.");
        if (standard.DeletePending > 1 || standard.Directory > 1 || standard.EndOfFile < 0)
            throw diag.CheckError(stage, Check.MetadataShape);
        if (!string.Equals(ActualPath(handle, diag, stage), expectedPath, StringComparison.OrdinalIgnoreCase))
            throw diag.CheckError(stage, Check.FinalPathMatch);
        return new(id, tag.Attributes, tag.Tag, standard.Links, standard.DeletePending != 0, standard.Directory != 0,
            standard.EndOfFile, basic.Creation, basic.LastWrite, basic.Change);
    }

    internal static void ReadExact(SafeFileHandle file, byte[] result, OwnedEcoQosFixtureDiagnostics diag, Stage stage, Check check)
    {
        try
        {
            int position = 0;
            while (position < result.Length)
            {
                int read = RandomAccess.Read(file, result.AsSpan(position), position);
                if (read <= 0) throw diag.CheckError(stage, check);
                position += read;
            }
            Span<byte> extra = stackalloc byte[1];
            if (RandomAccess.Read(file, extra, position) != 0) throw diag.CheckError(stage, check);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        { diag.Fail(stage, check, Kind.Managed); throw; }
    }

    private static string ActualPath(SafeFileHandle handle, OwnedEcoQosFixtureDiagnostics diag, Stage stage)
    {
        var buffer = new StringBuilder(32768);
        uint count = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (!diag.Win32(count != 0, stage, Check.FinalPathApi)) throw new IOException("Fixture path identity unavailable.");
        string resolved = buffer.ToString();
        if (count < 7 || count >= buffer.Capacity || resolved.Length != count ||
            !resolved.StartsWith(@"\\?\", StringComparison.Ordinal) || !char.IsAsciiLetter(resolved[4]) ||
            resolved[5] != ':' || resolved[6] != '\\') throw diag.CheckError(stage, Check.FinalPathShape);
        return Path.TrimEndingDirectorySeparator(resolved[4..]);
    }

    public void Dispose()
    {
        using var cleanup = _diag.CleanupScope();
        try
        {
            _image?.Handle.Dispose(); _image = null; _imageMetadata = null; _imageSha = null;
            for (int i = _directories.Count - 1; i >= 0; i--) _directories[i].Handle.Dispose();
            _directories.Clear();
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        { _diag.Fail(Stage.Cleanup, Check.Managed, Kind.Managed); throw; }
    }

    [StructLayout(LayoutKind.Sequential)] private struct AttributeTag { public uint Attributes, Tag; }
    [StructLayout(LayoutKind.Sequential)] private struct StandardInfo { public long Allocation, EndOfFile; public uint Links; public byte DeletePending, Directory; }
    [StructLayout(LayoutKind.Sequential)] private struct BasicInfo { public long Creation, Access, LastWrite, Change; public uint Attributes; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern uint GetDriveTypeW([MarshalAs(UnmanagedType.LPWStr)] string root);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] private static extern bool GetVolumeInformationByHandleW(SafeFileHandle file, StringBuilder? volume, uint volumeSize, out uint serial, out uint component, out uint flags, StringBuilder fs, uint fsSize);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool GetHandleInformation(SafeFileHandle handle, out uint flags);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out FileIdentity result, uint size);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out AttributeTag result, uint size);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out StandardInfo result, uint size);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out BasicInfo result, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint size, uint flags);
}
