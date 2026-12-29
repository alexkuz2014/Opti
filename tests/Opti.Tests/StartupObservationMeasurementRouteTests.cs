using Opti.Core.Fixes;
using Opti.ViewModels;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

/// <summary>Actual manual measurement VM entry, with a controllable passive provider and synthetic runner.</summary>
public sealed class StartupObservationMeasurementRouteTests
{
    private sealed class BlockingObservation : IMonitoringService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Active;
        public int Drained;

        public async Task<MonitoringResult> RunAsync(MonitoringDuration duration,
            IProgress<MonitoringProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Active);
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("The synthetic observation must be cancelled before a measurement.");
            }
            finally
            {
                Interlocked.Decrement(ref Active);
                Interlocked.Increment(ref Drained);
            }
        }
    }

    [Fact]
    public async Task ManualBeforeMeasureWaitsForStartupObservationAndKeepsAnyExplicitOptOut()
    {
        using var root = new TestDirectory();
        var passive = new BlockingObservation();
        MainViewModel? main = null;
        int runs = 0;
        var host = new ViewModelTests.FakeServices(root.Path, "desktop-rtx", _ =>
        {
            Assert.Equal(0, Volatile.Read(ref passive.Active));
            Assert.Equal(1, Volatile.Read(ref passive.Drained));
            if (Interlocked.Increment(ref runs) == 1)
                main!.QuickMonitor.PauseStartupObservationCommand.Execute(null);
            return 8;
        }) { SystemMonitoring = passive };
        main = new MainViewModel(host);
        try
        {
            await main.Home.AnalyzeCommand.ExecuteAsync(null);
            main.Analysis.MeasureBeforeCommand.Execute(null);
            var before = Assert.IsType<MeasureViewModel>(main.CurrentPage);
            main.QuickMonitor.StartStartupObservation();
            await passive.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, Volatile.Read(ref passive.Active));

            await before.StartCommand.ExecuteAsync(null);

            Assert.Equal(2, before.Completed.Count);
            Assert.Equal(2, runs);
            Assert.Equal(1, Volatile.Read(ref passive.Drained));
            Assert.Equal(0, Volatile.Read(ref passive.Active));
            Assert.False(main.QuickMonitor.StartupObservationEnabled);
            Assert.Empty(host.Journal.GetAll());
            Assert.Empty(host.Map[ChangeType.Registry].Writes);
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    private sealed class TestDirectory : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-startup-measure-route-");
        public string Path => _root.FullName;
        public void Dispose() => _root.Delete(recursive: true);
    }
}
