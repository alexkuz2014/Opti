using Microsoft.Data.Sqlite;
using Opti.Fixes.Backends;

namespace Opti.Tests;

public sealed class LegacyStateCopyTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-legacy-copy-");
    private string Original => Path.Combine(_root.FullName, "GameTune");
    private string Current => Path.Combine(_root.FullName, "Opti");
    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void ClosedStateIsCopiedButTheOriginalIsPreserved()
    {
        var sessions = Directory.CreateDirectory(Path.Combine(Original, "sessions"));
        File.WriteAllText(Path.Combine(sessions.FullName, "session.json"), "fixture");
        File.WriteAllBytes(Path.Combine(Original, "journal.db"), [1, 2, 3]);

        Assert.True(LegacyStateImport.CopyIfNeeded(Original, Current));
        Assert.Equal("fixture", File.ReadAllText(Path.Combine(Current, "sessions", "session.json")));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(Current, "journal.db")));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(Original, "journal.db")));
        Assert.True(File.Exists(Path.Combine(sessions.FullName, "session.json")));
        Assert.Equal(2, _root.GetDirectories().Length);
    }

    [Fact]
    public void ClosedSqliteJournalCanBeReadFromBothLocations()
    {
        Directory.CreateDirectory(Original);
        var originalDatabase = Path.Combine(Original, "journal.db");
        using (var db = Open(originalDatabase))
        {
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE test_state (value TEXT); INSERT INTO test_state VALUES ('fixture');";
            command.ExecuteNonQuery();
        }
        byte[] before = File.ReadAllBytes(originalDatabase);

        Assert.True(LegacyStateImport.CopyIfNeeded(Original, Current));
        Assert.Equal(before, File.ReadAllBytes(originalDatabase));
        using var copy = Open(Path.Combine(Current, "journal.db"));
        using var query = copy.CreateCommand();
        query.CommandText = "SELECT value FROM test_state;";
        Assert.Equal("fixture", query.ExecuteScalar());
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    [Fact]
    public void ExistingDestinationIsNeverReplaced()
    {
        Directory.CreateDirectory(Original);
        Directory.CreateDirectory(Current);
        File.WriteAllText(Path.Combine(Original, "settings.json"), "legacy");
        File.WriteAllText(Path.Combine(Current, "settings.json"), "current");

        Assert.False(LegacyStateImport.CopyIfNeeded(Original, Current));
        Assert.Equal("current", File.ReadAllText(Path.Combine(Current, "settings.json")));
        Assert.Equal("legacy", File.ReadAllText(Path.Combine(Original, "settings.json")));
    }

    [Theory]
    [InlineData("-wal")]
    [InlineData("-shm")]
    [InlineData("-journal")]
    public void OpenOrUnrecoveredJournalIsNotImported(string sidecar)
    {
        Directory.CreateDirectory(Original);
        File.WriteAllText(Path.Combine(Original, "journal.db" + sidecar), "temporary fixture");

        Assert.Throws<IOException>(() => LegacyStateImport.CopyIfNeeded(Original, Current));
        Assert.False(Directory.Exists(Current));
        Assert.Single(_root.GetDirectories());
        Assert.True(File.Exists(Path.Combine(Original, "journal.db" + sidecar)));
    }

    [Fact]
    public void FailedImportDoesNotPublishAStagedPartialTree()
    {
        // Windows fixture still tests journal protections above; making a link can require privilege there.
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Original);
        File.WriteAllText(Path.Combine(Original, "settings.json"), "fixture");
        Directory.CreateSymbolicLink(Path.Combine(Original, "link"), Path.Combine(Original, "empty"));
        Directory.CreateDirectory(Path.Combine(Original, "empty"));

        Assert.Throws<IOException>(() => LegacyStateImport.CopyIfNeeded(Original, Current));
        Assert.False(Directory.Exists(Current));
        Assert.Single(_root.GetDirectories());
        Assert.Equal("fixture", File.ReadAllText(Path.Combine(Original, "settings.json")));
    }
}
