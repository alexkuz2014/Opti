using Opti.Core.Fixes;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class WindowCloseGuardTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-apply-close-");
    public void Dispose() => _dir.Delete(recursive: true);

    private sealed class PageProbe(MainViewModel main) : PageViewModel(main)
    {
        public override string Title => "test";
        public int Calls { get; private set; }
        public override void OnShown()
        {
            Calls++;
            Assert.Same(this, Main.CurrentPage);
            Assert.DoesNotContain(Main.Nav, item => item.IsActive);
        }
    }

    [Fact]
    public void OrdinaryNavigate_UpdatesSelectionBeforeCallingOnShownOnce()
    {
        var main = new MainViewModel(new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8));
        var page = new PageProbe(main);
        main.Navigate(page);
        Assert.Equal(1, page.Calls);
        Assert.False(main.TryDeferWindowClose());
    }

    [Fact]
    public async Task OneClick_HoldsThroughPublication_NotDuringEitherCapture()
    {
        var order = new List<string>();
        MainViewModel main = null!;
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", i =>
        {
            var page = (MeasureViewModel)main.CurrentPage;
            order.Add($"run {page.Phase} {page.IsRunning} {main.TryDeferWindowClose()}");
            return i < 2 ? 9 : 7;
        });
        main = new MainViewModel(svc);
        Assert.False(main.TryDeferWindowClose());
        Assert.Null(main.Toast);
        MeasureViewModel? before = null;
        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(main.CurrentPage)) return;
            if (main.CurrentPage is MeasureViewModel { Phase: MeasurePhase.Before } m) before = m;
            var name = main.CurrentPage is MeasureViewModel p ? p.Phase.ToString() : main.CurrentPage.GetType().Name;
            order.Add($"show {name} {main.TryDeferWindowClose()}");
        };

        using var release = new ManualResetEventSlim();
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var display = svc.Map[ChangeType.Display];
        display.FailWriteWhen = _ =>
        {
            writing.TrySetResult();
            return !release.Wait(TimeSpan.FromSeconds(20));
        };
        await main.Home.MaximumCommand.ExecuteAsync(null);
        try
        {
            await writing.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(main.TryDeferWindowClose());
            Assert.Contains("закройте окно ещё раз", main.Toast);
            Assert.Contains("не отменяет", main.Toast);
            Assert.True(main.TryDeferWindowClose());
            Assert.Empty(display.Writes);
            Assert.Same(before, main.CurrentPage);
            // The window hold stays active, but the automatic continuation is
            // deliberately disabled durably until a terminal apply receipt is saved.
            Assert.False(main.Session!.AutoMode);
            Assert.True(main.Session.AutomaticApplyPending);
            var during = svc.Workflow.Store.Load(main.Session.Id)!;
            Assert.False(during.AutoMode);
            Assert.True(during.AutomaticApplyPending);
            Assert.False(svc.Restarted);
        }
        finally
        {
            release.Set();
            if (before?.FinishCommand.ExecutionTask is { } finish) await finish;
        }
        Assert.IsType<CompareViewModel>(main.CurrentPage);
        Assert.True(main.Nav[3].IsActive);
        Assert.Single(display.Writes);
        var finished = svc.Workflow.Store.Load(main.Session!.Id)!;
        Assert.Contains(FixIds.DisplayMaxHz, finished.AppliedFixIds);
        Assert.False(finished.AutomaticApplyPending);
        Assert.Equal(new[]
        {
            "show Before False", "run Before True False", "run Before True False",
            "show MaxRunViewModel True", "show After True",
            "run After True False", "run After True False", "show CompareViewModel False",
        }, order);
        Assert.False(main.TryDeferWindowClose());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Strategy_HoldsOnlyAfterConsent_ReleasesOnSuccessOrFailure(bool approve, bool fail)
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8);
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        main.Navigate(main.Strategy);
        foreach (var fix in main.Strategy.Fixes) fix.IsSelected = fix.Id == FixIds.DisplayMaxHz;
        var consent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        svc.Confirm = (_, _) => consent.Task;
        using var release = new ManualResetEventSlim();
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var display = svc.Map[ChangeType.Display];
        display.FailWriteWhen = _ =>
        {
            writing.TrySetResult();
            return !release.Wait(TimeSpan.FromSeconds(20)) || fail;
        };
        bool? heldAtReport = null;
        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(main.CurrentPage) && main.CurrentPage is ApplyViewModel)
                heldAtReport = main.TryDeferWindowClose();
        };
        var pending = main.Strategy.ApplyCommand.ExecuteAsync(null);
        try
        {
            Assert.False(pending.IsCompleted);
            Assert.False(main.TryDeferWindowClose());
            Assert.Empty(svc.Journal.GetAll());
            consent.TrySetResult(approve);
            if (approve)
            {
                await writing.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(main.TryDeferWindowClose());
                Assert.True(main.Strategy.IsApplying);
                Assert.Empty(display.Writes);
            }
        }
        finally
        {
            consent.TrySetResult(false);
            release.Set();
            await pending;
        }
        Assert.False(main.TryDeferWindowClose());
        Assert.False(main.Strategy.IsApplying);
        if (approve) Assert.True(heldAtReport);
        else Assert.Null(heldAtReport);
        Assert.Equal(approve && !fail, display.Writes.Count != 0);
        Assert.Equal(fail, main.Session!.FailedFixes.Count != 0);
    }

    [Fact]
    public async Task ExplicitNoTest_ReleasesBeforePendingRestartReview()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        await main.Analysis.AutoFixCommand.ExecuteAsync(null);
        var setup = Assert.IsType<AutoSetupViewModel>(main.CurrentPage);
        setup.OptionalFixes.Single(f => f.Id == FixIds.MpoReset).IsSelected = true;
        setup.SelectedLevel = setup.Levels.Single(level => level.Level == TestLevel.None);
        bool? blockedDuringConsent = null;
        svc.Confirm = (_, _) =>
        {
            blockedDuringConsent = main.TryDeferWindowClose();
            return Task.FromResult(true);
        };
        await setup.StartCommand.ExecuteAsync(null);
        Assert.False(blockedDuringConsent);
        Assert.True(Assert.IsType<ApplyViewModel>(main.CurrentPage).RebootRequired);
        Assert.Equal(SessionStage.AwaitingReboot, main.Session!.Stage);
        Assert.False(main.TryDeferWindowClose());
        Assert.False(svc.Restarted);
    }

    [Fact]
    public async Task FailedPagePublication_ReleasesApplyHold()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8);
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        main.Session!.SkipMeasure = true;
        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(main.CurrentPage) || main.CurrentPage is not ApplyViewModel) return;
            Assert.True(main.TryDeferWindowClose());
            throw new InvalidOperationException("report interrupted");
        };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => main.RunAutoFlowAsync(main.Session));
        Assert.Equal("report interrupted", error.Message);
        Assert.False(main.TryDeferWindowClose());
    }

    [Fact]
    public async Task DirectExtras_CancelIsSeparateFromCloseAndDoesNotLeakHold()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8);
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(main.CurrentPage) || main.CurrentPage is not MaxRunViewModel page) return;
            Assert.True(main.TryDeferWindowClose());
            Assert.False(page.Token.IsCancellationRequested);
            page.CancelCommand.Execute(null);
            Assert.True(main.TryDeferWindowClose());
        };
        Assert.False(await main.RunMaximumExtrasAsync(main.Session!));
        Assert.False(main.TryDeferWindowClose());
        Assert.Empty(svc.Journal.GetAll());
    }
}
