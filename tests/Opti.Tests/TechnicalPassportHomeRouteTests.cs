using System.Net;
using System.Text;
using System.Xml.Linq;
using Opti.Analysis;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.ViewModels;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

/// <summary>Actual existing Home Brain and OpenHtml commands with owned synthetic
/// providers. No browser launch, OS reads, network, real hardware or settings writes.</summary>
public sealed class TechnicalPassportHomeRouteTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("opti-passport-route-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private sealed class Clock : TimeProvider
    {
        private long ticks;
        private readonly DateTimeOffset epoch = DateTimeOffset.UtcNow.AddMinutes(-5);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public override DateTimeOffset GetUtcNow() => epoch.AddTicks(GetTimestamp());
        public Task Delay(TimeSpan by, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Interlocked.Add(ref ticks, by.Ticks); return Task.CompletedTask; }
    }

    private sealed class Monitor(Clock clock) : IMonitoringService
    {
        public int Calls;
        public async Task<MonitoringResult> RunAsync(MonitoringDuration duration,
            IProgress<MonitoringProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            Assert.Equal(MonitoringDuration.Minutes5, duration);
            var result = await new MonitoringRunner(clock, clock.Delay).RunAsync(duration, () =>
            {
                var sample = MonitoringSample.Unknown();
                sample.PowerSource = PowerSourceReading.Ac;
                sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(45);
                sample[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(60);
                sample[MonitoringMetric.MemoryAvailableMiB] = MetricReading.Valid(8192);
                sample[MonitoringMetric.CommitUsedPercent] = MetricReading.Valid(55);
                sample[MonitoringMetric.MemoryPagesInputPerSecond] = MetricReading.Valid(0);
                return Task.FromResult(sample);
            }, progress, cancellationToken);
            // Legacy source has no minute trend receipt; absence is not a fabricated invalid receipt.
            return result with { CongestionRadar = null };
        }
    }

    private sealed class Events : IReliabilityEvidenceService
    {
        public Task<ReliabilityResult> ReadAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new ReliabilityResult(end, start, end, Enum.GetValues<ReliabilitySource>()
                .Select(s => new ReliabilitySourceSummary(s, ReliabilityQueryState.CompleteRetained, [])).ToArray()));
        }
    }

    private (MainViewModel Main, ViewModelTests.FakeServices Host, Clock Clock, Monitor Monitor,
        Func<AnalysisResult?> Accepted, Func<int> ConsentCount) Make(bool successfulTimings = true)
    {
        var clock = new Clock(); var monitor = new Monitor(clock);
        var host = new ViewModelTests.FakeServices(_root, "desktop-rtx", _ => 16)
        { SystemMonitoring = monitor, MonitoringClock = clock, ReliabilityEvidence = new Events() };
        AnalysisResult? accepted = null; int consents = 0;
        host.MonitoringAnalysisFixture = _ =>
        {
            var profile = TechnicalPassportPrivacyRegressionTests.GoodProfile(clock.GetUtcNow());
            accepted = TechnicalPassportPrivacyRegressionTests.Receipt(profile, successfulTimings);
            return Task.FromResult<AnalysisResult?>(accepted);
        };
        host.Confirm = (title, _) =>
        {
            consents++;
            Assert.Contains("умную проверку", title, StringComparison.OrdinalIgnoreCase);
            return Task.FromResult(true);
        };
        return (new MainViewModel(host), host, clock, monitor, () => accepted, () => consents);
    }

    private static async Task Complete(MainViewModel main, ViewModelTests.FakeServices host)
    {
        Assert.Same(main.Home, main.CurrentPage);
        Assert.True(main.QuickMonitor.StartBrainCommand.CanExecute(null));
        await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.False(main.QuickMonitor.IsRunning);
        Assert.True(main.QuickMonitor.HasResult);
        Assert.Same(main.Home, main.CurrentPage);
        Assert.Empty(host.Journal.GetAll());
        Assert.False(host.Restarted);
        Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
    }

    private static async Task<string> Export(MainViewModel main, ViewModelTests.FakeServices host)
    {
        int prior = host.Opened.Count;
        Assert.True(main.QuickMonitor.OpenHtmlCommand.CanExecute(null));
        await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(prior + 1, host.Opened.Count);
        string path = host.Opened[^1];
        Assert.True(MonitoringHtmlFile.CanRequestOpen(host.ReportsDir, path));
        Assert.True(File.Exists(path));
        var html = File.ReadAllText(path);
        Assert.InRange(Encoding.UTF8.GetByteCount(html), 1, 120 * 1024);
        TechnicalPassportPrivacyRegressionTests.AssertNoPrivateOrActiveContent(html);
        Assert.Empty(host.Journal.GetAll());
        Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
        return html;
    }

    private const string ConnectivityHeading = "Состояние Интернета по данным Windows (NCSI)";
    private const string ConnectivityCard = "Статус Интернета в Windows";

    private static AnalysisResult ConnectivityReceipt(DateTimeOffset now, string variant)
    {
        var profile = TechnicalPassportPrivacyRegressionTests.GoodProfile(now);
        var row = new NetAdapterInfo { IsUp = true, Kind = NetAdapterKind.Ethernet,
            WindowsIpv4Connectivity = WindowsConnectivityLevel.LocalNetwork,
            WindowsIpv6Connectivity = WindowsConnectivityLevel.NoTraffic };
        profile.Network = [row]; // Dedicated monitoring source emits anonymous rows; no raw identity retained.
        profile.NetSettings.WindowsConnectivityStatus = variant switch
        {
            "missing-status" => null,
            "unavailable-status" => WindowsConnectivitySnapshotStatus.Unavailable,
            _ => WindowsConnectivitySnapshotStatus.InventoryCaptured,
        };
        if (variant == "unknown-family") row.WindowsIpv6Connectivity = null;
        if (variant == "internet") row.WindowsIpv6Connectivity = WindowsConnectivityLevel.Internet;
        if (variant == "unknown-adapter") profile.Network.Add(new() { IsUp = true, Kind = NetAdapterKind.Other });
        if (variant == "invalid-enum") row.WindowsIpv6Connectivity = (WindowsConnectivityLevel)999;
        if (variant == "identity-leak") row.InterfaceGuid = TechnicalPassportPrivacyRegressionTests.PrivateGuid;
        if (variant == "duplicate-row") profile.Network.Add(row);
        var analysis = TechnicalPassportPrivacyRegressionTests.Receipt(profile);
        if (variant != "ambiguous-source") analysis.Timings.RemoveAll(t => t.Name == "Сеть");
        if (variant != "missing-source") analysis.Timings.Add(new("Состояние сети Windows", TimeSpan.FromMilliseconds(10),
            variant == "source-error" ? "unavailable" : null));
        return analysis;
    }

    [Theory]
    [InlineData("known-no-internet", true, true)]
    [InlineData("unknown-family", false, true)]
    [InlineData("internet", false, true)]
    [InlineData("unknown-adapter", false, true)]
    [InlineData("invalid-enum", false, true)]
    [InlineData("identity-leak", false, false)]
    [InlineData("duplicate-row", false, false)]
    [InlineData("source-error", false, false)]
    [InlineData("ambiguous-source", false, false)]
    [InlineData("missing-source", false, false)]
    [InlineData("missing-status", false, false)]
    [InlineData("unavailable-status", false, false)]
    public async Task ActualHomeWindowsConnectivityAdviceRequiresCompleteExactAcceptedStatus(string variant, bool advice, bool inventory)
    {
        var (main, host, clock, monitor, _, consents) = Make();
        host.MonitoringAnalysisFixture = _ => Task.FromResult<AnalysisResult?>(ConnectivityReceipt(clock.GetUtcNow(), variant));
        try
        {
            await Complete(main, host);
            var cards = main.QuickMonitor.BrainResolutionCards.Where(c => c.Title == ConnectivityCard).ToArray();
            if (advice)
            {
                var card = Assert.Single(cards);
                Assert.Contains("Это состояние Windows, а не измерение", card.Observed);
                Assert.Contains("Параметры → Сеть и Интернет", card.NextTest);
                Assert.Contains("Не прерывайте", card.NextTest);
                Assert.Contains("Нет доказательства проблемы провайдера", card.Tradeoff);
                Assert.Null(card.DisplaySeverity);
                Assert.Contains(main.QuickMonitor.HomeBriefCards, c => c.Title == ConnectivityCard);
            }
            else Assert.Empty(cards);
            string html = WebUtility.HtmlDecode(await Export(main, host));
            Assert.Equal(inventory, html.Contains(ConnectivityHeading, StringComparison.Ordinal));
            Assert.Equal(!inventory, html.Contains("Состояние Интернета по данным Windows: нет подтверждённых данных.", StringComparison.Ordinal));
            if (inventory)
            {
                Assert.Contains("IPv4", html); Assert.Contains("IPv6", html);
                Assert.Contains("не проверка доступности Интернета", html);
                Assert.Contains("Для этой классификации Opti не отправлял пробный трафик", html);
            }
            if (variant is "unknown-family" or "invalid-enum")
                Assert.Contains("<td>IPv6</td><td>0</td><td>0</td><td>0</td><td>0</td><td>0</td><td>1</td>", html);
            if (variant == "internet")
                Assert.Contains("<td>IPv6</td><td>0</td><td>0</td><td>0</td><td>0</td><td>1</td><td>0</td>", html);
            Assert.Equal(advice, html.Contains("В принятом снимке Windows не сообщила статус Internet", StringComparison.Ordinal));
            Assert.Equal(1, monitor.Calls); Assert.Equal(1, host.MonitoringAnalyses); Assert.Equal(1, consents());
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public async Task AcceptedWindowsConnectivitySnapshotDoesNotReadChangedProfileOrResurrectAfterOwnerLoss()
    {
        var (main, host, clock, monitor, _, _) = Make();
        AnalysisResult? accepted = null;
        host.MonitoringAnalysisFixture = _ => Task.FromResult<AnalysisResult?>(accepted = ConnectivityReceipt(clock.GetUtcNow(), "known-no-internet"));
        try
        {
            await Complete(main, host);
            var owner = Assert.IsType<TuneSession>(main.Session);
            var initial = Assert.Single(main.QuickMonitor.BrainResolutionCards.Where(c => c.Title == ConnectivityCard));
            string first = await Export(main, host);
            Assert.Contains(ConnectivityHeading, first);
            Assert.NotNull(accepted);
            accepted.Profile.Network[0].WindowsIpv4Connectivity = WindowsConnectivityLevel.Internet;
            accepted.Profile.Network[0].Name = TechnicalPassportPrivacyRegressionTests.Marker;
            Assert.Equal(initial, Assert.Single(main.QuickMonitor.BrainResolutionCards.Where(c => c.Title == ConnectivityCard)));
            Assert.Contains(ConnectivityHeading, await Export(main, host)); // Detached exact snapshot, not mutable profile.
            main.Session = null;
            Assert.DoesNotContain(main.QuickMonitor.BrainResolutionCards, c => c.Title == ConnectivityCard);
            Assert.DoesNotContain(ConnectivityHeading, await Export(main, host));
            main.Session = owner;
            Assert.DoesNotContain(main.QuickMonitor.BrainResolutionCards, c => c.Title == ConnectivityCard);
            Assert.DoesNotContain(ConnectivityHeading, await Export(main, host));
            Assert.Equal(1, monitor.Calls); Assert.Equal(1, host.MonitoringAnalyses);
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public void FullInventoryRequiresUniquePhysicalIdentityButDoesNotRenderIt()
    {
        var profile = TechnicalPassportPrivacyRegressionTests.GoodProfile(DateTimeOffset.UtcNow);
        var row = profile.Network[0];
        profile.NetSettings.WindowsConnectivityStatus = WindowsConnectivitySnapshotStatus.InventoryCaptured;
        row.WindowsIpv4Connectivity = WindowsConnectivityLevel.Subnet;
        row.WindowsIpv6Connectivity = WindowsConnectivityLevel.Disconnected;
        var analysis = TechnicalPassportPrivacyRegressionTests.Receipt(profile);
        var inventory = Assert.IsType<TechnicalPassportInventory>(TechnicalPassportInventory.Capture(analysis));
        Assert.NotNull(inventory.ConnectivityPracticalCard());
        TechnicalPassportPrivacyRegressionTests.AssertNoPrivateOrActiveContent(TechnicalPassportPrivacyRegressionTests.Fragment(inventory));
        profile.Network.Add(new() { IsUp = true, InterfaceGuid = row.InterfaceGuid, WindowsIpv4Connectivity = WindowsConnectivityLevel.Subnet,
            WindowsIpv6Connectivity = WindowsConnectivityLevel.Disconnected });
        var conflicted = Assert.IsType<TechnicalPassportInventory>(TechnicalPassportInventory.Capture(analysis));
        Assert.Null(conflicted.ConnectivityPracticalCard());
        Assert.Contains("<td>IPv4</td><td>0</td><td>0</td><td>0</td><td>0</td><td>0</td><td>2</td>", TechnicalPassportPrivacyRegressionTests.Fragment(conflicted));
    }

    [Fact]
    public async Task ActualHomeBrainExportsOnlyAcceptedImmutableInventoryWithoutExtraReads()
    {
        var (main, host, _, monitor, accepted, consents) = Make();
        try
        {
            Assert.False(Directory.Exists(host.ReportsDir));
            await Complete(main, host);
            Assert.Equal(1, monitor.Calls); Assert.Equal(1, host.MonitoringAnalyses); Assert.Equal(1, consents());
            var analysis = Assert.IsType<AnalysisResult>(accepted());
            var owner = Assert.IsType<TuneSession>(main.Session);
            Assert.Same(analysis.Profile, owner.Profile);
            var inventory = Assert.IsType<TechnicalPassportInventory>(TechnicalPassportInventory.Capture(analysis));
            string exactFragment = TechnicalPassportPrivacyRegressionTests.Fragment(inventory);
            Assert.Contains("7800X3D", exactFragment);
            string first = await Export(main, host);
            Assert.Contains(exactFragment, first);
            Assert.Contains("<td>NVIDIA GeForce RTX 4070 TI</td><td>NVIDIA</td><td>31.0.15.4572</td><td>12288</td>", first);
            // Mutable DTO edit must not cause unreviewed content to enter the prior receipt.
            analysis.Profile.Cpu.Name = TechnicalPassportPrivacyRegressionTests.Marker;
            analysis.Profile.Cpu.Cores = 1;
            var html = await Export(main, host);
            // Depending on exact bound-input checking, either original detached facts remain
            // or inventory is explicitly unavailable. Never regenerate from changed profile.
            var unavailable = TechnicalPassportPrivacyRegressionTests.Fragment(null);
            Assert.True(html.Contains(exactFragment, StringComparison.Ordinal) || html.Contains(unavailable, StringComparison.Ordinal));
            Assert.DoesNotContain(owner.Id, html, StringComparison.Ordinal);
            Assert.Equal(1, monitor.Calls); Assert.Equal(1, host.MonitoringAnalyses); Assert.Equal(1, consents());
            Assert.Equal(2, Directory.GetFiles(Path.Combine(host.ReportsDir, "monitoring"), "*.html").Length);
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("source")]
    [InlineData("profile")]
    public async Task DriftObservedThenRestoredCannotMintOrResurrectHardwareInventory(string drift)
    {
        var (main, host, clock, monitor, accepted, _) = Make();
        try
        {
            await Complete(main, host);
            var analysis = Assert.IsType<AnalysisResult>(accepted());
            var owner = Assert.IsType<TuneSession>(main.Session);
            var inventory = Assert.IsType<TechnicalPassportInventory>(TechnicalPassportInventory.Capture(analysis));
            var expected = TechnicalPassportPrivacyRegressionTests.Fragment(inventory);
            Assert.Contains(expected, await Export(main, host));
            var oldProfile = owner.Profile;
            switch (drift)
            {
                case "owner":
                    // Same ID/timestamp is deliberately insufficient: object owner differs.
                    main.Session = new TuneSession { Id = owner.Id, CreatedAt = owner.CreatedAt, Profile = oldProfile };
                    break;
                case "source":
                    host.SystemMonitoring = new Monitor(clock);
                    break;
                case "profile":
                    owner.Profile = new SystemProfile { Label = TechnicalPassportPrivacyRegressionTests.Marker,
                        Cpu = new() { Name = "Intel Core i9-14900K", Vendor = CpuVendor.Intel, Cores = 24 } };
                    break;
            }
            string unknown = TechnicalPassportPrivacyRegressionTests.Fragment(null);
            var drifted = await Export(main, host);
            Assert.Contains(unknown, drifted);
            Assert.DoesNotContain(expected, drifted);
            Assert.DoesNotContain("14900K", drifted);
            main.Session = owner; host.SystemMonitoring = monitor; owner.Profile = oldProfile;
            var restored = await Export(main, host);
            Assert.Contains(unknown, restored);
            Assert.DoesNotContain(expected, restored);
            Assert.Equal(1, monitor.Calls); Assert.Equal(1, host.MonitoringAnalyses);
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public async Task NewRunWithoutSuccessfulCollectorReceiptsDoesNotReusePreviousHardware()
    {
        var (main, host, clock, monitor, accepted, _) = Make();
        try
        {
            await Complete(main, host);
            var inventory = Assert.IsType<TechnicalPassportInventory>(TechnicalPassportInventory.Capture(accepted()));
            var expected = TechnicalPassportPrivacyRegressionTests.Fragment(inventory);
            Assert.Contains(expected, await Export(main, host));
            host.MonitoringAnalysisFixture = _ => Task.FromResult<AnalysisResult?>(
                SystemAnalyzer.FromProfile(TechnicalPassportPrivacyRegressionTests.GoodProfile(clock.GetUtcNow())));
            await Complete(main, host);
            string html = await Export(main, host);
            Assert.Contains(TechnicalPassportPrivacyRegressionTests.Fragment(null), html);
            Assert.DoesNotContain(expected, html);
            Assert.Equal(2, monitor.Calls); Assert.Equal(2, host.MonitoringAnalyses);
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public async Task HistoricalObservationWithoutAcceptedAnalysisStillHasSingleHtmlAndUnavailableInventory()
    {
        var (main, host, _, monitor, _, _) = Make();
        try
        {
            host.MonitoringAnalysisFixture = _ => Task.FromResult<AnalysisResult?>(null);
            await Complete(main, host);
            Assert.Null(main.Session);
            string html = await Export(main, host);
            Assert.Contains(TechnicalPassportPrivacyRegressionTests.Fragment(null), html);
            Assert.DoesNotContain("7800X3D", html);
            Assert.Equal(1, monitor.Calls); Assert.Equal(1, host.MonitoringAnalyses);
            Assert.Single(Directory.GetFiles(Path.Combine(host.ReportsDir, "monitoring"), "*.html"));
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public async Task DisplayedPrimaryReviewAndExplicitApplyAppearAsNamedReceiptInSameHtml()
    {
        var (main, host, clock, monitor, _, consents) = Make();
        string target = Opti.Fixes.Backends.Targets.Reg(@"HKCU\Software\Microsoft\GameBar", "AutoGameModeEnabled");
        host.Map[ChangeType.Registry].Seed(target, StateValue.DWord(0));
        host.MonitoringAnalysisFixture = _ =>
        {
            var profile = TechnicalPassportPrivacyRegressionTests.GoodProfile(clock.GetUtcNow());
            profile.CollectorErrors.Clear();
            profile.Os.Build = 22621;
            profile.Os.PendingReboot = false;
            profile.Device.IsLaptop = false;
            profile.Device.FormFactorUnverified = false;
            profile.Thermals.ThrottleObserved = false;
            profile.Graphics.GameModeEnabled = host.Map[ChangeType.Registry].Read(target) == StateValue.DWord(1);
            profile.Graphics.WindowedOptimizationsEnabled = true;
            profile.Graphics.VrrOptimizationsEnabled = true;
            return Task.FromResult<AnalysisResult?>(TechnicalPassportPrivacyRegressionTests.Receipt(profile));
        };
        try
        {
            await Complete(main, host);
            Assert.True(main.QuickMonitor.HasReviewPlan);
            var card = Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
            Assert.Equal("Улучшить ПК", card.Title);
            Assert.True(main.Home.ExecutePrimaryCommand.CanExecute(card));
            await main.Home.ExecutePrimaryCommand.ExecuteAsync(card).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Same(main.Strategy, main.CurrentPage);
            Assert.Equal(new[] { FixIds.GameModeOn }, main.Strategy.SelectedFixes().Select(f => f.Id));
            Assert.Empty(host.Journal.GetAll());
            int approvals = 0;
            host.Confirm = (_, text) =>
            {
                approvals++;
                Assert.Contains("выключен", text, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("включён", text, StringComparison.OrdinalIgnoreCase);
                Assert.Empty(host.Journal.GetAll());
                return Task.FromResult(true);
            };
            await main.Strategy.ApplyCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(1, approvals);
            Assert.IsType<ApplyViewModel>(main.CurrentPage);
            Assert.Single(host.Journal.GetAll());
            Assert.Equal(1, consents());
            main.Navigate(main.Home);
            Assert.True(main.QuickMonitor.OpenHtmlCommand.CanExecute(null));
            await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15));
            string path = Assert.Single(host.Opened);
            Assert.True(MonitoringHtmlFile.CanRequestOpen(host.ReportsDir, path));
            string html = File.ReadAllText(path);
            Assert.InRange(Encoding.UTF8.GetByteCount(html), 1, 120 * 1024);
            TechnicalPassportPrivacyRegressionTests.AssertNoPrivateOrActiveContent(html);
            string decoded = WebUtility.HtmlDecode(html);
            Assert.Contains("Действия по названиям на момент применения", decoded);
            Assert.Contains("Игровой режим Windows", decoded);
            Assert.Contains("Подтверждено при применении", decoded);
            Assert.DoesNotContain("AutoGameModeEnabled", decoded);
            Assert.DoesNotContain(target, decoded);
            Assert.Contains("7800X3D", decoded);
            Assert.Equal(1, monitor.Calls);
            Assert.Single(host.Journal.GetAll());
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public async Task BrainWithoutReviewCandidatesPrimaryStartsOnlySeparateReadOnlyAnalysis()
    {
        var (main, host, _, monitor, _, consents) = Make();
        host.Settings.ExcludedFixIds = host.Workflow.Catalog.Select(f=>f.Id).ToList();
        try
        {
            var cold = Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
            Assert.Equal("Ускорить",cold.Title);
            await main.Home.ExecutePrimaryCommand.ExecuteAsync(cold).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Same(main.Home,main.CurrentPage); // no candidates: do not automatically navigate
            Assert.True(main.QuickMonitor.HasResult);
            Assert.False(main.QuickMonitor.HasReviewPlan);
            Assert.False(main.QuickMonitor.ReviewPlanCommand.CanExecute(null));
            var monitoringOwner = Assert.IsType<TuneSession>(main.Session);
            Assert.True(monitoringOwner.MonitoringReviewOnly);
            string monitoringFile = host.Workflow.Store.PathOf(monitoringOwner.Id);
            byte[] original = File.ReadAllBytes(monitoringFile);
            var next = Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
            Assert.Equal("Проверить настройки",next.Title);
            Assert.True(main.Home.ExecutePrimaryCommand.CanExecute(next));
            await main.Home.ExecutePrimaryCommand.ExecuteAsync(next).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Same(main.Analysis,main.CurrentPage);
            var ordinaryOwner = Assert.IsType<TuneSession>(main.Session);
            Assert.NotSame(monitoringOwner,ordinaryOwner);
            Assert.False(ordinaryOwner.MonitoringReviewOnly);
            Assert.False(main.Analysis.CanAutoFix);
            Assert.Equal(original,File.ReadAllBytes(monitoringFile));
            Assert.Equal(2,Directory.GetFiles(Path.Combine(host.DataDir,"sessions"),"*.json").Length);
            Assert.Equal(1,monitor.Calls);
            Assert.Equal(1,host.MonitoringAnalyses);
            Assert.Equal(1,consents());
#if DEV
            Assert.Equal(1,host.DevStandaloneAnalyses);
#endif
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values,backend=>Assert.Empty(backend.Writes));
            Assert.Empty(ordinaryOwner.SelectedFixIds);
            Assert.Empty(ordinaryOwner.AppliedFixIds);
            Assert.Empty(ordinaryOwner.Before);
            Assert.Empty(ordinaryOwner.After);
            Assert.False(host.Restarted);
            Assert.Empty(host.Opened);
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public void HomeHasOneExistingHtmlCommandEntryNotSeparateHardwareExport()
    {
        var path = "src/Opti.App/Views/HomeView.xaml";
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, path);
            if (!File.Exists(candidate)) continue;
            var xaml = XElement.Load(candidate);
            Assert.Single(xaml.Descendants(), e => (string?)e.Attribute("Command") == "{Binding Main.QuickMonitor.OpenHtmlCommand}");
            return;
        }
        throw new FileNotFoundException(path);
    }
}
