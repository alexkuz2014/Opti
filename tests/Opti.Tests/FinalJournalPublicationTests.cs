using Opti.Analysis;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Measuring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class FinalJournalPublicationTests
{
    private const string PrivateDetail = @"C:\private-fixture\journal.db";
    private sealed class DatabaseFault() : System.Data.Common.DbException(PrivateDetail) { }

    private sealed class FailingJournal(Exception error, int failAt = 2) : IChangeJournal
    {
        public InMemoryChangeJournal Store { get; } = new();
        public int Saves { get; private set; }
        public int ReadsAfterFault { get; private set; }
        public void SaveSession(SessionInfo session)
        {
            if (++Saves == failAt) throw error;
            Store.SaveSession(session);
        }
        public IReadOnlyList<ChangeRecord> GetAll()
        {
            if (Saves >= failAt) ReadsAfterFault++;
            return Store.GetAll();
        }
        public StateValue? GetActiveOriginal(ChangeType type, string target) => Store.GetActiveOriginal(type, target);
        public long Append(ChangeRecord record) => Store.Append(record);
        public void Remove(long recordId) => Store.Remove(recordId);
        public void MarkRolledBack(long recordId, DateTimeOffset at) => Store.MarkRolledBack(recordId, at);
        public IReadOnlyList<SessionInfo> GetSessions() => Store.GetSessions();
    }

    private sealed class Display(InMemoryBackend state, string fault) : IStateBackend, IScopedDisplayRefreshBackend
    {
        private bool _unreadable;
        public int ScopedBinds { get; private set; }
        public ChangeType Type => ChangeType.Display;

        public IStateBackend BindDisplayRefresh(DisplayRefreshScope scope)
        {
            // The one-click fixture models only the known synthetic laptop display.
            // Direct legacy compensation tests below intentionally still use unscoped Set.
            Assert.Equal(Targets.DisplayRefresh(@"\\.\DISPLAY1"), scope.Target);
            Assert.Equal((1920, 1080, 32, 60, 144),
                (scope.Width, scope.Height, scope.BitsPerPixel, scope.BeforeHz, scope.ProposedHz));
            ScopedBinds++;
            return this;
        }
        public StateValue Read(string target) => _unreadable ? throw new UnauthorizedAccessException(PrivateDetail) : state.Read(target);
        public void Write(string target, StateValue value)
        {
            state.Write(target, value);
            _unreadable = fault is "unverified" or "late";
            if (fault == "late") throw new IOException(PrivateDetail);
        }
    }

    private sealed class FixtureFix(Action<ChangeContext> run) : FixBase
    {
        public override string Id => "test-display";
        public override string Title => Id;
        public override string Explanation => Id;
        public override FixCategory Category => FixCategory.Display;
        public override bool IsAlreadyApplied(SystemProfile profile) => false;
        protected override void Execute(ChangeContext ctx) => run(ctx);
    }

    private static void CheckWarning(string? message, bool incomplete)
    {
        Assert.Contains("итоговую запись в журнале", message);
        Assert.Contains("Настройки могли измениться", message);
        Assert.Contains("Не повторяйте применение", message);
        Assert.Contains("«Истории»", message);
        Assert.DoesNotContain(PrivateDetail, message);
        Assert.Equal(incomplete, message!.Contains("Откат после ошибки не подтверждён"));
    }

    [Theory]
    [InlineData("applied")]
    [InlineData("unverified")]
    [InlineData("late")]
    [InlineData("conflict")]
    public void FinalSave_OnlyMentionsRollbackForUnresolvedCompensation(string mode)
    {
        Exception cause = mode switch
        {
            "applied" => new DatabaseFault(),
            "unverified" => new UnauthorizedAccessException(PrivateDetail),
            _ => new IOException(PrivateDetail),
        };
        var journal = new FailingJournal(cause);
        var state = new InMemoryBackend(ChangeType.Display);
        var service = new ApplyService(new BackendRegistry([new Display(state, mode)]), journal, null);
        var fix = new FixtureFix(ctx =>
        {
            ctx.Set(ChangeType.Display, "screen", StateValue.Str("144"));
            if (mode != "conflict") return;
            state.Seed("screen", StateValue.Str("120"));
            throw new IOException(PrivateDetail);
        });

        var error = Assert.Throws<InvalidOperationException>(() => service.Apply(new SystemProfile(), [fix], UserGoal.MaxFps));

        CheckWarning(error.Message, mode is "late" or "conflict");
        Assert.Same(cause, error.InnerException);
        Assert.Equal(2, journal.Saves);
        Assert.Equal(0, journal.ReadsAfterFault);
        Assert.Single(state.Writes);
        Assert.Equal(StateValue.Str(mode == "conflict" ? "120" : "144"), state.Read("screen"));
        Assert.False(Assert.Single(journal.Store.GetAll()).RolledBack);
    }

    [Theory]
    [InlineData("first")]
    [InlineData("empty")]
    [InlineData("same")]
    [InlineData("denied")]
    [InlineData("compensated")]
    public void NoOutstandingWrite_PreservesOriginalErrorEvenWithOlderRows(string mode)
    {
        var cause = new IOException(PrivateDetail);
        var journal = new FailingJournal(cause, mode == "first" ? 1 : 2);
        var state = new InMemoryBackend(ChangeType.Display);
        var registry = new BackendRegistry([state]);
        new ChangeContext(registry, journal.Store, "existing", "earlier", new SystemProfile())
            .Set(ChangeType.Display, "older", StateValue.Str("60"));
        if (mode == "same") state.Seed("screen", StateValue.Str("144"));
        state.FailWriteWhen = _ => mode == "denied";
        var fix = new FixtureFix(ctx =>
        {
            ctx.Set(ChangeType.Display, "screen", StateValue.Str("144"));
            if (mode == "compensated") throw new IOException("stop");
        });
        var service = new ApplyService(registry, journal, null);

        var error = Assert.Throws<IOException>(() => service.Apply(new SystemProfile(), mode == "empty" ? [] : [fix],
            UserGoal.MaxFps, sessionId: "existing"));

        Assert.Same(cause, error);
        Assert.Equal(mode == "first" ? 1 : 2, journal.Saves);
        Assert.Equal(0, journal.ReadsAfterFault);
        Assert.Equal("older", Assert.Single(journal.Store.GetAll(), r => !r.RolledBack).Target);
        Assert.Equal(mode == "compensated" ? 3 : 1, state.Writes.Count);
    }

    private sealed class Services(ViewModelTests.FakeServices fake, TuneWorkflow workflow) : IAppServices
    {
        public TuneWorkflow Workflow => workflow;
        public IChangeJournal Journal => workflow.Journal;
        public OptiSettings Settings => fake.Settings;
        public TweakService Tweaks => fake.Tweaks;
        public string DataDir => fake.DataDir;
        public string ReportsDir => fake.ReportsDir;
        public string AppVersion => fake.AppVersion;
        public string ResumeExePath => fake.ResumeExePath;
        public string? StartupNotice => null;
        public Task<AnalysisResult> AnalyzeAsync(IProgress<string> progress, CancellationToken ct) => fake.AnalyzeAsync(progress, ct);
        public bool IsModeAvailable(MeasureMode mode) => fake.IsModeAvailable(mode);
        public IMeasureRunner CreateRunner(MeasureMode mode) => fake.CreateRunner(mode);
        public void KeepAwake(bool on) => fake.KeepAwake(on);
        public void RestartComputer() => fake.RestartComputer();
        public void OpenPath(string pathOrUrl) => fake.OpenPath(pathOrUrl);
        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(false);
        public Task<UpdateInfo?> CheckForUpdatesAsync() => Task.FromResult<UpdateInfo?>(null);
        public IReadOnlyList<Opti.Workflow.Cleanup.ICleanupTarget> CleanupTargets() => [];
    }

    [Fact]
    public async Task OneClick_ReadbackAndFinalJournalSaveDenied_StopsBeforeExtrasOrComparison()
    {
        var folder = Directory.CreateTempSubdirectory("opti-journal-issue-");
        try
        {
            var fake = new ViewModelTests.FakeServices(folder.FullName, "laptop-optimus", _ => 8);
            fake.Settings.ExcludedFixIds = fake.Workflow.Catalog.Where(f => f.Id != FixIds.DisplayMaxHz).Select(f => f.Id).ToList();
            var state = fake.Map[ChangeType.Display];
            var journal = new FailingJournal(new IOException(PrivateDetail));
            var display = new Display(state, "late");
            var workflow = new TuneWorkflow(fake.Settings, fake.Workflow.Store, new BackendRegistry([display]), journal);
            var main = new MainViewModel(new Services(fake, workflow));

            await main.Home.MaximumCommand.ExecuteAsync(null);
            var page = Assert.IsType<MeasureViewModel>(main.CurrentPage);
            await page.FinishCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Same(page, main.CurrentPage);
            Assert.Equal(MeasurePhase.Before, page.Phase);
            Assert.Equal(Palette.Bad, main.ToastColor);
            // The scoped call became uncertain; the new contract deliberately does
            // not attempt rollback through the legacy Hz-only backend. The final save
            // still reports potentially changed settings and requires History review.
            CheckWarning(main.Toast, incomplete: false);
            Assert.Equal(1, display.ScopedBinds);
            Assert.Equal(2, journal.Saves);
            Assert.Equal(0, journal.ReadsAfterFault);
            Assert.Single(state.Writes);
            Assert.False(Assert.Single(journal.Store.GetAll()).RolledBack);
            var saved = workflow.Store.Load(main.Session!.Id)!;
            Assert.Equal(SessionStage.MeasuredBefore, saved.Stage);
            Assert.Equal(2, saved.Before.Count);
            Assert.Empty(saved.AppliedFixIds);
            Assert.Null(saved.MaxSteps);
            Assert.Empty(saved.After);
            Assert.Null(main.Compare);
            Assert.False(fake.Restarted);
            Assert.False(fake.Awake);
            Assert.False(main.TryDeferWindowClose());
        }
        finally { folder.Delete(recursive: true); }
    }
}
