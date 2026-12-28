using Microsoft.Data.Sqlite;
using Opti.Fixes.Journal;

namespace Opti.Tests;

public sealed class SqliteJournalSnapshotTests
{
    private const string Snapshot = "journal-point-in-time.db";
    private const string Pending = "fixture-after-frozen-boundary";
    private const string Session = "fixture-session";
    private const string At = "2026-12-01T04:05:06.1234567+01:00";
    private const string RetiredAt = "2026-12-02T03:04:05.1234567+01:00";
    private const string State = """{"exists":true,"kind":"String","value":"fixture-value"}""";
    private const string Layer = """{"value":{"exists":true,"kind":"String","value":"fixture-value"},"parentId":5}""";

    [Fact]
    public void LiveWalSnapshotKeepsCommittedRowsButNotUncommittedOrLaterRows()
    {
        using var temp = new Fixture();
        using var activeWriter = Fixture.Open(temp.Source);
        Fixture.CreateJournal(activeWriter, 12, wal: true);
        Fixture.AddRegistration(activeWriter);
        Fixture.AddChange(activeWriter, 5, "baseline-only", columns: 12);
        Fixture.Run(activeWriter, "PRAGMA wal_checkpoint(TRUNCATE)");
        byte[] checkpointed = Fixture.ReadMainFileWithLiveWriter(temp.Source);

        Fixture.AddChange(activeWriter, 7, "committed-wal-witness", columns: 12, readback: 1, layer: Layer);
        Fixture.Run(activeWriter, "UPDATE changes SET rolled_back=1,rolled_back_at=$retired WHERE id=5", ("$retired", RetiredAt));
        Assert.True(new FileInfo(temp.Source + "-wal").Length > 32);
        Assert.Equal(checkpointed, Fixture.ReadMainFileWithLiveWriter(temp.Source)); // The committed witness was not checkpointed.

        using var uncommitted = activeWriter.BeginTransaction();
        Fixture.AddChange(activeWriter, 8, "fixture-not-committed", columns: 12, transaction: uncommitted);
        string published = SqliteJournalSnapshot.Create(temp.Source, temp.Output, Snapshot);
        Assert.Equal(Path.Combine(temp.Output, Snapshot), published);
        uncommitted.Rollback();
        Fixture.AddChange(activeWriter, 9, Pending, columns: 12);
        Assert.Equal("wal", Fixture.Scalar(activeWriter, "PRAGMA journal_mode"));
        Assert.Equal(3L, Fixture.Scalar(activeWriter, "SELECT count(*) FROM changes"));
        Assert.Equal(3007L, Fixture.Scalar(activeWriter, "PRAGMA user_version"));

        using var proof = Fixture.Open(published, SqliteOpenMode.ReadOnly);
        Assert.Equal("delete", Fixture.Scalar(proof, "PRAGMA journal_mode"));
        Assert.Equal("ok", Fixture.Scalar(proof, "PRAGMA integrity_check"));
        Assert.Equal(3007L, Fixture.Scalar(proof, "PRAGMA user_version"));
        Assert.Equal(7L, Fixture.Scalar(proof, "SELECT seq FROM sqlite_sequence WHERE name='changes'"));
        Assert.Equal(Fixture.Schema(activeWriter), Fixture.Schema(proof));
        using var cmd = proof.CreateCommand();
        cmd.CommandText = """
            SELECT id, session_id, target, rolled_back, rolled_back_at, previous_json, readback_evidence, ts, after_json
            FROM changes ORDER BY id
            """;
        using var read = cmd.ExecuteReader();
        Assert.True(read.Read());
        Assert.Equal(5L, read.GetInt64(0));
        Assert.Equal(Session, read.GetString(1));
        Assert.Equal("baseline-only", read.GetString(2));
        Assert.Equal(1L, read.GetInt64(3));
        Assert.Equal(RetiredAt, read.GetString(4));
        Assert.True(read.IsDBNull(5));
        Assert.Equal(0L, read.GetInt64(6));
        Assert.Equal(At, read.GetString(7));
        Assert.Equal(State, read.GetString(8));
        Assert.True(read.Read());
        Assert.Equal(7L, read.GetInt64(0));
        Assert.Equal(Session, read.GetString(1));
        Assert.Equal("committed-wal-witness", read.GetString(2));
        Assert.Equal(0L, read.GetInt64(3));
        Assert.True(read.IsDBNull(4));
        Assert.Equal(Layer, read.GetString(5)); // Raw parent link is not rebuilt or inferred.
        Assert.Equal(1L, read.GetInt64(6));
        Assert.Equal(At, read.GetString(7));
        Assert.Equal(State, read.GetString(8));
        Assert.False(read.Read());
        read.Close();
        Assert.Equal($"{Session}|{At}|fixture-goal|fixture-restore-point|fixture-note",
            Fixture.Scalar(proof, "SELECT session_id||'|'||started_at||'|'||goal||'|'||restore_point||'|'||notes FROM sessions"));
        proof.Close();
        temp.OnlyPublished();
        if (OperatingSystem.IsLinux())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(published));
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(11, false)]
    [InlineData(11, true)]
    public void HistoricalSchemaAndRawValuesArePreservedWithoutRunningMigrations(int columnCount, bool wal)
    {
        using var temp = new Fixture();
        string[] oldSchema;
        using (var seed = Fixture.Open(temp.Source))
        {
            Fixture.CreateJournal(seed, columnCount, wal);
            Fixture.AddRegistration(seed);
            Fixture.AddChange(seed, 5, "legacy-row", columnCount, layer: columnCount == 11 ? Layer : null);
            oldSchema = Fixture.Schema(seed);
        }

        string published = SqliteJournalSnapshot.Create(temp.Source, temp.Output, Snapshot);

        using var input = Fixture.Open(temp.Source, SqliteOpenMode.ReadOnly);
        using var copy = Fixture.Open(published, SqliteOpenMode.ReadOnly);
        foreach (var db in new[] { input, copy })
        {
            Assert.Equal(oldSchema, Fixture.Schema(db));
            Assert.Equal((long)columnCount, Fixture.Scalar(db, "SELECT count(*) FROM pragma_table_info('changes')"));
            Assert.Equal(0L, Fixture.Scalar(db, "SELECT count(*) FROM pragma_table_info('changes') WHERE name='readback_evidence'"));
            Assert.Equal(3007L, Fixture.Scalar(db, "PRAGMA user_version"));
            Assert.Equal("legacy-row", Fixture.Scalar(db, "SELECT target FROM changes WHERE id=5"));
            Assert.Equal(State, Fixture.Scalar(db, "SELECT before_json FROM changes WHERE id=5"));
            Assert.Equal("fixture-note", Fixture.Scalar(db, "SELECT notes FROM sessions"));
            if (columnCount == 11) Assert.Equal(Layer, Fixture.Scalar(db, "SELECT previous_json FROM changes WHERE id=5"));
        }
        temp.OnlyPublished();
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("not-sqlite")]
    [InlineData("different-schema")]
    [InlineData("changes-only")]
    [InlineData("mixed-data")]
    [InlineData("wrong-column")]
    public void UnrecognizedOrMissingSourceNeverPublishesOrLeavesAStagingFile(string kind)
    {
        using var temp = new Fixture();
        if (kind == "not-sqlite") File.WriteAllText(temp.Source, new string('x', 120));
        if (kind is "different-schema" or "changes-only" or "mixed-data" or "wrong-column")
        {
            using var db = Fixture.Open(temp.Source);
            if (kind != "different-schema") Fixture.CreateJournal(db, 12, wal: false);
            if (kind == "wrong-column") Fixture.Run(db, "ALTER TABLE changes RENAME COLUMN target TO unknown_field");
            else if (kind == "changes-only") Fixture.Run(db, "DROP TABLE sessions");
            else Fixture.Run(db, "CREATE TABLE unrelated_fixture_data(k TEXT PRIMARY KEY)");
        }

        var error = Record.Exception(() => SqliteJournalSnapshot.Create(temp.Source, temp.Output, Snapshot));
        if (kind == "missing")
        {
            Assert.IsType<FileNotFoundException>(error);
            Assert.False(File.Exists(temp.Source));
        }
        else Assert.IsType<InvalidDataException>(error);
        Assert.Empty(Directory.GetFileSystemEntries(temp.Output));
    }

    [Theory]
    [InlineData("")]
    [InlineData("-wal")]
    [InlineData("-shm")]
    [InlineData("-journal")]
    public void ExistingDestinationAndExistingCompanionsAreNeverChanged(string suffix)
    {
        using var temp = new Fixture();
        using var db = Fixture.Open(temp.Source);
        Fixture.CreateJournal(db, 12, wal: false);
        string claimed = Path.Combine(temp.Output, Snapshot + suffix);
        File.WriteAllText(claimed, "fixture-do-not-replace");

        Assert.Throws<IOException>(() => SqliteJournalSnapshot.Create(temp.Source, temp.Output, Snapshot));

        Assert.Equal("fixture-do-not-replace", File.ReadAllText(claimed));
        Assert.Equal(claimed, Assert.Single(Directory.GetFileSystemEntries(temp.Output)));
    }

    [Fact]
    public void SourceAliasAndRelativePathsAreRejected()
    {
        using var temp = new Fixture();
        using (var db = Fixture.Open(temp.Source))
            Fixture.CreateJournal(db, 11, wal: false);
        Assert.Throws<ArgumentException>(() => SqliteJournalSnapshot.Create("relative.db", temp.Output, Snapshot));
        Assert.Throws<ArgumentException>(() => SqliteJournalSnapshot.Create(temp.Source, ".", Snapshot));
        Assert.Throws<ArgumentException>(() => SqliteJournalSnapshot.Create(temp.Source, temp.Output, "../outside.db"));
        Assert.Throws<ArgumentException>(() => SqliteJournalSnapshot.Create(temp.Source, temp.Output, "CON.db"));
        byte[] original = File.ReadAllBytes(temp.Source);
        Assert.Throws<IOException>(() => SqliteJournalSnapshot.Create(temp.Source, Path.GetDirectoryName(temp.Source)!, Path.GetFileName(temp.Source)));
        Assert.Equal(original, File.ReadAllBytes(temp.Source));
        Assert.Empty(Directory.GetFileSystemEntries(temp.Output));
    }

    [Fact]
    public void ReservesTheLiveJournalNameEvenWhenTheDestinationDoesNotExist()
    {
        using var temp = new Fixture();
        using (var db = Fixture.Open(temp.Source))
            Fixture.CreateJournal(db, 12, wal: false);
        string reserved = Path.Combine(temp.Output, "Journal.DB");
        Assert.False(File.Exists(reserved));

        Assert.Throws<ArgumentException>(() => SqliteJournalSnapshot.Create(temp.Source, temp.Output, "Journal.DB"));

        Assert.Empty(Directory.GetFileSystemEntries(temp.Output));
    }

    [Fact]
    public void LinuxRejectsLinksAndAGroupAccessibleDestinationDirectory()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var temp = new Fixture();
        using (var db = Fixture.Open(temp.Source))
            Fixture.CreateJournal(db, 12, wal: false);
        string fileLink = Path.Combine(Path.GetDirectoryName(temp.Source)!, "alias.db");
        File.CreateSymbolicLink(fileLink, temp.Source);
        Assert.Throws<IOException>(() => SqliteJournalSnapshot.Create(fileLink, temp.Output, Snapshot));

        string directoryLink = Path.Combine(Path.GetDirectoryName(temp.Source)!, "destination-alias");
        Directory.CreateSymbolicLink(directoryLink, temp.Output);
        Assert.Throws<IOException>(() => SqliteJournalSnapshot.Create(temp.Source, directoryLink, Snapshot));

        string claimed = Path.Combine(temp.Output, Snapshot);
        string absent = Path.Combine(Path.GetDirectoryName(temp.Source)!, "must-stay-absent.db");
        File.CreateSymbolicLink(claimed, absent);
        Assert.Throws<IOException>(() => SqliteJournalSnapshot.Create(temp.Source, temp.Output, Snapshot));
        Assert.False(File.Exists(absent));
        Assert.Equal(absent, new FileInfo(claimed).LinkTarget);
        File.Delete(claimed);

        string sourceSidecar = temp.Source + "-wal";
        File.CreateSymbolicLink(sourceSidecar, absent);
        Assert.Throws<IOException>(() => SqliteJournalSnapshot.Create(temp.Source, temp.Output, Snapshot));
        File.Delete(sourceSidecar);

        File.SetUnixFileMode(temp.Output, File.GetUnixFileMode(temp.Output) | UnixFileMode.GroupExecute);
        Assert.Throws<IOException>(() => SqliteJournalSnapshot.Create(temp.Source, temp.Output, Snapshot));
        Assert.Empty(Directory.GetFileSystemEntries(temp.Output));
    }

    [Fact]
    public async Task CompetingCallersNeverOverwriteAndLeaveASingleVerifiedDatabase()
    {
        using var temp = new Fixture();
        string other = Path.Combine(Path.GetDirectoryName(temp.Source)!, "second-journal.db");
        using (var first = Fixture.Open(temp.Source))
        using (var second = Fixture.Open(other))
        {
            Fixture.CreateJournal(first, 10, wal: false);
            Fixture.CreateJournal(second, 12, wal: false);
            Fixture.AddChange(first, 5, "first-candidate", 10);
            Fixture.AddChange(second, 5, "second-candidate", 12);
        }
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(string Source, bool Won)> Attempt(string source) => Task.Run(async () =>
        {
            await start.Task;
            try { SqliteJournalSnapshot.Create(source, temp.Output, Snapshot); return (source, true); }
            catch (IOException) { return (source, false); }
        });
        var a = Attempt(temp.Source);
        var b = Attempt(other);
        start.SetResult();
        var winner = Assert.Single(await Task.WhenAll(a, b), x => x.Won);
        string expected = winner.Source == temp.Source ? "first-candidate" : "second-candidate";
        using var completed = Fixture.Open(Path.Combine(temp.Output, Snapshot), SqliteOpenMode.ReadOnly);
        Assert.Equal(expected, Fixture.Scalar(completed, "SELECT target FROM changes"));
        Assert.Equal("ok", Fixture.Scalar(completed, "PRAGMA integrity_check"));
        completed.Close();
        temp.OnlyPublished();
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-journal-snapshot-tests-");
        public string Source => Path.Combine(_root.FullName, "fixture.db");
        public string Output { get; }

        public Fixture()
        {
            Output = Path.Combine(_root.FullName, "private");
            if (OperatingSystem.IsLinux())
                Directory.CreateDirectory(Output, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            else Directory.CreateDirectory(Output);
        }

        public void OnlyPublished() =>
            Assert.Equal(Path.Combine(Output, Snapshot), Assert.Single(Directory.GetFileSystemEntries(Output)));

        // The WAL fixture deliberately keeps its SQLite writer open. Windows requires the observing
        // read-only handle to share the writer's existing access; closing/checkpointing the writer
        // instead would defeat the raw-main-file equality assertion.
        public static byte[] ReadMainFileWithLiveWriter(string path)
        {
            using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var bytes = new MemoryStream();
            source.CopyTo(bytes);
            return bytes.ToArray();
        }

        public static SqliteConnection Open(string path, SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate)
        {
            var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
            db.Open();
            return db;
        }

        public static void CreateJournal(SqliteConnection db, int columns, bool wal)
        {
            if (wal) Run(db, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
            string previous = columns >= 11 ? ", previous_json TEXT NULL" : "";
            string readback = columns >= 12 ? ", readback_evidence INTEGER NOT NULL DEFAULT 0" : "";
            Run(db, $"""
                PRAGMA user_version=3007;
                CREATE TABLE changes(id INTEGER PRIMARY KEY AUTOINCREMENT, fix_id TEXT NOT NULL, type TEXT NOT NULL,
                  target TEXT NOT NULL COLLATE NOCASE, before_json TEXT NOT NULL, after_json TEXT NOT NULL,
                  ts TEXT NOT NULL, session_id TEXT NOT NULL, rolled_back INTEGER NOT NULL DEFAULT 0,
                  rolled_back_at TEXT NULL{previous}{readback});
                CREATE INDEX ix_changes_target ON changes(type,target);
                CREATE TABLE sessions(session_id TEXT PRIMARY KEY, started_at TEXT NOT NULL,
                  goal TEXT NULL,restore_point TEXT NULL,notes TEXT NULL);
                """);
        }

        public static void AddRegistration(SqliteConnection db) =>
            Run(db, "INSERT INTO sessions VALUES($s,$at,'fixture-goal','fixture-restore-point','fixture-note')", ("$s", Session), ("$at", At));

        public static void AddChange(SqliteConnection db, long id, string target, int columns, long readback = 0,
            string? layer = null, SqliteTransaction? transaction = null)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = transaction;
            string tail = columns >= 11 ? ",previous_json" : "", values = columns >= 11 ? ",$layer" : "";
            if (columns >= 12) { tail += ",readback_evidence"; values += ",$evidence"; }
            cmd.CommandText = $"""
                INSERT INTO changes(id,fix_id,type,target,before_json,after_json,ts,session_id{tail})
                VALUES($id,'fixture-fix','Display',$target,$state,$state,$at,$session{values})
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$target", target);
            cmd.Parameters.AddWithValue("$state", State);
            cmd.Parameters.AddWithValue("$at", At);
            cmd.Parameters.AddWithValue("$session", Session);
            if (columns >= 11) cmd.Parameters.AddWithValue("$layer", (object?)layer ?? DBNull.Value);
            if (columns >= 12) cmd.Parameters.AddWithValue("$evidence", readback);
            cmd.ExecuteNonQuery();
        }

        public static void Run(SqliteConnection db, string sql, params (string Name, object Value)[] values)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value);
            cmd.ExecuteNonQuery();
        }

        public static object? Scalar(SqliteConnection db, string sql)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar();
        }

        public static string[] Schema(SqliteConnection db)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT type||'|'||name||'|'||coalesce(sql,'') FROM sqlite_schema ORDER BY name";
            using var reader = cmd.ExecuteReader();
            List<string> values = [];
            while (reader.Read()) values.Add(reader.GetString(0));
            return values.ToArray();
        }

        public void Dispose() => _root.Delete(true);
    }
}
