using Opti.Core.Fixes;
using Opti.Fixes.Journal;

namespace Opti.Tests;

public sealed class SqliteAppendEvidenceTests
{
    private static readonly DateTimeOffset Time = new DateTimeOffset(2026, 10, 1, 11, 35, 0, TimeSpan.FromHours(-4)).AddTicks(1234567);

    private static ChangeRecord Row(long id = 0, string? difference = null, long? parent = null) => new()
    {
        Id = id,
        SessionId = difference == "session" ? "other" : "session",
        FixId = difference == "fix" ? "other" : "fix",
        Type = difference == "type" ? ChangeType.Display : ChangeType.Registry,
        Target = difference == "target" ? "KEY" : "key",
        Before = difference == "before" ? StateValue.Str("other") : StateValue.Missing,
        Previous = difference switch
        {
            "previous" => StateValue.Str("other"),
            "legacy" => null,
            _ => parent is null ? StateValue.Missing : StateValue.Str("первый"),
        },
        ParentId = difference == "parent" ? 5 : parent,
        After = difference == "after" ? StateValue.Str("other") : StateValue.Str(parent is null ? "первый" : "второй"),
        Timestamp = difference switch { "time" => Time.AddTicks(1), "offset" => Time.ToUniversalTime(), _ => Time },
        RolledBack = difference == "retired",
        RolledBackAt = difference == "stamp" ? Time : null,
    };

    [Theory]
    [InlineData(null)]
    [InlineData(-1L)]
    [InlineData(0L)]
    [InlineData(40L)]
    [InlineData("41")]
    public void MissingOrMismatchedAcknowledgementIsNotAnInsert(object? acknowledgement)
    {
        Assert.Throws<InvalidDataException>(() =>
            SqliteChangeJournal.VerifyAppend(acknowledgement, Row(), Row(41)));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("session")]
    [InlineData("fix")]
    [InlineData("type")]
    [InlineData("target")]
    [InlineData("before")]
    [InlineData("previous")]
    [InlineData("legacy")]
    [InlineData("parent")]
    [InlineData("after")]
    [InlineData("time")]
    [InlineData("offset")]
    [InlineData("retired")]
    [InlineData("stamp")]
    public void NumberAloneCannotConfirmAnUnrelatedOrIncompleteRow(string difference)
    {
        var saved = difference == "missing" ? null : Row(41, difference);
        Assert.Throws<InvalidDataException>(() => SqliteChangeJournal.VerifyAppend(41L, Row(), saved));
    }

    [Fact]
    public void CommittedRowsRoundTripWithExactLayerAndTimestamp()
    {
        using var temp = new JournalDirectory();
        long firstId, nextId;
        using (var writer = new SqliteChangeJournal(temp.Database))
        {
            firstId = writer.Append(Row());
            nextId = writer.Append(Row(parent: firstId));
            Assert.True(firstId > 0 && nextId > firstId);
        }
        using var reader = new SqliteChangeJournal(temp.Database);
        var rows = reader.GetAll();
        Assert.Equal(2, rows.Count);
        Assert.Equal(firstId, SqliteChangeJournal.VerifyAppend(firstId, Row(), rows[0]));
        Assert.Equal(nextId, SqliteChangeJournal.VerifyAppend(nextId, Row(parent: firstId), rows[1]));
        Assert.True(Time.EqualsExact(rows[1].Timestamp));
        Assert.Equal(firstId, rows[1].ParentId);
        Assert.Equal(rows[0].After, rows[1].Previous);
        Assert.Equal(StateValue.Missing, rows[1].Before);
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("retired")]
    [InlineData("stamp")]
    public void UnrepresentableNewLayerIsNotCommitted_AndWriterCanRetry(string difference)
    {
        using var temp = new JournalDirectory();
        using var writer = new SqliteChangeJournal(temp.Database);
        using var reader = new SqliteChangeJournal(temp.Database);
        long firstId = writer.Append(Row());

        // В старой форме без Previous нельзя сохранить ParentId. Снятые записи тоже не новые.
        Assert.Throws<InvalidDataException>(() => writer.Append(Row(difference: difference, parent: firstId)));
        Assert.Equal(firstId, Assert.Single(reader.GetAll()).Id);
        Assert.Equal(firstId, Assert.Single(writer.GetAll()).Id);

        long id = writer.Append(Row(parent: firstId));
        Assert.True(id > firstId);
        Assert.Equal(id, reader.GetActiveLatest(ChangeType.Registry, "key")!.Id);
        Assert.Equal(2, reader.GetAll().Count);
    }

    [Fact]
    public void LegacyRootWithoutPreviousRemainsReadableAndDistinctFromMissing()
    {
        using var temp = new JournalDirectory();
        using var journal = new SqliteChangeJournal(temp.Database);
        long id = journal.Append(Row(difference: "legacy"));
        var stored = Assert.Single(journal.GetAll());
        Assert.Equal(id, stored.Id);
        Assert.Null(stored.Previous);
        Assert.Null(stored.ParentId);
        Assert.Equal(StateValue.Missing, stored.Before);
    }

    private sealed class JournalDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("opti-sqlite-ack-");
        public string Database => Path.Combine(_directory.FullName, "journal.db");
        public void Dispose() => _directory.Delete(true);
    }
}
