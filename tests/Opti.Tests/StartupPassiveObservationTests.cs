using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Monitoring;
using System.Threading.Channels;

namespace Opti.Tests;

public sealed class StartupPassiveObservationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("opti-startup-passive-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class ControlledProvider : IMonitoringService, IMonitoringLeaseObserver
    {
        public sealed record Window(CancellationToken Token, TaskCompletionSource<bool> Complete, TaskCompletionSource Ended);
        public Channel<Window> Started { get; } = Channel.CreateUnbounded<Window>();
        public int Calls, Active, Peak;
        public TaskCompletionSource? DrainBarrier;
        public async Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Assert.Equal(MonitoringDuration.Minutes5, duration);
            Interlocked.Increment(ref Calls);
            int active = Interlocked.Increment(ref Active);
            Peak = Math.Max(Peak, active);
            var complete = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Started.Writer.TryWrite(new(cancellationToken, complete, ended));
            try
            {
                bool cancelled;
                try { cancelled = !await complete.Task.WaitAsync(cancellationToken); }
                catch (OperationCanceledException) { cancelled = true; }
                var now = DateTimeOffset.UtcNow;
                var elapsed = TimeSpan.FromMinutes(cancelled ? 1 : 5);
                int attempted = cancelled ? 12 : 60;
                var metrics = new[] { MonitoringMetric.CpuPercent, MonitoringMetric.MemoryUsedPercent }.Select(m =>
                    new MonitoringMetricSummary(m, cancelled ? MonitoringAvailability.Partial : MonitoringAvailability.Available,
                    attempted, 0, 0, 0, 30, 40, 50, 100d * attempted / 60)).ToArray();
                return new(duration, now - elapsed, now, elapsed, TimeSpan.FromSeconds(5), 60, attempted, 0, cancelled, metrics);
            }
            finally { Interlocked.Decrement(ref Active); ended.TrySetResult(); }
        }
        public Task WaitUntilIdleAsync(CancellationToken token) => DrainBarrier?.Task.WaitAsync(token) ?? Task.CompletedTask;
        public async Task<Window> NextAsync() => await Started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4));
    }

    private (MainViewModel Main, ViewModelTests.FakeServices Host, ControlledProvider Provider) Make()
    {
        var provider = new ControlledProvider();
        var host = new ViewModelTests.FakeServices(_dir, "desktop-rtx", _ => 16)
        {
            SystemMonitoring = provider, Confirm = (_, _) => throw new InvalidOperationException("Passive startup is not an action or consented capture."),
        };
        return (new MainViewModel(host), host, provider);
    }

    private static async Task UntilAsync(Func<bool> ready)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!ready()) await Task.Delay(10, limit.Token);
    }

    [Fact]
    public async Task OpenStartsSingleReadOnlyProvider_NoSessionOrExplicitResult_PausePersistsAndExitStops()
    {
        var (main, host, provider) = Make();
        try
        {
            Assert.Equal(0, provider.Calls);
            main.QuickMonitor.StartStartupObservation();
            main.QuickMonitor.StartStartupObservation();
            var first = await provider.NextAsync();
            Assert.True(main.QuickMonitor.IsStartupObservationRunning);
            Assert.True(main.QuickMonitor.StartBrainCommand.CanExecute(null));
            Assert.Equal(1, provider.Calls);
            Assert.Null(main.Session);
            Assert.False(main.QuickMonitor.HasResult);
            Assert.Equal(0, host.MonitoringAnalyses);
            Assert.False(File.Exists(Path.Combine(_dir, "settings.json")));
            main.QuickMonitor.PauseStartupObservationCommand.Execute(null);
            await first.Ended.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await UntilAsync(() => !main.QuickMonitor.IsStartupObservationRunning);
            Assert.True(first.Token.IsCancellationRequested);
            Assert.False(main.QuickMonitor.StartupObservationEnabled);
            Assert.False(OptiSettings.Load(Path.Combine(_dir, "settings.json")).StartupPassiveObservation);
            Assert.Null(main.QuickMonitor.StartupObservationSummary);
            Assert.Null(main.Session);
            main.QuickMonitor.ResumeStartupObservationCommand.Execute(null);
            var second = await provider.NextAsync();
            Assert.True(main.QuickMonitor.StartupObservationEnabled);
            main.QuickMonitor.Shutdown();
            await second.Ended.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.True(second.Token.IsCancellationRequested);
            Assert.Equal(1, provider.Peak);
            Assert.Equal(2, provider.Calls);
            Assert.True(OptiSettings.Load(Path.Combine(_dir, "settings.json")).StartupPassiveObservation);
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public async Task ManualHoldDrainsNativeLease_ResumesOnlyAfterLastHoldAndNotAfterOptOut()
    {
        var (main, _, provider) = Make();
        try
        {
            main.QuickMonitor.StartStartupObservation();
            var first = await provider.NextAsync();
            provider.DrainBarrier = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var holdTask = main.QuickMonitor.SuspendStartupObservationAsync();
            await first.Ended.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.False(holdTask.IsCompleted);
            provider.DrainBarrier.SetResult();
            using var one = Assert.IsAssignableFrom<IDisposable>(await holdTask.WaitAsync(TimeSpan.FromSeconds(4)));
            using var two = Assert.IsAssignableFrom<IDisposable>(await main.QuickMonitor.SuspendStartupObservationAsync());
            one.Dispose();
            Assert.Equal(1, provider.Calls);
            two.Dispose();
            var second = await provider.NextAsync();
            using var three = Assert.IsAssignableFrom<IDisposable>(await main.QuickMonitor.SuspendStartupObservationAsync());
            Assert.True(second.Token.IsCancellationRequested);
            main.QuickMonitor.PauseStartupObservationCommand.Execute(null);
            three.Dispose();
            Assert.False(main.QuickMonitor.StartupObservationEnabled);
            Assert.Equal(2, provider.Calls);
            Assert.Equal(1, provider.Peak);
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public async Task CompletedWindowProducesOnlyBoundedSystemSummary_NoProfileOrPlan()
    {
        var (main, host, provider) = Make();
        try
        {
            main.QuickMonitor.StartStartupObservation();
            var first = await provider.NextAsync();
            first.Complete.SetResult(true);
            await UntilAsync(() => main.QuickMonitor.StartupObservationSummary is not null);
            Assert.Contains("60/60", main.QuickMonitor.StartupObservationSummary);
            Assert.Contains("ЦП 40%", main.QuickMonitor.StartupObservationSummary);
            Assert.Contains("ОЗУ 40%", main.QuickMonitor.StartupObservationSummary);
            Assert.Contains("Среднее:", main.QuickMonitor.StartupObservationSummary);
            Assert.Contains("Подробно — «Ускорить»", main.QuickMonitor.StartupObservationSummary);
            Assert.Null(main.Session);
            Assert.False(main.QuickMonitor.HasResult);
            Assert.Equal(0, host.MonitoringAnalyses);
            Assert.Equal(1, provider.Calls);
#if DEV
            Assert.Empty(host.DevMonitoringReceipts);
#endif
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public async Task LocalInitializationStartsPassiveObservationBeforePendingOptionalUpdate()
    {
        var (main, host, provider) = Make();
        var updateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updateFinished = new TaskCompletionSource<UpdateInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Settings.CheckForUpdates = true;
        host.UpdateCheckFixture = () => { updateStarted.TrySetResult(); return updateFinished.Task; };
        Task initialization = main.InitializeAsync(main.QuickMonitor.StartStartupObservation);
        try
        {
            await updateStarted.Task.WaitAsync(TimeSpan.FromSeconds(4));
            var first = await provider.NextAsync();
            Assert.False(initialization.IsCompleted);
            Assert.True(main.QuickMonitor.IsStartupObservationRunning);
            Assert.True(main.QuickMonitor.StartupObservationControlsAvailable);
            Assert.Equal(1, provider.Calls);
            Assert.Null(main.Session);
            main.QuickMonitor.Shutdown();
            await first.Ended.Task.WaitAsync(TimeSpan.FromSeconds(4));
        }
        finally
        {
            main.QuickMonitor.Shutdown();
            updateFinished.TrySetResult(null);
            await initialization.WaitAsync(TimeSpan.FromSeconds(4));
        }
    }

    [Fact]
    public async Task FailedLocalHistoryCustodyDoesNotStartPassiveOrOptionalNetworkUpdate()
    {
        var (main, host, provider) = Make();
        var badPath = host.Workflow.Store.PathOf("corrupt-startup-fixture");
        Directory.CreateDirectory(Path.GetDirectoryName(badPath)!);
        File.WriteAllText(badPath, "{ invalid session data");
        host.Settings.CheckForUpdates = true;
        int updates = 0;
        host.UpdateCheckFixture = () => { updates++; return Task.FromResult<UpdateInfo?>(null); };
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => main.InitializeAsync(main.QuickMonitor.StartStartupObservation));
            Assert.Equal(0, updates);
            Assert.Equal(0, provider.Calls);
            Assert.False(main.QuickMonitor.IsStartupObservationRunning);
            Assert.NotNull(main.Home.HistoryIssue);
            Assert.Contains("не запущен", main.QuickMonitor.StartupObservationStatus);
            Assert.Contains("Историю", main.QuickMonitor.StartupObservationStatus);
            Assert.False(main.QuickMonitor.StartupObservationControlsAvailable);
            Assert.False(main.QuickMonitor.PauseStartupObservationCommand.CanExecute(null));
            Assert.False(main.QuickMonitor.ResumeStartupObservationCommand.CanExecute(null));
            main.QuickMonitor.StartStartupObservation();
            Assert.Equal(0, provider.Calls);
            Assert.True(host.Settings.StartupPassiveObservation);
            Assert.False(File.Exists(Path.Combine(_dir, "settings.json")));
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public void DisabledPreferenceNeverStartsProviderOnOpen()
    {
        var (main, host, provider) = Make();
        host.Settings.StartupPassiveObservation = false;
        main.QuickMonitor.StartStartupObservation();
        Assert.Equal(0, provider.Calls);
        Assert.False(main.QuickMonitor.IsStartupObservationRunning);
        Assert.True(main.QuickMonitor.ResumeStartupObservationCommand.CanExecute(null));
        main.QuickMonitor.Shutdown();
        main.QuickMonitor.StartStartupObservation();
        Assert.Equal(0, provider.Calls);
    }
    private sealed class StartupSecurity : ISecurityEvidenceService
    {
        public int Calls;
        public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<SecurityEvidenceReceipt> ReadAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls); Started.TrySetResult(cancellationToken);
            await Release.Task;
            return new(DateTimeOffset.UtcNow, new(SecurityEvidenceCoverage.Complete, SecurityCenterAntivirusHealth.Good),
                new(SecurityEvidenceCoverage.Complete, true, true, 3), new(SecurityEvidenceCoverage.CompleteRetained, 0, 0, 0));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupSecurityRunsOnceAfterCompletionAndPausePreventsPublication(bool pause)
    {
        var (main, host, provider) = Make();
        var security = new StartupSecurity();
        host.SecurityEvidence = security;
        try
        {
            main.QuickMonitor.StartStartupObservation();
            var first = await provider.NextAsync();
            Assert.Equal(0, security.Calls);
            first.Complete.SetResult(true);
            var token = await security.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(1, security.Calls);
            if (pause) main.QuickMonitor.PauseStartupObservationCommand.Execute(null);
            security.Release.TrySetResult();
            if (pause)
            {
                using var hold = await main.QuickMonitor.SuspendStartupObservationAsync();
                Assert.True(token.IsCancellationRequested);
                Assert.Null(main.QuickMonitor.StartupObservationSummary);
            }
            else
            {
                await UntilAsync(() => main.QuickMonitor.StartupObservationSummary is not null);
                Assert.Contains("Defender сообщил", main.QuickMonitor.StartupObservationSummary);
                Assert.Contains("не вывод из загрузки", main.QuickMonitor.StartupObservationSummary);
                Assert.Contains("Журнал защиты", main.QuickMonitor.StartupObservationSummary);
                Assert.DoesNotContain("Среднее:", main.QuickMonitor.StartupObservationSummary);
            }
            Assert.Equal(1, security.Calls);
            Assert.False(main.QuickMonitor.HasResult);
            Assert.Equal(0, host.MonitoringAnalyses);
#if DEV
            Assert.Empty(host.DevMonitoringReceipts);
#endif
        }
        finally { security.Release.TrySetResult(); main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public async Task StartupSecurityDoesNotPublishWindowFromReplacedSession()
    {
        var (main, host, provider) = Make();
        var security = new StartupSecurity(); host.SecurityEvidence = security;
        var summary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        main.QuickMonitor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(main.QuickMonitor.StartupObservationSummary) && main.QuickMonitor.StartupObservationSummary is not null)
                summary.TrySetResult();
        };
        try
        {
            main.QuickMonitor.StartStartupObservation();
            var first = await provider.NextAsync(); first.Complete.SetResult(true);
            await security.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            main.Session = new Opti.Workflow.Sessions.TuneSession();
            security.Release.TrySetResult();
            var next = provider.Started.Reader.ReadAsync().AsTask();
            Task winner = await Task.WhenAny(next, summary.Task).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Same(next, winner);
            Assert.Null(main.QuickMonitor.StartupObservationSummary);
            Assert.Equal(1, security.Calls);
        }
        finally { security.Release.TrySetResult(); main.QuickMonitor.Shutdown(); }
    }

    private sealed class StartupForbiddenHardware : IHardwareBehaviorSnapshotService
    {
        public int Calls;
        public Task<Opti.Core.Profile.HardwareBehaviorSnapshot> ReadAsync(CancellationToken token=default)
        { Calls++; throw new InvalidOperationException("Startup may not request hardware snapshot."); }
    }
    private sealed class StartupForbiddenIdleProcess : IIdleProcessObservationService
    {
        public int Calls;
        public Task WaitUntilIdleAsync(CancellationToken token)=>Task.CompletedTask;
        public Task<Opti.Native.IdleProcessAttributionEvidence?> ReadAsync(int osBuild,int osRevision,CancellationToken token)
        { Calls++; throw new InvalidOperationException("Startup may not request process cohort."); }
    }
    [Fact]
    public async Task PassiveStartupCompletedWindowNeverInvokesConsentedHardwareOrIdleProcessFollowups()
    {
        var (main,host,monitor)=Make();
        var hardware=new StartupForbiddenHardware();var process=new StartupForbiddenIdleProcess();
        host.HardwareBehaviorSnapshot=hardware;host.IdleProcessObservation=process;
        try
        {
            main.QuickMonitor.StartStartupObservation();
            var first=await monitor.NextAsync(); first.Complete.SetResult(true);
            await UntilAsync(()=>main.QuickMonitor.StartupObservationSummary is not null);
            Assert.Equal(0,hardware.Calls);Assert.Equal(0,process.Calls);
            Assert.Equal(1,monitor.Calls);Assert.Null(main.Session);Assert.False(main.QuickMonitor.HasResult);
            Assert.Equal(0,host.MonitoringAnalyses);
#if DEV
            Assert.Empty(host.DevMonitoringReceipts);
#endif
        }
        finally {main.QuickMonitor.Shutdown();}
    }

}
