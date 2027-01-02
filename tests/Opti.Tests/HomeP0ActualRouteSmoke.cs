using Opti.Core.Fixes;
using Opti.ViewModels;
using Opti.Workflow.Sessions;
using Xunit;

namespace Opti.Tests;

public sealed class HomeP0ActualRouteSmoke
{
    [Fact]
    public async Task OrdinaryAnalyzeReviewApplyAndContinueUseActualCommandsWithOwnedMemoryBackends()
    {
        using var root = new FixtureDirectory();
        var svc = new ViewModelTests.FakeServices(root.Path,"desktop-rtx",_=>16);
        var main = new MainViewModel(svc);
        var cold = Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
        Assert.Equal("Проверить настройки", cold.Title);
        Assert.Equal("Проверка ПК", cold.Heading);
        Assert.Equal("\uE9D9", cold.StateGlyph);
        await main.Home.ExecutePrimaryCommand.ExecuteAsync(cold);
        Assert.Same(main.Analysis,main.CurrentPage);
        var owner=Assert.IsType<TuneSession>(main.Session);
        Assert.Empty(svc.Journal.GetAll());
        main.NavigateToCommand.Execute(main.Nav[0]);
        Assert.Same(main.Home,main.CurrentPage);
        var review=Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
        Assert.Equal("Улучшить ПК",review.Title);
        Assert.Equal("Есть исправления",review.Heading);
        Assert.Equal("\uE90F",review.StateGlyph);
        await main.Home.ExecutePrimaryCommand.ExecuteAsync(review);
        Assert.Same(main.Strategy,main.CurrentPage);
        Assert.Same(owner,main.Session);
        Assert.Empty(svc.Journal.GetAll());
        var game=Assert.Single(main.Strategy.Fixes,f=>f.Id==FixIds.GameModeOn);
        foreach(var f in main.Strategy.Fixes) f.IsSelected=ReferenceEquals(f,game);
        svc.ConfirmAnswer=false;
        await main.Strategy.ApplyCommand.ExecuteAsync(null);
        Assert.Empty(svc.Journal.GetAll());
        Assert.Same(main.Strategy,main.CurrentPage);
        svc.ConfirmAnswer=true;
        await main.Strategy.ApplyCommand.ExecuteAsync(null);
        Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.Contains(svc.Journal.GetAll(),r=>r.FixId==FixIds.GameModeOn);
        main.NavigateToCommand.Execute(main.Nav[0]);
        var next=Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
        Assert.Equal("Продолжить оптимизацию",next.Title);
        Assert.Equal("Следующая проверка",next.Heading);
        Assert.Equal("\uE9D9",next.StateGlyph);
        var count=svc.Journal.GetAll().Count;
        await main.Home.ExecutePrimaryCommand.ExecuteAsync(next);
        Assert.Same(main.Analysis,main.CurrentPage);
        Assert.NotSame(owner,main.Session);
        Assert.Equal(count,svc.Journal.GetAll().Count);
        main.QuickMonitor.Shutdown();
    }

    [Fact]
    public async Task StaleDisplayedActionNeverFallsThroughToNewCommand()
    {
        using var root=new FixtureDirectory();
        var svc=new ViewModelTests.FakeServices(root.Path,"desktop-rtx",_=>16);
        var main=new MainViewModel(svc);
        var cold=Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
        await main.Home.ExecutePrimaryCommand.ExecuteAsync(cold);
        main.NavigateToCommand.Execute(main.Nav[0]);
        var current=Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
        var owner=main.Session;
        await main.Home.ExecutePrimaryCommand.ExecuteAsync(cold);
        Assert.Same(main.Home,main.CurrentPage);
        Assert.Same(owner,main.Session);
        Assert.Empty(svc.Journal.GetAll());
        Assert.Equal("Улучшить ПК",current.Title);
        main.QuickMonitor.Shutdown();
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdinaryNoEligibleFixPrimaryOpensExistingReportWithNoNewAnalysisOrWrites(bool partial)
    {
        using var root = new FixtureDirectory();
        int measures = 0;
        var svc = new ViewModelTests.FakeServices(root.Path,"desktop-rtx",_=> { measures++; return 16; });
        svc.Profile.CollectorErrors.Clear();
        const string unavailable = "Аппаратные датчики: нет доступных показаний.";
        if (partial) svc.Profile.CollectorErrors.Add(unavailable);
        svc.Settings.ExcludedFixIds = svc.Workflow.Catalog.Select(f=>f.Id).ToList();
        svc.Confirm = (_,_) => throw new InvalidOperationException("Read-only primary must not request apply consent.");
        var main = new MainViewModel(svc);
        try
        {
            var cold = Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
            Assert.Equal("Проверить настройки",cold.Title);
            await main.Home.ExecutePrimaryCommand.ExecuteAsync(cold);
            Assert.Same(main.Analysis,main.CurrentPage);
            var owner = Assert.IsType<TuneSession>(main.Session);
            Assert.NotEmpty(owner.Findings);
            Assert.Empty(svc.Workflow.BuildPlan(owner).Fixes);
            Assert.Empty(owner.SelectedFixIds);
            Assert.Empty(owner.AppliedFixIds);
            string sessionFile = svc.Workflow.Store.PathOf(owner.Id);
            byte[] original = File.ReadAllBytes(sessionFile);
            main.NavigateToCommand.Execute(main.Nav[0]);
            var report = Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
            Assert.Equal("Посмотреть отчёт",report.Title);
            Assert.Equal("Проверка завершена",report.Heading);
            Assert.Equal("\uE946",report.StateGlyph);
            Assert.Contains("нет доступных обычных исправлений",report.Hint,StringComparison.OrdinalIgnoreCase);
            if (partial)
            {
                Assert.Contains("Часть проверок недоступна",report.Hint);
                Assert.True(main.Home.ShowSecondaryAnalyze);
                Assert.True(main.Home.AnalyzeCommand.CanExecute(null));
            }
            Assert.True(main.Home.ExecutePrimaryCommand.CanExecute(report));
            await main.Home.ExecutePrimaryCommand.ExecuteAsync(report);
            Assert.Same(main.Analysis,main.CurrentPage);
            Assert.Same(owner,main.Session);
            Assert.False(main.Analysis.CanAutoFix);
            Assert.Equal(0,main.Analysis.RecommendedCount);
            if (partial)
            {
                Assert.Contains(unavailable,main.Analysis.Errors);
                Assert.Contains("Проверка неполная",main.Analysis.Summary);
            }
            Assert.Equal(original,File.ReadAllBytes(sessionFile));
            Assert.Equal(sessionFile,Assert.Single(Directory.GetFiles(Path.Combine(svc.DataDir,"sessions"),"*.json")));
#if DEV
            Assert.Equal(1,svc.DevStandaloneAnalyses);
#endif
            Assert.Empty(svc.Journal.GetAll());
            Assert.All(svc.Map.Values,backend=>Assert.Empty(backend.Writes));
            Assert.Empty(owner.Before);
            Assert.Empty(owner.After);
            Assert.Equal(0,measures);
            Assert.False(svc.Restarted);
            Assert.Empty(svc.Opened);
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    private sealed class FixtureDirectory : IDisposable
    {
        public string Path {get;}=Directory.CreateTempSubdirectory("opti-home-p0-route-").FullName;
        public void Dispose()=>Directory.Delete(Path,true);
    }
}
