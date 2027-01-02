using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.ViewModels;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

/// <summary>Test-only, public so the native WPF fixture can share the exact same
/// synthetic accepted VM route. Never constructs WindowsAppServices or writes OS
/// settings, loads user profiles, calls network, captures game frames or opens paths.</summary>
public sealed class HomeViewportOwnedScenario : IDisposable
{
    private readonly string _directory;
    private readonly ViewModelTests.FakeServices _host;
    private readonly FixtureMonitor _monitor;
    private readonly Func<int> _consents;
    public MainViewModel Main { get; }

    private HomeViewportOwnedScenario(string directory, MainViewModel main,
        ViewModelTests.FakeServices host, FixtureMonitor monitor, Func<int> consents)
    {
        _directory = directory;
        Main = main;
        _host = host;
        _monitor = monitor;
        _consents = consents;
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        private readonly DateTimeOffset _epoch = new(2031, 3, 4, 9, 0, 0, TimeSpan.Zero);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => _epoch.AddTicks(GetTimestamp());
        public Task Delay(TimeSpan by, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Interlocked.Add(ref _ticks, by.Ticks); return Task.CompletedTask; }
    }

    // Same sustained accepted idle-pressure shape as BrainIdleResolutionIntegrationTests.
    // These are synthetic inputs through the real slot runner, not assigned VM receipt/card flags.
    private static MonitoringSample Sample()
    {
        var s = MonitoringSample.Unknown();
        s.InputActivity = IdleInputReading.Idle;
        s.PowerSource = PowerSourceReading.Ac;
        s[MonitoringMetric.CpuPercent] = MetricReading.Valid(60);
        s[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(80);
        s[MonitoringMetric.MemoryAvailableMiB] = MetricReading.Valid(736);
        s[MonitoringMetric.CommitUsedPercent] = MetricReading.Valid(95);
        s[MonitoringMetric.MemoryPagesInputPerSecond] = MetricReading.Valid(24);
        s[MonitoringMetric.DiskQueueLength] = MetricReading.Valid(2);
        s[MonitoringMetric.DiskReadOperationsPerSecond] = MetricReading.Valid(5);
        s[MonitoringMetric.DiskWriteOperationsPerSecond] = MetricReading.Valid(0);
        s[MonitoringMetric.DiskAverageReadLatencyMilliseconds] = MetricReading.Valid(30);
        s[MonitoringMetric.NetworkReceivedBytesPerSecond] = MetricReading.Valid(300);
        s[MonitoringMetric.NetworkSentBytesPerSecond] = MetricReading.Valid(200);
        return s;
    }

    private sealed class FixtureMonitor(Clock clock) : IBrainMonitoringService
    {
        public int BrainCalls { get; private set; }
        public int Windows { get; private set; }
        public Task<MonitoringResult> RunAsync(MonitoringDuration duration,
            IProgress<MonitoringProgress>? progress = null, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The UI fixture must use the actual Brain route, not a legacy or native monitor.");

        public Task<BrainObservationResult> RunBrainAsync(BrainObservationBudget budget,
            IProgress<BrainObservationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            BrainCalls++;
            return new BrainObservationRunner(clock).RunAsync(budget, (p, ct) =>
            {
                Windows++;
                return new MonitoringRunner(clock, clock.Delay).RunAsync(MonitoringDuration.Minutes5,
                    () => Task.FromResult(Sample()), p, ct);
            }, progress, cancellationToken);
        }
    }

    private sealed class CompleteEvents : IReliabilityEvidenceService
    {
        public Task<ReliabilityResult> ReadAsync(DateTimeOffset start, DateTimeOffset end,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new ReliabilityResult(end, start, end,
                Enum.GetValues<ReliabilitySource>().Select(s =>
                    new ReliabilitySourceSummary(s, ReliabilityQueryState.CompleteRetained, [])).ToArray()));
        }
    }

    private sealed class StorageSnapshot(Clock clock, bool critical) : IHardwareBehaviorSnapshotService
    {
        public async Task<HardwareBehaviorSnapshot> ReadAsync(CancellationToken token = default)
        {
            var start = clock.GetUtcNow();
            await clock.Delay(TimeSpan.FromMilliseconds(100), token);
            return new(start, clock.GetUtcNow(),
                HardwareSnapshotCoverage.Available, [new(1, 3200, 4500)],
                HardwareSnapshotCoverage.Partial, [new(1, DiskMediaType.Ssd, HardwareDiskBus.Nvme,
                    critical ? HardwareDiskHealth.Healthy : HardwareDiskHealth.Warning,
                    [critical ? HardwareDiskOperation.FailedMedia : HardwareDiskOperation.Ok],
                    HardwareSnapshotCoverage.Unavailable, null, null, null)],
                HardwareSnapshotCoverage.Unavailable, null, HardwareSnapshotCoverage.Unavailable, null,
                HardwareSnapshotCoverage.Unavailable, null);
        }
    }

    public static async Task<HomeViewportOwnedScenario> CreateAsync(bool? storageCritical = null)
    {
        var directory = Directory.CreateTempSubdirectory("opti-home-viewport-owned-").FullName;
        MainViewModel? main = null;
        try
        {
            var clock = new Clock();
            var monitor = new FixtureMonitor(clock);
            var host = new ViewModelTests.FakeServices(directory, "desktop-rtx", _ => 16)
                { SystemMonitoring = monitor, ReliabilityEvidence = new CompleteEvents(), MonitoringClock = clock };
            if (storageCritical is bool critical) host.HardwareBehaviorSnapshot = new StorageSnapshot(clock, critical);
            host.Settings.CheckForUpdates = false;
            host.Settings.StartupPassiveObservation = false;
            host.AppVersion = "fixture";
            host.Profile.Os.Build = 22621;
            host.Profile.Os.PendingReboot = false;
            host.Profile.Thermals.ThrottleObserved = false;
            host.Profile.Device.IsLaptop = false;
            host.Profile.Device.FormFactorUnverified = false;
            host.Profile.Power.OnAcPower = true;
            host.Profile.Graphics.GameModeEnabled = false;
            host.Profile.Graphics.WindowedOptimizationsEnabled = false;
            host.Profile.Graphics.VrrOptimizationsEnabled = true;
            host.Profile.Displays = [new DisplayInfo { DeviceName = "fixture-display", Width = 1920, Height = 1080,
                CurrentHz = 60, MaxHzAtCurrentResolution = 120, VrrSupported = true }];
            TestProfiles.CaptureSyntheticCurrentDisplays(host.Profile);
            host.Profile.CollectorErrors.Clear();
            host.MonitoringAnalysisFixture = _ =>
            {
                host.Profile.CollectedAt = clock.GetUtcNow();
                var result = SystemAnalyzer.FromProfile(host.Profile);
                result.Timings.AddRange(new[] { "Windows", "Видеокарты и экраны", "Графические настройки Windows" }
                    .Select(name => new CollectorTiming(name, TimeSpan.FromMilliseconds(20), null)));
                return Task.FromResult<AnalysisResult?>(result);
            };
            int consents = 0;
            host.Confirm = (title, _) =>
            {
                consents++;
                Assert.Equal(1, consents);
                Assert.Contains("умную проверку", title, StringComparison.OrdinalIgnoreCase);
                return Task.FromResult(true);
            };
            main = new MainViewModel(host);
            Assert.Equal("Фон: отключён.", main.QuickMonitor.StartupObservationStatus);
            Assert.False(main.QuickMonitor.StartupObservationControlsAvailable);
            var cold = Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
            Assert.Equal("Ускорить", cold.Title);
            Assert.True(main.Home.ExecutePrimaryCommand.CanExecute(cold));
            // Exact command/token rendered by the Home CTA, not a direct state setter.
            await main.Home.ExecutePrimaryCommand.ExecuteAsync(cold);
            // A qualified Brain result may open the real review page. Return
            // via the ordinary Home navigation command, preserving the accepted
            // receipt; this is the populated Home the user will actually revisit.
            Assert.True(main.QuickMonitor.HasResult);
            main.NavigateToCommand.Execute(main.Nav[0]);
            var fixture = new HomeViewportOwnedScenario(directory, main, host, monitor, () => consents);
            fixture.VerifyReadOnlyAndPopulated();
            if (storageCritical is bool expectedCritical)
            {
                var expected = expectedCritical ? Opti.Core.Findings.Severity.Critical : Opti.Core.Findings.Severity.Important;
                var card = Assert.Single(main.QuickMonitor.BrainResolutionCards, c => c.DisplaySeverity == expected);
                Assert.Equal("Проверить накопитель", card.Title);
                Assert.Equal(card, main.QuickMonitor.HomeBriefCards[0]);
                Assert.Contains("Windows:", card.BriefObserved);
            }
            return fixture;
        }
        catch
        {
            main?.QuickMonitor.Shutdown();
            main?.Game.Shutdown();
            Directory.Delete(directory, recursive: true);
            throw;
        }
    }

    public void VerifyReadOnlyAndPopulated()
    {
        Assert.Same(Main.Home, Main.CurrentPage);
        Assert.True(Main.QuickMonitor.HasResult);
        Assert.False(Main.QuickMonitor.IsRunning);
        // The accepted explicit Brain run is not an implicit passive startup.
        Assert.False(Main.QuickMonitor.StartupObservationEnabled);
        Assert.False(Main.QuickMonitor.StartupObservationControlsAvailable);
        Assert.False(Main.QuickMonitor.IsStartupObservationRunning);
        Assert.Null(Main.QuickMonitor.StartupObservationSummary);
        Assert.Equal("Фон: отключён.", Main.QuickMonitor.StartupObservationStatus);
        Assert.NotNull(Main.QuickMonitor.BrainObservation);
        Assert.True(Main.QuickMonitor.BrainObservation!.CompletedWindows > 0);
        Assert.Equal(1, _monitor.BrainCalls);
        Assert.InRange(_monitor.Windows, 1, 12);
        Assert.Equal(1, _consents());
        var cards = Main.QuickMonitor.BrainResolutionCards;
        Assert.InRange(cards.Count, 3, 4);
        Assert.All(cards, c =>
        {
            Assert.False(string.IsNullOrWhiteSpace(c.Title));
            Assert.False(string.IsNullOrWhiteSpace(c.Observed));
            Assert.False(string.IsNullOrWhiteSpace(c.NextTest));
        });
        var primary = Assert.IsType<HomeViewModel.PrimaryActionCard>(Main.Home.PrimaryAction);
        Assert.True(Main.QuickMonitor.HasReviewPlan);
        Assert.Equal("Улучшить ПК", primary.Title);
        Assert.True(Main.Home.ExecutePrimaryCommand.CanExecute(primary));
        Assert.Empty(_host.Journal.GetAll());
        Assert.All(_host.Map.Values, backend => Assert.Empty(backend.Writes));
        Assert.Empty(_host.Opened);
        Assert.False(_host.Restarted);
        Assert.Equal(0, _host.KeepAwakeCalls);
    }

    public void Dispose()
    {
        Main.QuickMonitor.Shutdown();
        Main.Game.Shutdown();
        Directory.Delete(_directory, recursive: true);
    }
}

public sealed class HomeViewportOwnedScenarioTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StorageSeverityViewportUsesActualOwnedBrainRoute(bool critical)
    {
        using var scenario = await HomeViewportOwnedScenario.CreateAsync(critical).WaitAsync(TimeSpan.FromSeconds(15));
        scenario.VerifyReadOnlyAndPopulated();
    }

    [Fact]
    public async Task PopulatedViewportUsesRealAcceptedBrainRouteWithoutWrites()
    {
        using var scenario = await HomeViewportOwnedScenario.CreateAsync().WaitAsync(TimeSpan.FromSeconds(15));
        scenario.VerifyReadOnlyAndPopulated();
    }
}
