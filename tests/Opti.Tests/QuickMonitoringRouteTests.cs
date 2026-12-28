using Opti.ViewModels;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class QuickMonitoringRouteTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("opti-monitor-route-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class Monitor : IMonitoringService
    {
        public TaskCompletionSource<MonitoringDuration> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public async Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            Started.TrySetResult(duration);
            var cancelled = false;
            try { await Release.Task.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { cancelled = true; }
            return Observation(duration, cancelled);
        }
    }
    private sealed class Evidence : IReliabilityEvidenceService
    {
        public int Calls;
        public Task<ReliabilityResult> ReadAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new ReliabilityResult(end, start, end,
                [new(ReliabilitySource.ResourceExhaustion, ReliabilityQueryState.CompleteRetained, [new(2004, 3, 2, 1, end)])]));
        }
    }
    private static MonitoringResult Observation(MonitoringDuration duration, bool cancelled = false)
    {
        var elapsed = TimeSpan.FromMinutes(cancelled ? 1 : (int)duration);
        var end = DateTimeOffset.UtcNow;
        return new(duration, end - elapsed, end, elapsed, TimeSpan.FromSeconds(5), (int)duration * 12,
            cancelled ? 12 : (int)duration * 12, 0, cancelled,
            [new(MonitoringMetric.MemoryUsedPercent, cancelled ? MonitoringAvailability.Partial : MonitoringAvailability.Available,
                    cancelled ? 12 : (int)duration * 12, 0, 0, 0, 85, 90, 94, cancelled ? 20 : 100),
             new(MonitoringMetric.GpuUtilizationPercent, MonitoringAvailability.Unavailable, 0, 12, 0, 0, null,null,null,0)]);
    }
    [Fact]
    public async Task PrimaryStartsRealServiceOnce_NavigationKeepsRunning_CompletedReportExplainsLimits()
    {
        var service = new Monitor();
        var evidence = new Evidence();
        var host = new ViewModelTests.FakeServices(_dir, "laptop-optimus", _ => 16) { SystemMonitoring = service, ReliabilityEvidence = evidence };
        var main = new MainViewModel(host);
        Assert.Empty(main.QuickMonitor.StatusText);
        var work = main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
        Assert.Equal(MonitoringDuration.Minutes5, await service.Started.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(main.QuickMonitor.IsRunning);
        Assert.False(main.Home.AnalyzeCommand.CanExecute(null));
        Assert.False(main.Home.MaximumCommand.CanExecute(null));
        Assert.True(main.QuickMonitor.StopCommand.CanExecute(null));
        await main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
        Assert.Equal(1, service.Calls);
        main.NavigateToCommand.Execute(main.Nav.Last());
        Assert.Same(main.SettingsPage, main.CurrentPage);
        Assert.True(main.QuickMonitor.IsRunning);
        service.Release.SetResult();
        await work.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, evidence.Calls);
        Assert.False(main.QuickMonitor.IsRunning);
        Assert.True(main.QuickMonitor.HasResult);
        Assert.Contains("памяти занята", main.QuickMonitor.ResultText);
        Assert.Contains("совпадение по времени", main.QuickMonitor.ResultText);
        Assert.Contains("время кадров игры не записано", main.QuickMonitor.ResultText);
        Assert.Contains("Код 2004", main.QuickMonitor.DetailText);
        Assert.Contains("Графический процессор: недоступно", main.QuickMonitor.DetailText);
        Assert.True(main.Home.AnalyzeCommand.CanExecute(null));
        main.QuickMonitor.OpenResultCommand.Execute(null);
        Assert.Same(main.Home, main.CurrentPage);
        Assert.Null(main.Session); // no new tuning session, plan, test or state writes
        Assert.False(host.Restarted);
        Assert.Equal(0, host.KeepAwakeCalls);
    }

    [Theory]
    [InlineData(20)] [InlineData(30)] [InlineData(60)]
    public async Task BackgroundExplicitChoice_StopReturnsPartial_NoExtraJournalRead(int minutes)
    {
        var service = new Monitor();
        var evidence = new Evidence();
        var main = new MainViewModel(new ViewModelTests.FakeServices(_dir, "laptop-optimus", _ => 16) { SystemMonitoring = service, ReliabilityEvidence = evidence });
        Assert.False(main.QuickMonitor.StartBackgroundCommand.CanExecute(null));
        main.QuickMonitor.SelectedBackgroundMinutes = 21;
        Assert.False(main.QuickMonitor.StartBackgroundCommand.CanExecute(null));
        main.QuickMonitor.SelectedBackgroundMinutes = minutes;
        Assert.True(main.QuickMonitor.StartBackgroundCommand.CanExecute(null));
        var work = main.QuickMonitor.StartBackgroundCommand.ExecuteAsync(null);
        Assert.Equal((MonitoringDuration)minutes, await service.Started.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        main.QuickMonitor.StopCommand.Execute(null);
        await work.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(main.QuickMonitor.IsRunning);
        Assert.Contains("остановлена", main.QuickMonitor.StatusText);
        Assert.DoesNotContain("Большая часть", main.QuickMonitor.ResultText); // low coverage cannot suggest pressure
        Assert.Contains("данные неполные", main.QuickMonitor.DetailText);
        Assert.Equal(0, evidence.Calls);
    }
    [Fact]
    public async Task ShutdownCancelsInProcessReading_LeavesNoResultOrRestart()
    {
        var service = new Monitor();
        var main = new MainViewModel(new ViewModelTests.FakeServices(_dir, "laptop-optimus", _ => 16) { SystemMonitoring = service });
        var work = main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
        await service.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        main.QuickMonitor.Shutdown();
        await work.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(main.QuickMonitor.HasResult);
        Assert.False(main.QuickMonitor.StartQuickCommand.CanExecute(null));
    }
    [Fact]
    public async Task SinglePrimaryBuildsRealReadOnlyPlan_OnlyExplicitReviewAndHtml_NoAutomaticApply()
    {
        var monitor = new Monitor();
        var host = new ViewModelTests.FakeServices(_dir, "laptop-optimus", _ => 16)
        {
            SystemMonitoring = monitor, ReliabilityEvidence = new Evidence(), ReturnMonitoringAnalysis = true,
            Confirm = (_, _) => throw new InvalidOperationException("No confirmation or apply may be requested by scanning."),
        };
        var main = new MainViewModel(host);
        var work = main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
        await monitor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        monitor.Release.SetResult();
        await work.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, host.MonitoringAnalyses);
        Assert.Same(main.Home, main.CurrentPage);
        var session = Assert.IsType<Opti.Workflow.Sessions.TuneSession>(main.Session);
        Assert.Equal(Opti.Workflow.Sessions.SessionStage.Analyzed, session.Stage);
        Assert.Empty(session.AppliedFixIds);
        Assert.Empty(session.SelectedFixIds);
        Assert.False(session.AutoMode);
        Assert.False(host.Restarted);
        Assert.Contains("Ничего не изменено", main.QuickMonitor.PlanText);
        Assert.True(main.QuickMonitor.HasReviewPlan);
        Assert.True(main.QuickMonitor.ReviewPlanCommand.CanExecute(null));
        Assert.False(Directory.Exists(host.ReportsDir));
        bool reveal = false;
        main.QuickMonitor.ResultRequested += (_, _) => reveal = true;
        main.QuickMonitor.OpenResultCommand.Execute(null); // explicit reveal even while already on Home
        Assert.True(reveal);
        await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
        var path = Assert.Single(host.Opened);
        Assert.EndsWith(".html", path);
        Assert.True(File.Exists(path));
        var html = File.ReadAllText(path);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(session.Id, html, StringComparison.Ordinal);
        main.QuickMonitor.ReviewPlanCommand.Execute(null);
        Assert.Same(main.Strategy, main.CurrentPage);
        Assert.Equal(Opti.Workflow.Sessions.SessionStage.Analyzed, session.Stage);
        Assert.Empty(session.AppliedFixIds);
    }

    [Fact]
    public void NoService_NoMonitorAction()
    {
        var main = new MainViewModel(new ViewModelTests.FakeServices(_dir, "laptop-optimus", _ => 16));
        Assert.False(main.QuickMonitor.CanStart);
        Assert.False(main.QuickMonitor.StartQuickCommand.CanExecute(null));
    }
}
