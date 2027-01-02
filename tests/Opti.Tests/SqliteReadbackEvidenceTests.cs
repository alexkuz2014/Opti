using Microsoft.Data.Sqlite;
using Opti.Core.Fixes;
using Opti.Core.Json;
using Opti.Fixes.Journal;

namespace Opti.Tests;

public sealed class SqliteReadbackEvidenceTests
{
    private const string Target = "fixture-display";
    private static readonly DateTimeOffset Time = new(2026, 10, 1, 11, 35, 0, TimeSpan.FromHours(-4));
    private static readonly StateValue Original = StateValue.Str("60");
    private static readonly StateValue Proposed = StateValue.Str("120");
    private static readonly StateValue Later = StateValue.Str("144");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExistingRowsMigrateWithoutInventingReadback(bool hadPreviousColumn)
    {
        using var temp = new JournalDirectory();
        temp.CreateOldSchema(hadPreviousColumn);
        long newId;
        using (var journal = new SqliteChangeJournal(temp.Database))
        {
            var old = Assert.Single(journal.GetAll());
            Assert.Equal(1L, old.Id);
            Assert.Equal(Original, old.Before);
            Assert.Equal(Proposed, old.After);
            Assert.True(Time.EqualsExact(old.Timestamp));
            Assert.Equal(hadPreviousColumn ? Original : null, old.Previous);
            Assert.Null(old.ParentId);
            Assert.Equal<ChangeReadbackEvidence?>(ChangeReadbackEvidence.Unknown, journal.GetReadbackEvidence(old));

            newId = journal.Append(Row("fixture-new-display"));
            Assert.True(newId > old.Id);
        }

        // Reopening an already migrated database leaves both forms and the default intact.
        using var reopened = new SqliteChangeJournal(temp.Database);
        Assert.Equal(2, reopened.GetAll().Count);
        Assert.All(reopened.GetAll(), row =>
            Assert.Equal<ChangeReadbackEvidence?>(ChangeReadbackEvidence.Unknown, reopened.GetReadbackEvidence(row)));
        var historical = reopened.GetAllWithHistoricalReadback();
        Assert.Equal(reopened.GetAll().Select(r=>r.Id),historical.Select(r=>r.Record.Id));
        Assert.All(historical,row=>Assert.Equal(HistoricalReadbackMark.Unknown,row.Readback));
        Assert.Equal(Original, Find(reopened, newId).Previous);
    }

    [Fact]
    public void ExactObservedValuePersistsSeparatelyFromTheChangeRow()
    {
        using var temp = new JournalDirectory();
        long first;
        long other;
        using (var journal = new SqliteChangeJournal(temp.Database))
        {
            first = journal.Append(Row());
            other = journal.Append(Row("fixture-second-display"));
            var snapshot = Find(journal, first);
            Assert.False(journal.TryMarkVerifiedReadback(snapshot, StateValue.DWord(120)));
            Assert.False(journal.TryMarkVerifiedReadback(Row(id: first, time: Time.ToUniversalTime()), Proposed));
            Assert.Equal<ChangeReadbackEvidence?>(ChangeReadbackEvidence.Unknown, journal.GetReadbackEvidence(snapshot));
            Assert.True(journal.TryMarkVerifiedReadback(snapshot, Proposed));
            Assert.True(journal.TryMarkVerifiedReadback(snapshot, Proposed));
        }

        using var reopened = new SqliteChangeJournal(temp.Database);
        var saved = Find(reopened, first);
        Assert.Equal(first, SqliteChangeJournal.VerifyAppend(first, Row(), saved));
        Assert.Equal<ChangeReadbackEvidence?>(ChangeReadbackEvidence.Verified, reopened.GetReadbackEvidence(saved));
        Assert.Equal<ChangeReadbackEvidence?>(ChangeReadbackEvidence.Unknown, reopened.GetReadbackEvidence(Find(reopened, other)));
    }

    [Fact]
    public void SupersededRetiredAndRemovedIntentsDoNotAcquireEvidence()
    {
        using var temp = new JournalDirectory();
        using var journal = new SqliteChangeJournal(temp.Database);
        var first = Find(journal, journal.Append(Row()));
        var second = Find(journal, journal.Append(Row(parent: first.Id)));

        Assert.False(journal.TryMarkVerifiedReadback(first, Proposed));
        Assert.Null(journal.GetReadbackEvidence(first));
        Assert.Equal<ChangeReadbackEvidence?>(ChangeReadbackEvidence.Unknown, journal.GetReadbackEvidence(second));

        journal.MarkRolledBack(second.Id, Time.AddHours(1));
        Assert.False(journal.TryMarkVerifiedReadback(second, Later));
        Assert.Null(journal.GetReadbackEvidence(second));
        Assert.True(Find(journal, second.Id).RolledBack);
        Assert.Equal<ChangeReadbackEvidence?>(ChangeReadbackEvidence.Unknown, journal.GetReadbackEvidence(first));

        journal.Remove(first.Id);
        Assert.False(journal.TryMarkVerifiedReadback(first, Proposed));
        Assert.Null(journal.GetReadbackEvidence(first));
        Assert.Equal(second.Id, Assert.Single(journal.GetAll()).Id);
    }

    private static ChangeRecord Find(SqliteChangeJournal journal, long id) =>
        Assert.Single(journal.GetAll(), row => row.Id == id);

    private static ChangeRecord Row(string target = Target, long id = 0, long? parent = null, DateTimeOffset? time = null) => new()
    {
        Id = id, SessionId = "fixture-session", FixId = "fixture-fix", Type = ChangeType.Display, Target = target,
        Before = Original, Previous = parent is null ? Original : Proposed, ParentId = parent,
        After = parent is null ? Proposed : Later, Timestamp = time ?? Time,
    };

    private sealed class JournalDirectory : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-readback-journal-");
        public string Database => Path.Combine(_root.FullName, "journal.db");

        public void CreateOldSchema(bool hadPreviousColumn)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
            db.Open();
            using var sql = db.CreateCommand();
            var oldColumn = hadPreviousColumn ? ", previous_json TEXT NULL" : "";
            sql.CommandText = $"""
                CREATE TABLE changes(
                  id INTEGER PRIMARY KEY AUTOINCREMENT, fix_id TEXT NOT NULL, type TEXT NOT NULL,
                  target TEXT NOT NULL COLLATE NOCASE, before_json TEXT NOT NULL, after_json TEXT NOT NULL,
                  ts TEXT NOT NULL, session_id TEXT NOT NULL, rolled_back INTEGER NOT NULL DEFAULT 0,
                  rolled_back_at TEXT NULL{oldColumn});
                """;
            sql.ExecuteNonQuery();

            var previousColumn = hadPreviousColumn ? ",previous_json" : "";
            var previousValue = hadPreviousColumn ? ",$previous" : "";
            sql.CommandText = $"""
                INSERT INTO changes(fix_id,type,target,before_json,after_json,ts,session_id{previousColumn})
                VALUES('fixture-fix','Display',$target,$before,$after,$time,'fixture-session'{previousValue});
                """;
            sql.Parameters.AddWithValue("$target", Target);
            sql.Parameters.AddWithValue("$before", OptiJson.Serialize(Original));
            sql.Parameters.AddWithValue("$after", OptiJson.Serialize(Proposed));
            sql.Parameters.AddWithValue("$time", Time.ToString("O"));
            if (hadPreviousColumn)
                sql.Parameters.AddWithValue("$previous", OptiJson.Serialize(new { Value = Original, ParentId = (long?)null }));
            sql.ExecuteNonQuery();
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
