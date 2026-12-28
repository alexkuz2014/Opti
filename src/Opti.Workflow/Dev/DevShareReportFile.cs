using System.Text;
using System.Text.Json;

namespace Opti.Workflow.Dev;

public enum DevShareReportSaveStatus
{
    Ready, Saved, Cancelled, InvalidReport, InvalidDestination, CapacityReached, Failed, Incomplete,
}

public sealed record DevShareReportSaveResult(DevShareReportSaveStatus Status, int? SnapshotSlot = null)
{
    public bool Saved => Status == DevShareReportSaveStatus.Saved;
    // Only the fixed name emitted by a successful publication is identified for manual sharing.
    public string? SnapshotFileName => Saved && SnapshotSlot is >= 1 and <= DevShareReportFile.MaximumSnapshots
        ? "report-" + SnapshotSlot.Value.ToString("00", System.Globalization.CultureInfo.InvariantCulture) + ".json"
        : null;
    // Never interpolate a path, exception, machine value, or user-supplied filename into this receipt.
    public string SafeMessage => Status switch
    {
        DevShareReportSaveStatus.Ready => "Снимок готов к сохранению.",
        DevShareReportSaveStatus.Saved when SnapshotFileName is { } file => $"Снимок {file} сохранён в папке Opti.Dev-report.",
        DevShareReportSaveStatus.Saved => "Снимок сохранён в папке Opti.Dev-report.",
        DevShareReportSaveStatus.Cancelled => "Сохранение отменено до записи снимка.",
        DevShareReportSaveStatus.InvalidReport => "Не удалось подготовить корректный снимок разрешённого размера.",
        DevShareReportSaveStatus.InvalidDestination => "Папка рядом с DEV-программой недоступна или не является обычной локальной папкой. Другая папка не используется.",
        DevShareReportSaveStatus.CapacityReached => "Все 16 мест для снимков заняты. Новые снимки не созданы; сохраните нужные отчёты отдельно и освободите место вручную.",
        DevShareReportSaveStatus.Incomplete => "Сохранение не подтверждено. В папке мог остаться незавершённый снимок; ничего не удалялось автоматически.",
        _ => "Не удалось сохранить снимок. Существующие файлы не перезаписывались.",
    };
}

/// <summary>Local UI metadata only. Never include FolderPath in a shared report.</summary>
public sealed record DevShareReportFolderResult(bool Available, string? FolderPath, string SafeMessage);

/// <summary>
/// A frozen, bounded serialization of the typed safe projection. Creation and preview are read-only.
/// The caller must supply its verified portable DEV executable path, never a data/base/temp directory.
/// Publication accepts an ordinary, stable, trusted local directory. Existing files are never replaced,
/// renamed away or deleted. Managed directory checks do not prove safety against a malicious concurrent
/// rename of an ancestor; that stronger Windows ownership/handle contract requires separate validation.
/// </summary>
public sealed class DevShareReportFile
{
    public const int MaximumBytes = DevShareReport.MaximumUtf8Bytes;
    public const int MaximumSnapshots = 16;
    public const string PortableFolderName = "Opti.Dev-report";
    private const int MaximumPathLength = 240;
    private const FileAttributes DisallowedAttributes = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly object PublicationGate = new();
    private readonly byte[] _bytes;

    private DevShareReportFile(string previewText, byte[] bytes, DevShareReportSaveStatus status)
    {
        PreviewText = previewText;
        _bytes = bytes;
        PreparationStatus = status;
    }

    public string PreviewText { get; }
    public int ByteCount => _bytes.Length;
    public DevShareReportSaveStatus PreparationStatus { get; }
    public bool IsReady => PreparationStatus == DevShareReportSaveStatus.Ready;

    public static DevShareReportFile Prepare(DevShareReport report)
    {
        // A raw JSON string, archive, profile, exception, report path or user-entered text is not an input API.
        try
        {
            ArgumentNullException.ThrowIfNull(report);
            var text = report.ToJson();
            if (string.IsNullOrEmpty(text) || text.Length > MaximumBytes || Utf8.GetByteCount(text) > MaximumBytes)
                return Invalid();
            var bytes = Utf8.GetBytes(text);
            using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
            return json.RootElement.ValueKind == JsonValueKind.Object
                ? new DevShareReportFile(text, bytes, DevShareReportSaveStatus.Ready) : Invalid();
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or InvalidOperationException or NotSupportedException)
        {
            return Invalid();
        }
    }

    private static DevShareReportFile Invalid() => new("", [], DevShareReportSaveStatus.InvalidReport);

    /// <summary>No directory creation, file writing or fallback. Re-inspect immediately before the user's explicit Open Folder action.</summary>
    public static DevShareReportFolderResult InspectPortableReportFolder(string executablePath)
    {
        try
        {
            var directory = ResolveFolder(executablePath);
            if (Attributes(directory) is null)
                return new(false, null, "Папка снимков ещё не создана.");
            CheckDirectories(directory);
            return new(true, directory, "Папка снимков доступна. Ранее существовавшие и добавленные вручную файлы не проверялись.");
        }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            return new(false, null, new DevShareReportSaveResult(DevShareReportSaveStatus.InvalidDestination).SafeMessage);
        }
    }

    /// <summary>
    /// Append one new immutable snapshot to the verified portable folder. The 16 fixed slots also
    /// bound failed/in-progress reservations; a pre-existing file, even one with our name, is never ours.
    /// A successful same-directory, no-overwrite move publishes an already flushed and read-back stage.
    /// </summary>
    public DevShareReportSaveResult SavePortableSnapshot(string executablePath, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return Result(DevShareReportSaveStatus.Cancelled);
        if (!IsReady) return Result(DevShareReportSaveStatus.InvalidReport);
        lock (PublicationGate)
        {
            string directory;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                directory = ResolveFolder(executablePath);
                if (Attributes(directory) is null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Directory.CreateDirectory(directory); // all parents were verified and already exist
                }
                CheckDirectories(directory);
            }
            catch (OperationCanceledException) { return Result(DevShareReportSaveStatus.Cancelled); }
            catch (Exception ex) when (IsFileFailure(ex)) { return Result(DevShareReportSaveStatus.InvalidDestination); }

            bool reservationAttempted = false;
            try
            {
                for (int slot = 1; slot <= MaximumSnapshots; slot++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    CheckDirectories(directory);
                    string number = slot.ToString("00", System.Globalization.CultureInfo.InvariantCulture);
                    string destination = Path.Combine(directory, $"report-{number}.json");
                    string stage = Path.Combine(directory, $".opti-dev-report-{number}.pending");
                    var existing = Attributes(destination);
                    var pending = Attributes(stage);
                    if (UnsafeEntry(existing) || UnsafeEntry(pending))
                        return Result(DevShareReportSaveStatus.InvalidDestination);
                    if (existing is not null || pending is not null) continue;

                    cancellationToken.ThrowIfCancellationRequested();
                    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None };
                    if (OperatingSystem.IsLinux()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    // Do not infer ownership of a failed CreateNew, and never retry/overwrite by name on ambiguity.
                    reservationAttempted = true;
                    using (var stream = new FileStream(stage, options))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        stream.Write(_bytes);
                        stream.Flush(flushToDisk: true);
                        if (!MatchesSnapshot(stream))
                            return Result(DevShareReportSaveStatus.Incomplete);
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    CheckDirectories(directory);
                    RequireFile(stage);
                    if (Attributes(destination) is not null)
                        return Result(DevShareReportSaveStatus.Incomplete);
                    File.Move(stage, destination, overwrite: false); // same directory, bounded names, never replaces
                    // Confirm the published snapshot, rather than assuming success from a move alone.
                    // This is a bounded equality read of the just-published file, not directory or user-data collection.
                    CheckDirectories(directory);
                    RequireFile(destination);
                    using var published = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (!MatchesSnapshot(published)) return Result(DevShareReportSaveStatus.Incomplete);
                    // Nothing that might have been substituted for our stage or receipt is removed by path.
                    return Result(DevShareReportSaveStatus.Saved, slot);
                }
                return Result(DevShareReportSaveStatus.CapacityReached);
            }
            catch (OperationCanceledException)
            {
                return Result(reservationAttempted ? DevShareReportSaveStatus.Incomplete : DevShareReportSaveStatus.Cancelled);
            }
            catch (Exception ex) when (IsFileFailure(ex))
            {
                return Result(reservationAttempted ? DevShareReportSaveStatus.Incomplete : DevShareReportSaveStatus.Failed);
            }
        }
    }

    private bool MatchesSnapshot(FileStream stream)
    {
        if (stream.Length != _bytes.Length) return false;
        stream.Position = 0;
        byte[] readback = new byte[_bytes.Length];
        stream.ReadExactly(readback);
        return readback.AsSpan().SequenceEqual(_bytes);
    }

    private static DevShareReportSaveResult Result(DevShareReportSaveStatus status, int? slot = null) => new(status, slot);

    private static string ResolveFolder(string executablePath)
    {
        string full = CanonicalPath(executablePath);
        if (!Path.GetExtension(full).Equals(".exe", StringComparison.OrdinalIgnoreCase)) throw InvalidPath();
        string directory = Path.GetDirectoryName(full) ?? throw InvalidPath();
        CheckDirectories(directory); // before reading the executable path, which could otherwise traverse a link
        RequireFile(full);
        string reportFolder = Path.Combine(directory, PortableFolderName);
        if (Path.Combine(reportFolder, ".opti-dev-report-16.pending").Length > MaximumPathLength) throw InvalidPath();
        return reportFolder;
    }

    private static string CanonicalPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > MaximumPathLength || path.StartsWith("//", StringComparison.Ordinal) ||
            path.StartsWith("\\\\", StringComparison.Ordinal) || !Path.IsPathFullyQualified(path)) throw InvalidPath();
        // Reject normalization/aliases instead of accepting a different location than the caller selected.
        string full = Path.GetFullPath(path);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.Equals(path, comparison) || Path.EndsInDirectorySeparator(full)) throw InvalidPath();
        var root = Path.GetPathRoot(full) ?? throw InvalidPath();
        if (OperatingSystem.IsWindows())
        {
            if (root.Length != 3 || !char.IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != '\\' ||
                full.Contains('/')) throw InvalidPath();
        }
        else if (!OperatingSystem.IsLinux() || root != "/" || full.Contains('\\')) throw InvalidPath();
        foreach (var segment in full[root.Length..].Split(Path.DirectorySeparatorChar))
            if (!ValidSegment(segment)) throw InvalidPath();
        return full;
    }

    private static bool ValidSegment(string segment)
    {
        if (string.IsNullOrEmpty(segment) || segment is "." or ".." || segment.EndsWith(' ') || segment.EndsWith('.') ||
            segment.Any(c => char.IsControl(c) || c is ':' or '<' or '>' or '"' or '|' or '?' or '*' or '\\' or '/')) return false;
        string stem = segment.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CLOCK$" or "CONIN$" or "CONOUT$") return false;
        // Reserved DOS device names are rejected even with an extension, including superscript digit aliases.
        return !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
            stem[3] is >= '0' and <= '9' or '¹' or '²' or '³');
    }

    private static void CheckDirectories(string directory)
    {
        string root = Path.GetPathRoot(directory) ?? throw InvalidPath();
        if (OperatingSystem.IsWindows() && new DriveInfo(root).DriveType != DriveType.Fixed) throw InvalidPath();
        RequireDirectory(root);
        string current = root;
        foreach (var segment in directory[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            RequireDirectory(current); // parent first; never query a descendant of an observed reparse point
        }
        // Linux is the managed synthetic test platform, not the Windows portable product.
        // Avoid knowingly accepting a non-local mount for fixtures that use this boundary.
        if (OperatingSystem.IsLinux() && new DriveInfo(current).DriveType is not (DriveType.Fixed or DriveType.Ram)) throw InvalidPath();
    }

    private static void RequireDirectory(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (DisallowedAttributes | FileAttributes.Directory)) != FileAttributes.Directory) throw InvalidPath();
    }

    private static void RequireFile(string path)
    {
        if ((File.GetAttributes(path) & (DisallowedAttributes | FileAttributes.Directory)) != 0) throw InvalidPath();
    }

    private static bool UnsafeEntry(FileAttributes? attributes) => attributes is { } a &&
        (a & (DisallowedAttributes | FileAttributes.Directory)) != 0;

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static IOException InvalidPath() => new("Unsafe or unavailable local destination.");

    private static bool IsFileFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException or
        NotSupportedException or InvalidOperationException or System.Security.SecurityException;
}
