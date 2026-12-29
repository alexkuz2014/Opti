using Microsoft.Data.Sqlite;
using Opti.Analysis;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class AutomaticBatchFailStopTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("opti-auto-stop-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private const string First = "SYNTHETIC_FIRST", Second = "SYNTHETIC_SECOND", Third = "SYNTHETIC_THIRD";
    private static TestFix Set(string id, string target) => new(id, ctx => ctx.Set(ChangeType.Registry, target, StateValue.DWord(1)));
    private static TestFix Fail(string id) => new(id, _ => throw new IOException("Synthetic read unavailable."));

    private (TuneWorkflow Workflow, TuneSession Session) Workflow(IStateBackend backend, IChangeJournal journal, bool auto)
    {
        var workflow = new TuneWorkflow(new OptiSettings(), new SessionStore(Path.Combine(_root, "sessions")),
            new BackendRegistry([backend]), journal);
        var session = workflow.StartSession(SystemAnalyzer.FromProfile(new SystemProfile()), UserGoal.LowLatency);
        session.AutoMode = auto;
        workflow.Store.Save(session);
        return (workflow, session);
    }

    [Fact]
    public void FirstFailureWithoutChangesStopsApprovedRemainderAndPublishesNonAutoResult()
    {
        var backend = new InMemoryBackend(ChangeType.Registry);
        var journal = new InMemoryChangeJournal();
        var (wf, s) = Workflow(backend, journal, true);
        var report = wf.Apply(s, [Fail(First), Set(Second, "synthetic-second")]);
        Assert.True(report.StoppedForReview);
        Assert.True(report.RequiresAutomaticReview);
        Assert.Equal(new[] { FixOutcome.Failed, FixOutcome.Skipped }, report.Results.Select(r => r.Outcome));
        Assert.Equal(new[] { First, Second }, report.Results.Select(r => r.FixId));
        Assert.All(report.Results, row => Assert.Empty(row.Changes));
        Assert.Contains("Не выполнялось", report.Results[1].Error);
        Assert.Empty(backend.Writes);
        Assert.Empty(journal.GetAll());
        var saved = wf.Store.Load(s.Id)!;
        Assert.False(saved.AutoMode);
        Assert.False(saved.AutomaticApplyPending);
        Assert.True(saved.SkipMeasure);
        Assert.Empty(saved.AppliedFixIds);
        Assert.Single(saved.FailedFixes);
        Assert.Equal(new[] { First, Second }, saved.SelectedFixIds);
        Assert.Contains(saved.Notes, note => note.Contains(Second) && note.Contains("Не выполнялось"));
        saved.AutoMode = true; // explicit stale invocation is refused; no algorithmic retry.
        Assert.Throws<InvalidOperationException>(() => wf.Apply(saved, [Set(Second, "synthetic-second")]));
        Assert.False(saved.AutoMode);
        Assert.Empty(backend.Writes);
    }

    [Fact]
    public void UnverifiedWritePreservesRealJournalIntentAndDoesNotAttemptLaterFixes()
    {
        var backend = new IgnoreWriteBackend();
        var journal = new InMemoryChangeJournal();
        var (wf, s) = Workflow(backend, journal, true);
        var report = wf.Apply(s, [Set(First, "synthetic-first"), Set(Second, "synthetic-second")]);
        Assert.True(report.StoppedForReview);
        Assert.Equal(new[] { FixOutcome.Unverified, FixOutcome.Skipped }, report.Results.Select(r => r.Outcome));
        Assert.Single(report.Results[0].Unverified);
        Assert.Null(report.Results[0].Compensation); // existing readback policy, no blind rollback
        Assert.Equal(new[] { "synthetic-first" }, backend.Attempts);
        Assert.False(Assert.Single(journal.GetAll()).RolledBack);
        Assert.Empty(s.AppliedFixIds);
        Assert.False(wf.Store.Load(s.Id)!.AutoMode);
        Assert.False(wf.Store.Load(s.Id)!.AutomaticApplyPending);
    }

    [Fact]
    public void PriorVerifiedWriteRemainsRecordedWhenLaterFixFailsAndRestIsSkipped()
    {
        var backend = new InMemoryBackend(ChangeType.Registry);
        var journal = new InMemoryChangeJournal();
        var (wf, s) = Workflow(backend, journal, true);
        var report = wf.Apply(s, [Set(First, "synthetic-first"), Fail(Second), Set(Third, "synthetic-third")]);
        Assert.Equal(new[] { FixOutcome.Applied, FixOutcome.Failed, FixOutcome.Skipped }, report.Results.Select(r => r.Outcome));
        Assert.Equal(StateValue.DWord(1), backend.Read("synthetic-first"));
        Assert.Equal(StateValue.Missing, backend.Read("synthetic-third"));
        Assert.Single(backend.Writes);
        Assert.False(Assert.Single(journal.GetAll()).RolledBack);
        var saved = wf.Store.Load(s.Id)!;
        Assert.Equal(new[] { First }, saved.AppliedFixIds);
        Assert.False(saved.AutoMode);
        Assert.False(saved.AutomaticApplyPending);
        Assert.False(saved.SkipMeasure);
    }

    [Fact]
    public void ManualBatchKeepsExistingExplicitlyApprovedContinuationPolicy()
    {
        var backend = new InMemoryBackend(ChangeType.Registry);
        var journal = new InMemoryChangeJournal();
        var (wf, s) = Workflow(backend, journal, false);
        var report = wf.Apply(s, [Fail(First), Set(Second, "synthetic-second")]);
        Assert.False(report.StoppedForReview);
        Assert.Equal(new[] { FixOutcome.Failed, FixOutcome.Applied }, report.Results.Select(r => r.Outcome));
        Assert.Equal(StateValue.DWord(1), backend.Read("synthetic-second"));
        Assert.Single(journal.GetAll());
        Assert.False(wf.Store.Load(s.Id)!.AutomaticApplyPending);
    }

    [Fact]
    public void HealthyAutomaticBatchIsPausedDurablyDuringWritesThenPublishesContinuation()
    {
        var backend = new InMemoryBackend(ChangeType.Registry);
        var journal = new InMemoryChangeJournal();
        var (wf, s) = Workflow(backend, journal, true);
        int observed = 0;
        backend.FailWriteWhen = _ =>
        {
            var during = wf.Store.Load(s.Id)!;
            Assert.True(during.AutomaticApplyPending);
            Assert.False(during.AutoMode);
            observed++;
            return false;
        };
        var report = wf.Apply(s, [Set(First, "synthetic-first"), Set(Second, "synthetic-second")]);
        Assert.Equal(2, observed);
        Assert.False(report.StoppedForReview);
        Assert.False(report.RequiresAutomaticReview);
        Assert.All(report.Results, r => Assert.Equal(FixOutcome.Applied, r.Outcome));
        var after = wf.Store.Load(s.Id)!;
        Assert.True(after.AutoMode);
        Assert.False(after.AutomaticApplyPending);
        Assert.DoesNotContain("automaticApplyPending", File.ReadAllText(wf.Store.PathOf(s.Id)), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new[] { First, Second }, after.AppliedFixIds);
    }

    [Fact]
    public void ExplicitReadbackEvidenceStorageFailureStopsAutomaticPolicyWithoutUndoOrRetry()
    {
        var db = Path.Combine(_root, "fixture.db");
        using var journal = new SqliteChangeJournal(db);
        using (var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString()))
        {
            sqlite.Open();
            using var command = sqlite.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER synthetic_stop_evidence BEFORE UPDATE OF readback_evidence ON changes
                BEGIN SELECT RAISE(FAIL, 'synthetic evidence failure'); END;
                """;
            command.ExecuteNonQuery();
        }
        var backend = new InMemoryBackend(ChangeType.Registry);
        var report = new ApplyService(new BackendRegistry([backend]), journal, null)
            .Apply(new SystemProfile(), [Set(First, "synthetic-first"), Set(Second, "synthetic-second")],
                UserGoal.LowLatency, sessionId: "fixture", recordReadbackEvidence: true, stopAutomaticBatchOnReview: true);
        Assert.Equal(new[] { FixOutcome.Applied, FixOutcome.Skipped }, report.Results.Select(r => r.Outcome));
        Assert.Equal(1, report.UnrecordedReadbackCount);
        Assert.True(report.StoppedForReview);
        Assert.True(report.RequiresAutomaticReview);
        Assert.Single(backend.Writes);
        Assert.Equal(StateValue.DWord(1), backend.Read("synthetic-first"));
        Assert.Equal(StateValue.Missing, backend.Read("synthetic-second"));
        Assert.Null(report.Results[0].Compensation);
        Assert.False(Assert.Single(journal.GetAll()).RolledBack);
    }

    [Fact]
    public void FinalJournalReceiptFailureLeavesDurablePendingAndManualRollbackAvailable()
    {
        var backend = new InMemoryBackend(ChangeType.Registry);
        var journal = new FailedFinalJournal();
        var (wf, s) = Workflow(backend, journal, true);
        Assert.Throws<InvalidOperationException>(() => wf.Apply(s, [Set(First, "synthetic-first")]));
        Assert.True(s.AutomaticApplyPending);
        Assert.False(s.AutoMode);
        Assert.Single(backend.Writes);
        var reopened = wf.Store.Load(s.Id)!;
        Assert.True(reopened.AutomaticApplyPending);
        Assert.False(reopened.AutoMode);
        Assert.Single(journal.GetAll());

        reopened.AutoMode = true;
        Assert.Throws<InvalidOperationException>(() => wf.Apply(reopened, [Set(Second, "synthetic-second")]));
        Assert.False(reopened.AutoMode);
        Assert.Single(backend.Writes);

        var rollback = wf.RollbackSession(reopened); // existing scoped manual rollback
        Assert.Single(rollback.Restored);
        Assert.Empty(rollback.Errors);
        Assert.Equal(StateValue.Missing, backend.Read("synthetic-first"));
        Assert.True(Assert.Single(journal.GetAll()).RolledBack);
        var afterRollback = wf.Store.Load(s.Id)!;
        Assert.False(afterRollback.AutoMode);
        Assert.True(afterRollback.AutomaticApplyPending); // never clear merely by entering History/rollback
        var resolved = Assert.IsType<TuneSession>(wf.ResolveInterruptedAutomaticApply(afterRollback));
        Assert.False(resolved.AutomaticApplyPending);
        Assert.False(resolved.AutoMode);
        Assert.Equal(SessionStage.Closed, resolved.Stage);
        Assert.Equal(SessionOutcome.RolledBack, resolved.Outcome); // preserve established rollback receipt
    }

    [Fact]
    public void FinalSessionPublicationFailureLeavesPendingAndNoNewWritesOnRetry()
    {
        var backend = new InMemoryBackend(ChangeType.Registry);
        var journal = new InMemoryChangeJournal();
        var (wf, s) = Workflow(backend, journal, true);
        string unfinished = wf.Store.PathOf(s.Id) + ".tmp";
        backend.FailWriteWhen = _ =>
        {
            // Owned synthetic staging conflict introduced only after the durable pending
            // marker and the journal intent; never tamper with a real session.
            File.WriteAllText(unfinished, "synthetic unfinished publication");
            return false;
        };
        Assert.Throws<InvalidOperationException>(() => wf.Apply(s, [Set(First, "synthetic-first")]));
        Assert.True(s.AutomaticApplyPending);
        Assert.False(s.AutoMode);
        Assert.Equal("synthetic unfinished publication", File.ReadAllText(unfinished));
        Assert.Single(backend.Writes);
        File.Delete(unfinished); // only our fixture's own marker
        var reopened = wf.Store.Load(s.Id)!;
        Assert.True(reopened.AutomaticApplyPending);
        Assert.False(reopened.AutoMode);
        Assert.Throws<InvalidOperationException>(() => wf.Apply(reopened, [Set(Second, "synthetic-second")]));
        Assert.Single(backend.Writes);
        Assert.Null(wf.ResolveInterruptedAutomaticApply(reopened)); // active owned record still present
    }

    [Fact]
    public async Task ReopenedPendingOwnerCannotStartAutomaticOrExtraActions()
    {
        var svc = new ViewModelTests.FakeServices(_root, "laptop-optimus", _ => 8);
        var session = svc.Workflow.StartSession(SystemAnalyzer.FromProfile(svc.Profile), UserGoal.LowLatency);
        // Old/default JSON omits the additive pending marker; reading it does not invent a pending execution.
        Assert.DoesNotContain("automaticApplyPending", File.ReadAllText(svc.Workflow.Store.PathOf(session.Id)), StringComparison.OrdinalIgnoreCase);
        Assert.False(svc.Workflow.Store.Load(session.Id)!.AutomaticApplyPending);

        session.AutomaticApplyPending = true;
        session.AutoMode = false;
        svc.Workflow.Store.Save(session);
        var main = new MainViewModel(svc);
        await main.InitializeAsync();
        Assert.True(main.Session!.AutomaticApplyPending);
        Assert.False(main.Session.AutoMode);
        Assert.Same(main.Home, main.CurrentPage);
        Assert.Contains("не завершилось", main.Toast);
        Assert.False(main.Home.AnalyzeCommand.CanExecute(null));
        Assert.False(main.Home.MaximumCommand.CanExecute(null));
        // Drive the public read-only route with a bounded fake monitor; a pending owner
        // must not be replaced by an automatically prepared configuration session.
        svc.SystemMonitoring = new EmptySyntheticMonitor();
        svc.ReturnMonitoringAnalysis = true;
        await main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
        Assert.Equal(0, svc.MonitoringAnalyses);
        Assert.Equal(session.Id, main.Session.Id);
        Assert.True(main.Session.AutomaticApplyPending);
        main.Strategy.Load(main.Session);
        Assert.Contains("не завершилось", main.Strategy.Notice);
        await Assert.ThrowsAsync<InvalidOperationException>(() => main.RunAutoFlowAsync(main.Session));
        await Assert.ThrowsAsync<InvalidOperationException>(() => main.ApplyRecommendedAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => main.RunMaximumExtrasAsync(main.Session));
        Assert.Empty(svc.Journal.GetAll());
        main.Navigate(main.History); // read-only History remains available
        Assert.Same(main.History, main.CurrentPage);
        Assert.True(svc.Workflow.Store.Load(session.Id)!.AutomaticApplyPending);
        // Explicit recheck refuses a recoverable active record. It does not roll back or reapply it.
        var backend = svc.Map[ChangeType.Registry];
        var target = "synthetic-pending";
        backend.Seed(target, StateValue.DWord(1));
        svc.Journal.Append(new ChangeRecord
        {
            SessionId = session.Id, FixId = First, Type = ChangeType.Registry, Target = target,
            Before = StateValue.Missing, Previous = StateValue.Missing, After = StateValue.DWord(1),
        });
        main.Navigate(main.Home);
        main.Home.RecheckHistoryCommand.Execute(null);
        Assert.True(svc.Workflow.Store.Load(session.Id)!.AutomaticApplyPending);
        Assert.False(main.Home.AnalyzeCommand.CanExecute(null));
        Assert.Equal(StateValue.DWord(1), backend.Read(target));
        // Retiring the exact synthetic record is a separate, explicit rollback.
        var rollback = svc.Workflow.RollbackSession(svc.Workflow.Store.Load(session.Id)!);
        Assert.Single(rollback.Restored);
        Assert.True(svc.Workflow.Store.Load(session.Id)!.AutomaticApplyPending);
        main.Home.RecheckHistoryCommand.Execute(null);
        Assert.False(main.Session!.AutomaticApplyPending);
        Assert.Equal(SessionStage.Closed, main.Session.Stage);
        Assert.False(main.Session.AutoMode);
        Assert.True(main.Home.AnalyzeCommand.CanExecute(null));
        Assert.Equal(StateValue.Missing, backend.Read(target));
    }

    [Fact]
    public async Task ExplicitZeroRowRecheckClosesUnknownInterruptedPlanWithoutInventingSuccess()
    {
        var svc = new ViewModelTests.FakeServices(_root, "laptop-optimus", _ => 8);
        var session = svc.Workflow.StartSession(SystemAnalyzer.FromProfile(svc.Profile), UserGoal.LowLatency);
        session.AutomaticApplyPending = true;
        svc.Workflow.Store.Save(session);
        var main = new MainViewModel(svc);
        await main.InitializeAsync();
        Assert.False(main.Home.AnalyzeCommand.CanExecute(null));
        Assert.True(svc.Workflow.Store.Load(session.Id)!.AutomaticApplyPending);
        main.Home.RecheckHistoryCommand.Execute(null);
        var saved = svc.Workflow.Store.Load(session.Id)!;
        Assert.False(saved.AutomaticApplyPending);
        Assert.False(saved.AutoMode);
        Assert.Equal(SessionStage.Closed, saved.Stage);
        Assert.Equal(SessionOutcome.Unknown, saved.Outcome);
        Assert.Contains(saved.Notes, note => note.Contains("Итог прерванного автоплана неизвестен"));
        Assert.Empty(svc.Journal.GetAll());
        Assert.True(main.Home.AnalyzeCommand.CanExecute(null));
        Assert.Null(main.Home.HistoryIssue);
    }

    [Fact]
    public void ExplicitRecoveryRefusesUnavailableJournal()
    {
        var backend = new InMemoryBackend(ChangeType.Registry);
        var journal = new FailedFinalJournal { ReadUnavailable = true };
        var (wf, s) = Workflow(backend, journal, false);
        s.AutomaticApplyPending = true;
        wf.Store.Save(s);
        Assert.Throws<IOException>(() => wf.ResolveInterruptedAutomaticApply(s));
        Assert.True(wf.Store.Load(s.Id)!.AutomaticApplyPending);
        Assert.Empty(backend.Writes);
    }

    [Fact]
    public void ExplicitRecoveryRefusesStaleOwnerOrUnfinishedHistory()
    {
        var backend = new InMemoryBackend(ChangeType.Registry);
        var journal = new InMemoryChangeJournal();
        var (wf, s) = Workflow(backend, journal, false);
        s.AutomaticApplyPending = true;
        wf.Store.Save(s);
        var newer = wf.Store.Load(s.Id)!;
        newer.Notes.Add("synthetic newer history");
        wf.Store.Save(newer);
        Assert.Throws<InvalidOperationException>(() => wf.ResolveInterruptedAutomaticApply(s));
        var verified = wf.Store.Load(s.Id)!;
        string pendingPath = wf.Store.PathOf(s.Id) + ".tmp";
        File.WriteAllText(pendingPath, "synthetic");
        Assert.Throws<InvalidOperationException>(() => wf.ResolveInterruptedAutomaticApply(verified));
        File.Delete(pendingPath);
        Assert.True(wf.Store.Load(s.Id)!.AutomaticApplyPending);
        Assert.Empty(backend.Writes);
        Assert.Empty(journal.GetAll());
    }

    [Fact]
    public async Task ActualMaximumRouteStopsBeforeExtrasAndAfterMeasurementOnZeroRowFailure()
    {
        var svc = new ViewModelTests.FakeServices(_root, "laptop-optimus", _ => 8);
        var main = new MainViewModel(svc);
        var session = svc.Workflow.StartSession(SystemAnalyzer.FromProfile(svc.Profile), UserGoal.LowLatency);
        svc.Workflow.RecordBefore(session, [new MeasurementRun { Label = "synthetic-before", FrameTimesMs = Enumerable.Repeat(16d, 500).ToList() }]);
        session.Maximum = true;
        svc.Workflow.Store.Save(session);
        main.Session = session;
        Assert.True(main.RecommendedFixes(session).Count > 1);
        int writes = 0;
        foreach (var backend in svc.Map.Values) backend.FailWriteWhen = _ => { writes++; return true; };

        await main.RunAutoFlowAsync(session);
        var page = Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.Single(page.Log, row => row.Status == "не применилось");
        Assert.Contains(page.Log, row => row.Status == "пропущено");
        Assert.Contains("Автоцикл остановлен", page.NextText);
        Assert.Equal(1, writes);
        Assert.Null(session.MaxSteps);
        Assert.Empty(session.After);
        Assert.Empty(svc.Journal.GetAll());
        Assert.False(svc.Awake);
        Assert.False(svc.Workflow.Store.Load(session.Id)!.AutoMode);
        Assert.False(svc.Workflow.Store.Load(session.Id)!.AutomaticApplyPending);
    }

    private sealed class EmptySyntheticMonitor : IMonitoringService
    {
        public Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            var elapsed = TimeSpan.FromMinutes((int)duration);
            var end = DateTimeOffset.UtcNow;
            return Task.FromResult(new MonitoringResult(duration, end - elapsed, end, elapsed,
                TimeSpan.FromSeconds(5), (int)duration * 12, 0, (int)duration * 12, false, []));
        }
    }

    private sealed class TestFix(string id, Action<ChangeContext> operation) : FixBase
    {
        public override string Id => id;
        public override string Title => id;
        public override string Explanation => "Synthetic fixture only.";
        public override FixCategory Category => FixCategory.Power;
        public override bool IsAlreadyApplied(SystemProfile p) => false;
        protected override void Execute(ChangeContext ctx) => operation(ctx);
    }

    private sealed class IgnoreWriteBackend : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        public List<string> Attempts { get; } = new();
        public StateValue Read(string target) => StateValue.Missing;
        public void Write(string target, StateValue value) => Attempts.Add(target);
    }

    private sealed class FailedFinalJournal : IChangeJournal
    {
        private readonly InMemoryChangeJournal _journal = new();
        private int _saves;
        public bool ReadUnavailable { get; init; }
        public StateValue? GetActiveOriginal(ChangeType type, string target) => _journal.GetActiveOriginal(type, target);
        public long Append(ChangeRecord record) => _journal.Append(record);
        public void Remove(long recordId) => _journal.Remove(recordId);
        public void MarkRolledBack(long recordId, DateTimeOffset at) => _journal.MarkRolledBack(recordId, at);
        public IReadOnlyList<ChangeRecord> GetAll() => ReadUnavailable
            ? throw new IOException("Synthetic journal read unavailable.") : _journal.GetAll();
        public IReadOnlyList<SessionInfo> GetSessions() => _journal.GetSessions();
        public void SaveSession(SessionInfo session)
        {
            if (++_saves == 2) throw new IOException("Synthetic terminal journal receipt unavailable.");
            _journal.SaveSession(session);
        }
    }
}
