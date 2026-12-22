using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Fixes.Services;
using Opti.Measure.Stats;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class JournalRollbackOwnerTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-journal-owners-");
    private readonly Journal _journal = new();
    private readonly Scheduler _scheduler = new();
    private readonly Backend _backend = new();
    private readonly SessionStore _store;
    private readonly TuneWorkflow _wf;
    private static readonly StateValue On = StateValue.DWord(1);
    private static readonly StateValue Off = StateValue.DWord(0);
    private static readonly StateValue Other = StateValue.DWord(7);

    public JournalRollbackOwnerTests()
    {
        _store = new SessionStore(_dir.FullName);
        _wf = new TuneWorkflow(new OptiSettings(), _store, new BackendRegistry([_backend]), _journal,
            scheduler: _scheduler, catalog: []);
    }

    public void Dispose() => _dir.Delete(true);

    private TuneSession Session(string id, int minute = 0, SessionStage stage = SessionStage.AwaitingReboot, bool auto = true)
    {
        var s = new TuneSession
        {
            Id = id, Stage = stage, CreatedAt = DateTimeOffset.UnixEpoch.AddMinutes(minute),
            AutoMode = auto, RebootRequired = stage == SessionStage.AwaitingReboot,
            Before = { new() { Label = "до" } },
        };
        _store.Save(s);
        return s;
    }

    private ChangeRecord Add(string session, string key, string fix = "test")
    {
        var r = new ChangeRecord
        {
            Id = _journal.Rows.Count + 1, SessionId = session, FixId = fix,
            Timestamp = DateTimeOffset.UnixEpoch.AddDays(1), Type = ChangeType.Registry,
            Target = key, Before = Off, Previous = Off, After = On,
        };
        _journal.Rows.Add(r);
        _backend.State.Seed(key, On);
        return Copy(r);
    }

    private static ChangeRecord Copy(ChangeRecord r, string? diff = null) => new()
    {
        Id = r.Id, Type = diff == "type" ? ChangeType.Display : r.Type,
        SessionId = diff == "owner" ? "unknown" : r.SessionId, FixId = diff == "fix" ? "other" : r.FixId,
        Target = diff == "key" ? r.Target.ToUpperInvariant() : r.Target,
        Timestamp = diff == "time" ? r.Timestamp.AddTicks(1) : r.Timestamp,
        Before = diff == "before" ? Other : r.Before, Previous = diff == "previous" ? Other : r.Previous,
        ParentId = diff == "parent" ? 99 : r.ParentId, After = diff == "after" ? Other : r.After,
        RolledBack = diff == "retired" || r.RolledBack, RolledBackAt = r.RolledBackAt,
    };

    private TuneSession Load(string id) => _store.Load(id)!;
    private string Json(string id) => File.ReadAllText(_store.PathOf(id));

    private void Blocked(RollbackReport r)
    {
        Assert.NotEmpty(r.Errors);
        Assert.Empty(r.Restored);
        Assert.Empty(r.SkippedSupersededBy);
        Assert.Empty(_backend.State.Writes);
        Assert.Equal(0, _backend.Reads);
        Assert.Equal(0, _journal.Marks);
        Assert.Equal(0, _scheduler.Calls);
        Assert.DoesNotContain(_dir.FullName, string.Join(" ", r.Errors));
    }

    [Theory]
    [InlineData(SessionStage.Applied)]
    [InlineData(SessionStage.AwaitingReboot)]
    [InlineData(SessionStage.VerifiedAfterReboot)]
    public void RawFixPausesOlderOwnerBeforeFirstRead_PreservesManualReviewAndUnselectedRows(SessionStage stage)
    {
        var owner = Session("older", stage: stage);
        var latest = Session("newer", 2);
        var selected = Add(owner.Id, "x", "first");
        Add(owner.Id, "y", "remaining");
        Add(latest.Id, "other");
        Assert.Equal(latest.Id, _store.LatestOpen()!.Id);
        var unaffected = Json(latest.Id);
        bool? stopped = null;
        _backend.AtFirstRead = () => stopped = Load(owner.Id) is { AutoMode: false, ResumeSuppressedByRollback: true };

        var report = _wf.RollbackJournal([selected]);

        Assert.True(stopped);
        Assert.Empty(report.Errors);
        Assert.Equal("x", Assert.Single(report.Restored).Target);
        Assert.Equal("x", Assert.Single(_backend.State.Writes).Target);
        var saved = Load(owner.Id);
        Assert.Equal(stage, saved.Stage);
        Assert.Equal(owner.RebootRequired, saved.RebootRequired);
        Assert.False(saved.SkipMeasure);
        Assert.Single(saved.Before);
        Assert.Equal(2, _journal.Rows.Count(r => !r.RolledBack));
        Assert.Equal(unaffected, Json(latest.Id));
        Assert.Equal(0, _scheduler.Calls);
    }

    [Theory]
    [InlineData(AbPhase.AwaitRebootB)]
    [InlineData(AbPhase.MeasureB)]
    public void BulkStopsAllExactOwnersAndOnlyAffectedAbBeforeFirstRead(AbPhase phase)
    {
        var regular = Session("first");
        var parent = Session("second", stage: SessionStage.Analyzed, auto: false);
        var child = new AbTestRecord { FixId = "B", Phase = phase };
        parent.AbTests.Add(new AbTestRecord { FixId = "B", Phase = AbPhase.Decided, Verdict = Verdict.Better, KeptB = true });
        parent.AbTests.Add(child);
        parent.AbTests.Add(new AbTestRecord { FixId = "other", Phase = AbPhase.MeasureB });
        _store.Save(parent);
        var untouched = Session("second-similar");
        var first = Add(regular.Id, "a");
        var second = Add(TuneWorkflow.AbSessionId(parent, child), "b", "B");
        var loose = Add(untouched.Id + "-ab-undeclared", "c");
        var later = Add(untouched.Id, "not-approved");
        var original = Json(untouched.Id);
        bool? paused = null;
        _backend.AtFirstRead = () =>
        {
            var ab = Load(parent.Id);
            paused = !Load(regular.Id).AutoMode && ab.ResumeSuppressedByRollback &&
                ab.AbTests[1] is { Phase: AbPhase.Decided, Verdict: Verdict.Insufficient, KeptB: false };
        };

        var report = _wf.RollbackJournal([first, second, loose]);

        Assert.True(paused);
        Assert.Empty(report.Errors);
        Assert.Equal(3, report.Restored.Count);
        Assert.Equal(later.Id, Assert.Single(_journal.Rows, r => !r.RolledBack).Id);
        var saved = Load(parent.Id);
        Assert.True(saved.AbTests[0].KeptB);
        Assert.Equal(Verdict.Better, saved.AbTests[0].Verdict);
        Assert.Contains("по запросу отката", saved.AbTests[1].Summary);
        Assert.Equal(AbPhase.MeasureB, saved.AbTests[2].Phase);
        Assert.Equal(original, Json(untouched.Id));
        Assert.Equal(0, _scheduler.Calls);
    }

    [Fact]
    public void ExternalConflictStillStopsMeasurementWithoutClaimingSuccessfulRollback()
    {
        var owner = Session("open");
        var child = new AbTestRecord { FixId = "B", Phase = AbPhase.AwaitRebootB };
        owner.AbTests.Add(child);
        _store.Save(owner);
        var row = Add(TuneWorkflow.AbSessionId(owner, child), "key", "B");
        _backend.State.Seed("key", Other);
        var result = _wf.RollbackJournal([row]);

        Assert.Single(result.SkippedChangedExternally);
        Assert.Empty(result.Restored);
        Assert.Empty(_backend.State.Writes);
        var saved = Load(owner.Id);
        Assert.True(saved.ResumeSuppressedByRollback);
        Assert.False(saved.AutoMode);
        Assert.Equal(SessionOutcome.Unknown, saved.Outcome);
        Assert.Equal(Verdict.Insufficient, Assert.Single(saved.AbTests).Verdict);
        Assert.Equal(SessionStage.AwaitingReboot, saved.Stage);
        Assert.Equal(0, _scheduler.Calls);
    }

    [Fact]
    public void ClosedOrUnrelatedHistoryIsUnchanged_LegacyDefaultDoesNotSuppress()
    {
        Session("old", stage: SessionStage.Closed);
        Session("other");
        var selected = Add("old", "key");
        var manual = Add("tweaks", "manual");
        var old = Json("old");
        var other = Json("other");
        Assert.DoesNotContain("resumeSuppressedByRollback", old);
        Assert.False(Load("other").ResumeSuppressedByRollback);

        Assert.Equal(2, _wf.RollbackJournal([selected, manual]).Restored.Count);
        Assert.Equal(old, Json("old"));
        Assert.Equal(other, Json("other"));
        Assert.Equal(0, _scheduler.Calls);
    }

    [Fact]
    public void EmptySelectionNeverMeansEverything()
    {
        Session("s");
        Add("s", "key");
        var result = _wf.RollbackJournal([]);
        Assert.Empty(result.Errors);
        Assert.Empty(result.Restored);
        Assert.True(Load("s").AutoMode);
        Assert.Equal(0, _journal.Reads);
        Assert.Equal(0, _backend.Reads);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("owner")]
    [InlineData("fix")]
    [InlineData("type")]
    [InlineData("key")]
    [InlineData("time")]
    [InlineData("before")]
    [InlineData("previous")]
    [InlineData("parent")]
    [InlineData("after")]
    [InlineData("retired")]
    public void StaleOrAmbiguousSelectionRejectsEntireRequestBeforePause(string diff)
    {
        Session("s");
        var approved = Add("s", "key");
        var valid = Add("s", "second");
        if (diff == "missing") _journal.Rows.RemoveAt(0);
        else _journal.Rows[0] = Copy(approved, diff);

        Blocked(_wf.RollbackJournal(diff == "duplicate" ? [approved, valid, approved] : [approved, valid]));
        Assert.True(Load("s").AutoMode);
        Assert.False(Load("s").ResumeSuppressedByRollback);
    }

    [Theory]
    [InlineData("corrupt")]
    [InlineData("unfinished")]
    [InlineData("directory")]
    [InlineData("ab-null")]
    [InlineData("ab-phase")]
    [InlineData("journal-denied")]
    public void UnverifiableHistoryCannotBeTreatedAsUnowned(string fault)
    {
        Session("s");
        var approved = Add("s", "key");
        var path = _store.PathOf("unknown");
        if (fault == "corrupt") File.WriteAllText(path, "{");
        if (fault == "unfinished") File.WriteAllText(path + ".tmp", "{");
        if (fault == "directory") Directory.CreateDirectory(path + ".tmp");
        if (fault == "ab-null")
        {
            Session("unknown");
            var broken = System.Text.Json.Nodes.JsonNode.Parse(Json("unknown"))!.AsObject();
            broken["abTests"] = null;
            File.WriteAllText(path, broken.ToJsonString());
        }
        if (fault == "ab-phase") _store.Save(new TuneSession { Id = "unknown",
            AbTests = { new AbTestRecord { FixId = "fix", Phase = (AbPhase)99 } } });
        if (fault == "journal-denied") _journal.OnRead = _ => throw new IOException();
        Blocked(_wf.RollbackJournal([approved]));
        Assert.True(Load("s").AutoMode);
    }

    [Theory]
    [InlineData("two-owners")]
    [InlineData("duplicate")]
    [InlineData("premature")]
    public void UnresolvedAbOwnershipStopsAllOwnersBeforeSavingAnything(string fault)
    {
        var normal = Session("regular");
        var parent = Session("s");
        var child = new AbTestRecord { FixId = "fix", Phase = fault == "premature" ? AbPhase.ApplyB : AbPhase.AwaitRebootB };
        parent.AbTests.Add(child);
        if (fault == "duplicate") parent.AbTests.Add(new AbTestRecord { FixId = "fix", Phase = AbPhase.MeasureB });
        _store.Save(parent);
        var id = TuneWorkflow.AbSessionId(parent, child);
        if (fault == "two-owners") Session(id);
        Blocked(_wf.RollbackJournal([Add(normal.Id, "first"), Add(id, "second", "fix")]));
        Assert.True(Load("s").AutoMode);
        Assert.True(Load(normal.Id).AutoMode);
    }

    [Fact]
    public void StaleSecondOwnerStopsAllWritesAndNeverRearmsTheFirst()
    {
        Session("first");
        Session("second");
        var a = Add("first", "a");
        var b = Add("second", "b");
        _journal.OnRead = n =>
        {
            if (n != 1) return;
            var newer = Load("second");
            newer.Notes.Add("another save");
            _store.Save(newer);
        };
        Blocked(_wf.RollbackJournal([a, b]));
        Assert.False(Load("first").AutoMode);
        Assert.True(Load("first").ResumeSuppressedByRollback);
        Assert.True(Load("second").AutoMode);
        Assert.Equal("another save", Assert.Single(Load("second").Notes));
    }

    [Fact]
    public void LateOwnerAppearingForLooseRowCannotBeBypassed()
    {
        var row = Add("late", "key");
        _journal.OnRead = n => { if (n == 1) Session("late"); };
        Blocked(_wf.RollbackJournal([row]));
        Assert.True(Load("late").AutoMode);
    }

    [Fact]
    public void BackendCannotBeReachedIfSelectionIsReplacedAfterDurablePause()
    {
        Session("s");
        var row = Add("s", "key");
        _journal.OnRead = n => { if (n == 2) _journal.Rows[0] = Copy(row, "owner"); };
        Blocked(_wf.RollbackJournal([row]));
        Assert.True(Load("s").ResumeSuppressedByRollback);
    }

    private sealed class Backend : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        public InMemoryBackend State { get; } = new(ChangeType.Registry);
        public Action? AtFirstRead { get; set; }
        public int Reads { get; private set; }
        public StateValue Read(string target)
        {
            if (++Reads == 1) AtFirstRead?.Invoke();
            return State.Read(target);
        }
        public void Write(string target, StateValue value) => State.Write(target, value);
    }

    private sealed class Journal : IChangeJournal
    {
        public List<ChangeRecord> Rows { get; } = new();
        public Action<int>? OnRead { get; set; }
        public int Reads { get; private set; }
        public int Marks { get; private set; }
        public IReadOnlyList<ChangeRecord> GetAll()
        {
            Reads++;
            OnRead?.Invoke(Reads);
            return Rows.Select(r => Copy(r)).ToArray();
        }
        public void MarkRolledBack(long id, DateTimeOffset at)
        {
            Marks++;
            var r = Rows.Single(x => x.Id == id);
            r.RolledBack = true;
            r.RolledBackAt = at;
        }
        public StateValue? GetActiveOriginal(ChangeType type, string target) => throw new NotSupportedException();
        public long Append(ChangeRecord r) => throw new NotSupportedException();
        public void Remove(long id) => throw new NotSupportedException();
        public void SaveSession(SessionInfo session) => throw new NotSupportedException();
        public IReadOnlyList<SessionInfo> GetSessions() => throw new NotSupportedException();
    }

    private sealed class Scheduler : IResumeScheduler
    {
        public int Calls { get; private set; }
        public void ScheduleOnLogon(string exePath, string arguments) => Calls++;
        public void Cancel() => Calls++;
        public bool IsScheduled() { Calls++; return false; }
    }
}
