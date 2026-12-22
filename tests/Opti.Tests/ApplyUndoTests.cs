using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ApplyUndoTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-apply-undo-");
    public void Dispose() => _dir.Delete(recursive: true);

    private async Task<(ViewModelTests.FakeServices svc, MainViewModel main, ApplyViewModel page)> Apply(bool reboot = false)
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, reboot ? "desktop-rtx" : "laptop-optimus", _ => 8);
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        var id = reboot ? FixIds.MpoReset : FixIds.DisplayMaxHz;
        var report = svc.Workflow.Apply(main.Session!, [svc.Workflow.Catalog.Single(f => f.Id == id)]);
        var page = new ApplyViewModel(main, report);
        main.Navigate(page);
        Assert.Equal(reboot, page.RebootRequired);
        return (svc, main, page);
    }

    [Fact]
    public async Task NoBaseline_UndoIsAvailableWithoutARecommendationAndAffectsOnlyThisSession()
    {
        var (svc, main, page) = await Apply();
        var s = main.Session!;
        new ChangeContext(svc.Workflow.BackendsForRollback, svc.Journal, s.Id + "-ab-unrelated", "other", svc.Profile)
            .Set(ChangeType.Registry, "other", StateValue.DWord(1));
        Assert.Equal("Открыть историю", page.ContinueText);
        Assert.Contains("Сравнения не будет", page.NextText);
        Assert.False(page.SuggestRollback);
        Assert.True(page.RollbackCommand.CanExecute(null));
        svc.ConfirmAnswer = false;
        await page.RollbackCommand.ExecuteAsync(null);
        Assert.Same(page, main.CurrentPage);
        Assert.Equal(1, page.PendingCount);
        Assert.All(svc.Journal.GetAll(), r => Assert.False(r.RolledBack));

        svc.ConfirmAnswer = true;
        await page.RollbackCommand.ExecuteAsync(null);
        Assert.Same(main.History, main.CurrentPage);
        Assert.Equal(SessionStage.Closed, s.Stage);
        Assert.Equal(SessionOutcome.RolledBack, s.Outcome);
        Assert.Equal("60", svc.Map[ChangeType.Display].Read(Targets.DisplayRefresh(svc.Profile.Displays.Single().DeviceName)).Value);
        Assert.Equal("other", Assert.Single(svc.Journal.GetAll(), r => !r.RolledBack).FixId);
        Assert.Empty(s.After);
    }

    [Fact]
    public async Task DeferredRestart_ReopenedPageCanUndoAndCannotRestartDuringConfirmation()
    {
        var (svc, main, old) = await Apply(reboot: true);
        old.RebootLaterCommand.Execute(null);
        main.Home.ContinueSessionCommand.Execute(null);
        var current = Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.True(current.RollbackCommand.CanExecute(null));
        Assert.False(old.RollbackCommand.CanExecute(null));
        await old.RollbackCommand.ExecuteAsync(null);
        Assert.All(svc.Journal.GetAll(), r => Assert.False(r.RolledBack));
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int prompts = 0;
        svc.Confirm = (_, _) => ++prompts == 1 ? decision.Task : Task.FromResult(true);
        var undo = current.RollbackCommand.ExecuteAsync(null);
        try
        {
            Assert.False(current.IsIdle);
            Assert.False(current.RebootNowCommand.CanExecute(null));
            await current.RebootNowCommand.ExecuteAsync(null);
            current.RebootLaterCommand.Execute(null);
            Assert.Same(current, main.CurrentPage);
        }
        finally { decision.SetResult(true); await undo; }
        Assert.Equal(1, prompts);
        Assert.False(svc.Restarted);
        Assert.Equal(SessionStage.Closed, main.Session!.Stage);
        Assert.All(svc.Journal.GetAll(), r => Assert.True(r.RolledBack));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SessionOrJournalChangesWhileConfirming_DoNotExpandApproval(bool replaceSession)
    {
        var (svc, main, page) = await Apply();
        var original = main.Session!;
        svc.Confirm = (_, _) =>
        {
            if (replaceSession) main.Session = new TuneSession { Profile = svc.Profile };
            else new ChangeContext(svc.Workflow.BackendsForRollback, svc.Journal, original.Id, "later", svc.Profile)
                .Set(ChangeType.Registry, "later", StateValue.DWord(1));
            return Task.FromResult(true);
        };
        await page.RollbackCommand.ExecuteAsync(null);
        Assert.All(svc.Journal.GetAll(), r => Assert.False(r.RolledBack));
        Assert.Equal(SessionStage.Applied, original.Stage);
        Assert.True(page.IsIdle);
        if (!replaceSession) Assert.Contains("Состав записей изменился", main.Toast);
    }

    [Fact]
    public async Task ConflictAfterReboot_LeavesTheRecordVisibleAndDoesNotCloseSession()
    {
        var (svc, main, _) = await Apply(reboot: true);
        var s = main.Session!;
        s.AppliedAt = RebootHelper.LastBootTime.AddMinutes(-3);
        svc.Workflow.Store.Save(s);
        var record = Assert.Single(svc.Journal.GetAll());
        svc.Map[record.Type].Seed(record.Target, StateValue.DWord(7));
        var reopened = new MainViewModel(svc);
        await reopened.InitializeAsync();
        var page = Assert.IsType<ApplyViewModel>(reopened.CurrentPage);
        Assert.True(page.RollbackCommand.CanExecute(null));
        await page.RollbackCommand.ExecuteAsync(null);
        Assert.Contains("Осталось записей: 1", reopened.Toast);
        Assert.Equal(Palette.Bad, reopened.ToastColor);
        Assert.Equal(SessionStage.VerifiedAfterReboot, reopened.Session!.Stage);
        Assert.True(Assert.Single(reopened.History.Sessions).CanRollback);
        Assert.Equal(StateValue.DWord(7), svc.Map[record.Type].Read(record.Target));
    }

    [Fact]
    public async Task AbPageAndEmptySession_DoNotOfferWholeSessionUndo()
    {
        var (svc, main, _) = await Apply();
        var ab = new ApplyViewModel(main, null, abMode: true);
        main.Navigate(ab);
        Assert.False(ab.RollbackCommand.CanExecute(null));
        await ab.RollbackCommand.ExecuteAsync(null);
        main.Session = new TuneSession { Profile = svc.Profile };
        var empty = new ApplyViewModel(main, null) { SuggestRollback = true };
        main.Navigate(empty);
        Assert.Equal(0, empty.PendingCount);
        Assert.False(empty.RollbackCommand.CanExecute(null));
        Assert.All(svc.Journal.GetAll(), r => Assert.False(r.RolledBack));
    }
}
