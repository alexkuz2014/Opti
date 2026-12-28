using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ChangeRecoveryBoundaryTests
{
    private const ChangeType FixtureType = ChangeType.Display;
    private const string Uncertain = "fixture-display-a";
    private const string Verified = "fixture-display-b";
    private static readonly StateValue Original = StateValue.Str("60");
    private static readonly StateValue Proposed = StateValue.Str("120");
    private static readonly StateValue External = StateValue.Str("75");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingAppendAcknowledgmentNeverStartsTheSettingWrite(bool persistedBeforeFailure)
    {
        var backend = new InMemoryBackend(FixtureType);
        backend.Seed(Uncertain, Original);
        var registry = new BackendRegistry([backend]);
        var journal = new AppendFailureJournal(persistedBeforeFailure);
        var context = new ChangeContext(registry, journal, "fixture-session", "fixture-fix", new SystemProfile());

        var failure = Assert.Throws<ChangeAbortedException>(() => context.Set(FixtureType, Uncertain, Proposed));
        Assert.IsType<IOException>(failure.InnerException);
        Assert.Equal(1, journal.AppendCalls);
        Assert.Empty(backend.Writes);
        Assert.Empty(context.Records);
        Assert.Empty(context.Unverified);
        if (persistedBeforeFailure)
        {
            var intent = Assert.Single(journal.GetAll());
            Assert.Equal(Original, intent.Previous);
            Assert.Equal(Proposed, intent.After);
        }
        else
            Assert.Empty(journal.GetAll());

        // With only a possible intent and the original value still present, there is nothing to restore.
        var recovery = new RollbackService(registry, journal).RollbackSession(context.SessionId);
        Assert.Empty(recovery.Restored);
        Assert.Empty(recovery.RestoredValues);
        Assert.Empty(backend.Writes);
        Assert.Equal(Original, backend.Read(Uncertain));
    }

    [Fact]
    public async Task DeclinedUndoThenFreshApprovalPreservesExternalEditAndPausesRecovery()
    {
        var root = Directory.CreateTempSubdirectory("opti-recovery-boundary-");
        try
        {
            var backend = new ReadbackFaultDisplay();
            backend.State.Seed(Uncertain, Original);
            backend.State.Seed(Verified, Original);
            var services = new ViewModelTests.FakeServices(root.FullName, "laptop-optimus", _ => 8,
                new BackendRegistry([backend]));
            var session = new TuneSession { Profile = services.Profile, AutoMode = true };
            var main = new MainViewModel(services) { Session = session };
            var workflow = services.Workflow;
            var report = workflow.Apply(session, [new TwoDisplays()]);
            var result = Assert.Single(report.Results);
            Assert.Equal(FixOutcome.Unverified, result.Outcome);
            Assert.Equal(Uncertain, Assert.Single(result.Unverified).Target);
            Assert.Empty(session.AppliedFixIds);
            Assert.Equal(2, backend.State.Writes.Count);

            var page = new ApplyViewModel(main, report);
            main.Navigate(page);
            Assert.True(page.RollbackCommand.CanExecute(null));
            Assert.Equal(Palette.Warn, Assert.Single(page.Log).Color);
            var savedBeforePrompt = File.ReadAllText(workflow.Store.PathOf(session.Id));

            int prompts = 0;
            services.Confirm = (_, _) =>
            {
                prompts++;
                // The user changed one display independently while deciding whether to undo.
                backend.State.Seed(Uncertain, External);
                backend.FailReadback = false;
                return Task.FromResult(false);
            };
            await page.RollbackCommand.ExecuteAsync(null);

            Assert.Equal(1, prompts);
            Assert.Same(page, main.CurrentPage);
            Assert.Equal(2, page.PendingCount);
            Assert.Equal(2, backend.State.Writes.Count);
            Assert.All(services.Journal.GetAll(), row => Assert.False(row.RolledBack));
            Assert.Equal(savedBeforePrompt, File.ReadAllText(workflow.Store.PathOf(session.Id)));
            Assert.Equal(External, backend.State.Read(Uncertain));
            Assert.Equal(Proposed, backend.State.Read(Verified));

            services.Confirm = (_, _) => { prompts++; return Task.FromResult(true); };
            await page.RollbackCommand.ExecuteAsync(null);

            Assert.Equal(2, prompts);
            Assert.Equal((Verified, Original), Assert.Single(backend.State.Writes.Skip(2)));
            Assert.Equal(External, backend.State.Read(Uncertain));
            Assert.Equal(Original, backend.State.Read(Verified));
            Assert.Equal(Uncertain, Assert.Single(services.Journal.GetAll(), row => !row.RolledBack).Target);
            Assert.Equal(Verified, Assert.Single(services.Journal.GetAll(), row => row.RolledBack).Target);
            Assert.Same(main.History, main.CurrentPage);
            Assert.Equal(Palette.Bad, main.ToastColor);
            Assert.Contains("Откат не завершён", main.Toast);

            var reopened = new MainViewModel(services);
            await reopened.InitializeAsync();
            Assert.Same(reopened.Home, reopened.CurrentPage);
            var recovered = Assert.IsType<TuneSession>(reopened.Session);
            Assert.Equal(SessionStage.Applied, recovered.Stage);
            Assert.False(recovered.AutoMode);
            Assert.Equal(SessionOutcome.Unknown, recovered.Outcome);
            Assert.Empty(recovered.After);
            Assert.Equal(3, backend.State.Writes.Count);
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class TwoDisplays : FixBase
    {
        public override string Id => "fixture-display-refresh";
        public override string Title => Id;
        public override string Explanation => Id;
        public override FixCategory Category => FixCategory.Display;
        public override bool IsAlreadyApplied(SystemProfile profile) => false;

        protected override void Execute(ChangeContext context)
        {
            context.Set(FixtureType, Uncertain, Proposed);
            context.Set(FixtureType, Verified, Proposed);
        }
    }

    private sealed class ReadbackFaultDisplay : IStateBackend
    {
        public InMemoryBackend State { get; } = new(FixtureType);
        public bool FailReadback { get; set; } = true;
        ChangeType IStateBackend.Type => FixtureType;

        public StateValue Read(string target) =>
            FailReadback && target == Uncertain && State.Writes.Any(write => write.Target == Uncertain)
                ? throw new IOException("fixture readback unavailable")
                : State.Read(target);

        public void Write(string target, StateValue value) => State.Write(target, value);
    }

    private sealed class AppendFailureJournal(bool persistedBeforeFailure) : IChangeJournal
    {
        private readonly InMemoryChangeJournal _inner = new();
        public int AppendCalls { get; private set; }

        public long Append(ChangeRecord record)
        {
            AppendCalls++;
            if (persistedBeforeFailure) _inner.Append(record);
            throw new IOException("fixture append acknowledgment unavailable");
        }

        public StateValue? GetActiveOriginal(ChangeType type, string target) => _inner.GetActiveOriginal(type, target);
        public IReadOnlyList<ChangeRecord> GetAll() => _inner.GetAll();
        public void MarkRolledBack(long id, DateTimeOffset at) => _inner.MarkRolledBack(id, at);
        public void Remove(long id) => _inner.Remove(id);
        public IReadOnlyList<SessionInfo> GetSessions() => _inner.GetSessions();
        public void SaveSession(SessionInfo session) => _inner.SaveSession(session);
    }
}
