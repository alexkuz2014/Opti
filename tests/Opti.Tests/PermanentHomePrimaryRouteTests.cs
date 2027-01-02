using Opti.Core.Fixes;
using Opti.ViewModels;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;
using Xunit;

namespace Opti.Tests;

/// <summary>Independent coexistence/identity checks through actual immutable Home commands.
/// Every service and settings backend is owned synthetic data, never Windows.</summary>
public sealed class PermanentHomePrimaryRouteTests
{
    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root=Directory.CreateTempSubdirectory("opti-permanent-home-");
        public ViewModelTests.FakeServices Host { get; }
        public MainViewModel Main { get; }
        public Fixture(bool excludeAll=false, IMonitoringService? monitor=null)
        {
            Host=new(_root.FullName,"desktop-rtx",_=>16) { SystemMonitoring=monitor };
            if(excludeAll) Host.Settings.ExcludedFixIds=Host.Workflow.Catalog.Select(f=>f.Id).ToList();
            Main=new MainViewModel(Host);
        }
        public HomeViewModel.PrimaryActionCard Permanent(bool enabled=true)
        {
            Assert.Same(Main.Home,Main.CurrentPage);
            var card=Assert.IsType<HomeViewModel.PrimaryActionCard>(Main.Home.PrimaryAction);
            Assert.Equal("Ускорить",card.Title);
            Assert.Equal(enabled,Main.Home.ExecutePrimaryCommand.CanExecute(card));
            return card;
        }
        public HomeViewModel.PrimaryActionCard Secondary(string title)
        {
            var permanent=Permanent(enabled:Host.SystemMonitoring is not null);
            var next=Assert.IsType<HomeViewModel.PrimaryActionCard>(Main.Home.NextAction);
            Assert.NotSame(permanent,next);
            Assert.Equal(title,next.Title);
            Assert.True(Main.Home.ExecuteNextCommand.CanExecute(next));
            Assert.False(Main.Home.ExecutePrimaryCommand.CanExecute(next));
            Assert.False(Main.Home.ExecuteNextCommand.CanExecute(permanent));
            return next;
        }
        public void Home()=>Main.NavigateToCommand.Execute(Main.Nav[0]);
        public void NoWrites()
        {
            Assert.Empty(Host.Journal.GetAll());
            Assert.All(Host.Map.Values,b=>Assert.Empty(b.Writes));
            Assert.Empty(Host.Opened);
            Assert.False(Host.Restarted);
        }
        public void Dispose(){ Main.QuickMonitor.Shutdown();Main.Game.Shutdown();_root.Delete(true); }
    }

    private sealed class NeverRunMonitor : IMonitoringService
    {
        public int Calls;
        public Task<MonitoringResult> RunAsync(MonitoringDuration duration,IProgress<MonitoringProgress>? progress=null,CancellationToken cancellationToken=default)
        { Calls++;throw new InvalidOperationException("Declined observation must not start."); }
    }

    [Fact]
    public async Task ColdPermanentActionWithMonitorUsesActualConsentAndDeclineNeverStartsOrWrites()
    {
        var monitor=new NeverRunMonitor();
        using var f=new Fixture(monitor:monitor);
        int consents=0;
        f.Host.Confirm=(title,copy)=>
        {
            consents++;
            Assert.Contains("умную проверку",title,StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Без записи кадров игры и изменения процессов или настроек",copy);
            return Task.FromResult(false);
        };
        var stale=f.Permanent();
        f.Main.Navigate(f.Main.History);
        f.Home();
        var live=f.Permanent();
        Assert.NotSame(stale,live);
        Assert.False(f.Main.Home.ExecutePrimaryCommand.CanExecute(stale));
        await f.Main.Home.ExecutePrimaryCommand.ExecuteAsync(stale);
        Assert.Equal(0,consents);
        Assert.Equal(0,monitor.Calls);
        await f.Main.Home.ExecutePrimaryCommand.ExecuteAsync(live);
        Assert.Equal(1,consents);
        Assert.Equal(0,monitor.Calls);
        Assert.Null(f.Main.Session);
        Assert.Empty(f.Host.Workflow.Store.All());
        f.Permanent();
        f.NoWrites();
    }

    [Fact]
    public async Task ReentrantHomeLeaveReturnDuringPrimaryPublicationRetiresOldCommand()
    {
        var monitor=new NeverRunMonitor();
        using var f=new Fixture(monitor:monitor);
        int consents=0;
        f.Host.Confirm=(_,_)=>{ consents++; return Task.FromResult(false); };
        f.Permanent();
        f.Main.Navigate(f.Main.History);
        HomeViewModel.PrimaryActionCard? abandoned=null;
        bool? executableInCallback=null;
        f.Main.Home.PropertyChanged+=(_,e)=>
        {
            if(e.PropertyName!=nameof(HomeViewModel.PrimaryAction) || abandoned is not null ||
                f.Main.Home.PrimaryAction is not { } displayed) return;
            abandoned=displayed;
            // A real synchronous binding observer leaves and returns while the
            // reducer is still publishing the previous token.
            f.Main.Navigate(f.Main.History);
            f.Home();
            executableInCallback=f.Main.Home.ExecutePrimaryCommand.CanExecute(displayed);
        };
        f.Home();
        Assert.NotNull(abandoned);
        Assert.False(executableInCallback);
        var live=f.Permanent();
        Assert.NotSame(abandoned,live);
        Assert.False(f.Main.Home.ExecutePrimaryCommand.CanExecute(abandoned));
        await f.Main.Home.ExecutePrimaryCommand.ExecuteAsync(abandoned);
        Assert.Equal(0,consents);
        await f.Main.Home.ExecutePrimaryCommand.ExecuteAsync(live);
        Assert.Equal(1,consents);
        Assert.Equal(0,monitor.Calls);
        f.NoWrites();
    }

    [Fact]
    public async Task ReentrantHomeLeaveReturnDuringSecondaryPublicationRetiresOldReport()
    {
        using var f=new Fixture(excludeAll:true);
        await f.Main.Home.ExecutePrimaryCommand.ExecuteAsync(f.Permanent());
        var owner=Assert.IsType<TuneSession>(f.Main.Session);
        var path=f.Host.Workflow.Store.PathOf(owner.Id);
        var before=File.ReadAllBytes(path);
        HomeViewModel.PrimaryActionCard? abandoned=null;
        bool? executableInCallback=null;
        f.Main.Home.PropertyChanged+=(_,e)=>
        {
            if(e.PropertyName!=nameof(HomeViewModel.NextAction) || abandoned is not null ||
                f.Main.Home.NextAction is not { } displayed) return;
            abandoned=displayed;
            f.Main.Navigate(f.Main.History);
            f.Home();
            executableInCallback=f.Main.Home.ExecuteNextCommand.CanExecute(displayed);
        };
        f.Home();
        Assert.NotNull(abandoned);
        Assert.False(executableInCallback);
        var live=f.Secondary("Посмотреть отчёт");
        Assert.NotSame(abandoned,live);
        await f.Main.Home.ExecuteNextCommand.ExecuteAsync(abandoned);
        Assert.Same(f.Main.Home,f.Main.CurrentPage);
        await f.Main.Home.ExecuteNextCommand.ExecuteAsync(live);
        Assert.Same(f.Main.Analysis,f.Main.CurrentPage);
        Assert.Same(owner,f.Main.Session);
        Assert.Equal(before,File.ReadAllBytes(path));
        f.NoWrites();
    }

    [Fact]
    public void RepeatedReentrantNavigationFailsClosedWithBoundedPublicationAndRecovers()
    {
        using var f=new Fixture(monitor:new NeverRunMonitor());
        f.Permanent();
        f.Main.Navigate(f.Main.History);
        int roundTrips=0;
        System.ComponentModel.PropertyChangedEventHandler observer=(_,e)=>
        {
            if(e.PropertyName!=nameof(HomeViewModel.PrimaryAction) || f.Main.Home.PrimaryAction is not { } displayed) return;
            // The test observer is itself bounded, even against a regression.
            if(++roundTrips>10) return;
            f.Main.Navigate(f.Main.History);
            f.Home();
            Assert.False(f.Main.Home.ExecutePrimaryCommand.CanExecute(displayed));
        };
        f.Main.Home.PropertyChanged+=observer;
        f.Home();
        f.Main.Home.PropertyChanged-=observer;
        Assert.InRange(roundTrips,1,4);
        Assert.Null(f.Main.Home.PrimaryAction);
        Assert.Null(f.Main.Home.NextAction);
        f.Main.Navigate(f.Main.History);
        f.Home();
        f.Permanent();
        f.NoWrites();
    }

    [Fact]
    public async Task NoMonitorColdPrimaryOpensReadOnlyAnalysisAndBothImmutableCommandsRemainDistinct()
    {
        using var f=new Fixture();
        f.Host.Confirm=(_,_)=>throw new InvalidOperationException("Read-only analysis/review must not solicit apply consent.");
        var cold=f.Permanent();
        await f.Main.Home.ExecutePrimaryCommand.ExecuteAsync(cold);
        Assert.Same(f.Main.Analysis,f.Main.CurrentPage);
        var owner=Assert.IsType<TuneSession>(f.Main.Session);
        Assert.NotEmpty(f.Host.Workflow.BuildPlan(owner).Fixes);
        byte[] before=File.ReadAllBytes(f.Host.Workflow.Store.PathOf(owner.Id));
        f.Home();
        var review=f.Secondary("Улучшить ПК");
        var live=f.Permanent(enabled:false);
        Assert.NotSame(cold,live);
        Assert.False(f.Main.Home.ExecutePrimaryCommand.CanExecute(cold));
        await f.Main.Home.ExecutePrimaryCommand.ExecuteAsync(cold);
        Assert.Same(f.Main.Home,f.Main.CurrentPage);
        Assert.Same(owner,f.Main.Session);
        // Both actual commands reject cross-route tokens, not merely their captions.
        await f.Main.Home.ExecutePrimaryCommand.ExecuteAsync(review);
        await f.Main.Home.ExecuteNextCommand.ExecuteAsync(live);
        Assert.Same(f.Main.Home,f.Main.CurrentPage);
        await f.Main.Home.ExecuteNextCommand.ExecuteAsync(review);
        Assert.Same(f.Main.Strategy,f.Main.CurrentPage);
        Assert.Same(owner,f.Main.Session);
        Assert.Equal(before,File.ReadAllBytes(f.Host.Workflow.Store.PathOf(owner.Id)));
        f.NoWrites();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QualifiedNoFixReportStaysSecondaryWithoutReanalysisOrStaleTokenDispatch(bool partial)
    {
        using var f=new Fixture(excludeAll:true);
        f.Host.Profile.CollectorErrors.Clear();
        if(partial) f.Host.Profile.CollectorErrors.Add("Тестовый источник недоступен.");
        f.Host.Confirm=(_,_)=>throw new InvalidOperationException("Report must not request consent.");
        await f.Main.Home.ExecutePrimaryCommand.ExecuteAsync(f.Permanent());
        var owner=Assert.IsType<TuneSession>(f.Main.Session);
        var path=f.Host.Workflow.Store.PathOf(owner.Id);
        byte[] original=File.ReadAllBytes(path);
        f.Home();
        var staleReport=f.Secondary("Посмотреть отчёт");
        f.Main.Navigate(f.Main.History);
        f.Home();
        var freshReport=f.Secondary("Посмотреть отчёт");
        Assert.NotSame(staleReport,freshReport);
        Assert.False(f.Main.Home.ExecuteNextCommand.CanExecute(staleReport));
        await f.Main.Home.ExecuteNextCommand.ExecuteAsync(staleReport);
        Assert.Same(f.Main.Home,f.Main.CurrentPage);
        await f.Main.Home.ExecuteNextCommand.ExecuteAsync(freshReport);
        Assert.Same(f.Main.Analysis,f.Main.CurrentPage);
        Assert.Same(owner,f.Main.Session);
        Assert.Equal(original,File.ReadAllBytes(path));
        Assert.Single(f.Host.Workflow.Store.All());
        Assert.False(f.Main.Analysis.CanAutoFix);
        if(partial) Assert.Contains("Тестовый источник недоступен.",f.Main.Analysis.Errors);
        f.NoWrites();
    }
}
