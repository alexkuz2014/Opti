using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

namespace Opti.Fixes.Journal;

/// <summary>Internal on-demand snapshot of one trusted, local Opti journal. Not an import, export or restore.</summary>
internal static class SqliteJournalSnapshot
{
    private const FileAttributes Unsafe = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device;
    private static readonly string[] Companions = ["-wal", "-shm", "-journal"];

    /// <remarks>
    /// Caller owns the existing private output directory (including its ACL on Windows), and trusts the
    /// source and its directory. No concurrent path replacement or reconfiguration; ordinary SQLite
    /// writes are allowed. The source connection is read-only, not immutable, so SQLite can read WAL.
    /// </remarks>
    internal static string Create(string trustedSource, string trustedPrivateDirectory, string fileName)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("No verified atomic publication primitive for this platform.");

        string safeName = SnapshotName(fileName);
        string source = CanonicalPath(trustedSource), directory = CanonicalPath(trustedPrivateDirectory);
        CheckDirectories(Path.GetDirectoryName(source) ?? throw new ArgumentException("Expected a source file."));
        CheckPrivateDirectory(directory);
        if (!Path.GetExtension(source).Equals(".db", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected an existing journal .db file.", nameof(trustedSource));
        RequireFile(source);
        foreach (var suffix in Companions)
            if (Attributes(source + suffix) is { } attributes) RequireFileAttributes(attributes);
        var sourceInfo = new FileInfo(source);
        if (sourceInfo.Length < 100) throw new InvalidDataException("Not a SQLite database.");
        using (var headerFile = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            Span<byte> header = stackalloc byte[16];
            headerFile.ReadExactly(header);
            if (!header.SequenceEqual("SQLite format 3\0"u8)) throw new InvalidDataException("Not a SQLite database.");
        }

        string destination = Path.Combine(directory, safeName);
        RequireAbsent(destination);
        RequireNoCompanions(destination);
        string temporary = Path.Combine(directory, $".opti-journal-{Guid.NewGuid():N}.tmp");
        bool ownsStage = false;
        try
        {
            var reservation = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (OperatingSystem.IsLinux()) reservation.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temporary, reservation)) ownsStage = true;

            using (var input = Open(source, SqliteOpenMode.ReadOnly))
            using (var output = Open(temporary, SqliteOpenMode.ReadWrite))
            {
                ValidateJournal(input);
                input.BackupDatabase(output);
                // Only change the backup's pager mode: never checkpoint or change the source.
                if (Scalar(output, "PRAGMA main.journal_mode=DELETE") is not string mode || mode != "delete")
                    throw new InvalidDataException("Snapshot cannot be made independent of SQLite sidecars.");
            }

            RequireNoCompanions(temporary);
            RequireFile(temporary);
            using (var verify = Open(temporary, SqliteOpenMode.ReadOnly))
            {
                ValidateJournal(verify);
                if (Scalar(verify, "PRAGMA main.journal_mode") is not "delete" ||
                    Scalar(verify, "PRAGMA main.integrity_check(1)") is not "ok")
                    throw new InvalidDataException("SQLite did not confirm the standalone snapshot.");
            }

            CheckPrivateDirectory(directory);
            RequireFile(temporary);
            RequireNoCompanions(temporary);
            RequireNoCompanions(destination);
            using (var flush = new FileStream(temporary, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
                flush.Flush(flushToDisk: true);
            PublishWithoutReplace(temporary, destination);
            ownsStage = false; // Native rename moved our file, never copied it.
            return destination;
        }
        finally
        {
            if (ownsStage)
            {
                foreach (var suffix in Companions) TryRemoveStage(temporary + suffix);
                TryRemoveStage(temporary);
            }
        }
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false,
            Cache = SqliteCacheMode.Private,
            DefaultTimeout = 5,
        }.ToString());
        try
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = mode == SqliteOpenMode.ReadOnly
                ? "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;"
                : "PRAGMA trusted_schema=OFF;";
            cmd.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private static object? Scalar(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private sealed record Column(string Name, string Storage, bool NotNull = false, int Key = 0);
    private static readonly Column[] Changes =
    [
        new("id", "INTEGER", Key: 1), new("fix_id", "TEXT", true), new("type", "TEXT", true),
        new("target", "TEXT", true), new("before_json", "TEXT", true), new("after_json", "TEXT", true),
        new("ts", "TEXT", true), new("session_id", "TEXT", true), new("rolled_back", "INTEGER", true),
        new("rolled_back_at", "TEXT"), new("previous_json", "TEXT"), new("readback_evidence", "INTEGER", true),
    ];
    private static readonly Column[] Sessions =
    [
        new("session_id", "TEXT", Key: 1), new("started_at", "TEXT", true), new("goal", "TEXT"),
        new("restore_point", "TEXT"), new("notes", "TEXT"),
    ];

    private static void ValidateJournal(SqliteConnection db)
    {
        using (var kind = db.CreateCommand())
        {
            kind.CommandText = """
                SELECT count(*) FROM pragma_table_list
                WHERE schema='main' AND name IN ('changes','sessions') AND type='table' AND wr=0 AND strict=0
                """;
            if (kind.ExecuteScalar() is not 2L) throw BadSchema();
            kind.CommandText = "SELECT type,name,tbl_name FROM main.sqlite_schema";
            using var rows = kind.ExecuteReader();
            while (rows.Read())
            {
                if ((rows.GetString(0), rows.GetString(1), rows.GetString(2)) is not
                    (("table", "changes", "changes") or ("table", "sessions", "sessions") or
                     ("table", "sqlite_sequence", "sqlite_sequence") or ("index", "ix_changes_target", "changes") or
                     ("index", "sqlite_autoindex_sessions_1", "sessions")))
                    throw BadSchema();
            }
        }
        ValidateColumns(db, "SELECT name,type,\"notnull\",pk,hidden FROM pragma_table_xinfo('changes','main') ORDER BY cid",
            Changes, minimum: 10);
        ValidateColumns(db, "SELECT name,type,\"notnull\",pk,hidden FROM pragma_table_xinfo('sessions','main') ORDER BY cid",
            Sessions, minimum: Sessions.Length);
    }

    private static void ValidateColumns(SqliteConnection db, string sql, Column[] expected, int minimum)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        using var rows = cmd.ExecuteReader();
        int i = 0;
        while (rows.Read())
        {
            var actual = new Column(rows.GetString(0), rows.GetString(1).ToUpperInvariant(), rows.GetInt64(2) != 0, rows.GetInt32(3));
            if (i >= expected.Length || rows.GetInt64(4) != 0 || actual != expected[i++]) throw BadSchema();
        }
        if (i < minimum) throw BadSchema();
    }

    private static InvalidDataException BadSchema() => new("Not a recognized Opti journal schema.");

    private static string CanonicalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Expected an absolute local path.");
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(full, Path.TrimEndingDirectorySeparator(path), comparison))
            throw new ArgumentException("Expected a canonical path, not navigation segments.");
        if (OperatingSystem.IsWindows())
        {
            var root = Path.GetPathRoot(full);
            if (root is not { Length: 3 } || !char.IsAsciiLetter(root[0]) || root[1] != ':' ||
                full.AsSpan(3).Contains(':') || new DriveInfo(root).DriveType != DriveType.Fixed)
                throw new ArgumentException("Expected a fixed local drive, not a device, stream or network path.");
        }
        return full;
    }

    private static string SnapshotName(string name)
    {
        if (!name.EndsWith(".db", StringComparison.OrdinalIgnoreCase) || name.Length is < 4 or > 96)
            throw new ArgumentException("Expected a simple snapshot .db filename.", nameof(name));
        if (name.Equals("journal.db", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The live journal filename is reserved, even when missing.", nameof(name));
        string stem = name[..^3].ToUpperInvariant();
        if (stem.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_') ||
            stem is "CON" or "PRN" or "AUX" or "NUL" ||
            stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
            char.IsAsciiDigit(stem[3]))
            throw new ArgumentException("Unsafe snapshot filename.", nameof(name));
        return name;
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void CheckDirectories(string path)
    {
        for (DirectoryInfo? dir = new(path); dir is not null; dir = dir.Parent)
            if (Attributes(dir.FullName) is not { } a || (a & (Unsafe | FileAttributes.Directory)) != FileAttributes.Directory)
                throw new IOException("An expected local directory is missing or is a link.");
    }

    private static void CheckPrivateDirectory(string path)
    {
        CheckDirectories(path);
        if (OperatingSystem.IsLinux() && (File.GetUnixFileMode(path) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)) != 0)
            throw new IOException("The snapshot directory permits access outside its owner.");
    }

    private static void RequireFile(string path) => RequireFileAttributes(Attributes(path) ?? throw new FileNotFoundException("Expected SQLite file."));

    private static void RequireFileAttributes(FileAttributes a)
    {
        if ((a & (Unsafe | FileAttributes.Directory)) != 0) throw new IOException("Expected a local non-link file.");
    }

    private static void RequireAbsent(string path)
    {
        if (Attributes(path) is not null || new FileInfo(path).LinkTarget is not null)
            throw new IOException("Snapshot name or one of its companion names already exists.");
    }

    private static void RequireNoCompanions(string path)
    {
        foreach (var suffix in Companions) RequireAbsent(path + suffix);
    }

    private static void TryRemoveStage(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void PublishWithoutReplace(string staged, string destination)
    {
        // File.Move can fall back to copying on some filesystems. Fail instead of exposing partial bytes.
        const int cwd = -100; // AT_FDCWD; the actual paths passed are absolute.
        const uint noReplace = 1; // RENAME_NOREPLACE
        bool renamed = OperatingSystem.IsWindows()
            ? MoveFileEx(staged, destination, 0) // Neither REPLACE_EXISTING nor COPY_ALLOWED.
            : RenameAt2(cwd, staged, cwd, destination, noReplace) == 0;
        if (!renamed) throw new IOException("Atomic no-replace snapshot publication failed.", new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string from, string to, uint flags);

    [DllImport("libc.so.6", EntryPoint = "renameat2", ExactSpelling = true, SetLastError = true)]
    private static extern int RenameAt2(int oldDir, [MarshalAs(UnmanagedType.LPUTF8Str)] string from,
        int newDir, [MarshalAs(UnmanagedType.LPUTF8Str)] string to, uint flags);
}
