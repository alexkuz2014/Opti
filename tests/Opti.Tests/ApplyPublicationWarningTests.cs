using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ApplyPublicationWarningTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-publish-fixture-");
    public void Dispose() => _dir.Delete(recursive: true);

    private static void PublishNewer(SessionStore store, string id)
    {
        var newer = store.Load(id)!;
        newer.Notes.Add("newer fixture");
        store.Save(newer);
    }

    private void CheckWarning(string? text)
    {
        Assert.Contains("Настройки могли измениться", text);
        Assert.Contains("Не удалось сохранить результат сессии", text);
        Assert.Contains("Не повторяйте применение", text);
        Assert.Contains("«Истории»", text);
        Assert.DoesNotContain(_dir.FullName, text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentPublicationAfterPreflight_WarnsWithoutRetryOrNextStep(bool automatic)
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8);
        svc.Settings.ExcludedFixIds = svc.Workflow.Catalog.Where(f => f.Id != FixIds.DisplayMaxHz).Select(f => f.Id).ToList();
        var main = new MainViewModel(svc);
        var display = svc.Map[ChangeType.Display];
        display.FailWriteWhen = _ =>
        {
            PublishNewer(svc.Workflow.Store, main.Session!.Id);
            return false; // the emulated write succeeds; only the subsequent save is stale
        };
        if (automatic)
        {
            await main.Home.MaximumCommand.ExecuteAsync(null);
            var before = Assert.IsType<MeasureViewModel>(main.CurrentPage);
            Assert.Equal(MeasurePhase.Before, before.Phase);
            await before.FinishCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Same(before, main.CurrentPage);
        }
        else
        {
            await main.Home.AnalyzeCommand.ExecuteAsync(null);
            main.Navigate(main.Strategy);
            Assert.Equal(FixIds.DisplayMaxHz, Assert.Single(main.Strategy.SelectedFixes()).Id);
            await main.Strategy.ApplyCommand.ExecuteAsync(null);
            Assert.Same(main.Strategy, main.CurrentPage);
        }

        var session = main.Session!;
        Assert.Single(display.Writes);
        Assert.False(Assert.Single(svc.Journal.GetAll()).RolledBack);
        Assert.Contains("newer fixture", svc.Workflow.Store.Load(session.Id)!.Notes);
        Assert.Null(session.MaxSteps);
        Assert.Empty(session.After);
        Assert.Null(main.Compare);
        Assert.False(svc.Restarted);
        Assert.False(svc.Awake);
        Assert.False(main.TryDeferWindowClose());
        Assert.Equal(Palette.Bad, main.ToastColor);
        CheckWarning(main.Toast);
    }

    private sealed class ProbeFix(Action<ChangeContext> run) : FixBase
    {
        public override string Id => "publish-fixture";
        public override string Title => Id;
        public override string Explanation => Id;
        public override FixCategory Category => FixCategory.Display;
        public override bool IsAlreadyApplied(SystemProfile profile) => false;
        protected override void Execute(ChangeContext ctx) => run(ctx);
    }

    private sealed class UnverifiedDisplay : IStateBackend
    {
        public ChangeType Type => ChangeType.Display;
        public int Attempts { get; private set; }
        public StateValue Read(string target) => StateValue.Missing;
        public void Write(string target, StateValue value) => Attempts++;
    }

    [Fact]
    public void UnverifiedWrite_WithPublicationPathUnavailable_RetainsPrivateCauseOnlyAsInnerException()
    {
        var display = new UnverifiedDisplay();
        var wf = new TuneWorkflow(new OptiSettings(), new SessionStore(_dir.FullName),
            new BackendRegistry([display]), new InMemoryChangeJournal());
        var s = new TuneSession { Profile = new SystemProfile() };
        wf.Store.Save(s);
        var fix = new ProbeFix(ctx =>
        {
            ctx.Set(ChangeType.Display, "screen", StateValue.Str("144"));
            Directory.CreateDirectory(wf.Store.PathOf(s.Id) + ".tmp");
        });

        var error = Assert.Throws<InvalidOperationException>(() => wf.Apply(s, [fix]));
        CheckWarning(error.Message);
        Assert.True(error.InnerException is IOException or UnauthorizedAccessException);
        Assert.Equal(1, display.Attempts);
        Assert.False(Assert.Single(wf.Journal.GetAll()).RolledBack);
        Assert.Empty(s.AppliedFixIds);
        Assert.Contains("Не подтверждено", Assert.Single(s.FailedFixes));
    }

    [Theory]
    [InlineData("none", false)]
    [InlineData("denied", false)]
    [InlineData("compensated", false)]
    [InlineData("unresolved", true)]
    public void OnlyOutstandingRowsFromThisAttemptChangeTheError(string mode, bool warn)
    {
        var state = new InMemoryBackend(ChangeType.Display);
        var wf = new TuneWorkflow(new OptiSettings(), new SessionStore(_dir.FullName),
            new BackendRegistry([state]), new InMemoryChangeJournal());
        var s = new TuneSession { Profile = new SystemProfile() };
        wf.Store.Save(s);
        new ChangeContext(wf.BackendsForRollback, wf.Journal, s.Id, "older", s.Profile)
            .Set(ChangeType.Display, "other", StateValue.Str("120"));
        var fix = new ProbeFix(ctx =>
        {
            PublishNewer(wf.Store, s.Id);
            if (mode == "none") return;
            state.FailWriteWhen = _ => mode == "denied";
            ctx.Set(ChangeType.Display, "screen", StateValue.Str("144"));
            state.FailWriteWhen = _ => mode == "unresolved";
            throw new IOException("finish fault");
        });

        var error = Assert.Throws<InvalidOperationException>(() => wf.Apply(s, [fix]));
        if (warn)
        {
            CheckWarning(error.Message);
            Assert.Contains("изменён", Assert.IsType<InvalidOperationException>(error.InnerException).Message);
        }
        else
        {
            Assert.Contains("изменён", error.Message);
            Assert.DoesNotContain("Настройки могли", error.Message);
            Assert.Null(error.InnerException);
        }
        var active = wf.Journal.GetAll().Where(r => !r.RolledBack).ToArray();
        Assert.Equal(warn ? 2 : 1, active.Length);
        Assert.Contains(active, r => r.FixId == "older");
        Assert.Equal(warn, state.Read("screen").Exists);
        Assert.Contains("newer fixture", wf.Store.Load(s.Id)!.Notes);
    }
}
