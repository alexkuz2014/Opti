using Opti.ViewModels;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

/// <summary>Portable postmortem of the standalone WPF fixture's synthetic window.
/// The real Brain VM and validation are unchanged; no Windows/physical input/provider.</summary>
public sealed class UiRouteObservationClockPostmortemTests
{
    private sealed class BackdatedMonitor(UiRouteFixtureClock clock) : IMonitoringService
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);
        internal DateTimeOffset CapturedStart { get; private set; }
        internal MonitoringResult? Receipt { get; private set; }

        public async Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            Assert.Equal(MonitoringDuration.Minutes5, duration);
            CapturedStart = clock.GetUtcNow();
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);

            // Model the exact failed hosted fixture deterministically: a gate
            // releases after seconds but labels the data as a backdated five-minute
            // window. Use precisely the corrected fixture's metric construction.
            clock.Advance(TimeSpan.FromSeconds(1));
            var end = clock.GetUtcNow();
            Receipt = UiRouteFixtureMonitor.BuildReceipt(duration, end.AddMinutes(-(int)duration), end);
            return Receipt;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualBrainVmRejectsBackdatedShortFixtureButPublishesCoherentFakeWindow(bool coherent)
    {
        var dir = Directory.CreateTempSubdirectory("opti-route-clock-postmortem-").FullName;
        try
        {
            var clock = new UiRouteFixtureClock(new(2031, 5, 6, 9, 0, 0, TimeSpan.Zero));
            var corrected = coherent ? new UiRouteFixtureMonitor(clock) : null;
            var backdated = coherent ? null : new BackdatedMonitor(clock);
            IMonitoringService service = (IMonitoringService?)corrected ?? backdated!;
            var entered = corrected?.Entered ?? backdated!.Entered;
            var release = corrected?.Release ?? backdated!.Release;
            int Calls() => corrected?.Calls ?? backdated!.Calls;
            var host = new ViewModelTests.FakeServices(dir, "desktop-rtx", _ => 16)
            {
                SystemMonitoring = service,
                MonitoringClock = clock,
                ReturnMonitoringAnalysis = false
            };
            int confirmations = 0;
            host.Confirm = (title, _) =>
            {
                Assert.Equal("Начать умную проверку Opti?", title);
                return Task.FromResult(++confirmations == 2);
            };
            var main = new MainViewModel(host);
            var vm = main.QuickMonitor;
            // Direct VM command test, not a claim of physical/native WPF input.
            await vm.StartBrainCommand.ExecuteAsync(null);
            Assert.Equal(1, confirmations);
            Assert.Equal(0, Calls());
            Assert.False(vm.IsRunning);
            Assert.True(vm.StartBrainCommand.CanExecute(null));

            var command = vm.StartBrainCommand.ExecuteAsync(null);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, confirmations);
            Assert.Equal(1, Calls());
            Assert.True(vm.IsRunning);
            Assert.True(vm.StopCommand.CanExecute(null));
            Assert.False(vm.CanStart);
            release.TrySetResult();
            await command.WaitAsync(TimeSpan.FromSeconds(5));

            var receipt = Assert.IsType<MonitoringResult>(corrected?.Receipt ?? backdated?.Receipt);
            var capturedStart = corrected?.CapturedStart ?? backdated!.CapturedStart;
            var details = DiagnosticDecisionEngine.ValidatedDetails(receipt, null, clock.GetUtcNow());
            // Both the old and corrected receipts are internally self-consistent.
            // Old provenance fails the Brain runner's independently observed clock.
            Assert.True(details.LedgerValid);
            Assert.True(details.ClockAligned);
            Assert.Equal(TimeSpan.FromMinutes(5), receipt.Elapsed);
            Assert.Equal(60, receipt.AttemptedSamples);
            var actual = Assert.IsType<BrainObservationResult>(vm.BrainObservation);
            Assert.False(vm.IsRunning);
            Assert.False(vm.HasReviewPlan);
            Assert.Null(main.Session);
            Assert.Empty(host.Workflow.Store.All());

            if (coherent)
            {
                Assert.Equal(capturedStart, receipt.StartedUtc);
                Assert.Equal(TimeSpan.FromMinutes(5), actual.Elapsed);
                Assert.Equal(1, actual.CompletedWindows);
                Assert.Equal(BrainObservationReason.RadarUnavailable, actual.Reason);
                Assert.Same(receipt, actual.LastWindow);
                Assert.True(vm.HasResult);
                Assert.Contains("время кадров игры не записано", vm.ResultText);
                Assert.True(vm.OpenHtmlCommand.CanExecute(null));
                await vm.OpenHtmlCommand.ExecuteAsync(null);
                Assert.True(File.Exists(Assert.Single(host.Opened)));
            }
            else
            {
                Assert.True(receipt.StartedUtc < capturedStart);
                Assert.Equal(TimeSpan.FromSeconds(1), actual.Elapsed);
                Assert.Equal(0, actual.CompletedWindows);
                Assert.Equal(BrainObservationReason.InvalidWindow, actual.Reason);
                Assert.Null(actual.LastWindow);
                Assert.False(vm.HasResult);
                Assert.Null(vm.ResultText);
                Assert.Contains("Время или качество окна не подтверждено", vm.StatusText);
                Assert.False(vm.OpenHtmlCommand.CanExecute(null));
                Assert.Empty(host.Opened);
            }
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
            Assert.False(host.Restarted);
            Assert.Equal(1, Calls());
            vm.Shutdown();
        }
        finally { Directory.Delete(dir, true); }
    }
}
