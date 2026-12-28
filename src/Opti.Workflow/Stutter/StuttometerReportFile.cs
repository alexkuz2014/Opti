namespace Opti.Workflow.Stutter;

/// <summary>Reads an explicitly selected local JSON report without initializing Opti state.</summary>
public static class StuttometerReportFile
{
    /// <summary>Null means the file is unavailable or not an ordinary local JSON file.</summary>
    public static Task<StuttometerImportResult?> ReadAsync(string path, CancellationToken cancellationToken = default) =>
        ReadLocalAsync(path, ".json", StuttometerSessionImport.ReadAsync, cancellationToken);

    /// <summary>Separate NDJSON format; only the explicitly selected local file is read.</summary>
    public static Task<StuttometerEventStreamImportResult?> ReadEventStreamAsync(string path, CancellationToken cancellationToken = default) =>
        ReadLocalAsync(path, ".ndjson", StuttometerEventStreamImport.ReadAsync, cancellationToken);

    internal static async Task<T?> ReadLocalAsync<T>(string path, string extension,
        Func<Stream, CancellationToken, Task<T>> reader, CancellationToken cancellationToken) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path) || IsNonLocalPathSyntax(path)) return null;

        try
        {
            var fullPath = Path.GetFullPath(path);
            if (IsNonLocalPathSyntax(fullPath)
                || !string.Equals(Path.GetExtension(fullPath), extension, StringComparison.OrdinalIgnoreCase))
                return null;

            if (OperatingSystem.IsWindows()
                && (Path.GetPathRoot(fullPath) is not { } root
                    || fullPath.AsSpan(root.Length).Contains(':')
                    || new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram)))
                return null;

            // Check ancestors before probing the leaf; do not intentionally follow links to a
            // remote or redirected source. Attribute checks are not a race-proof filesystem boundary.
            var file = new FileInfo(fullPath);
            var ancestors = new Stack<DirectoryInfo>();
            for (var dir = file.Directory; dir is not null; dir = dir.Parent) ancestors.Push(dir);
            const FileAttributes ignored = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device;
            while (ancestors.TryPop(out var dir))
                if ((File.GetAttributes(dir.FullName) & (ignored | FileAttributes.Directory)) != FileAttributes.Directory)
                    return null;

            if ((File.GetAttributes(fullPath) & (ignored | FileAttributes.Directory)) != 0 || file.Length <= 0)
                return null;
            cancellationToken.ThrowIfCancellationRequested();
            await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return await reader(stream, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // File paths and OS messages can be identifying; front ends use a fixed error.
            return null;
        }
    }

    private static bool IsNonLocalPathSyntax(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)
        || path.Contains("://", StringComparison.Ordinal);
}
