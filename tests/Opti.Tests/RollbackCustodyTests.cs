using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class RollbackCustodyTests
{
    private static readonly StateValue Zero = StateValue.DWord(0);
    private static readonly StateValue One = StateValue.DWord(1);
    private static readonly StateValue Two = StateValue.DWord(2);

    private static ChangeRecord Row(long id, string target = "key", long? parent = null) => new()
    {
        Id = id, Timestamp = DateTimeOffset.UnixEpoch.AddMinutes(id), SessionId = $"s{id}", FixId = $"f{id}",
        Type = ChangeType.Registry, Target = target, ParentId = parent, Before = Zero,
        Previous = parent is null ? Zero : One, After = parent is null ? One : Two,
    };

    // Как в SQLite, новое чтение возвращает отдельные объекты, а не изменённый снимок вызывающего кода.
    private static ChangeRecord Copy(ChangeRecord r, string? different = null) => new()
    {
        Id = r.Id, SessionId = different == "session" ? "foreign" : r.SessionId,
        FixId = different == "fix" ? "other" : r.FixId,
        Type = different == "type" ? ChangeType.File : r.Type,
        Target = different == "target" ? "foreign" : r.Target,
        Timestamp = different == "time" ? r.Timestamp.AddTicks(1) : r.Timestamp,
        ParentId = different == "parent" ? 99L : r.ParentId,
        Before = different == "baseline" ? Two : r.Before,
        Previous = different == "previous" ? Two : r.Previous,
        After = different == "after" ? Two : r.After,
        RolledBack = r.RolledBack, RolledBackAt = r.RolledBackAt,
    };

    [Theory]
    [InlineData("session")]
    [InlineData("fix")]
    [InlineData("type")]
    [InlineData("target")]
    [InlineData("time")]
    [InlineData("parent")]
    [InlineData("baseline")]
    [InlineData("previous")]
    [InlineData("after")]
    [InlineData("missing")]
    public void ReplacedJournalCannotTransferConsentByReusingIds(string different)
    {
        var first = Row(1);
        var other = Row(2, "valid");
        var journal = different == "missing" ? new Ledger(other) : new Ledger(Copy(first, different), other);
        var backend = new Backend();
        backend.State.Seed("valid", One);
        var result = Service(backend, journal).RollbackRecords([first, other]);

        Incomplete(result);
        Assert.Equal(0, backend.Reads);
        Assert.Empty(backend.State.Writes);
        Assert.Empty(journal.Marks);
    }

    [Theory]
    [InlineData("silent")]
    [InlineData("throw")]
    [InlineData("unreadable")]
    [InlineData("replace-row")]
    [InlineData("wrong-stamp")]
    [InlineData("drop-row")]
    public void ConfirmedBackendWithoutConfirmedJournalNeverEarnsCreditOrAnExtraWrite(string failure)
    {
        var journal = new Ledger(Row(1)) { Failure = failure };
        var backend = new Backend();
        backend.State.Seed("key", One);
        var report = Service(backend, journal).RollbackSession("s1");

        Incomplete(report);
        Assert.Contains("журнал", Assert.Single(report.Errors));
        Assert.Equal(Zero, Assert.Single(backend.State.Writes).Value);
        Assert.Single(journal.Marks);
        if (failure is "silent" or "throw")
        {
            journal.Failure = null;
            var retry = Service(backend, journal).RollbackAll();
            Assert.Single(retry.SkippedChangedExternally);
            Assert.Empty(retry.Restored);
            Assert.Empty(retry.RestoredValues);
            Assert.Single(backend.State.Writes);
            Assert.False(Assert.Single(journal.GetAll()).RolledBack);
        }
    }

    [Fact]
    public void PartialRetirementOfOneTargetCannotCountAsRestored()
    {
        var journal = new Ledger(Row(1), Row(2, parent: 1)) { Failure = "ignore-first" };
        var backend = new Backend();
        backend.State.Seed("key", Two);
        var report = Service(backend, journal).RollbackAll();

        Incomplete(report);
        Assert.Equal(Zero, Assert.Single(backend.State.Writes).Value);
        Assert.Equal(new long[] { 2, 1 }, journal.Marks);
        Assert.False(journal.GetAll()[0].RolledBack);
        Assert.True(journal.GetAll()[1].RolledBack);
    }

    [Fact]
    public void SupersededLayerStillRequiresVerifiedRetirement_NoBackendWrite()
    {
        var journal = new Ledger(Row(1), Row(2, parent: 1)) { Failure = "silent" };
        var backend = new Backend();
        backend.State.Seed("key", Two);
        var rollback = Service(backend, journal);
        Incomplete(rollback.RollbackFix("f1"));
        journal.Failure = null;
        var retry = rollback.RollbackFix("f1");

        Assert.Empty(retry.Errors);
        Assert.True(Assert.Single(retry.SkippedSupersededBy).RolledBack);
        Assert.Empty(backend.State.Writes);
        Assert.False(journal.GetAll()[1].RolledBack);
    }

    [Fact]
    public void BatchReadbackConfirmsOnlyTheIndependentlyPersistedTarget()
    {
        var journal = new Ledger(Row(1), Row(2, "second")) { Failure = "ignore-first" };
        var backend = new Backend();
        backend.State.Seed("key", One);
        backend.State.Seed("second", One);
        var report = Service(backend, journal).RollbackAll();

        Assert.Single(report.Errors);
        Assert.Equal(2, journal.Reads);
        Assert.Equal("second", Assert.Single(report.Restored).Target);
        Assert.Equal(Zero, Assert.Single(report.RestoredValues).Value);
        Assert.Equal(2, backend.State.Writes.Count);
    }

    [Fact]
    public void FailedBackendReadbackPreservesLedger_NoGuessingOnRetry()
    {
        var journal = new Ledger(Row(1));
        var backend = new Backend { DenyReadback = true };
        backend.State.Seed("key", One);
        var rollback = Service(backend, journal);
        var report = rollback.RollbackAll();

        Incomplete(report);
        Assert.Contains("readback", Assert.Single(report.Errors));
        Assert.False(Assert.Single(journal.GetAll()).RolledBack);
        backend.DenyReadback = false;
        var retry = rollback.RollbackAll();
        Assert.Single(retry.SkippedChangedExternally);
        Assert.Empty(retry.Restored);
        Assert.Single(backend.State.Writes);
        Assert.Empty(journal.Marks);
    }

    [Fact]
    public void NoWritesWhenInitialJournalReadFails()
    {
        var backend = new Backend();
        var journal = new Ledger(Row(1)) { Failure = "initial" };
        Incomplete(Service(backend, journal).RollbackAll());
        Assert.Equal(0, backend.Reads);
        Assert.Empty(backend.State.Writes);
        Assert.Empty(journal.Marks);
    }

    private static void Incomplete(RollbackReport report)
    {
        Assert.NotEmpty(report.Errors);
        Assert.Empty(report.Restored);
        Assert.Empty(report.RestoredValues);
        Assert.Empty(report.SkippedSupersededBy);
        Assert.Empty(report.SkippedChangedExternally);
    }

    private static RollbackService Service(Backend backend, Ledger journal) =>
        new(new BackendRegistry([backend]), journal);

    private sealed class Backend : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        public InMemoryBackend State { get; } = new(ChangeType.Registry);
        public int Reads { get; private set; }
        public bool DenyReadback { get; set; }
        public StateValue Read(string target)
        {
            Reads++;
            if (DenyReadback && State.Writes.Count > 0) throw new IOException("readback denied");
            return State.Read(target);
        }
        public void Write(string target, StateValue value) => State.Write(target, value);
    }

    private sealed class Ledger(params ChangeRecord[] rows) : IChangeJournal
    {
        public string? Failure { get; set; }
        public int Reads { get; private set; }
        public List<long> Marks { get; } = new();

        public void MarkRolledBack(long id, DateTimeOffset at)
        {
            Marks.Add(id);
            if (Failure == "throw") throw new IOException("mark failed");
            if (Failure == "silent" || Failure == "ignore-first" && id == 1) return;
            var row = rows.Single(r => r.Id == id);
            row.RolledBack = true;
            row.RolledBackAt = Failure == "wrong-stamp" ? at.AddTicks(-1) : at;
        }

        public IReadOnlyList<ChangeRecord> GetAll()
        {
            Reads++;
            if (Failure == "initial" || Failure == "unreadable" && Marks.Count > 0) throw new IOException("journal unavailable");
            if (Failure == "drop-row" && Marks.Count > 0) return [];
            return rows.Select(r => Copy(r, Failure == "replace-row" && Marks.Count > 0 ? "session" : null)).ToList();
        }

        public StateValue? GetActiveOriginal(ChangeType type, string target) => throw new NotSupportedException();
        public long Append(ChangeRecord record) => throw new NotSupportedException();
        public void Remove(long recordId) => throw new NotSupportedException();
        public void SaveSession(SessionInfo session) => throw new NotSupportedException();
        public IReadOnlyList<SessionInfo> GetSessions() => throw new NotSupportedException();
    }
}
