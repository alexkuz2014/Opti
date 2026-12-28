using Opti.ViewModels;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

/// <summary>Exercises the actual command/view-model entry points with local fake services only.</summary>
public sealed class BrainActionFeedbackTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("opti-brain-feedback-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class NeverStartedMonitor : IMonitoringService
    {
        public int Calls;
        public Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("The refused attempt must not sample.");
        }
    }

    private (MainViewModel Main, ViewModelTests.FakeServices Host, NeverStartedMonitor Monitor) Context()
    {
        var monitor = new NeverStartedMonitor();
        var host = new ViewModelTests.FakeServices(_dir, "desktop-rtx", _ => 16) { SystemMonitoring = monitor };
        return (new MainViewModel(host), host, monitor);
    }

    private static void AssertNoWork(MainViewModel main, ViewModelTests.FakeServices host, NeverStartedMonitor monitor)
    {
        Assert.Equal(0, monitor.Calls);
        Assert.Equal(0, host.MonitoringAnalyses);
        Assert.False(main.QuickMonitor.IsRunning);
        Assert.Empty(host.Workflow.Store.All());
        Assert.Empty(host.Journal.GetAll());
        Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
        Assert.False(host.Restarted);
    }

    [Fact]
    public async Task AvailableBrainClickWhileAnotherOperationBusyExplainsWaitAndDoesNotAskForConsent()
    {
        var (main, host, monitor) = Context();
        int confirmations = 0;
        host.Confirm = (_, _) => { confirmations++; return Task.FromResult(true); };
        main.History.IsBusy = true; // synthetic in-flight operation; no real history writes
        Assert.True(main.QuickMonitor.StartBrainCommand.CanExecute(null));
        await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
        Assert.Equal(0, confirmations);
        Assert.Contains("Сначала завершите текущую операцию", main.Toast);
        Assert.Same(main.Home, main.CurrentPage);
        AssertNoWork(main, host, monitor);
        main.History.IsBusy = false;
        Assert.True(main.QuickMonitor.StartBrainCommand.CanExecute(null));
    }

    [Fact]
    public async Task ConsentWindowErrorGivesActionableFixedMessageAndAllowsRetry()
    {
        var (main, host, monitor) = Context();
        host.Confirm = (_, _) => throw new InvalidOperationException("synthetic private error detail");
        await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
        Assert.Contains("Не удалось открыть подтверждение", main.Toast);
        Assert.DoesNotContain("synthetic private error detail", main.Toast!);
        Assert.True(main.QuickMonitor.StartBrainCommand.CanExecute(null));
        AssertNoWork(main, host, monitor);
    }

    [Fact]
    public async Task NormalDeclineDoesNotInventErrorOrStartObservation()
    {
        var (main, host, monitor) = Context();
        host.ConfirmAnswer = false;
        main.QuickMonitor.StatusText = "Предыдущая проверка завершена.";
        await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
        Assert.Null(main.Toast);
        Assert.Equal("Предыдущая проверка завершена.", main.QuickMonitor.StatusText);
        Assert.True(main.QuickMonitor.StartBrainCommand.CanExecute(null));
        AssertNoWork(main, host, monitor);
    }

    [Theory]
    [InlineData("page")]
    [InlineData("owner")]
    [InlineData("source")]
    [InlineData("busy")]
    public async Task ChangedContextAfterYesStopsBeforeSamplingAndExplainsNextStep(string change)
    {
        var (main, host, monitor) = Context();
        var alternate = new NeverStartedMonitor();
        host.Confirm = (_, _) =>
        {
            switch (change)
            {
                case "page": main.Navigate(main.SettingsPage); break;
                case "owner": main.Session = new TuneSession(); break;
                case "source": host.SystemMonitoring = alternate; break;
                case "busy": main.History.IsBusy = true; break;
            }
            return Task.FromResult(true);
        };
        await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
        Assert.Contains(change == "busy" ? "Не удалось начать проверку" : "Условия проверки изменились", main.Toast);
        Assert.Equal(0, alternate.Calls);
        AssertNoWork(main, host, monitor);
    }

    [Fact]
    public void HomeHasOneActiveEnabledRouteAndUnavailableResultExplainsWhy()
    {
        var (main, host, monitor) = Context();
        main.Navigate(main.SettingsPage);
        main.Navigate(main.Home);
        Assert.Same(main.Nav[0], Assert.Single(main.Nav, n => n.IsActive));
        Assert.False(main.Nav[3].IsEnabled);
        main.NavigateToCommand.Execute(main.Nav[3]);
        Assert.Same(main.Home, main.CurrentPage);
        Assert.Contains("Появится после сопоставимых замеров", main.Toast);
        Assert.Same(main.Nav[0], Assert.Single(main.Nav, n => n.IsActive));
        AssertNoWork(main, host, monitor);
    }

    [Fact]
    public void BusySidebarRouteExplainsWhyThenNavigatesNormallyWhenIdle()
    {
        var (main, host, monitor) = Context();
        main.History.IsBusy = true;
        main.NavigateToCommand.Execute(main.Nav.Last());
        Assert.Same(main.Home, main.CurrentPage);
        Assert.Contains("Дождитесь окончания", main.Toast);
        main.History.IsBusy = false;
        main.NavigateToCommand.Execute(main.Nav.Last());
        Assert.Same(main.SettingsPage, main.CurrentPage);
        Assert.Same(main.Nav.Last(), Assert.Single(main.Nav, n => n.IsActive));
        AssertNoWork(main, host, monitor);
    }

    [Fact]
    public void ReviewThatIsNoLongerAvailableExplainsNextStepInsteadOfExecutingSettings()
    {
        var (main, host, monitor) = Context();
        Assert.False(main.QuickMonitor.ReviewPlanCommand.CanExecute(null));
        main.QuickMonitor.ReviewPlanCommand.Execute(null);
        Assert.Contains("Подтверждённый план больше недоступен", main.Toast);
        Assert.Same(main.Home, main.CurrentPage);
        AssertNoWork(main, host, monitor);
    }
}
