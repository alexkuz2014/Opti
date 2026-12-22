using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Opti.Tests")]

namespace Opti.Fixes.Backends;

/// <summary>Copies colocated legacy state into a private staging directory before publishing it.</summary>
internal static class LegacyStateImport
{
    private const int MaxEntries = 10_000;
    private const int MaxDepth = 32;
    private const long MaxBytes = 512L * 1024 * 1024;
    private const FileAttributes UnsafeAttributes = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device;
    private static readonly EnumerationOptions Entries = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
    };

    public static bool CopyIfNeeded(string oldPath, string newPath)
    {
        var source = new DirectoryInfo(Path.GetFullPath(oldPath));
        var target = new DirectoryInfo(Path.GetFullPath(newPath));
        var casing = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (target.Parent is not { } parent || !string.Equals(source.Parent?.FullName, parent.FullName, casing)
            || string.Equals(source.FullName, target.FullName, casing))
            throw new ArgumentException("Для импорта нужны разные соседние папки данных.");
        if (!source.Exists || target.Exists || File.Exists(target.FullName)) return false;

        EnsureLocal(source);
        EnsureClosedJournal(source);
        var stage = parent.CreateSubdirectory(".opti-import-" + Guid.NewGuid().ToString("N"));
        bool committed = false;
        int entries = 0;
        long bytes = 0;
        byte[] buffer = new byte[64 * 1024];
        try
        {
            CopyContents(source, stage, 0);
            EnsureClosedJournal(source);
            Directory.Move(stage.FullName, target.FullName); // Only our finished staged copy is renamed.
            committed = true;
            return true;
        }
        finally
        {
            if (!committed)
            {
                try { stage.Delete(recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        void CopyContents(DirectoryInfo folder, DirectoryInfo destination, int depth)
        {
            if (depth > MaxDepth) throw new IOException("Слишком глубокая структура старых данных. Папка не изменена.");
            EnsureLocal(folder);
            foreach (var entry in folder.EnumerateFileSystemInfos("*", Entries))
            {
                if (++entries > MaxEntries) throw new IOException("В старых данных слишком много файлов. Папка не изменена.");
                EnsureLocal(entry);
                if (entry is DirectoryInfo sub)
                    CopyContents(sub, destination.CreateSubdirectory(sub.Name), depth + 1);
                else
                {
                    using var input = new FileStream(entry.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (input.Length > MaxBytes - bytes)
                        throw new IOException("Размер старых данных превышает предел для автоматического импорта. Папка не изменена.");
                    using var output = new FileStream(Path.Combine(destination.FullName, entry.Name), FileMode.CreateNew,
                        FileAccess.Write, FileShare.None);
                    int n;
                    while ((n = input.Read(buffer)) != 0)
                    {
                        if (n > MaxBytes - bytes) throw new IOException("Размер старых данных изменился. Папка не изменена.");
                        output.Write(buffer, 0, n);
                        bytes += n;
                    }
                    output.Flush(flushToDisk: true);
                }
            }
        }
    }

    private static void EnsureLocal(FileSystemInfo entry)
    {
        if ((entry.Attributes & UnsafeAttributes) != 0)
            throw new IOException("В старых данных найдена ссылка или недоступный локальный файл. Папка не изменена.");
    }

    private static void EnsureClosedJournal(DirectoryInfo source)
    {
        if (source.EnumerateFileSystemInfos("*", Entries).Any(entry => entry.Name.Equals("journal.db-wal", StringComparison.OrdinalIgnoreCase)
            || entry.Name.Equals("journal.db-shm", StringComparison.OrdinalIgnoreCase)
            || entry.Name.Equals("journal.db-journal", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Сначала закройте GameTune, чтобы программа сохранила и закрыла свой журнал. Папка Opti не заменена.");
    }
}
