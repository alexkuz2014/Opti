using System.Diagnostics;

namespace Opti.Workflow.Cleanup;

public sealed record SpaceFile(string RelativePath, long Bytes);
public sealed record SpaceScanResult(IReadOnlyList<SpaceFile> Largest, int FileCount, long Bytes, int Skipped, bool LimitReached);

/// <summary>Только метаданные одной локальной папки. Не является целью очистки и не открывает сами файлы.</summary>
public static class SpaceScanner
{
    public const int ResultLimit = 15;
    private const int EntryLimit = 50_000, DepthLimit = 32;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(15);
    private const FileAttributes Skip = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device;

    public static Task<SpaceScanResult> ScanAsync(string folder, CancellationToken ct = default,
        int maxEntries = EntryLimit, TimeSpan? timeLimit = null)
    {
        if (maxEntries is < 1 or > EntryLimit) throw new ArgumentOutOfRangeException(nameof(maxEntries));
        var budget = timeLimit ?? Budget;
        if (budget < TimeSpan.Zero || budget > Budget) throw new ArgumentOutOfRangeException(nameof(timeLimit));
        return Task.Run(() => Scan(folder, ct, maxEntries, budget), ct);
    }

    private static DirectoryInfo? LocalFolder(string folder, Func<bool> expired)
    {
        var path = folder.Trim();
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"') path = path[1..^1];
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.StartsWith("//", StringComparison.Ordinal))
            throw new ArgumentException("Укажите полный путь к локальной папке.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var volume = Path.GetPathRoot(full)!;
        if (full.Length == volume.Length) throw new ArgumentException("Выберите отдельную папку, а не весь диск.");
        if (expired()) return null;
        if (OperatingSystem.IsWindows() && (volume.Length != 3 ||
            new DriveInfo(volume).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram)))
            throw new ArgumentException("Нужна папка на локальном диске.");

        // Проверяем путь от диска вниз, не сохраняя все родительские пути в памяти.
        // До проверки текущего сегмента не обращаемся к следующему: здесь может быть ссылка.
        int end = volume.Length;
        while (true)
        {
            if (expired()) return null;
            var attributes = File.GetAttributes(full[..end]);
            if ((attributes & Skip) != 0) throw new ArgumentException("Выберите локальную папку без ссылок в пути.");
            if ((attributes & FileAttributes.Directory) == 0) throw new ArgumentException("Укажите папку, а не файл.");
            if (end == full.Length) return new DirectoryInfo(full);
            int next = full.IndexOf(Path.DirectorySeparatorChar, end + 1);
            end = next < 0 ? full.Length : next;
        }
    }

    private static SpaceScanResult Scan(string folder, CancellationToken ct, int maxEntries, TimeSpan budget)
    {
        var timer = Stopwatch.StartNew();
        bool Expired()
        {
            ct.ThrowIfCancellationRequested();
            return timer.Elapsed >= budget;
        }

        var root = LocalFolder(folder, Expired);
        if (root is null) return new SpaceScanResult(Array.Empty<SpaceFile>(), 0, 0, 0, true);
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false };
        // В памяти остаются только первые 15. При равном размере порядок задан относительным путём.
        var largest = new SortedSet<SpaceFile>(Comparer<SpaceFile>.Create((a, b) =>
            a.Bytes == b.Bytes ? string.CompareOrdinal(a.RelativePath, b.RelativePath) : b.Bytes.CompareTo(a.Bytes)));
        int visited = 0, count = 0, skipped = 0;
        long bytes = 0;
        bool limited = false;

        bool Stop() => limited = Expired() || visited >= maxEntries;

        void Visit(DirectoryInfo dir, int depth)
        {
            if (Stop()) return;
            try
            {
                if ((File.GetAttributes(dir.FullName) & Skip) != 0) { skipped++; return; }
                foreach (var entry in dir.EnumerateFileSystemInfos("*", options))
                {
                    if (Stop()) return;
                    visited++;
                    try
                    {
                        if ((entry.Attributes & Skip) != 0) { skipped++; continue; }
                        if (entry is DirectoryInfo sub)
                        {
                            if (depth >= DepthLimit) { skipped++; continue; }
                            Visit(sub, depth + 1);
                            if (limited) return;
                            continue;
                        }
                        var file = (FileInfo)entry;
                        long length = file.Length;
                        if (length < 0 || length > long.MaxValue - bytes) { skipped++; continue; }
                        count++;
                        bytes += length;
                        if (largest.Count == ResultLimit && length < largest.Max!.Bytes) continue;
                        largest.Add(new SpaceFile(Path.GetRelativePath(root.FullName, file.FullName), length));
                        if (largest.Count > ResultLimit) largest.Remove(largest.Max!);
                    }
                    catch (Exception ex) when (Unavailable(ex)) { skipped++; }
                }
            }
            catch (Exception ex) when (depth != 0 && Unavailable(ex)) { skipped++; }
        }

        Visit(root, 0);
        ct.ThrowIfCancellationRequested();
        return new SpaceScanResult(largest.ToArray(), count, bytes, skipped, limited);
    }

    private static bool Unavailable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;
}
