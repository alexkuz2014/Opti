using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class DriftCustodyTests
{
    private static readonly StateValue Original = StateValue.DWord(0);
    private static readonly StateValue Applied = StateValue.DWord(1);
    private static readonly StateValue Reset = StateValue.DWord(2);
    private static readonly StateValue Edited = StateValue.DWord(3);

    private static ChangeRecord Row(long id = 1, string key = "key", ChangeType type = ChangeType.Registry) => new()
    {
        Id = id, SessionId = "session", FixId = "fix", Timestamp = DateTimeOffset.UnixEpoch.AddMinutes(id),
        Target = key, Type = type, Before = Original, Previous = Original, After = Applied,
    };

    // Независимый снимок, как при повторном чтении SQLite. В тестах замены сохраняем номер строки.
    private static ChangeRecord Copy(ChangeRecord r, string? diff = null) => new()
    {
        Id = r.Id, SessionId = diff == "session" ? "another" : r.SessionId,
        FixId = diff == "fix" ? "different" : r.FixId, Type = diff == "type" ? ChangeType.Bcd : r.Type,
        Target = diff == "target" ? r.Target.ToUpperInvariant() : r.Target,
        Timestamp = diff == "time" ? r.Timestamp.AddTicks(1) : r.Timestamp,
        Before = diff == "baseline" ? Edited : r.Before, Previous = diff == "previous" ? Edited : r.Previous,
        After = diff == "after" ? Edited : r.After, ParentId = diff == "parent" ? 99 : r.ParentId,
        RolledBack = diff == "retired" || r.RolledBack, RolledBackAt = r.RolledBackAt,
    };

    [Fact]
    public void UnknownIsNeitherHealthyNorActionable_AndCountResets()
    {
        var journal = new Ledger(Row(), Row(2, "KEY"), Row(3, "reset"), Row(4, "same"), Row(5, "alias"),
            Row(6, "ignored", ChangeType.File), Copy(Row(7, "gone"), "retired"));
        var backend = new Backend();
        backend.State.Seed("same", Applied);
        backend.State.Seed("alias", Edited);
        backend.AliasIsApplied = true;
        backend.BeforeRead = key => { if (key == "KEY") throw new UnauthorizedAccessException(); };
        var svc = Service(backend, journal);

        var drift = Assert.Single(svc.Check());
        Assert.Equal("reset", drift.Record.Target);
        Assert.Equal(StateValue.Missing, drift.Current); // Достоверное отсутствие значения реестра.
        Assert.Equal(1, svc.UnreadableCount);
        Assert.Equal(4, backend.Reads);
        backend.BeforeRead = null;
        backend.State.Seed("key", Applied);
        Assert.Single(svc.Check());
        Assert.Equal(0, svc.UnreadableCount);
        Assert.Empty(backend.Attempts);
        Assert.Equal(0, journal.Appends);
    }

    [Theory]
    [InlineData(ChangeType.PowerSetting)]
    [InlineData(ChangeType.NetAdapter)]
    [InlineData(ChangeType.Display)]
    public void MissingDeviceReadingIsNotProofOfReset(ChangeType type)
    {
        var journal = new Ledger(Row(type: type));
        var backend = new Backend(type);
        var svc = Service(backend, journal);
        Assert.Empty(svc.Check());
        Assert.Equal(1, svc.UnreadableCount);
        Assert.Equal(0, svc.Restore([new DriftItem(journal.Rows[0], StateValue.Missing)]));
        Assert.Equal(0, journal.Appends);
        Assert.Empty(backend.Attempts);
    }

    [Fact]
    public void FailedSnapshotDoesNotBecomeCleanScanOrPermissionToWrite()
    {
        var journal = new Ledger(Row()) { Unreadable = true };
        var backend = new Backend();
        var svc = Service(backend, journal);
        Assert.Throws<IOException>(() => svc.Check());
        Assert.Equal(0, svc.Restore([new DriftItem(Row(), Reset)]));
        Assert.Equal(0, backend.Reads);
        Assert.Equal(0, journal.Appends);
    }

    [Theory]
    [InlineData("session")]
    [InlineData("fix")]
    [InlineData("type")]
    [InlineData("target")]
    [InlineData("time")]
    [InlineData("baseline")]
    [InlineData("parent")]
    [InlineData("previous")]
    [InlineData("after")]
    [InlineData("retired")]
    [InlineData("superseded")]
    [InlineData("missing")]
    public void StaleOrReusedIdIsNotPermissionToWrite(string diff)
    {
        var (svc, ledger, backend, item) = Scanned();
        ledger.Rows[0] = Copy(item.Record, diff);
        if (diff == "superseded") ledger.Rows.Add(Row(2, "KEY"));
        if (diff == "missing") ledger.Rows.Clear();
        Assert.Equal(0, svc.Restore([item]));
        Assert.Equal(1, backend.Reads); // только исходный Check()
        Assert.Empty(backend.Attempts);
        Assert.Equal(0, ledger.Appends);
    }

    [Fact]
    public void ManuallySuppliedFileCannotBypassExclusion()
    {
        var ledger = new Ledger(Row(type: ChangeType.File));
        var backend = new Backend(ChangeType.File);
        Assert.Equal(0, Service(backend, ledger).Restore([new DriftItem(ledger.Rows[0], Reset)]));
        Assert.Equal(0, backend.Reads);
        Assert.Empty(backend.Attempts);
        Assert.Equal(0, ledger.Appends);
    }

    [Theory]
    [InlineData("edited")]
    [InlineData("already-restored")]
    [InlineData("denied")]
    [InlineData("replace-while-reading")]
    public void EvidenceMustStillMatchAtChangeContextRead(string failure)
    {
        var (svc, ledger, backend, item) = Scanned();
        if (failure == "edited") backend.State.Seed("key", Edited);
        if (failure == "already-restored") backend.State.Seed("key", Applied);
        if (failure == "denied") backend.BeforeRead = _ => throw new IOException();
        if (failure == "replace-while-reading") backend.BeforeRead = _ => ledger.Rows[0] = Copy(item.Record, "session");
        Assert.Equal(0, svc.Restore([item]));
        Assert.Empty(backend.Attempts);
        Assert.Equal(0, ledger.Appends);
    }

    [Theory]
    [InlineData("silent")]
    [InlineData("unreadable")]
    [InlineData("replace-owner")]
    [InlineData("replace-child")]
    [InlineData("interleaved-owner")]
    [InlineData("edit")]
    [InlineData("read-failure")]
    public void RevalidateAfterWriteAheadAppendBeforeTouchingTheSetting(string failure)
    {
        var (svc, ledger, backend, item) = Scanned();
        if (failure == "interleaved-owner") ledger.BeforeAppend = () => ledger.Rows.Add(Row(2, "KEY"));
        ledger.AfterAppend = () =>
        {
            if (failure == "silent") ledger.Rows.RemoveAt(1);
            if (failure == "unreadable") ledger.Unreadable = true;
            if (failure == "replace-owner") ledger.Rows[0] = Copy(item.Record, "time");
            if (failure == "replace-child") ledger.Rows[1] = Copy(ledger.Rows[1], "session");
            if (failure == "edit") backend.State.Seed("key", Edited);
            if (failure == "read-failure") backend.BeforeRead = _ => throw new IOException();
        };
        Assert.Equal(0, svc.Restore([item, item]));
        Assert.Equal(1, ledger.Appends);
        Assert.Empty(backend.Attempts);
        Assert.Equal(failure == "edit" ? Edited : Reset, backend.State.Read("key"));
        if (failure == "edit") Assert.Equal(2L, Assert.Single(ledger.Removals));
        else Assert.Empty(ledger.Removals);
    }

    [Theory]
    [InlineData("ignored")]
    [InlineData("readback-denied")]
    [InlineData("throw-after")]
    [InlineData("receipt-denied")]
    [InlineData("replace-owner")]
    [InlineData("replace-child")]
    [InlineData("replace-and-throw")]
    public void FailedVerificationOrReplacedEvidenceNeverEarnsCreditOrARetry(string failure)
    {
        var (svc, ledger, backend, item) = Scanned();
        backend.Ignore = _ => failure is "ignored" or "replace-and-throw";
        backend.AfterWrite = () =>
        {
            if (failure == "readback-denied") backend.BeforeRead = _ => throw new IOException();
            if (failure == "receipt-denied") ledger.Unreadable = true;
            if (failure == "replace-owner") ledger.Rows[0] = Copy(item.Record, "session");
            if (failure is "replace-child" or "replace-and-throw") ledger.Rows[1] = Copy(ledger.Rows[1], "time");
            if (failure is "throw-after" or "replace-and-throw") throw new IOException();
        };
        Assert.Equal(0, svc.Restore([item, item]));
        Assert.Single(backend.Attempts);
        Assert.Equal(1, ledger.Appends);
        Assert.Empty(ledger.Removals);
        Assert.Equal(2, ledger.Rows.Count);
    }

    [Fact]
    public void FailedWriteWhenPreviousValueConfirmedRetiresOnlyItsOwnTentativeRow()
    {
        var (svc, ledger, backend, item) = Scanned();
        backend.Ignore = _ => true;
        backend.AfterWrite = () => throw new IOException();
        Assert.Equal(0, svc.Restore([item]));
        Assert.Equal(2, Assert.Single(ledger.Removals));
        Assert.Equal(1, Assert.Single(ledger.Rows).Id);
        Assert.Single(backend.Attempts);
    }

    [Fact]
    public void MixedResultsCountOnlyVerifiedTargetsEvenForOneFix()
    {
        var ledger = new Ledger(Row(), Row(2, "other"));
        var backend = new Backend { Ignore = key => key == "key" };
        backend.State.Seed("key", Reset);
        backend.State.Seed("other", Edited);
        var svc = Service(backend, ledger);
        var drift = svc.Check();
        Assert.Equal(2, drift.Count);
        Assert.Equal(1, svc.Restore(drift));
        Assert.Equal(2, backend.Attempts.Count);
        var receipt = ledger.Rows.Single(r => r.ParentId == 2);
        Assert.Equal(Original, receipt.Before);
        Assert.Equal(Edited, receipt.Previous);
        Assert.Equal(Applied, receipt.After);
        Assert.Equal(Applied, backend.State.Read("other"));
        Assert.Equal("key", Assert.Single(svc.Check()).Record.Target);
    }

    private static (DriftService Service, Ledger Ledger, Backend Backend, DriftItem Item) Scanned()
    {
        var ledger = new Ledger(Row());
        var backend = new Backend();
        backend.State.Seed("key", Reset);
        var svc = Service(backend, ledger);
        return (svc, ledger, backend, Assert.Single(svc.Check()));
    }

    private static DriftService Service(Backend backend, Ledger journal) => new(new BackendRegistry([backend]), journal);

    private sealed class Backend(ChangeType type = ChangeType.Registry) : IStateBackend
    {
        public ChangeType Type => type;
        public InMemoryBackend State { get; } = new(type);
        public int Reads { get; private set; }
        public bool AliasIsApplied { get; set; }
        public List<string> Attempts { get; } = new();
        public Action<string>? BeforeRead { get; set; }
        public Func<string, bool>? Ignore { get; set; }
        public Action? AfterWrite { get; set; }

        public bool SameValue(StateValue snapshot, StateValue value) =>
            snapshot == value || AliasIsApplied && snapshot == Edited && value == Applied;

        public StateValue Read(string target)
        {
            Reads++;
            BeforeRead?.Invoke(target);
            return State.Read(target);
        }

        public void Write(string target, StateValue value)
        {
            Attempts.Add(target);
            if (Ignore?.Invoke(target) != true) State.Write(target, value);
            AfterWrite?.Invoke();
        }
    }

    private sealed class Ledger(params ChangeRecord[] rows) : IChangeJournal
    {
        public List<ChangeRecord> Rows { get; } = new(rows);
        public bool Unreadable { get; set; }
        public Action? BeforeAppend { get; set; }
        public Action? AfterAppend { get; set; }
        public int Appends { get; private set; }
        public List<long> Removals { get; } = new();

        public IReadOnlyList<ChangeRecord> GetAll() =>
            Unreadable ? throw new IOException("unavailable") : Rows.Select(r => Copy(r)).ToList();

        public long Append(ChangeRecord record)
        {
            Appends++;
            BeforeAppend?.Invoke();
            record.Id = Rows.Max(r => r.Id) + 1;
            Rows.Add(Copy(record));
            AfterAppend?.Invoke();
            return record.Id;
        }

        public void Remove(long id)
        {
            Removals.Add(id);
            Rows.RemoveAll(r => r.Id == id);
        }

        public StateValue? GetActiveOriginal(ChangeType type, string target) => throw new NotSupportedException();
        public void MarkRolledBack(long recordId, DateTimeOffset at) => throw new NotSupportedException();
        public void SaveSession(SessionInfo session) => throw new NotSupportedException();
        public IReadOnlyList<SessionInfo> GetSessions() => throw new NotSupportedException();
    }
}
