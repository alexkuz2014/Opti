namespace Opti.Workflow.Stutter;

/// <summary>Reads an explicitly selected local JSON report (.json or .txt) without initializing Opti state.</summary>
public static class StuttometerReportFile
{
    /// <summary>Null means the file is unavailable or not an ordinary local JSON/TXT report.</summary>
    public static Task<StuttometerImportResult?> ReadAsync(string path, CancellationToken cancellationToken = default) =>
        ReadAsync(path, null, cancellationToken);

    /// <summary>Read-only JSON preview with byte progress, no file names in its result.</summary>
    public static Task<StuttometerImportResult?> ReadAsync(string path, IProgress<StuttometerImportProgress>? progress,
        CancellationToken cancellationToken) =>
        ReadLocalAsync(path, [".json", ".txt"], (stream, ct) => StuttometerSessionImport.ReadAsync(stream, progress, ct),
            cancellationToken, () => new StuttometerImportResult(StuttometerImportStatus.SourceChanged));

    /// <summary>Separate NDJSON format; only the explicitly selected local file is read.</summary>
    public static Task<StuttometerEventStreamImportResult?> ReadEventStreamAsync(string path, CancellationToken cancellationToken = default) =>
        ReadLocalAsync(path, [".ndjson"], StuttometerEventStreamImport.ReadAsync, cancellationToken);

    internal static async Task<T?> ReadLocalAsync<T>(string path, IReadOnlyList<string> extensions,
        Func<Stream, CancellationToken, Task<T>> reader, CancellationToken cancellationToken,
        Func<T>? changedSource = null) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path) || IsNonLocalPathSyntax(path)) return null;

        try
        {
            var fullPath = Path.GetFullPath(path);
            if (IsNonLocalPathSyntax(fullPath)
                || !extensions.Any(extension => string.Equals(Path.GetExtension(fullPath), extension, StringComparison.OrdinalIgnoreCase)))
                return null;

            if (OperatingSystem.IsWindows()
                && (Path.GetPathRoot(fullPath) is not { } root
                    || fullPath.AsSpan(root.Length).Contains(':')
                    || new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram)))
                return null;

            if (TryStampOrdinaryFile(fullPath) is not { Length: > 0 } initial) return null;
            cancellationToken.ThrowIfCancellationRequested();
            // On Windows, deny other ordinary writers and deletion while the selected file is open.
            await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (changedSource is not null && (stream.Length != initial.Length || !SameOrdinaryFile(fullPath, initial)))
                return changedSource();
            var result = await reader(stream, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            // Reject detectable length, timestamp or observed path changes; not an inode-identity or race-proof guarantee.
            if (changedSource is not null && (stream.Length != initial.Length || !SameOrdinaryFile(fullPath, initial)))
                return changedSource();
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // File paths and OS messages can be identifying; front ends use a fixed error.
            return null;
        }
    }

    private readonly record struct FileStamp(long Length, DateTime WriteUtc, DateTime CreationUtc, FileAttributes Attributes);

    private static FileStamp? TryStampOrdinaryFile(string fullPath)
    {
        // Check ancestors before probing the leaf; do not intentionally follow links to a
        // remote or redirected source. Attribute checks are not a race-proof filesystem boundary.
        var file = new FileInfo(fullPath);
        var ancestors = new Stack<DirectoryInfo>();
        for (var dir = file.Directory; dir is not null; dir = dir.Parent) ancestors.Push(dir);
        const FileAttributes ignored = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device;
        while (ancestors.TryPop(out var dir))
            if ((File.GetAttributes(dir.FullName) & (ignored | FileAttributes.Directory)) != FileAttributes.Directory)
                return null;

        if ((File.GetAttributes(fullPath) & (ignored | FileAttributes.Directory)) != 0) return null;
        file.Refresh();
        var attributes = file.Attributes;
        if ((attributes & (ignored | FileAttributes.Directory)) != 0) return null;
        return new(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc, attributes);
    }

    private static bool SameOrdinaryFile(string path, FileStamp expected)
    {
        try { return TryStampOrdinaryFile(path) == expected; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return false; }
    }

    private static bool IsNonLocalPathSyntax(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)
        || path.Contains("://", StringComparison.Ordinal);
}
