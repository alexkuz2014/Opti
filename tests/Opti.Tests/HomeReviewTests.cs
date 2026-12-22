using Opti.Core.Fixes;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class HomeReviewTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-home-review-");
    public void Dispose() => _dir.Delete(recursive: true);

    [Fact]
    public async Task PartialDiagnosis_DoesNotClaimNoProblemsEvenIfNoFindingsWereSaved()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8);
        svc.Profile.CollectorErrors.Add("Дисплеи: данные недоступны");
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        main.Navigate(main.Home);
        Assert.Contains("проверка неполная", main.Home.LastAnalysisText);
        main.Home.OpenLastReportCommand.Execute(null);
        Assert.Contains("Дисплеи: данные недоступны", main.Analysis.Errors);
        main.Session = new TuneSession { Profile = svc.Profile };
        main.Navigate(main.Home);
        Assert.Contains("проверка неполная", main.Home.LastAnalysisText);
        Assert.DoesNotContain("проблем не найдено", main.Home.LastAnalysisText);
        Assert.Contains("проверить не удалось", main.Home.LastAnalysisHint);
        Assert.Empty(svc.Journal.GetAll());
    }

    [Fact]
    public async Task FailedOneClick_ReturnsToReviewBeforeAnyOptionalAfterTest()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8);
        svc.Map[ChangeType.Registry].FailWriteWhen = key => key.EndsWith("|UseNexusForGameBarEnabled");
        var main = new MainViewModel(svc);
        await main.Home.MaximumCommand.ExecuteAsync(null);
        await ViewModelTests.WaitForPage<ApplyViewModel>(main, 30000);
        var s = main.Session!;
        Assert.NotEmpty(s.FailedFixes);
        Assert.NotEmpty(s.Before);
        var ids = svc.Journal.GetAll().Select(r => r.Id).ToArray();
        main.Navigate(main.Home);
        Assert.Equal("Посмотреть замечания", main.Home.ContinueText);
        Assert.Equal(Palette.Warn, main.Home.SessionTone);
        Assert.Contains("В журнале", main.Home.ActiveChangesText);
        main.Home.ContinueSessionCommand.Execute(null);
        var review = Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.Contains(review.Log, row => row.Color == Palette.Warn);
        Assert.True(review.RollbackCommand.CanExecute(null));
        Assert.Empty(s.After);
        Assert.Equal(ids, svc.Journal.GetAll().Select(r => r.Id).ToArray());
        review.ContinueCommand.Execute(null);
        Assert.False(Assert.IsType<MeasureViewModel>(main.CurrentPage).AutoRun);
        Assert.False(svc.Awake);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PostRebootProblems_StayVisibleEvenIfMeasurementsWereSkipped(bool crash)
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8);
        var report = new PostRebootReport { Verified = 1 };
        if (crash) report.Crashes.Add(new CrashEvent(DateTimeOffset.Now, 41, "test", ""));
        else report.ReadErrors.Add("Нет доступа к журналу");
        var s = new TuneSession
        {
            Profile = svc.Profile, Stage = SessionStage.VerifiedAfterReboot, PostReboot = report,
            SkipMeasure = crash, Before = { new() { Label = "до" } },
        };
        svc.Workflow.Store.Save(s);
        var main = new MainViewModel(svc);
        await main.InitializeAsync();
        Assert.Contains(crash ? "сбои системы" : "не удалось подтвердить", main.Home.OpenSessionText);
        Assert.DoesNotContain("выполнена и проверена", main.Home.OpenSessionText);
        main.Home.ContinueSessionCommand.Execute(null);
        var review = Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.Equal(crash, review.SuggestRollback);
        Assert.Contains(review.PostRebootItems, row => row.Color is Palette.Warn or Palette.Bad);
        Assert.Empty(main.Session!.After);
        Assert.Empty(svc.Journal.GetAll());
        Assert.False(svc.Restarted);
    }

    [Fact]
    public async Task DeferredAbRestartAndPendingVariantB_CannotBeReplacedByOneClick()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        main.Analysis.SkipToStrategyCommand.Execute(null);
        await main.Strategy.StartAbCommand.ExecuteAsync(main.Strategy.AbFixes.Single(f => f.Id == FixIds.HagsAb));
        var a = Assert.IsType<MeasureViewModel>(main.CurrentPage);
        await a.StartCommand.ExecuteAsync(null);
        await a.FinishCommand.ExecuteAsync(null);
        Assert.IsType<ApplyViewModel>(main.CurrentPage).RebootLaterCommand.Execute(null);
        var s = main.Session!;
        Assert.Equal(AbPhase.AwaitRebootB, Assert.Single(s.AbTests).Phase);
        Assert.True(main.Home.WaitingForReboot);
        Assert.True(main.Home.HasOpenSession);
        Assert.False(main.Home.MaximumCommand.CanExecute(null));
        await main.Home.MaximumCommand.ExecuteAsync(null);
        Assert.Same(s, main.Session);
        main.Home.ContinueSessionCommand.Execute(null);
        Assert.True(Assert.IsType<ApplyViewModel>(main.CurrentPage).RebootRequired);
        Assert.False(svc.Restarted);

        s.AppliedAt = RebootHelper.LastBootTime.AddMinutes(-3);
        svc.Workflow.Store.Save(s);
        var resumed = new MainViewModel(svc);
        await resumed.InitializeAsync();
        resumed.Navigate(resumed.Home);
        Assert.False(resumed.Home.WaitingForReboot);
        Assert.False(resumed.Home.CanStartNewSession);
        Assert.False(resumed.Home.AnalyzeCommand.CanExecute(null));
        await resumed.Home.MaximumCommand.ExecuteAsync(null);
        Assert.Equal(s.Id, resumed.Session!.Id);
        resumed.Home.ContinueSessionCommand.Execute(null);
        var b = Assert.IsType<MeasureViewModel>(resumed.CurrentPage);
        Assert.Equal(MeasurePhase.AbB, b.Phase);
        Assert.False(b.AutoRun);
        Assert.Empty(b.Completed);
        Assert.Single(svc.Workflow.Store.All());
        Assert.False(svc.Restarted);
    }
}
