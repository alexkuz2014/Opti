using Opti.ViewModels;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class FlightRecorderStartupRouteTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("opti-flight-startup-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class Clock : TimeProvider
    {
        long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddYears(55).AddTicks(GetTimestamp());
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private sealed class Provider(Clock clock) : IMonitoringService
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Complete = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ResumedStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ResumedComplete = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public async Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            int call = Interlocked.Increment(ref Calls);
            var start = clock.GetUtcNow();
            if (call == 1)
            {
                Started.TrySetResult();
                await Complete.Task.WaitAsync(cancellationToken);
            }
            else
            {
                ResumedStarted.TrySetResult();
                await ResumedComplete.Task.WaitAsync(cancellationToken);
            }
            clock.Advance(TimeSpan.FromMinutes(5));
            var rows = new[] { MonitoringMetric.CpuPercent, MonitoringMetric.MemoryUsedPercent, MonitoringMetric.CommitUsedPercent }
                .Select(m => new MonitoringMetricSummary(m, MonitoringAvailability.Available, 60, 0, 0, 0, 20, 40, 60, 100)).ToArray();
            return new(duration, start, clock.GetUtcNow(), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5), 60, 60, 0, false, rows);
        }
    }

    [Fact]
    public async Task CompletedBackgroundWindowReadFromHistoryDoesNotLaunchAnalysisOrMeasurement()
    {
        var clock = new Clock(); var provider = new Provider(clock);
        var host = new ViewModelTests.FakeServices(_dir, "desktop-rtx", _ => 16)
        { SystemMonitoring = provider, MonitoringClock = clock, Confirm = (_, _) => throw new InvalidOperationException("History is not consent") };
        var main = new MainViewModel(host); var quick = main.QuickMonitor;
        try
        {
            quick.StartStartupObservation();
            await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            provider.Complete.TrySetResult();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            while (!quick.HasFlightRecorderHistory) await Task.Delay(10, timeout.Token);
            Assert.True(quick.OpenFlightRecorderSummaryCommand.CanExecute(null));
            quick.OpenFlightRecorderSummaryCommand.Execute(null);
            Assert.Contains("60/60", quick.FlightRecorderSummaryText);
            Assert.Contains("ЦП 60%", quick.FlightRecorderSummaryText);
            Assert.Contains("Без кадров игры", quick.FlightRecorderSummaryText);
            Assert.False(quick.RecentFlightRecorderContextForBrain()!.CanAuthorizeAction);
            Assert.Null(main.Session); Assert.False(quick.HasResult);
            Assert.Equal(0, host.MonitoringAnalyses); Assert.Equal(1, provider.Calls);
            Assert.Equal("Скрыть сводку", quick.FlightRecorderSummaryButtonText);
            using var hold = Assert.IsAssignableFrom<IDisposable>(await quick.SuspendStartupObservationAsync());
            quick.OpenFlightRecorderSummaryCommand.Execute(null);
            Assert.Null(quick.FlightRecorderSummaryText);
            Assert.Equal("Сводка без проверки", quick.FlightRecorderSummaryButtonText);
            quick.OpenFlightRecorderSummaryCommand.Execute(null);
            Assert.NotNull(quick.FlightRecorderSummaryText);
            Assert.Equal(1, provider.Calls);
            quick.PauseStartupObservationCommand.Execute(null);
            Assert.Null(quick.RecentFlightRecorderContextForBrain());
            Assert.True(quick.HasFlightRecorderHistory);
            Assert.True(quick.ResumeStartupObservationCommand.CanExecute(null));
            quick.ResumeStartupObservationCommand.Execute(null);
            hold.Dispose();
            await provider.ResumedStarted.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.True(quick.HasFlightRecorderHistory);
            Assert.Null(quick.RecentFlightRecorderContextForBrain());
            Assert.True(quick.OpenFlightRecorderSummaryCommand.CanExecute(null));
            quick.OpenFlightRecorderSummaryCommand.Execute(null);
            Assert.Contains("историческое", quick.FlightRecorderSummaryText);
            Assert.Contains("60/60", quick.FlightRecorderSummaryText);
            Assert.Equal(2, provider.Calls); // resumption starts one window, opening history starts none
            Assert.Null(main.Session); Assert.False(quick.HasResult);
            Assert.Equal(0, host.MonitoringAnalyses);
            provider.ResumedComplete.TrySetResult();
            using var resumedTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            while (quick.RecentFlightRecorderContextForBrain() is null) await Task.Delay(10, resumedTimeout.Token);
            quick.OpenFlightRecorderSummaryCommand.Execute(null); // close old immutable summary
            quick.OpenFlightRecorderSummaryCommand.Execute(null); // read newly accepted result
            Assert.Contains("120/120", quick.FlightRecorderSummaryText);
            Assert.Contains("свежее", quick.FlightRecorderSummaryText);
            Assert.Equal(2, provider.Calls);
            main.QuickMonitor.Shutdown();
            Assert.False(quick.HasFlightRecorderHistory);
        }
        finally { quick.Shutdown(); }
    }

    [Fact]
    public async Task SystemSuspendKeepsCompletedHistoryButRequiresFreshPostResumeWindowForBrain()
    {
        var clock = new Clock(); var provider = new Provider(clock);
        var host = new ViewModelTests.FakeServices(_dir, "desktop-rtx", _ => 16)
        { SystemMonitoring = provider, MonitoringClock = clock, Confirm = (_, _) => throw new InvalidOperationException("History is not consent") };
        var main = new MainViewModel(host); var quick = main.QuickMonitor;
        try
        {
            quick.StartStartupObservation();
            await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            provider.Complete.TrySetResult();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            while (quick.RecentFlightRecorderContextForBrain() is null) await Task.Delay(10, timeout.Token);
            quick.OnSystemSuspending();
            Assert.True(quick.HasFlightRecorderHistory);
            Assert.Null(quick.RecentFlightRecorderContextForBrain());
            quick.OnSystemResuming();
            await provider.ResumedStarted.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.True(quick.HasFlightRecorderHistory);
            Assert.Null(quick.RecentFlightRecorderContextForBrain());
            quick.OpenFlightRecorderSummaryCommand.Execute(null);
            Assert.Contains("историческое", quick.FlightRecorderSummaryText);
            Assert.Contains("60/60", quick.FlightRecorderSummaryText);
            provider.ResumedComplete.TrySetResult();
            using var resumedTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            while (quick.RecentFlightRecorderContextForBrain() is null) await Task.Delay(10, resumedTimeout.Token);
            quick.OpenFlightRecorderSummaryCommand.Execute(null);
            quick.OpenFlightRecorderSummaryCommand.Execute(null);
            Assert.Contains("120/120", quick.FlightRecorderSummaryText);
            Assert.Contains("свежее", quick.FlightRecorderSummaryText);
            Assert.Null(main.Session);
            Assert.False(quick.HasResult);
            Assert.Equal(0, host.MonitoringAnalyses);
            Assert.Equal(2, provider.Calls);
        }
        finally { quick.Shutdown(); }
    }

}
