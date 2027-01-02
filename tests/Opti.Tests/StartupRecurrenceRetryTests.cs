using System.Threading.Channels;
using Opti.ViewModels;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

/// <summary>Real passive startup scheduler with a controlled owned provider; no Windows probes.
/// The real cancellable backoff is allowed to elapse, not bypassed or replaced by a test-only loop.</summary>
public sealed class StartupRecurrenceRetryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("opti-startup-retry-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class Clock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddYears(55).AddTicks(GetTimestamp());
        public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
    }
    private sealed class Provider(Clock clock) : IMonitoringService
    {
        internal Channel<TaskCompletionSource<bool>> Started { get; } = Channel.CreateUnbounded<TaskCompletionSource<bool>>();
        internal int Calls, Active, Peak;
        public async Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);var active=Interlocked.Increment(ref Active);Peak=Math.Max(Peak,active);
            try
            {
                var start=clock.GetUtcNow();var ready=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Started.Writer.TryWrite(ready);bool usable=await ready.Task.WaitAsync(cancellationToken);
                clock.Advance(TimeSpan.FromMinutes(5));
                var rows=usable?new[] {new MonitoringMetricSummary(MonitoringMetric.CpuPercent, MonitoringAvailability.Available,60,0,0,0,20,40,60,100)}:[];
                return new(duration,start,clock.GetUtcNow(),TimeSpan.FromMinutes(5),TimeSpan.FromSeconds(5),60,60,0,false,rows);
            }
            finally { Interlocked.Decrement(ref Active); }
        }
        public Task<TaskCompletionSource<bool>> Next()=>Started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
    }
    private static async Task Until(Func<bool> ready)
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while(!ready())await Task.Delay(10,limit.Token);
    }
    private (MainViewModel Main, ViewModelTests.FakeServices Host, Provider Provider) Make()
    {
        var clock=new Clock();var provider=new Provider(clock);
        var host=new ViewModelTests.FakeServices(_dir,"desktop-rtx",_=>16)
        {SystemMonitoring=provider, MonitoringClock=clock, Confirm=(_,_)=>throw new InvalidOperationException("Passive retry is not user permission")};
        return(new MainViewModel(host),host,provider);
    }

    [Fact]
    public async Task UnusableCompleteWindowsStopAfterTwoPacedRetries_ExplicitRestartIsFresh()
    {
        var(main,host,provider)=Make();var q=main.QuickMonitor;
        try
        {
            q.StartStartupObservation();(await provider.Next()).SetResult(false);
            await Until(()=>q.StartupObservationStatus.Contains("повтор 1/2"));Assert.Equal(1,provider.Calls);
            Assert.Null(q.StartupObservationSummary);Assert.Null(q.RecentFlightRecorderRecurrenceForBrain());
            var second=await provider.Next();second.SetResult(false);
            await Until(()=>q.StartupObservationStatus.Contains("повтор 2/2"));Assert.Equal(2,provider.Calls);
            var third=await provider.Next();third.SetResult(false);
            await Until(()=>q.StartupObservationStatus.Contains("Фон остановлен: нет пригодных показаний"));
            Assert.Equal(3,provider.Calls);Assert.Equal(1,provider.Peak);Assert.False(q.IsStartupObservationRunning);
            Assert.Null(q.StartupObservationSummary);Assert.False(q.HasFlightRecorderHistory);
            // No fourth acquisition, power notification or duplicate Start may resurrect the stopped generation.
            q.StartStartupObservation();q.OnSystemSuspending();q.OnSystemResuming();
            await Task.Delay(TimeSpan.FromMilliseconds(150));Assert.Equal(3,provider.Calls);
            q.PauseStartupObservationCommand.Execute(null);q.ResumeStartupObservationCommand.Execute(null);
            (await provider.Next()).SetResult(false);
            await Until(()=>q.StartupObservationStatus.Contains("повтор 1/2"));Assert.Equal(4,provider.Calls);
            Assert.Null(main.Session);Assert.False(q.HasResult);Assert.Empty(host.Journal.GetAll());
        }
        finally {q.Shutdown();}
    }

    [Fact]
    public async Task AcceptedWindowResetsRetryBudgetAndOptOutCancelsBackoff()
    {
        var(main,host,provider)=Make();var q=main.QuickMonitor;
        try
        {
            q.StartStartupObservation();(await provider.Next()).SetResult(false);
            await Until(()=>q.StartupObservationStatus.Contains("повтор 1/2"));
            (await provider.Next()).SetResult(true);
            await Until(()=>q.StartupObservationSummary is not null);
            Assert.Contains("ЦП 40%",q.StartupObservationSummary);Assert.True(q.HasFlightRecorderHistory);
            (await provider.Next()).SetResult(false);
            await Until(()=>q.StartupObservationStatus.Contains("повтор 1/2")); // success reset
            Assert.Null(q.StartupObservationSummary);Assert.True(q.HasFlightRecorderHistory);
            var nextGeneration=typeof(QuickMonitorViewModel).GetField("_startupTask",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(q);
            q.PauseStartupObservationCommand.Execute(null);
            await Assert.IsAssignableFrom<Task>(nextGeneration).WaitAsync(TimeSpan.FromSeconds(4));
            Assert.False(q.StartupObservationEnabled);Assert.Equal(3,provider.Calls);Assert.Equal(1,provider.Peak);
            Assert.Equal("Фон: пауза.",q.StartupObservationStatus);Assert.Null(main.Session);Assert.Empty(host.Journal.GetAll());
        }
        finally {q.Shutdown();}
    }
}
