using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class AdaptiveSettingRecheckRouteTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("opti-adaptive-recheck-").FullName;
    public void Dispose() => Directory.Delete(_root, true);
    private const string DisplayName = "PRIVATE-FIXTURE-DISPLAY";
    private static readonly string DisplayTarget = Targets.DisplayRefresh(DisplayName);
    private const string OneGameExe = @"D:\Games\PRIVATE-FIXTURE-GAME\Game.exe";
    private static readonly string GpuTarget = Targets.Reg(GpuPreferenceDgpuFix.Key, OneGameExe);
    private const string ConfiguredGameExe = @"D:\Games\AlreadyConfigured\Other.exe";
    private const string ConfiguredGameHelper = @"D:\Games\AlreadyConfigured\Bin\Render.exe";
    private static readonly string ConfiguredGameTarget = Targets.Reg(GpuPreferenceDgpuFix.Key, ConfiguredGameExe);
    private static readonly string ConfiguredGameHelperTarget = Targets.Reg(GpuPreferenceDgpuFix.Key, ConfiguredGameHelper);
    private static readonly string OtherGpuTarget = Targets.Reg(GpuPreferenceDgpuFix.Key, @"C:\Apps\Chrome\chrome.exe");
    private static readonly string GameModeTarget = Targets.Reg(@"HKCU\Software\Microsoft\GameBar", "AutoGameModeEnabled");

    private sealed class SyntheticMonitor : IMonitoringService
    {
        public Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            int slots = (int)duration * 12;
            var end = DateTimeOffset.UtcNow;
            return Task.FromResult(new MonitoringResult(duration, end.AddMinutes(-(int)duration), end, TimeSpan.FromMinutes((int)duration),
                TimeSpan.FromSeconds(5), slots, slots, 0, false, Enum.GetValues<MonitoringMetric>().Select(m =>
                {
                    if (m == MonitoringMetric.GpuUtilizationPercent)
                        return new MonitoringMetricSummary(m, MonitoringAvailability.Unavailable, 0, slots, 0, 0, null,null,null,0);
                    var value = m switch { MonitoringMetric.CpuPercent => 48, MonitoringMetric.MemoryUsedPercent => 63,
                        MonitoringMetric.CommitUsedPercent => 54, _ => 0 };
                    return new(m, MonitoringAvailability.Available, slots, 0, 0, 0, value, value, value, 100);
                }).ToArray()));
        }
    }

    private sealed class SyntheticReliability : IReliabilityEvidenceService
    {
        public Task<ReliabilityResult> ReadAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ReliabilityResult(end, start, end, Enum.GetValues<ReliabilitySource>()
                .Select(s => new ReliabilitySourceSummary(s, ReliabilityQueryState.CompleteRetained, [])).ToArray()));
    }

    private static AnalysisResult Analyze(SystemProfile profile)
    {
        var a = SystemAnalyzer.FromProfile(profile);
        a.Timings.AddRange(new[] { "Windows", "Видеокарты и экраны", "Графические настройки Windows", "Игры" }
            .Select(name => new CollectorTiming(name, TimeSpan.FromMilliseconds(20), null)));
        return a;
    }

    private static SystemProfile FreshRead(ViewModelTests.FakeServices host, bool gpuCandidate = false, bool configuredOthers = false)
    {
        var mode = host.Map[ChangeType.Registry].Read(GameModeTarget);
        var display = host.Map[ChangeType.Display].Read(DisplayTarget);
        var profile = new SystemProfile
        {
            Label = "PRIVATE-FIXTURE-PROFILE", CollectedAt = DateTimeOffset.UtcNow,
            Os = new() { Build = 22621 },
            // Match the native collector's ordinary default for a missing Game Mode registry value.
            // Adaptive recheck must not treat that fallback alone as explicit evidence.
            Graphics = new() { GameModeEnabled = mode == StateValue.Missing || mode == StateValue.DWord(1),
                WindowedOptimizationsEnabled = true, VrrOptimizationsEnabled = true },
            Displays = [new DisplayInfo { DeviceName = DisplayName, Width = 1920, Height = 1080,
                CurrentHz = int.TryParse(display.Value, out int hz) ? hz : 0, MaxHzAtCurrentResolution = 120, VrrSupported = true }],
        };
        TestProfiles.CaptureSyntheticCurrentDisplays(profile);
        if (gpuCandidate)
        {
            ConfigureSingleGame(profile);
            var current = host.Map[ChangeType.Registry].Read(GpuTarget);
            if (current == StateValue.Str("GpuPreference=2;"))
                profile.Games.Single().ExeGpuPreferences.Add(OneGameExe, 2);
            if (configuredOthers)
            {
                AddConfiguredGame(profile);
                var configured = profile.Games[1].ExeGpuPreferences;
                configured.Clear();
                if (host.Map[ChangeType.Registry].Read(ConfiguredGameTarget) == StateValue.Str("GpuPreference=1;AutoHDREnable=1;"))
                    configured.Add(ConfiguredGameExe, 1);
                if (host.Map[ChangeType.Registry].Read(ConfiguredGameHelperTarget) == StateValue.Str("GpuPreference=0;"))
                    configured.Add(ConfiguredGameHelper, 0);
            }
        }
        return profile;
    }

    private static void ConfigureSingleGame(SystemProfile profile)
    {
        var hybrid = TestProfiles.Load("laptop-optimus");
        profile.Gpus = hybrid.Gpus; profile.Hybrid = hybrid.Hybrid; profile.Displays = hybrid.Displays;
        profile.Device = hybrid.Device; profile.Power = hybrid.Power;
        profile.Power.OnAcPower = true; profile.Device.FormFactorUnverified = false;
        profile.Games = [new GameInfo { Name = "PRIVATE-FIXTURE-GAME", Launcher = GameLauncher.Steam,
            InstallDir = @"D:\Games\PRIVATE-FIXTURE-GAME", Executables = [OneGameExe] }];
    }

    private static void AddConfiguredGame(SystemProfile profile) =>
        profile.Games.Add(new GameInfo { Name = "Synthetic configured game", Launcher = GameLauncher.Epic,
            InstallDir = @"D:\Games\AlreadyConfigured", Executables = [ConfiguredGameExe, ConfiguredGameHelper],
            ExeGpuPreferences = new() { [ConfiguredGameExe] = 1, [ConfiguredGameHelper] = 0 } });

    // Simulates a local inventory mutation after exact dispatch validation, at
    // the journal session publication boundary, before any backend write.
    private sealed class SaveSessionMutation : IChangeJournal
    {
        private readonly InMemoryChangeJournal inner = new();
        internal Action? BeforeSave;
        internal bool ActiveLookupUnavailable;
        internal Action<ChangeRecord?>? AfterActiveLookup;
        public ChangeRecord? GetActiveLatest(ChangeType type, string target)
        {
            if (ActiveLookupUnavailable) throw new InvalidOperationException("Synthetic active journal lookup unavailable.");
            var record = ((IChangeJournal)inner).GetActiveLatest(type, target);
            AfterActiveLookup?.Invoke(record);
            return record;
        }
        public StateValue? GetActiveOriginal(ChangeType type, string target) => inner.GetActiveOriginal(type, target);
        public long Append(ChangeRecord record) => inner.Append(record);
        public void Remove(long recordId) => inner.Remove(recordId);
        public void MarkRolledBack(long recordId, DateTimeOffset at) => inner.MarkRolledBack(recordId, at);
        public IReadOnlyList<ChangeRecord> GetAll() => inner.GetAll();
        public void SaveSession(SessionInfo session) { BeforeSave?.Invoke(); inner.SaveSession(session); }
        public IReadOnlyList<SessionInfo> GetSessions() => inner.GetSessions();
    }

    private sealed class ReadCallbackRegistry : IBackendRegistry
    {
        public Dictionary<ChangeType,InMemoryBackend> Map { get; set; } = null!;
        public Action<string>? OnRead { get; set; }
        public IStateBackend Get(ChangeType type) => type == ChangeType.Registry ? new CallbackBackend(this) : Map[type];

        private sealed class CallbackBackend(ReadCallbackRegistry owner) : IStateBackend
        {
            public ChangeType Type => ChangeType.Registry;
            public StateValue Read(string target)
            {
                owner.OnRead?.Invoke(target);
                return owner.Map[Type].Read(target);
            }
            public void Write(string target, StateValue value) => owner.Map[Type].Write(target,value);
        }
    }

    private (MainViewModel Main, ViewModelTests.FakeServices Host) Setup(ReadCallbackRegistry? readCallback = null, IChangeJournal? journal = null)
    {
        var host = new ViewModelTests.FakeServices(_root, "desktop-rtx", _ => 16, workflowBackends: readCallback, journal: journal)
        { SystemMonitoring = new SyntheticMonitor(), ReliabilityEvidence = new SyntheticReliability() };
        if (readCallback is not null) readCallback.Map = host.Map;
        host.Profile.Os.Build = 22621;
        host.Profile.CollectorErrors.Clear();
        host.Profile.Graphics.GameModeEnabled = false;
        host.Profile.Graphics.WindowedOptimizationsEnabled = true;
        host.Profile.Graphics.VrrOptimizationsEnabled = true;
        host.Profile.Displays = [new DisplayInfo { DeviceName = DisplayName, Width = 1920, Height = 1080, CurrentHz = 60,
            MaxHzAtCurrentResolution = 120, VrrSupported = true }];
        TestProfiles.CaptureSyntheticCurrentDisplays(host.Profile);
        host.Map[ChangeType.Registry].Seed(GameModeTarget, StateValue.DWord(0));
        host.Map[ChangeType.Display].Seed(DisplayTarget, StateValue.Str("60"));
        host.MonitoringAnalysisFixture = _ =>
        {
            var profile = host.MonitoringAnalyses == 1 ? host.Profile : FreshRead(host);
            profile.CollectedAt = DateTimeOffset.UtcNow;
            return Task.FromResult<AnalysisResult?>(Analyze(profile));
        };
        return (new MainViewModel(host), host);
    }

    private sealed class BrainClock(DateTimeOffset epoch) : TimeProvider
    {
        private long ticks;
        private long? liveStart;
        public void StartRealtime()
        { ticks = Math.Max(ticks, (DateTimeOffset.UtcNow - epoch).Ticks); liveStart = global::System.Diagnostics.Stopwatch.GetTimestamp(); }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks + (liveStart is long start ? global::System.Diagnostics.Stopwatch.GetElapsedTime(start).Ticks : 0);
        public override DateTimeOffset GetUtcNow() => epoch.AddTicks(GetTimestamp());
        public Task Delay(TimeSpan by, CancellationToken token)
        { token.ThrowIfCancellationRequested(); ticks += by.Ticks; return Task.CompletedTask; }
    }

    private sealed class LegacyBrainMonitor(BrainClock clock) : IMonitoringService
    {
        public async Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            var result = await new MonitoringRunner(clock, clock.Delay).RunAsync(duration, () =>
            {
                var sample = MonitoringSample.Unknown();
                sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(48);
                sample[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(63);
                sample[MonitoringMetric.CommitUsedPercent] = MetricReading.Valid(54);
                return Task.FromResult(sample);
            }, progress, cancellationToken);
            return result with { CongestionRadar = null };
        }
    }

    private async Task<(MainViewModel Main, ViewModelTests.FakeServices Host, TuneSession Owner)> ReviewBrain(bool gpuCandidate = false,
        UserGoal gpuGoal = UserGoal.Smoothness, bool guidedHome = false, bool leaveHomeDuringConsent = false,
        ReadCallbackRegistry? readCallback = null, bool configuredOthers = false, IChangeJournal? journal = null)
    {
        var (main, host) = Setup(readCallback, journal);
        var clock = new BrainClock(DateTimeOffset.UtcNow.AddMinutes(-5));
        host.MonitoringClock = clock;
        host.SystemMonitoring = new LegacyBrainMonitor(clock);
        host.Profile.Os.PendingReboot = false;
        host.Profile.Thermals.ThrottleObserved = false;
        host.Profile.Device.IsLaptop = false;
        host.Profile.Device.FormFactorUnverified = false;
        host.Profile.Power.OnAcPower = true;
        host.Profile.Graphics.WindowedOptimizationsEnabled = false;
        if (gpuCandidate)
        {
            ConfigureSingleGame(host.Profile);
            main.Home.SelectedGoal = main.Home.Goals.Single(g => g.Goal == gpuGoal);
            host.Map[ChangeType.Registry].Seed(OtherGpuTarget, StateValue.Str("GpuPreference=1;AutoHDREnable=1;"));
            if (configuredOthers)
            {
                AddConfiguredGame(host.Profile);
                host.Map[ChangeType.Registry].Seed(ConfiguredGameTarget, StateValue.Str("GpuPreference=1;AutoHDREnable=1;"));
                host.Map[ChangeType.Registry].Seed(ConfiguredGameHelperTarget, StateValue.Str("GpuPreference=0;"));
            }
        }
        host.MonitoringAnalysisFixture = _ =>
        {
            var profile = host.MonitoringAnalyses == 1 ? host.Profile : FreshRead(host, gpuCandidate, configuredOthers);
            profile.CollectedAt = clock.GetUtcNow();
            return Task.FromResult<AnalysisResult?>(Analyze(profile));
        };
        if (guidedHome)
        {
            int observationConsents = 0;
            host.Confirm = (title, _) =>
            {
                observationConsents++;
                Assert.Contains("умную проверку", title, StringComparison.OrdinalIgnoreCase);
                Assert.Empty(host.Journal.GetAll());
                if (leaveHomeDuringConsent)
                {
                    main.NavigateToCommand.Execute(main.Nav.Last());
                    Assert.Same(main.SettingsPage, main.CurrentPage);
                    main.NavigateToCommand.Execute(main.Nav[0]);
                    Assert.Same(main.Home, main.CurrentPage);
                }
                return Task.FromResult(true);
            };
            var cold = Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
            Assert.Equal("Ускорить", cold.Title);
            await main.Home.ExecutePrimaryCommand.ExecuteAsync(cold).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(1, observationConsents);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
            host.Confirm = null;
            Assert.Same(leaveHomeDuringConsent ? (PageViewModel)main.Home : main.Strategy, main.CurrentPage);
        }
        else await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
        var owner = Assert.IsType<TuneSession>(main.Session);
        Assert.True(owner.MonitoringReviewOnly);
        Assert.True(main.QuickMonitor.HasReviewPlan);
        Assert.True(owner.BrainReviewOnly);
        if (!gpuCandidate) Assert.Contains("В параметрах Windows игровой режим выключен", main.QuickMonitor.PlanText);
        Assert.Contains("ничего не изменено", main.QuickMonitor.PlanText, StringComparison.OrdinalIgnoreCase);
        if (!guidedHome) main.QuickMonitor.ReviewPlanCommand.Execute(null);
        else if (leaveHomeDuringConsent)
        {
            // The navigation round-trip cancels the automatic handoff, not the
            // explicitly consented passive run. The review remains available.
            var review = Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
            Assert.Equal("Улучшить ПК", review.Title);
            await main.Home.ExecutePrimaryCommand.ExecuteAsync(review);
        }
        Assert.Same(main.Strategy, main.CurrentPage);
        Assert.Contains("FPS игры не измерен", main.Strategy.MeasurementText);
        Assert.Contains("A/B-проверка необязательна", main.Strategy.MeasurementText);
        if (gpuCandidate)
        {
            Assert.Equal(2, main.Strategy.SelectedFixes().Count);
            Assert.Contains(main.Strategy.SelectedFixes(), f => f.Id == FixIds.GpuPrefDgpu);
            var gameRow = Assert.Single(main.Strategy.Fixes, f => f.Id == FixIds.GpuPrefDgpu);
            Assert.Equal("Предпочтение видеокарты для одной игры", gameRow.Title);
            Assert.Contains("в Windows", gameRow.Explanation);
            Assert.Contains("прирост FPS не гарантированы", gameRow.Explanation);
            Assert.IsType<GpuPreferenceDgpuFix>(gameRow.Fix);
            Assert.Contains(main.Strategy.SelectedFixes(), f => f.Id == FixIds.GameModeOn);
            Assert.Equal(2, main.Strategy.Fixes.Count);
        }
        else
        {
            Assert.Equal(new[] { FixIds.GameModeOn }, main.Strategy.SelectedFixes().Select(f => f.Id));
            Assert.Single(main.Strategy.Fixes);
        }
        Assert.Empty(main.Strategy.OptionalFixes);
        Assert.Empty(main.Strategy.AbFixes);
        Assert.Empty(host.Journal.GetAll());
        if (gpuCandidate) clock.StartRealtime();
        return (main, host, owner);
    }

    [Fact]
    public void OrdinaryStrategyKeepsGenericGpuPreferencePresentationAndCatalogIdentity()
    {
        var (main, host) = Setup();
        ConfigureSingleGame(host.Profile);
        var ordinary = host.Workflow.StartSession(Analyze(host.Profile), UserGoal.Smoothness);
        main.Strategy.Load(ordinary);
        var row = Assert.Single(main.Strategy.Fixes, f => f.Id == FixIds.GpuPrefDgpu);
        var catalog = Assert.IsType<GpuPreferenceDgpuFix>(row.Fix);
        Assert.Equal(catalog.Title, row.Title);
        Assert.Equal(catalog.Explanation, row.Explanation);
        Assert.Equal("Привязать игры к дискретной видеокарте", row.Title);
        main.Session = ordinary;
        var ordinaryReceipt = new ApplyReport { SessionId=ordinary.Id };
        ordinaryReceipt.Results.Add(new(FixIds.GpuPrefDgpu,FixOutcome.NothingToChange,[]));
        var ordinaryPage = new ApplyViewModel(main,ordinaryReceipt);
        Assert.Equal(catalog.Title,Assert.Single(ordinaryPage.Log).Title);
        Assert.Empty(host.Journal.GetAll());
        main.QuickMonitor.Shutdown();
    }

    [Theory]
    [InlineData(UserGoal.Smoothness)]
    [InlineData(UserGoal.MaxFps)]
    public async Task BrainSingleGamePreferenceAndGameModeUseIndependentExactReadbackAndRollback(UserGoal goal)
    {
        var (main, host, owner) = await ReviewBrain(gpuCandidate: true, gpuGoal: goal);
        host.Confirm = (_, text) =>
        {
            Assert.Contains("Game.exe", text);
            Assert.Contains("Перезапустите игру вручную", text);
            Assert.Empty(host.Journal.GetAll());
            return Task.FromResult(true);
        };
        await main.Strategy.ApplyCommand.ExecuteAsync(null);
        var page = Assert.IsType<ApplyViewModel>(main.CurrentPage);
        const string singleTitle = "Предпочтение видеокарты для одной игры";
        Assert.Equal("применено",Assert.Single(page.Log,r=>r.Title==singleTitle).Status);
        Assert.DoesNotContain(page.Log,r=>r.Title=="Привязать игры к дискретной видеокарте");
        Assert.Contains(page.Overview,r=>r.Summary.Contains(singleTitle,StringComparison.Ordinal));
        Assert.False(page.RebootRequired);
        Assert.Equal(2, host.Journal.GetAll().Count);
        Assert.Equal(StateValue.Str("GpuPreference=2;"), host.Map[ChangeType.Registry].Read(GpuTarget));
        Assert.Equal(StateValue.DWord(1), host.Map[ChangeType.Registry].Read(GameModeTarget));
        Assert.Equal(StateValue.Str("GpuPreference=1;AutoHDREnable=1;"), host.Map[ChangeType.Registry].Read(OtherGpuTarget));
        Assert.All(host.Map[ChangeType.Registry].Writes, w => Assert.Contains(w.Target, new[] { GpuTarget, GameModeTarget }));
        Assert.False(host.Restarted);
        var receipt = Assert.IsType<AdaptiveRecheckReceipt>(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
        Assert.Equal(AdaptiveRecheckState.VerifiedSettingsOnly, receipt.State);
        var gpu = Assert.Single(receipt.Settings, r => r.Kind == AdaptiveSettingKind.SingleGameGpuPreference);
        Assert.Equal(AdaptiveGameGpuPreference.Missing, gpu.Before.GameGpuPreference);
        Assert.Equal(AdaptiveGameGpuPreference.HighPerformance, gpu.Observed!.GameGpuPreference);
        Assert.False(receipt.CanClaimPerformanceEffect);
        var feedback = Opti.Workflow.Reports.AdaptiveFeedbackReport.Capture(receipt)!;
        Assert.True(feedback.ReceiptAccepted);
        Assert.DoesNotContain("PRIVATE-FIXTURE", System.Text.Json.JsonSerializer.Serialize(feedback));
        // Even a report with a matching ID and known fix is not the exact live receipt.
        var sameId = new ApplyReport { SessionId=owner.Id, RebootRequired=true };
        sameId.Results.Add(new(FixIds.GpuPrefDgpu,FixOutcome.Failed,[]));
        var forged = new ApplyViewModel(main,sameId);
        Assert.Equal("Предпочтение видеокарты",Assert.Single(forged.Log).Title);
        Assert.Equal("не применилось",Assert.Single(forged.Log).Status);
        Assert.True(forged.RebootRequired);
        Assert.Equal("Открыть историю",forged.ContinueText);
        main.Navigate(forged);
        await forged.ContinueCommand.ExecuteAsync(null);
        Assert.Same(forged,main.CurrentPage);
        Assert.Same(owner,main.Session);
        Assert.Equal(2,host.Journal.GetAll().Count);
        Assert.False(host.Restarted);
        var foreign = new ApplyReport { SessionId="other-owner" };
        foreign.Results.Add(new(FixIds.GpuPrefDgpu,FixOutcome.Skipped,[]));
        var wrongOwner = new ApplyViewModel(main,foreign);
        Assert.DoesNotContain(wrongOwner.Log,r=>r.Title==singleTitle);
        Assert.Contains("другой сессии",wrongOwner.NextText);
        main.Navigate(wrongOwner);
        await wrongOwner.ContinueCommand.ExecuteAsync(null);
        Assert.Same(wrongOwner,main.CurrentPage);
        Assert.Same(owner,main.Session);
        Assert.Equal(2,host.Journal.GetAll().Count);
        main.NavigateToCommand.Execute(main.Nav[0]);
        var card = Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
        Assert.Contains(singleTitle + " — подтверждено при применении",card.Hint);
        Assert.DoesNotContain("Привязать игры",card.Hint);
        Assert.DoesNotContain(OneGameExe,card.Hint);
        Assert.True(main.Home.OpenPrimaryDetailsCommand.CanExecute(card));
        main.Home.OpenPrimaryDetailsCommand.Execute(card);
        var reopened = Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.Equal("применено",Assert.Single(reopened.Log,r=>r.Title==singleTitle).Status);
        Assert.Contains(reopened.Overview,r=>r.Summary.Contains(singleTitle,StringComparison.Ordinal));
        Assert.Equal(2,host.Journal.GetAll().Count);
        host.Confirm = (_, _) => Task.FromResult(true);
        await reopened.RollbackCommand.ExecuteAsync(null);
        Assert.Equal(StateValue.Missing, host.Map[ChangeType.Registry].Read(GpuTarget));
        Assert.Equal(StateValue.DWord(0), host.Map[ChangeType.Registry].Read(GameModeTarget));
        Assert.Equal(StateValue.Str("GpuPreference=1;AutoHDREnable=1;"), host.Map[ChangeType.Registry].Read(OtherGpuTarget));
        main.QuickMonitor.Shutdown();
    }

    [Fact]
    public async Task GuidedBrainWithOneUnassignedAmongConfiguredGamesAppliesOnlyReviewedPathAndRollsBack()
    {
        var (main, host, owner) = await ReviewBrain(gpuCandidate: true, guidedHome: true, configuredOthers: true);
        try
        {
            Assert.Equal(2, owner.Profile!.Games.Count);
            main.Strategy.Fixes.Single(r => r.Id == FixIds.GameModeOn).IsSelected = false;
            host.Confirm = (_, text) =>
            {
                Assert.Contains(OneGameExe, text);
                Assert.DoesNotContain(ConfiguredGameExe, text);
                Assert.DoesNotContain(ConfiguredGameHelper, text);
                Assert.Empty(host.Journal.GetAll());
                return Task.FromResult(true);
            };
            await main.Strategy.ApplyCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15));
            var page = Assert.IsType<ApplyViewModel>(main.CurrentPage);
            Assert.Equal("применено", Assert.Single(page.Log).Status);
            Assert.Equal(GpuTarget, Assert.Single(host.Journal.GetAll()).Target);
            Assert.Equal(StateValue.Str("GpuPreference=2;"), host.Map[ChangeType.Registry].Read(GpuTarget));
            Assert.Equal(StateValue.Str("GpuPreference=1;AutoHDREnable=1;"), host.Map[ChangeType.Registry].Read(ConfiguredGameTarget));
            Assert.Equal(StateValue.Str("GpuPreference=0;"), host.Map[ChangeType.Registry].Read(ConfiguredGameHelperTarget));
            Assert.Equal(StateValue.DWord(0), host.Map[ChangeType.Registry].Read(GameModeTarget));
            Assert.Equal(StateValue.Str("GpuPreference=1;AutoHDREnable=1;"), host.Map[ChangeType.Registry].Read(OtherGpuTarget));
            var receipt = Assert.IsType<AdaptiveRecheckReceipt>(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
            Assert.Equal(AdaptiveRecheckState.VerifiedSettingsOnly, receipt.State);
            Assert.Equal(AdaptiveGameGpuPreference.HighPerformance, Assert.Single(receipt.Settings).Observed!.GameGpuPreference);
            Assert.False(receipt.CanClaimPerformanceEffect);
            Assert.All(owner.FixOptions.Values, values => Assert.DoesNotContain(GpuPreferenceDgpuFix.BrainExactTargetOption, values.Keys));
            host.Confirm = (_, _) => Task.FromResult(true);
            await page.RollbackCommand.ExecuteAsync(null);
            Assert.Equal(StateValue.Missing, host.Map[ChangeType.Registry].Read(GpuTarget));
            Assert.Equal(StateValue.Str("GpuPreference=1;AutoHDREnable=1;"), host.Map[ChangeType.Registry].Read(ConfiguredGameTarget));
            Assert.Equal(StateValue.Str("GpuPreference=0;"), host.Map[ChangeType.Registry].Read(ConfiguredGameHelperTarget));
            Assert.All(host.Map[ChangeType.Registry].Writes, w => Assert.Equal(GpuTarget, w.Target));
            Assert.False(host.Restarted);
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Theory]
    [InlineData("unassigned")]
    [InlineData("overlap")]
    [InlineData("live-existing")]
    public async Task ReviewedGpuExecutorCannotExpandAfterDispatchOrOverwriteNewLiveChoice(string mutation)
    {
        var journal = new SaveSessionMutation();
        var (main, host, owner) = await ReviewBrain(gpuCandidate: true, configuredOthers: true, journal: journal);
        try
        {
            main.Strategy.Fixes.Single(r => r.Id == FixIds.GameModeOn).IsSelected = false;
            int mutations = 0;
            journal.BeforeSave = () =>
            {
                journal.BeforeSave = null;
                mutations++;
                if (mutation == "overlap")
                {
                    const string nested = @"D:\Games\PRIVATE-FIXTURE-GAME\Nested\New.exe";
                    owner.Profile!.Games.Add(new GameInfo { Name = "New configured overlap", Launcher = GameLauncher.Steam,
                        InstallDir = @"D:\Games\PRIVATE-FIXTURE-GAME\Nested", Executables = [nested],
                        ExeGpuPreferences = new() { [nested] = 1 } });
                }
                else if (mutation == "live-existing")
                    host.Map[ChangeType.Registry].Seed(GpuTarget, StateValue.Str("GpuPreference=1;AutoHDREnable=1;"));
                else
                    owner.Profile!.Games.Add(new GameInfo { Name = "New synthetic", Launcher = GameLauncher.Steam,
                        InstallDir = @"D:\Games\NewGame", Executables = [@"D:\Games\NewGame\New.exe"] });
            };
            await main.Strategy.ApplyCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(1, mutations);
            var page = Assert.IsType<ApplyViewModel>(main.CurrentPage);
            Assert.Equal("не применилось", Assert.Single(page.Log).Status);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
            Assert.Equal(mutation == "live-existing" ? StateValue.Str("GpuPreference=1;AutoHDREnable=1;") : StateValue.Missing,
                host.Map[ChangeType.Registry].Read(GpuTarget));
            Assert.Equal(StateValue.Str("GpuPreference=1;AutoHDREnable=1;"), host.Map[ChangeType.Registry].Read(ConfiguredGameTarget));
            Assert.Equal(StateValue.Str("GpuPreference=0;"), host.Map[ChangeType.Registry].Read(ConfiguredGameHelperTarget));
            Assert.NotEmpty(owner.FailedFixes);
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Theory]
    [InlineData("GpuPreference=0;")]
    [InlineData("GpuPreference=1;")]
    [InlineData("AutoHDREnable=1;")]
    public async Task BrainDoesNotWriteOpaqueOrExplicitChoiceAppearingDuringConsent(string existing)
    {
        var (main, host, owner) = await ReviewBrain(gpuCandidate: true);
        host.Confirm = (_, _) =>
        {
            host.Map[ChangeType.Registry].Seed(GpuTarget, StateValue.Str(existing));
            return Task.FromResult(true);
        };
        await main.Strategy.ApplyCommand.ExecuteAsync(null);
        Assert.Empty(host.Journal.GetAll());
        Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
        Assert.Equal(StateValue.Str(existing), host.Map[ChangeType.Registry].Read(GpuTarget));
        Assert.Empty(owner.SelectedFixIds);
        main.QuickMonitor.Shutdown();
    }

    [Theory]
    [InlineData("wrong-kind")]
    [InlineData("absent")]
    [InlineData("already-on")]
    [InlineData("opaque-gpu")]
    public async Task BrainBeforeConsentRejectsStaleGroupAndExplicitNewSelectionCanApplyRemainingRow(string issue)
    {
        var (main, host, owner) = await ReviewBrain(gpuCandidate:true);
        try
        {
            bool gpuInvalid = issue == "opaque-gpu";
            var invalid = issue switch
            {
                "wrong-kind" => StateValue.Str("0"), "absent" => StateValue.Missing,
                "already-on" => StateValue.DWord(1), _ => StateValue.Str("AutoHDREnable=1;")
            };
            var invalidTarget = gpuInvalid ? GpuTarget : GameModeTarget;
            var validTarget = gpuInvalid ? GameModeTarget : GpuTarget;
            host.Map[ChangeType.Registry].Seed(invalidTarget,invalid);
            int confirmations = 0;
            host.Confirm = (_, text) =>
            {
                confirmations++;
                Assert.Contains("Исправления (1)",text);
                if (gpuInvalid) Assert.Contains("выключен → включён",text);
                else Assert.Contains(OneGameExe,text);
                return Task.FromResult(true);
            };
            byte[] originalFile=File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id));
            await main.Strategy.ApplyCommand.ExecuteAsync(null);
            Assert.Equal(0,confirmations);
            Assert.Same(main.Strategy,main.CurrentPage);
            Assert.Equal(2,main.Strategy.SelectedFixes().Count); // never silently shrink
            Assert.Contains(gpuInvalid ? "Предпочтение видеокарты" : "Игровой режим",main.Toast);
            Assert.Contains("Снимите отметку",main.Toast);
            Assert.Empty(owner.SelectedFixIds);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
            Assert.Equal(originalFile,File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id)));
            // A new explicit selection/review, not an unattended fallback.
            main.Strategy.Fixes.Single(r=>r.Id==(gpuInvalid ? FixIds.GpuPrefDgpu : FixIds.GameModeOn)).IsSelected=false;
            await main.Strategy.ApplyCommand.ExecuteAsync(null);
            var page=Assert.IsType<ApplyViewModel>(main.CurrentPage);
            Assert.Equal(1,confirmations);
            Assert.Equal(validTarget,Assert.Single(host.Map[ChangeType.Registry].Writes).Target);
            Assert.Equal(validTarget,Assert.Single(host.Journal.GetAll()).Target);
            Assert.Equal(invalid,host.Map[ChangeType.Registry].Read(invalidTarget));
            Assert.Equal(StateValue.Str("GpuPreference=1;AutoHDREnable=1;"),host.Map[ChangeType.Registry].Read(OtherGpuTarget));
            var receipt=Assert.IsType<AdaptiveRecheckReceipt>(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
            Assert.Equal(AdaptiveRecheckState.VerifiedSettingsOnly,receipt.State);
            Assert.Single(receipt.Settings); Assert.False(receipt.CanClaimPerformanceEffect);
            host.Confirm=(_,_)=>Task.FromResult(true);
            await page.RollbackCommand.ExecuteAsync(null);
            Assert.Equal(gpuInvalid ? StateValue.DWord(0) : StateValue.Missing,host.Map[ChangeType.Registry].Read(validTarget));
            Assert.Equal(invalid,host.Map[ChangeType.Registry].Read(invalidTarget));
            Assert.All(host.Map[ChangeType.Registry].Writes,w=>Assert.Equal(validTarget,w.Target));
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Theory]
    [InlineData("wrong-kind")]
    [InlineData("absent")]
    [InlineData("already-on")]
    public async Task BrainGameModeDriftDuringConsentAbortsEntireSelectionBeforeJournal(string issue)
    {
        var (main,host,owner)=await ReviewBrain(gpuCandidate:true);
        try
        {
            var invalid=issue switch { "wrong-kind"=>StateValue.Str("0"),"absent"=>StateValue.Missing,_=>StateValue.DWord(1) };
            int confirmations=0;
            host.Confirm=(_,_)=>{ confirmations++; host.Map[ChangeType.Registry].Seed(GameModeTarget,invalid); return Task.FromResult(true); };
            byte[] originalFile=File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id));
            await main.Strategy.ApplyCommand.ExecuteAsync(null);
            Assert.Equal(1,confirmations); Assert.Same(main.Strategy,main.CurrentPage);
            Assert.Contains("Игровой режим",main.Toast);
            Assert.Contains("Снимите отметку",main.Toast);
            Assert.Equal(2,main.Strategy.SelectedFixes().Count);
            Assert.Empty(host.Journal.GetAll()); Assert.Empty(owner.SelectedFixIds);
            Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
            Assert.Equal(invalid,host.Map[ChangeType.Registry].Read(GameModeTarget));
            Assert.Equal(StateValue.Missing,host.Map[ChangeType.Registry].Read(GpuTarget));
            Assert.Equal(originalFile,File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id)));
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    [InlineData(true,true)]
    public async Task BrainAllOrSoleStaleSelectionRetiresOnlyCurrentReviewAndReturnsToFreshAnalysisWithoutRunningIt(bool both,bool afterConsent)
    {
        var (main,host,owner)=await ReviewBrain(gpuCandidate:both);
        try
        {
            void ExternalChange()
            {
                host.Map[ChangeType.Registry].Seed(GameModeTarget,StateValue.DWord(1));
                if(both) host.Map[ChangeType.Registry].Seed(GpuTarget,StateValue.Str("GpuPreference=1;"));
            }
            if(!afterConsent) ExternalChange();
            int confirmations=0;
            host.Confirm=(_,_)=>{ confirmations++; if(afterConsent) ExternalChange(); return Task.FromResult(true); };
            byte[] originalFile=File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id));
            await main.Strategy.ApplyCommand.ExecuteAsync(null);
            Assert.Equal(afterConsent ? 1 : 0,confirmations); Assert.Same(main.Home,main.CurrentPage);
            Assert.Same(owner,main.Session); Assert.False(main.QuickMonitor.HasReviewPlan);
            Assert.Equal("Проверить настройки",main.Home.PrimaryAction!.Title);
            Assert.Equal(1,host.MonitoringAnalyses);
            Assert.Contains("Ничего не изменено",main.Toast);
            Assert.Empty(host.Journal.GetAll()); Assert.Empty(owner.SelectedFixIds);
            Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
            Assert.Equal(originalFile,File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id)));
            // A stale Home review action cannot reopen the rejected plan after a value restores.
            host.Map[ChangeType.Registry].Seed(GameModeTarget,StateValue.DWord(0));
            if(both) host.Map[ChangeType.Registry].Seed(GpuTarget,StateValue.Missing);
            Assert.False(main.QuickMonitor.HasReviewPlan);
            Assert.False(main.QuickMonitor.ReviewPlanCommand.CanExecute(null));
            Assert.Equal("Проверить настройки",main.Home.PrimaryAction!.Title);
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrainLiveBaselineDriftAfterApprovalBeforeWorkflowDispatchDoesNotWriteEitherRow(bool gpuDrift)
    {
        var (main,host,owner)=await ReviewBrain(gpuCandidate:true);
        try
        {
            var selected=main.Strategy.SelectedFixes().ToArray();
            var approval=Assert.IsType<AdaptiveSettingApproval>(host.Workflow.PrepareAdaptiveSettingRecheck(owner,selected,
                main.QuickMonitor.ReviewedDefaultFixIdsFor(owner),host.MonitoringClock.GetUtcNow()));
            byte[] originalFile=File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id));
            host.Map[ChangeType.Registry].Seed(gpuDrift ? GpuTarget : GameModeTarget,
                gpuDrift ? StateValue.Str("GpuPreference=1;") : StateValue.DWord(1));
            Assert.Throws<BrainDispatchRejectedException>(()=>host.Workflow.Apply(owner,selected,brainApproval:approval));
            Assert.Empty(host.Journal.GetAll()); Assert.Empty(owner.SelectedFixIds);
            Assert.False(owner.AutomaticApplyPending);
            Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
            Assert.Equal(originalFile,File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id)));
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Theory]
    [InlineData("page")]
    [InlineData("selection")]
    [InlineData("page-roundtrip")]
    [InlineData("selection-roundtrip")]
    public async Task BrainPostConsentLiveReadCannotDispatchAfterReentrantPageOrSelectionChange(string scenario)
    {
        var callback=new ReadCallbackRegistry();
        var (main,host,owner)=await ReviewBrain(gpuCandidate:true,readCallback:callback);
        try
        {
            int readChanges=0;
            host.Confirm=(_,_) =>
            {
                callback.OnRead=target=>
                {
                    if(target!=GameModeTarget) return;
                    callback.OnRead=null;
                    readChanges++;
                    if(scenario.StartsWith("page",StringComparison.Ordinal))
                    {
                        main.Navigate(main.Home);
                        if(scenario=="page-roundtrip") main.Navigate(main.Strategy);
                    }
                    else
                    {
                        var row=main.Strategy.Fixes.Single(r=>r.Id==FixIds.GameModeOn);
                        row.IsSelected=false;
                        if(scenario=="selection-roundtrip") row.IsSelected=true;
                    }
                };
                return Task.FromResult(true);
            };
            byte[] originalFile=File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id));
            await main.Strategy.ApplyCommand.ExecuteAsync(null);
            Assert.Equal(1,readChanges);
            Assert.Same(owner,main.Session);
            Assert.Same(scenario=="page" ? (PageViewModel)main.Home : main.Strategy,main.CurrentPage);
            Assert.Empty(host.Journal.GetAll()); Assert.Empty(owner.SelectedFixIds);
            Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
            Assert.Equal(originalFile,File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id)));
        }
        finally { callback.OnRead=null;main.QuickMonitor.Shutdown(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BrainConfirmationRoundtripDoesNotReviveExactEarlierConsent(bool pageRoundtrip)
    {
        var (main,host,owner)=await ReviewBrain(gpuCandidate:true);
        try
        {
            var originalPlan=main.Strategy.Plan;
            int confirmations=0;
            host.Confirm=(_,_) =>
            {
                confirmations++;
                if(pageRoundtrip) { main.Navigate(main.Home);main.Navigate(main.Strategy); }
                else
                {
                    var row=main.Strategy.Fixes.Single(r=>r.Id==FixIds.GameModeOn);
                    row.IsSelected=false;row.IsSelected=true;
                }
                Assert.Same(originalPlan,main.Strategy.Plan);
                Assert.Equal(2,main.Strategy.SelectedFixes().Count);
                return Task.FromResult(true);
            };
            await main.Strategy.ApplyCommand.ExecuteAsync(null);
            Assert.Equal(1,confirmations);Assert.Same(owner,main.Session);Assert.Same(main.Strategy,main.CurrentPage);
            Assert.Empty(host.Journal.GetAll());Assert.Empty(owner.SelectedFixIds);
            Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public async Task BrainDirectMutableSelectionReorderedDuringFinalReadCannotDispatch()
    {
        var callback=new ReadCallbackRegistry();
        var (main,host,owner)=await ReviewBrain(gpuCandidate:true,readCallback:callback);
        try
        {
            var selected=main.Strategy.SelectedFixes().ToList();
            var approval=Assert.IsType<AdaptiveSettingApproval>(host.Workflow.PrepareAdaptiveSettingRecheck(owner,selected,
                main.QuickMonitor.ReviewedDefaultFixIdsFor(owner),host.MonitoringClock.GetUtcNow()));
            byte[] originalFile=File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id));
            int changes=0;
            callback.OnRead=target=>
            {
                if(target!=GameModeTarget) return;
                callback.OnRead=null;changes++;selected.Reverse();
            };
            Assert.Throws<BrainDispatchRejectedException>(()=>host.Workflow.Apply(owner,selected,brainApproval:approval));
            Assert.Equal(1,changes);Assert.Empty(host.Journal.GetAll());
            Assert.Empty(owner.SelectedFixIds);Assert.False(owner.AutomaticApplyPending);
            Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
            Assert.Equal(originalFile,File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id)));
        }
        finally { callback.OnRead=null;main.QuickMonitor.Shutdown(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrainActualFinalDispatchDriftRetiresOnlyCurrentReviewBeforeAnyWrite(bool gpuDrift)
    {
        var callback=new ReadCallbackRegistry();
        var (main,host,owner)=await ReviewBrain(gpuCandidate:true,readCallback:callback);
        try
        {
            string target=gpuDrift ? GpuTarget : GameModeTarget;
            var external=gpuDrift ? StateValue.Str("GpuPreference=1;") : StateValue.DWord(1);
            int confirmations=0,liveReadsAfterConsent=0;
            host.Confirm=(_,_) =>
            {
                confirmations++;
                callback.OnRead=readTarget=>
                {
                    if(readTarget!=target || ++liveReadsAfterConsent!=2) return;
                    // First read is the successful approval capture, second is
                    // the workflow's final live pre-dispatch gate.
                    callback.OnRead=null;
                    host.Map[ChangeType.Registry].Seed(target,external);
                };
                return Task.FromResult(true);
            };
            byte[] originalFile=File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id));
            await main.Strategy.ApplyCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(1,confirmations); Assert.Equal(2,liveReadsAfterConsent);
            Assert.Same(owner,main.Session); Assert.Same(main.Home,main.CurrentPage);
            Assert.False(main.QuickMonitor.HasReviewPlan);
            Assert.Equal("Проверить настройки",main.Home.PrimaryAction!.Title);
            Assert.Contains("Ничего не изменено",main.Toast);
            Assert.Equal(1,host.MonitoringAnalyses);
            Assert.Empty(host.Journal.GetAll()); Assert.Empty(owner.SelectedFixIds);
            Assert.False(owner.AutomaticApplyPending);
            Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
            Assert.Equal(originalFile,File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id)));
            Assert.Equal(external,host.Map[ChangeType.Registry].Read(target));
            // Restoring the original state cannot resurrect the rejected review.
            host.Map[ChangeType.Registry].Seed(target,gpuDrift ? StateValue.Missing : StateValue.DWord(0));
            Assert.False(main.QuickMonitor.HasReviewPlan);
            Assert.False(main.QuickMonitor.ReviewPlanCommand.CanExecute(null));
            Assert.Equal("Проверить настройки",main.Home.PrimaryAction!.Title);
        }
        finally { callback.OnRead=null;main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public async Task BrainOneButtonUsesOnlyFreshBatchAndActualGuardedApplyWithoutAB()
    {
        var (main, host, owner) = await ReviewBrain();
        int confirmations = 0;
        host.Confirm = (_, text) =>
        {
            confirmations++;
            Assert.DoesNotContain("60 → 120 Гц", text);
            Assert.Contains("выключен → включён", text);
            Assert.DoesNotContain("окон", text, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(host.Journal.GetAll());
            return Task.FromResult(true);
        };
        await main.Strategy.ApplyCommand.ExecuteAsync(null);
        Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.Equal(1, confirmations);
        Assert.Equal(new[] { FixIds.GameModeOn }, owner.SelectedFixIds);
        Assert.Single(host.Journal.GetAll());
        Assert.Empty(host.Map[ChangeType.Display].Writes);
        Assert.Single(host.Map[ChangeType.Registry].Writes);
        Assert.False(owner.AutoMode);
        Assert.Empty(owner.Before);
        Assert.Empty(owner.After);
        Assert.False(host.Restarted);
        Assert.NotNull(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
        main.QuickMonitor.Shutdown();
    }

    [Fact]
    public async Task SoleGameModeInlinePreparesReadOnlyPreviewButStillRequiresExistingApplyConsent()
    {
        var (main, host, owner) = await ReviewBrain(guidedHome: true);
        try
        {
            int consent = 0;
            host.Confirm = (_, _) => { consent++; return Task.FromResult(false); };
            var original = File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id));
            var preview = Assert.IsType<StrategyViewModel.GameModeInlineConsentPreview>(main.Strategy.PrepareGameModeInlineConsent());
            Assert.False(preview.InlineApplyAvailable);
            Assert.Equal("Выключен → включён", preview.Transition);
            Assert.Contains("FPS не измерено", preview.Scope);
            Assert.NotSame(preview, main.Strategy.PrepareGameModeInlineConsent());
            Assert.Equal(0, consent);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
            Assert.Equal(original, File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id)));
            await main.Strategy.ApplyCommand.ExecuteAsync(null);
            Assert.Equal(1, consent);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
            Assert.Equal(original, File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id)));
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Theory]
    [InlineData("mixed")]
    [InlineData("mixed-deselected")]
    [InlineData("deselected")]
    [InlineData("excluded")]
    [InlineData("current-value")]
    [InlineData("opaque-value")]
    [InlineData("recovery")]
    [InlineData("page")]
    public async Task GameModeInlinePreviewRejectsUnqualifiedCurrentRoute(string reason)
    {
        var (main, host, owner) = await ReviewBrain(gpuCandidate: reason.StartsWith("mixed", StringComparison.Ordinal), guidedHome: true);
        try
        {
            if (reason == "mixed-deselected") main.Strategy.Fixes.Single(r => r.Id == FixIds.GpuPrefDgpu).IsSelected = false;
            if (reason == "deselected") main.Strategy.Fixes.Single().IsSelected = false;
            if (reason == "excluded") host.Settings.ExcludedFixIds.Add(FixIds.GameModeOn);
            if (reason == "current-value") host.Map[ChangeType.Registry].Seed(GameModeTarget, StateValue.DWord(1));
            if (reason == "opaque-value") host.Map[ChangeType.Registry].Seed(GameModeTarget, StateValue.Str("0"));
            if (reason == "recovery") main.Home.ReportHistoryIssue();
            if (reason == "page") main.NavigateToCommand.Execute(main.Nav[0]);
            var original = File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id));
            Assert.Null(main.Strategy.PrepareGameModeInlineConsent());
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
            Assert.Equal(original, File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id)));
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GameModeInlinePreviewRejectsObservedRoundTripDuringLiveRead(bool pageRoundTrip)
    {
        var callback = new ReadCallbackRegistry();
        var (main, host, owner) = await ReviewBrain(guidedHome: true, readCallback: callback);
        try
        {
            int changed = 0;
            callback.OnRead = target =>
            {
                if (target != GameModeTarget || Interlocked.Exchange(ref changed, 1) != 0) return;
                if (pageRoundTrip)
                {
                    main.NavigateToCommand.Execute(main.Nav[0]);
                    main.NavigateToCommand.Execute(main.Nav[2]);
                }
                else
                {
                    var row = main.Strategy.Fixes.Single();
                    row.IsSelected = false;
                    row.IsSelected = true;
                }
            };
            var original = File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id));
            Assert.Null(main.Strategy.PrepareGameModeInlineConsent());
            Assert.Equal(1, changed);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
            Assert.Equal(original, File.ReadAllBytes(host.Workflow.Store.PathOf(owner.Id)));
        }
        finally { callback.OnRead = null; main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public async Task GuidedHomePresentsCompatibleBatchWithoutIntermediateClickAndUsesOneApplyConsent()
    {
        var (main, host, owner) = await ReviewBrain(gpuCandidate: true, guidedHome: true);
        try
        {
            Assert.Same(main.Strategy, main.CurrentPage);
            Assert.Equal(1, host.MonitoringAnalyses);
            Assert.Equal(2, main.Strategy.SelectedFixes().Count);
            int applyConsents = 0;
            host.Confirm = (title, text) =>
            {
                applyConsents++;
                Assert.Equal("Применить выбранное?", title);
                Assert.Contains("Исправления (2)", text);
                Assert.Contains("выключен → включён", text);
                Assert.Contains(OneGameExe, text);
                Assert.Contains("только при отсутствии явной настройки", text);
                Assert.Contains("Перезапустите игру вручную", text);
                Assert.Contains("прирост FPS не гарантированы", text);
                Assert.Empty(host.Journal.GetAll());
                return Task.FromResult(true);
            };
            await main.Strategy.ApplyCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15));
            var applyPage = Assert.IsType<ApplyViewModel>(main.CurrentPage);
            Assert.Equal(1, applyConsents);
            Assert.Equal(2, host.Journal.GetAll().Count);
            Assert.Equal(2, host.Map[ChangeType.Registry].Writes.Count);
            Assert.Equal(StateValue.DWord(1),host.Map[ChangeType.Registry].Read(GameModeTarget));
            Assert.Equal(StateValue.Str("GpuPreference=2;"),host.Map[ChangeType.Registry].Read(GpuTarget));
            Assert.Equal(StateValue.Str("GpuPreference=1;AutoHDREnable=1;"),host.Map[ChangeType.Registry].Read(OtherGpuTarget));
            Assert.Empty(host.Map[ChangeType.Display].Writes);
            Assert.Equal(2,host.MonitoringAnalyses); // automatic independent readback, not a second monitoring window/A/B
            var receipt = Assert.IsType<AdaptiveRecheckReceipt>(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
            Assert.Equal(AdaptiveRecheckState.VerifiedSettingsOnly,receipt.State);
            Assert.Equal(2,receipt.Settings.Count);
            Assert.False(receipt.CanClaimPerformanceEffect);
            Assert.Empty(owner.Before);
            Assert.Empty(owner.After);
            Assert.False(host.Restarted);
            Assert.Equal("Продолжить оптимизацию",applyPage.ContinueText);
            Assert.Contains("Настройки подтверждены повторным чтением",applyPage.NextText);
            Assert.Contains("Прирост FPS не измерен",applyPage.NextText);
            string previousSessionFile=host.Workflow.Store.PathOf(owner.Id);
            byte[] previousReceipt=File.ReadAllBytes(previousSessionFile);
            await applyPage.ContinueCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Same(main.Analysis,main.CurrentPage);
            Assert.NotSame(owner,main.Session);
            Assert.Equal(previousReceipt,File.ReadAllBytes(previousSessionFile));
#if DEV
            Assert.Equal(1,host.DevStandaloneAnalyses);
#endif
            Assert.Equal(1,applyConsents);
            Assert.Equal(2,host.Journal.GetAll().Count);
            Assert.Equal(2,host.Map[ChangeType.Registry].Writes.Count);
            Assert.False(host.Restarted);
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public void DirectReviewedRowBarrierStopsRemainderOnNothingToChange()
    {
        // Explicit synthetic order only: actual Brain uses GPU → Game Mode.
        // Exercise the new ApplyService barrier with an actual no-write first row.
        var profile = new SystemProfile();
        ConfigureSingleGame(profile);
        profile.Graphics.GameModeEnabled = false;
        var gpu = new GpuPreferenceDgpuFix();
        Assert.True(gpu.IsApplicable(profile));
        var backend = new InMemoryBackend(ChangeType.Registry);
        var journal = new InMemoryChangeJournal();
        backend.Seed(GameModeTarget, StateValue.DWord(1));
        int checkedRows = 0;
        var report = new ApplyService(new BackendRegistry([backend]), journal, null).Apply(profile,
            [new GameModeOnFix(), gpu], UserGoal.Smoothness, exactReviewedRow: row =>
            {
                checkedRows++;
                return row.Outcome == FixOutcome.Applied;
            });
        Assert.Equal(1, checkedRows);
        Assert.True(report.StoppedForReview);
        Assert.True(report.RequiresAutomaticReview);
        Assert.Equal(new[] { FixOutcome.NothingToChange, FixOutcome.Skipped }, report.Results.Select(r => r.Outcome));
        Assert.Empty(backend.Writes);
        Assert.Empty(journal.GetAll());
        Assert.Equal(StateValue.DWord(1), backend.Read(GameModeTarget));
        Assert.Equal(StateValue.Missing, backend.Read(GpuTarget));
    }

    [Fact]
    public async Task BrainFirstGpuDriftStopsRemainingConfirmedBatchAfterDispatch()
    {
        var journal = new SaveSessionMutation();
        var (main, host, owner) = await ReviewBrain(gpuCandidate:true, guidedHome:true, journal:journal);
        try
        {
            Assert.Equal(new[] { FixIds.GpuPrefDgpu, FixIds.GameModeOn }, main.Strategy.SelectedFixes().Select(f => f.Id));
            int mutation = 0;
            journal.BeforeSave = () =>
            {
                journal.BeforeSave = null;
                mutation++;
                // A user preference appears after final dispatch review.
                // The first exact GPU setter must refuse it without any write;
                // the later Game Mode row must not be executed.
                host.Map[ChangeType.Registry].Seed(GpuTarget, StateValue.Str("GpuPreference=1;AutoHDREnable=1;"));
            };
            await main.Strategy.ApplyCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(1, mutation);
            var page = Assert.IsType<ApplyViewModel>(main.CurrentPage);
            Assert.Equal("не применилось", page.Log[0].Status);
            Assert.Equal("пропущено", page.Log[1].Status);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
            Assert.Equal(StateValue.DWord(0), host.Map[ChangeType.Registry].Read(GameModeTarget));
            Assert.Equal(StateValue.Str("GpuPreference=1;AutoHDREnable=1;"), host.Map[ChangeType.Registry].Read(GpuTarget));
            Assert.Equal(StateValue.Str("GpuPreference=1;AutoHDREnable=1;"), host.Map[ChangeType.Registry].Read(OtherGpuTarget));
            Assert.Empty(owner.AppliedFixIds);
            Assert.NotEmpty(owner.FailedFixes); // group-level review requirement persists
            Assert.Equal(1, host.MonitoringAnalyses);
            var receipt = Assert.IsType<AdaptiveRecheckReceipt>(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
            Assert.Equal(AdaptiveRecheckState.ApplyUnconfirmed, receipt.State);
            Assert.True(receipt.RequiresReview);
            Assert.Null(receipt.RecheckedUtc);
            Assert.Equal(AdaptiveSettingApplyState.Unconfirmed, receipt.Settings.Single(r => r.Kind == AdaptiveSettingKind.GameMode).ApplyState);
            Assert.Equal(AdaptiveSettingApplyState.Unconfirmed, receipt.Settings.Single(r => r.Kind == AdaptiveSettingKind.SingleGameGpuPreference).ApplyState);
            Assert.All(receipt.Settings, r => Assert.Equal(AdaptiveSettingReadbackState.NotChecked, r.ReadbackState));
            Assert.Contains("Пропущено: 1", main.QuickMonitor.PostActionText);
            Assert.Contains("Пакет остановлен для проверки", main.QuickMonitor.PostActionText);
            Assert.Equal("Открыть историю", page.ContinueText);
            await page.ContinueCommand.ExecuteAsync(null);
            Assert.Same(main.History, main.CurrentPage);
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrainCompletedGpuRowMustStillMatchBeforeGameModeDispatch(bool unreadable)
    {
        var journal = new SaveSessionMutation();
        var callback = new ReadCallbackRegistry();
        var (main, host, owner) = await ReviewBrain(gpuCandidate:true, guidedHome:true, readCallback:callback, journal:journal);
        var external = StateValue.Str("GpuPreference=1;AutoHDREnable=1;");
        try
        {
            Assert.Equal(new[] { FixIds.GpuPrefDgpu, FixIds.GameModeOn }, main.Strategy.SelectedFixes().Select(f => f.Id));
            int mutation = 0, interRowReads = 0;
            journal.AfterActiveLookup = record =>
            {
                // The first valid journal receipt is observed only after the actual
                // setter's successful readback. Change the already written value,
                // or make its next direct read unavailable, before the next row.
                if (record?.Target != GpuTarget) return;
                journal.AfterActiveLookup = null;
                mutation++;
                Assert.Equal(StateValue.Str("GpuPreference=2;"), host.Map[ChangeType.Registry].Read(GpuTarget));
                Assert.Equal(GpuTarget, Assert.Single(host.Map[ChangeType.Registry].Writes).Target);
                if (unreadable)
                    callback.OnRead = target =>
                    {
                        if (target != GpuTarget) return;
                        interRowReads++;
                        throw new IOException("Synthetic inter-row current value unavailable.");
                    };
                else
                {
                    host.Map[ChangeType.Registry].Seed(GpuTarget, external);
                    callback.OnRead = target => { if (target == GpuTarget) interRowReads++; };
                }
            };
            await main.Strategy.ApplyCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15));
            callback.OnRead = null;
            Assert.Equal(1, mutation);
            Assert.Equal(1, interRowReads);
            var page = Assert.IsType<ApplyViewModel>(main.CurrentPage);
            Assert.Equal("применено", page.Log[0].Status); // historical write/readback only
            Assert.Equal("пропущено", page.Log[1].Status);
            Assert.Equal(GpuTarget, Assert.Single(host.Journal.GetAll()).Target);
            Assert.Equal(GpuTarget, Assert.Single(host.Map[ChangeType.Registry].Writes).Target);
            Assert.Equal(unreadable ? StateValue.Str("GpuPreference=2;") : external, host.Map[ChangeType.Registry].Read(GpuTarget));
            Assert.Equal(StateValue.DWord(0), host.Map[ChangeType.Registry].Read(GameModeTarget));
            Assert.Equal(FixIds.GpuPrefDgpu, Assert.Single(owner.AppliedFixIds));
            Assert.NotEmpty(owner.FailedFixes);
            Assert.Equal(1, host.MonitoringAnalyses);
            var receipt = Assert.IsType<AdaptiveRecheckReceipt>(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
            Assert.Equal(AdaptiveRecheckState.ApplyUnconfirmed, receipt.State);
            Assert.Null(receipt.RecheckedUtc);
            Assert.Equal(AdaptiveSettingApplyState.ConfirmedWrite, receipt.Settings.Single(r => r.Kind == AdaptiveSettingKind.SingleGameGpuPreference).ApplyState);
            Assert.Equal(AdaptiveSettingApplyState.Unconfirmed, receipt.Settings.Single(r => r.Kind == AdaptiveSettingKind.GameMode).ApplyState);
            Assert.All(receipt.Settings, r => Assert.Equal(AdaptiveSettingReadbackState.NotChecked, r.ReadbackState));
            Assert.False(receipt.CanClaimPerformanceEffect);
            Assert.Equal("Открыть историю", page.ContinueText);
            await page.ContinueCommand.ExecuteAsync(null);
            Assert.Same(main.History, main.CurrentPage);
            Assert.Single(host.Map[ChangeType.Registry].Writes);
            Assert.False(host.Restarted);
        }
        finally { callback.OnRead = null; journal.AfterActiveLookup = null; main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public async Task BrainLastGameModeNoWriteStopsExactGroupWithoutFalseSuccess()
    {
        var journal = new SaveSessionMutation();
        var (main, host, owner) = await ReviewBrain(gpuCandidate:true, guidedHome:true, journal:journal);
        try
        {
            Assert.Equal(new[] { FixIds.GpuPrefDgpu, FixIds.GameModeOn }, main.Strategy.SelectedFixes().Select(f => f.Id));
            journal.BeforeSave = () =>
            {
                journal.BeforeSave = null;
                // Game Mode becomes the desired value independently after exact
                // dispatch. The first GPU row may still succeed, but Opti does
                // not own the Game Mode value or a complete two-row package.
                host.Map[ChangeType.Registry].Seed(GameModeTarget, StateValue.DWord(1));
            };
            await main.Strategy.ApplyCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15));
            var page = Assert.IsType<ApplyViewModel>(main.CurrentPage);
            Assert.Equal("применено", page.Log[0].Status);
            Assert.Equal("без записи новых значений", page.Log[1].Status);
            Assert.Equal(GpuTarget, Assert.Single(host.Journal.GetAll()).Target);
            Assert.Equal(GpuTarget, Assert.Single(host.Map[ChangeType.Registry].Writes).Target);
            Assert.Equal(StateValue.DWord(1), host.Map[ChangeType.Registry].Read(GameModeTarget));
            Assert.Equal(StateValue.Str("GpuPreference=2;"), host.Map[ChangeType.Registry].Read(GpuTarget));
            Assert.Equal(StateValue.Str("GpuPreference=1;AutoHDREnable=1;"), host.Map[ChangeType.Registry].Read(OtherGpuTarget));
            Assert.Equal(FixIds.GpuPrefDgpu, Assert.Single(owner.AppliedFixIds));
            Assert.NotEmpty(owner.FailedFixes); // new group-level review requirement, not a failed setter
            Assert.Equal(1, host.MonitoringAnalyses);
            var receipt = Assert.IsType<AdaptiveRecheckReceipt>(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
            Assert.Equal(AdaptiveRecheckState.ApplyUnconfirmed, receipt.State);
            Assert.Null(receipt.RecheckedUtc);
            Assert.Equal(AdaptiveSettingApplyState.NoWrite, receipt.Settings.Single(r => r.Kind == AdaptiveSettingKind.GameMode).ApplyState);
            Assert.Equal(AdaptiveSettingApplyState.ConfirmedWrite, receipt.Settings.Single(r => r.Kind == AdaptiveSettingKind.SingleGameGpuPreference).ApplyState);
            Assert.All(receipt.Settings, r => Assert.Equal(AdaptiveSettingReadbackState.NotChecked, r.ReadbackState));
            Assert.Contains("Пакет остановлен для проверки", main.QuickMonitor.PostActionText);
            Assert.Equal("Открыть историю", page.ContinueText);
            await page.ContinueCommand.ExecuteAsync(null);
            Assert.Same(main.History, main.CurrentPage);
            Assert.Single(host.Map[ChangeType.Registry].Writes);
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrainSecondGameModeFailedReceiptDoesNotTurnHistoryIntoSuccessContinuation(bool journalUnavailable)
    {
        var journal = new SaveSessionMutation();
        var (main, host, owner) = await ReviewBrain(gpuCandidate:true, journal:journal);
        try
        {
            Assert.Equal(new[] { FixIds.GpuPrefDgpu, FixIds.GameModeOn }, main.Strategy.SelectedFixes().Select(f => f.Id));
            host.Map[ChangeType.Registry].FailWriteWhen = target=>target==GameModeTarget;
            int saves = 0;
            journal.BeforeSave = () =>
            {
                // The final journal publication occurs after the first row's
                // verified write and the second row's failure. Lose custody only
                // then to prove partial credit is never guessed from the report.
                if (++saves == 2 && journalUnavailable) journal.ActiveLookupUnavailable = true;
            };
            await main.Strategy.ApplyCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(2, saves);
            var page = Assert.IsType<ApplyViewModel>(main.CurrentPage);
            Assert.Equal("применено", page.Log[0].Status);
            Assert.Contains(page.Log[1].Status,new[]{"не применилось","откат не завершён"});
            Assert.Equal(StateValue.Str("GpuPreference=2;"),host.Map[ChangeType.Registry].Read(GpuTarget));
            Assert.False(page.RebootRequired);
            Assert.Equal("Открыть историю",page.ContinueText);
            Assert.DoesNotContain("Настройки подтверждены повторным чтением",page.NextText);
            Assert.NotEmpty(owner.FailedFixes);
            Assert.Equal(StateValue.DWord(0), host.Map[ChangeType.Registry].Read(GameModeTarget));
            Assert.Equal(StateValue.Str("GpuPreference=1;AutoHDREnable=1;"),host.Map[ChangeType.Registry].Read(OtherGpuTarget));
            Assert.Equal(1, host.MonitoringAnalyses); // no independent collector for a stopped batch
            var receipt = Assert.IsType<AdaptiveRecheckReceipt>(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
            Assert.Equal(AdaptiveRecheckState.ApplyUnconfirmed, receipt.State);
            Assert.Null(receipt.RecheckedUtc);
            Assert.True(receipt.RequiresReview);
            Assert.Equal(journalUnavailable ? AdaptiveSettingApplyState.Unconfirmed : AdaptiveSettingApplyState.ConfirmedWrite,
                receipt.Settings.Single(r => r.Kind == AdaptiveSettingKind.SingleGameGpuPreference).ApplyState);
            Assert.Equal(AdaptiveSettingApplyState.Unconfirmed, receipt.Settings.Single(r => r.Kind == AdaptiveSettingKind.GameMode).ApplyState);
            Assert.All(receipt.Settings, row => Assert.Equal(AdaptiveSettingReadbackState.NotChecked, row.ReadbackState));
            var feedback = Assert.IsType<Opti.Workflow.Reports.AdaptiveFeedbackReport>(Opti.Workflow.Reports.AdaptiveFeedbackReport.Capture(receipt));
            Assert.Equal(journalUnavailable ? 0 : 1, feedback.ConfirmedWrites);
            Assert.Equal(0, feedback.ConfirmedAtRecheck);
            Assert.False(feedback.CanClaimPerformanceEffect);
            Assert.True(feedback.RequiresReview);
            var writes = host.Map[ChangeType.Registry].Writes.Count;
            await page.ContinueCommand.ExecuteAsync(null);
            Assert.Same(main.History,main.CurrentPage);
            Assert.Equal(writes,host.Map[ChangeType.Registry].Writes.Count);
            Assert.False(host.Restarted);
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public async Task PersistedBrainGpuResultWithoutLiveReceiptUsesNeutralHistoricalTitle()
    {
        var (main, host, owner) = await ReviewBrain(gpuCandidate:true);
        MainViewModel? reopened = null;
        try
        {
            await main.Strategy.ApplyCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.IsType<ApplyViewModel>(main.CurrentPage);
            Assert.Contains(FixIds.GpuPrefDgpu,owner.AppliedFixIds);
            var writes = host.Map[ChangeType.Registry].Writes.Count;
            var records = host.Journal.GetAll().Count;
            main.QuickMonitor.Shutdown();
            reopened = new MainViewModel(host);
            await reopened.InitializeAsync();
            var stored = Assert.IsType<TuneSession>(reopened.Session);
            Assert.NotSame(owner,stored);
            Assert.Equal(owner.Id,stored.Id);
            Assert.True(stored.BrainReviewOnly);
            Assert.Null(reopened.QuickMonitor.AdaptiveRecheckForCurrentOwner());
            var card = Assert.IsType<HomeViewModel.PrimaryActionCard>(reopened.Home.PrimaryAction);
            Assert.Contains("Предпочтение видеокарты",card.Hint);
            Assert.DoesNotContain("для одной игры",card.Hint);
            Assert.DoesNotContain("Привязать игры",card.Hint);
            Assert.DoesNotContain(OneGameExe,card.Hint);
            Assert.Contains("не подтверждение текущего состояния или выигрыша FPS",card.Hint);
            Assert.Equal(records,host.Journal.GetAll().Count);
            Assert.Equal(writes,host.Map[ChangeType.Registry].Writes.Count);
        }
        finally { reopened?.QuickMonitor.Shutdown(); main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public async Task BrainSuccessfulPresentedContinuationDoesNotReuseStaleReadback()
    {
        var (main, host, owner) = await ReviewBrain(gpuCandidate:true);
        var original=host.SystemMonitoring;
        try
        {
            await main.Strategy.ApplyCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15));
            var page = Assert.IsType<ApplyViewModel>(main.CurrentPage);
            Assert.Equal("Продолжить оптимизацию",page.ContinueText);
            var count=host.Journal.GetAll().Count;
            var writes=host.Map[ChangeType.Registry].Writes.Count;
            host.SystemMonitoring = new SyntheticMonitor();
            Assert.Null(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
            host.SystemMonitoring=original; // observed drift cannot resurrect readback or continue permission
            await page.ContinueCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Same(main.Home,main.CurrentPage);
            Assert.Same(owner,main.Session);
            Assert.Equal(SessionStage.Applied,owner.Stage);
            Assert.Equal(count,host.Journal.GetAll().Count);
            Assert.Equal(writes,host.Map[ChangeType.Registry].Writes.Count);
            Assert.Equal(2,host.MonitoringAnalyses);
#if DEV
            Assert.Equal(0,host.DevStandaloneAnalyses);
#endif
            Assert.False(host.Restarted);
        }
        finally { host.SystemMonitoring=original; main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public async Task GuidedHomeNavigationRoundTripDoesNotHijackUserPageOrApply()
    {
        var (main, host, owner) = await ReviewBrain(guidedHome: true, leaveHomeDuringConsent: true);
        try
        {
            Assert.Same(main.Strategy,main.CurrentPage); // reached only after explicit later review in helper
            Assert.Empty(owner.SelectedFixIds);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values,backend=>Assert.Empty(backend.Writes));
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public async Task GuidedHomeDeclinedObservationDoesNotNavigateOrApply()
    {
        var (main, host) = Setup();
        int consents = 0;
        host.Confirm = (_,_) => { consents++; return Task.FromResult(false); };
        try
        {
            var cold = Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
            Assert.Equal("Ускорить",cold.Title);
            await main.Home.ExecutePrimaryCommand.ExecuteAsync(cold);
            Assert.Equal(1,consents);
            Assert.Same(main.Home,main.CurrentPage);
            Assert.Null(main.Session);
            Assert.False(main.QuickMonitor.HasResult);
            Assert.Equal(0,host.MonitoringAnalyses);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values,backend=>Assert.Empty(backend.Writes));
        }
        finally { main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public async Task BrainBatchUserDeselectionPersistsAndNeverAddsOtherActions()
    {
        var (main, host, owner) = await ReviewBrain();
        main.Strategy.Fixes.Single(r => r.Id == FixIds.GameModeOn).IsSelected = false;
        Assert.False(main.Strategy.ApplyCommand.CanExecute(null));
        await main.Strategy.ApplyCommand.ExecuteAsync(null);
        Assert.Empty(owner.SelectedFixIds);
        Assert.Empty(host.Journal.GetAll());
        Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
        main.QuickMonitor.Shutdown();
    }

    [Theory]
    [InlineData("intent")]
    [InlineData("profile")]
    [InlineData("selection")]
    public async Task BrainBatchCannotDispatchChangedSelectionOrReviewAfterConfirmation(string changed)
    {
        var (main, host, owner) = await ReviewBrain();
        host.Confirm = (_, _) =>
        {
            if (changed == "intent") host.Settings.ExcludedFixIds.Add(FixIds.GameModeOn);
            else if (changed == "profile") owner.Profile!.Graphics.GameModeEnabled = true;
            else main.Strategy.Fixes.Single(r => r.Id == FixIds.GameModeOn).IsSelected = false;
            return Task.FromResult(true);
        };
        await main.Strategy.ApplyCommand.ExecuteAsync(null);
        Assert.Same(main.Strategy, main.CurrentPage);
        Assert.Empty(host.Journal.GetAll());
        Assert.Empty(owner.SelectedFixIds);
        Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
        main.QuickMonitor.Shutdown();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrainReviewProviderReplacementDuringConsentCannotWriteOrResurrect(bool restoreInsideConsent)
    {
        var (main, host, owner) = await ReviewBrain();
        var original = host.SystemMonitoring;
        try
        {
            Assert.NotNull(original);
            Assert.True(main.Strategy.ApplyCommand.CanExecute(null));
            int approvals = 0;
            host.Confirm = (_,_) =>
            {
                approvals++;
                host.SystemMonitoring = new SyntheticMonitor();
                if (restoreInsideConsent)
                {
                    // Observe the actual replacement before reverting the reference.
                    Assert.Empty(main.QuickMonitor.ReviewedDefaultFixIds!);
                    host.SystemMonitoring = original;
                }
                return Task.FromResult(true);
            };
            await main.Strategy.ApplyCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(1,approvals);
            Assert.Same(main.Strategy,main.CurrentPage);
            Assert.Empty(owner.SelectedFixIds);
            Assert.Empty(owner.AppliedFixIds);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values,backend=>Assert.Empty(backend.Writes));
            Assert.Equal(1,host.MonitoringAnalyses);
            Assert.False(main.QuickMonitor.HasReviewPlan);
            host.SystemMonitoring = original;
            Assert.Empty(main.QuickMonitor.ReviewedDefaultFixIds!);
            Assert.False(main.QuickMonitor.HasReviewPlan);
            Assert.False(main.Strategy.ApplyCommand.CanExecute(null));
            await main.Strategy.ApplyCommand.ExecuteAsync(null);
            Assert.Equal(1,approvals);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values,backend=>Assert.Empty(backend.Writes));
        }
        finally { host.SystemMonitoring = original; main.QuickMonitor.Shutdown(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrainProviderReplacementDuringStaticReadCannotMintCurrentReview(bool restoreDuringRead)
    {
        var (main, host) = Setup();
        var clock = new BrainClock(DateTimeOffset.UtcNow.AddMinutes(-5));
        var original = new LegacyBrainMonitor(clock);
        host.MonitoringClock = clock;
        host.SystemMonitoring = original;
        host.Profile.Os.PendingReboot = false;
        host.Profile.Thermals.ThrottleObserved = false;
        host.Profile.Device.IsLaptop = false;
        host.Profile.Device.FormFactorUnverified = false;
        host.Profile.Power.OnAcPower = true;
        host.MonitoringAnalysisFixture = _ =>
        {
            host.Profile.CollectedAt = clock.GetUtcNow();
            var actual = Analyze(host.Profile);
            host.SystemMonitoring = new SyntheticMonitor();
            if (restoreDuringRead)
            {
                Assert.Null(main.QuickMonitor.ReviewedDefaultFixIds); // observe drift before any review exists
                host.SystemMonitoring = original;
            }
            return Task.FromResult<AnalysisResult?>(actual);
        };
        try
        {
            await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(main.QuickMonitor.HasResult);
            var owner = Assert.IsType<TuneSession>(main.Session);
            Assert.True(owner.BrainReviewOnly);
            Assert.Equal(1,host.MonitoringAnalyses);
            Assert.False(main.QuickMonitor.HasReviewPlan);
            Assert.Empty(main.QuickMonitor.ReviewedDefaultFixIds!);
            host.SystemMonitoring = original;
            Assert.False(main.QuickMonitor.HasReviewPlan);
            Assert.Empty(main.QuickMonitor.ReviewedDefaultFixIds!);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values,backend=>Assert.Empty(backend.Writes));
            Assert.Empty(owner.SelectedFixIds);
            Assert.Empty(owner.AppliedFixIds);
        }
        finally { host.SystemMonitoring = original; main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public async Task BrainFailedWriteDoesNotComparePerformanceOrWriteDisplay()
    {
        var (main, host, owner) = await ReviewBrain();
        host.Map[ChangeType.Registry].FailWriteWhen = _ => true;
        await main.Strategy.ApplyCommand.ExecuteAsync(null);
        Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.Empty(host.Map[ChangeType.Registry].Writes);
        Assert.Empty(host.Map[ChangeType.Display].Writes);
        Assert.NotEmpty(owner.FailedFixes);
        Assert.Empty(owner.Before);
        Assert.Empty(owner.After);
        var recheck = Assert.IsType<AdaptiveRecheckReceipt>(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
        Assert.Equal(AdaptiveRecheckState.ApplyUnconfirmed, recheck.State);
        main.QuickMonitor.Shutdown();
    }

    [Fact]
    public async Task RehydratedBrainOriginCannotBecomeManualOrAcquireAnotherLiveApproval()
    {
        var (main, host, owner) = await ReviewBrain();
        main.QuickMonitor.Shutdown();
        var reopened = new MainViewModel(host);
        await reopened.InitializeAsync();
        var restored = Assert.IsType<TuneSession>(reopened.Session);
        Assert.NotSame(owner, restored);
        Assert.Equal(owner.Id, restored.Id);
        Assert.True(restored.MonitoringReviewOnly);
        Assert.True(restored.BrainReviewOnly);
        Assert.False(reopened.QuickMonitor.HasReviewPlan);
        Assert.Empty(reopened.QuickMonitor.ReviewedDefaultFixIds!);
        reopened.NavigateToCommand.Execute(reopened.Nav[2]);
        Assert.Same(reopened.Strategy, reopened.CurrentPage);
        Assert.Empty(reopened.Strategy.Fixes);
        Assert.Empty(reopened.Strategy.AbFixes);
        Assert.False(reopened.Strategy.ApplyCommand.CanExecute(null));
        var game = host.Workflow.Catalog.Single(f => f.Id == FixIds.GameModeOn);
        Assert.Null(host.Workflow.PrepareAdaptiveSettingRecheck(restored, [game],
            new HashSet<string> { game.Id }, host.MonitoringClock.GetUtcNow()));
        Assert.Throws<BrainDispatchRejectedException>(() => host.Workflow.Apply(restored, [game]));
        Assert.Throws<InvalidOperationException>(() => host.Workflow.StartAb(restored, FixIds.HagsAb));
        Assert.Throws<InvalidOperationException>(() => host.Workflow.ApplyAbB(restored));
        Assert.Empty(host.Journal.GetAll());
        Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
        reopened.QuickMonitor.Shutdown();
    }

    private static async Task<TuneSession> Review(MainViewModel main)
    {
        await main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
        var s = Assert.IsType<TuneSession>(main.Session);
        Assert.True(s.MonitoringReviewOnly);
        Assert.True(main.QuickMonitor.HasReviewPlan);
        main.QuickMonitor.ReviewPlanCommand.Execute(null);
        Assert.Same(main.Strategy, main.CurrentPage);
        Assert.Equal(new[] { FixIds.DisplayMaxHz, FixIds.GameModeOn }, main.Strategy.SelectedFixes().Select(f => f.Id));
        return s;
    }

    [Fact]
    public async Task ActualExplicitApplyDoesOneIndependentRecheckAndNeitherReplacesOwnerNorClaimsEffect()
    {
        var (main, host) = Setup();
        int confirmations = 0;
        host.Confirm = (_, _) => { confirmations++; return Task.FromResult(true); };
        var s = await Review(main);
        var originalProfile = s.Profile;
        var originalFindings = s.Findings;
        Assert.Empty(host.Journal.GetAll());
        await main.Strategy.ApplyCommand.ExecuteAsync(null);
        Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.Same(s, main.Session);
        Assert.Same(originalProfile, s.Profile);
        Assert.Same(originalFindings, s.Findings);
        Assert.Equal(60, s.Profile!.Displays.Single().CurrentHz);
        Assert.False(s.Profile.Graphics.GameModeEnabled);
        Assert.Equal(SessionStage.Applied, s.Stage);
        Assert.Equal(2, host.MonitoringAnalyses);
        Assert.Equal(1, confirmations);
        Assert.Equal(2, host.Journal.GetAll().Count);
        Assert.Single(host.Map[ChangeType.Display].Writes);
        Assert.Single(host.Map[ChangeType.Registry].Writes);
        Assert.False(s.AutoMode);
        Assert.Empty(s.Before);
        Assert.Empty(s.After);
        Assert.False(host.Restarted);
        var receipt = Assert.IsType<AdaptiveRecheckReceipt>(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
        Assert.Equal(AdaptiveRecheckState.VerifiedSettingsOnly, receipt.State);
        Assert.False(receipt.RequiresReview);
        Assert.Equal(AdaptivePerformanceTrialState.NativeTargetCaptureUnavailable, receipt.PerformanceTrialState);
        Assert.False(receipt.CanClaimPerformanceEffect);
        Assert.False(receipt.CanKeepAutomatically);
        Assert.False(receipt.CanRollbackAutomatically);
        Assert.NotNull(receipt.RecheckedUtc);
        Assert.True(receipt.RecheckedUtc >= s.AppliedAt);
        Assert.Equal(2, receipt.Settings.Count);
        Assert.All(receipt.Settings, r => { Assert.Equal(AdaptiveSettingApplyState.ConfirmedWrite, r.ApplyState); Assert.Equal(AdaptiveSettingReadbackState.Desired, r.ReadbackState); });
        var display = Assert.Single(receipt.Settings, r => r.Kind == AdaptiveSettingKind.DisplayRefresh);
        Assert.Equal(60, display.Before.RefreshHz); Assert.Equal(120, display.Expected.RefreshHz); Assert.Equal(120, display.Observed!.RefreshHz);
        var mode = Assert.Single(receipt.Settings, r => r.Kind == AdaptiveSettingKind.GameMode);
        Assert.False(mode.Before.GameModeEnabled); Assert.True(mode.Observed!.GameModeEnabled);
        Assert.Contains("Независимой повторной проверкой подтверждено настроек: 2", main.QuickMonitor.PostActionText);
        Assert.Contains("профиль производительности не сохранён", main.QuickMonitor.PersonalMemoryText);
        var json = System.Text.Json.JsonSerializer.Serialize(receipt);
        Assert.DoesNotContain("PRIVATE-FIXTURE", json);
        Assert.DoesNotContain(s.Id, json);
        Assert.DoesNotContain("AutoGameModeEnabled", json);
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "sessions"), "*.json"));
        // The actual user command uses the same immutable returned receipt in its local HTML.
        await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
        var html = System.Net.WebUtility.HtmlDecode(File.ReadAllText(Assert.Single(host.Opened)));
        Assert.Contains("<h2>Повторная проверка настроек</h2>", html);
        Assert.Contains("профиль производительности не сохранён", html);
        Assert.Contains("подтверждённая запись кадров выбранной цели недоступна", html);
        Assert.DoesNotContain("PRIVATE-FIXTURE", html);
        Assert.DoesNotContain(s.Id, html);
        // Later explicit rollback uses the existing exact-custody route, and invalidates the historical
        // recheck as a claim about the current owner. No adaptive rollback was invoked by verification.
        await ((ApplyViewModel)main.CurrentPage).RollbackCommand.ExecuteAsync(null);
        Assert.Equal(2, confirmations);
        Assert.Null(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
        Assert.Null(main.QuickMonitor.PersonalMemoryText);
        Assert.All(host.Journal.GetAll(), row => Assert.True(row.RolledBack));
        Assert.Equal(2, host.MonitoringAnalyses);
        await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
        var afterRollback = System.Net.WebUtility.HtmlDecode(File.ReadAllText(host.Opened.Last()));
        Assert.DoesNotContain("<h2>Повторная проверка настроек</h2>", afterRollback);
        main.QuickMonitor.Shutdown();
    }

    [Fact]
    public async Task DeclinedApprovalDoesNoWorkAndCreatesNoAdaptiveReceipt()
    {
        var (main, host) = Setup();
        host.ConfirmAnswer = false;
        await Review(main);
        await main.Strategy.ApplyCommand.ExecuteAsync(null);
        Assert.Same(main.Strategy, main.CurrentPage);
        Assert.Null(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
        Assert.Equal(1, host.MonitoringAnalyses);
        Assert.Empty(host.Journal.GetAll());
        Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
        main.QuickMonitor.Shutdown();
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("already-external")]
    public async Task UnconfirmedOrNoWriteGroupStopsWithoutASecondCollector(string issue)
    {
        var (main, host) = Setup();
        await Review(main);
        if (issue == "failed") host.Map[ChangeType.Display].FailWriteWhen = _ => true;
        else host.Map[ChangeType.Display].Seed(DisplayTarget, StateValue.Str("120"));
        await main.Strategy.ApplyCommand.ExecuteAsync(null);
        var receipt = Assert.IsType<AdaptiveRecheckReceipt>(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
        Assert.Equal(AdaptiveRecheckState.ApplyUnconfirmed, receipt.State);
        Assert.True(receipt.RequiresReview);
        Assert.Null(receipt.RecheckedUtc);
        Assert.All(receipt.Settings, row => Assert.Null(row.Observed));
        Assert.Equal(1, host.MonitoringAnalyses);
        Assert.False(receipt.CanKeepAutomatically);
        Assert.False(receipt.CanRollbackAutomatically);
        if (issue == "failed") Assert.Empty(host.Map[ChangeType.Registry].Writes);
        else
        {
            Assert.Equal(AdaptiveSettingApplyState.NoWrite, receipt.Settings.Single(r => r.Kind == AdaptiveSettingKind.DisplayRefresh).ApplyState);
            // Ordinary monitoring review retains its established independent-row
            // behavior; the exact Brain policy must not change this route.
            Assert.Equal(StateValue.DWord(1), host.Map[ChangeType.Registry].Read(GameModeTarget));
        }
        main.QuickMonitor.Shutdown();
    }

    [Theory]
    [InlineData("different")]
    [InlineData("missing-mode")]
    [InlineData("stale-profile")]
    [InlineData("display-topology")]
    [InlineData("display-depth")]
    [InlineData("collector-error")]
    public async Task FreshReadMustBeIndependentExactAndExplicit_NotCollectorDefaultsOrDrift(string issue)
    {
        var (main, host) = Setup();
        var s = await Review(main);
        host.MonitoringAnalysisFixture = _ =>
        {
            if (issue == "different") host.Map[ChangeType.Registry].Seed(GameModeTarget, StateValue.DWord(0));
            if (issue == "missing-mode") host.Map[ChangeType.Registry].Seed(GameModeTarget, StateValue.Missing);
            if (issue == "stale-profile") return Task.FromResult<AnalysisResult?>(Analyze(host.Profile));
            var p = FreshRead(host);
            if (issue == "display-topology") p.Displays[0].Width = 1280;
            if (issue == "display-depth")
            {
                // Independent compatible list at a different reported display-mode depth, not a
                // mutation masquerading as the old local receipt. Same screen name, geometry/max Hz.
                p.Displays[0].CompatibleRefreshModeBitsPerPixel = 24;
                p.Displays[0].CaptureLocalCompatibleRefreshObservation();
                Assert.True(p.Displays[0].HasLocalCompatibleRefreshObservation);
            }
            if (issue == "collector-error") p.CollectorErrors.Add("PRIVATE-FIXTURE-ERROR");
            return Task.FromResult<AnalysisResult?>(Analyze(p));
        };
        await main.Strategy.ApplyCommand.ExecuteAsync(null);
        var receipt = Assert.IsType<AdaptiveRecheckReceipt>(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
        Assert.Equal(issue == "different" ? AdaptiveRecheckState.SettingsDiffer : AdaptiveRecheckState.RecheckUnavailable, receipt.State);
        Assert.True(receipt.RequiresReview);
        Assert.False(receipt.CanClaimPerformanceEffect);
        Assert.Equal(2, host.MonitoringAnalyses);
        Assert.Equal(2, host.Journal.GetAll().Count);
        Assert.Single(host.Map[ChangeType.Registry].Writes);
        Assert.Single(host.Map[ChangeType.Display].Writes);
        Assert.Same(s, main.Session);
        Assert.Same(host.Profile, s.Profile);
        Assert.Null(s.PostReboot);
        var mode = receipt.Settings.Single(r => r.Kind == AdaptiveSettingKind.GameMode);
        if (issue == "different")
        {
            Assert.Equal(AdaptiveSettingReadbackState.Different, mode.ReadbackState);
            Assert.False(mode.Observed!.GameModeEnabled);
        }
        else if (issue == "missing-mode")
        {
            Assert.Equal(AdaptiveSettingReadbackState.Unavailable, mode.ReadbackState);
            Assert.Null(mode.Observed);
        }
        if (issue is "display-topology" or "display-depth")
            Assert.Equal(AdaptiveSettingReadbackState.Unavailable, receipt.Settings.Single(r => r.Kind == AdaptiveSettingKind.DisplayRefresh).ReadbackState);
        if (issue == "stale-profile") Assert.Null(receipt.RecheckedUtc);
        Assert.DoesNotContain("PRIVATE-FIXTURE", System.Text.Json.JsonSerializer.Serialize(receipt));
        main.QuickMonitor.Shutdown();
    }

    [Fact]
    public async Task ChangedJournalLayerStopsWithoutOverwritingOrBlindRollback()
    {
        var (main, host) = Setup();
        var s = await Review(main);
        host.MonitoringAnalysisFixture = _ =>
        {
            // Invented external journal ownership change during the read-only verification.
            var row = host.Journal.GetAll().First();
            host.Journal.Append(new ChangeRecord { SessionId = "fixture-other-owner", FixId = row.FixId, Type = row.Type,
                Target = row.Target, Before = row.Before, Previous = row.After, ParentId = row.Id, After = row.After });
            return Task.FromResult<AnalysisResult?>(Analyze(FreshRead(host)));
        };
        await main.Strategy.ApplyCommand.ExecuteAsync(null);
        var receipt = Assert.IsType<AdaptiveRecheckReceipt>(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
        Assert.Equal(AdaptiveRecheckState.OwnerOrJournalChanged, receipt.State);
        Assert.Null(receipt.RecheckedUtc);
        Assert.All(receipt.Settings, row => Assert.Null(row.Observed));
        Assert.Equal(3, host.Journal.GetAll().Count);
        Assert.Single(host.Map[ChangeType.Display].Writes);
        Assert.Single(host.Map[ChangeType.Registry].Writes);
        Assert.Same(s, main.Session);
        main.QuickMonitor.Shutdown();
    }

    [Fact]
    public async Task LateReadAfterOwnerReplacementCannotPublishOrAlterEitherOwner()
    {
        var (main, host) = Setup();
        var s = await Review(main);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.MonitoringAnalysisFixture = async _ => { entered.TrySetResult(); await release.Task; return Analyze(FreshRead(host)); };
        var task = main.Strategy.ApplyCommand.ExecuteAsync(null);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(main.QuickMonitor.IsAdaptiveRechecking);
        var replacement = new TuneSession();
        main.Session = replacement;
        release.TrySetResult();
        await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(replacement, main.Session);
        Assert.Null(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
        Assert.False(main.QuickMonitor.IsAdaptiveRechecking);
        Assert.Equal(2, host.Journal.GetAll().Count);
        Assert.All(host.Journal.GetAll(), row => Assert.Equal(s.Id, row.SessionId));
        Assert.Single(host.Map[ChangeType.Display].Writes);
        Assert.Single(host.Map[ChangeType.Registry].Writes);
        main.QuickMonitor.Shutdown();
    }

    private sealed class ReplacementRecheckClock : TimeProvider { }

    [Theory]
    [InlineData(true,false)]
    [InlineData(false,false)]
    [InlineData(true,true)]
    [InlineData(false,true)]
    public async Task RecheckSourceOrClockReplacementDuringReadRetiresReceiptAndPreservesActualWrites(bool sourceChanged,bool restoreBeforeReturn)
    {
        var (main,host)=Setup();
        var owner=await Review(main);
        var originalSource=host.SystemMonitoring;
        var originalClock=host.MonitoringClock;
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.MonitoringAnalysisFixture=async _=>
        { entered.TrySetResult();await release.Task;return Analyze(FreshRead(host)); };
        var task=main.Strategy.ApplyCommand.ExecuteAsync(null);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(main.QuickMonitor.IsAdaptiveRechecking);
            if(sourceChanged)host.SystemMonitoring=new SyntheticMonitor();
            else host.MonitoringClock=new ReplacementRecheckClock();
            if(restoreBeforeReturn)
            {
                // Observed replacement cannot resurrect the same approval/result after
                // returning the old source/clock while the collector is still in flight.
                Assert.False(main.QuickMonitor.IsAdaptiveRechecking);
                Assert.Contains("Источник наблюдения или часы изменились",main.QuickMonitor.AdaptiveRecheckText);
                host.SystemMonitoring=originalSource;
                host.MonitoringClock=originalClock;
            }
            release.TrySetResult();
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(owner,main.Session);
            Assert.IsType<ApplyViewModel>(main.CurrentPage);
            Assert.False(main.QuickMonitor.IsAdaptiveRechecking);
            Assert.Null(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
            Assert.Null(main.QuickMonitor.PersonalMemoryText);
            Assert.Contains("Подтверждено при применении: 2",main.QuickMonitor.PostActionText);
            Assert.Contains("Источник наблюдения или часы изменились",main.QuickMonitor.PostActionText);
            Assert.Equal(2,host.MonitoringAnalyses);
            Assert.Equal(2,host.Journal.GetAll().Count);
            Assert.All(host.Journal.GetAll(),row=>{Assert.Equal(owner.Id,row.SessionId);Assert.False(row.RolledBack);});
            Assert.Single(host.Map[ChangeType.Display].Writes);
            Assert.Single(host.Map[ChangeType.Registry].Writes);
            Assert.Equal(StateValue.Str("120"),host.Map[ChangeType.Display].Read(DisplayTarget));
            Assert.Equal(StateValue.DWord(1),host.Map[ChangeType.Registry].Read(GameModeTarget));
            Assert.False(host.Restarted);
            // Existing explicit rollback remains usable; no second verification or automatic rollback.
            host.SystemMonitoring=originalSource;
            host.MonitoringClock=originalClock;
            Assert.Null(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
            await ((ApplyViewModel)main.CurrentPage).RollbackCommand.ExecuteAsync(null);
            Assert.All(host.Journal.GetAll(),row=>Assert.True(row.RolledBack));
            Assert.Equal(StateValue.Str("60"),host.Map[ChangeType.Display].Read(DisplayTarget));
            Assert.Equal(StateValue.DWord(0),host.Map[ChangeType.Registry].Read(GameModeTarget));
            Assert.Equal(2,host.MonitoringAnalyses);
        }
        finally
        {
            release.TrySetResult();
            main.QuickMonitor.Shutdown();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TerminalRecheckReceiptCannotReappearInUiOrHtmlAfterObservedSourceOrClockReplacement(bool sourceChanged)
    {
        var (main,host)=Setup();
        var owner=await Review(main);
        var originalSource=host.SystemMonitoring;
        var originalClock=host.MonitoringClock;
        try
        {
            await main.Strategy.ApplyCommand.ExecuteAsync(null);
            Assert.Equal(AdaptiveRecheckState.VerifiedSettingsOnly,main.QuickMonitor.AdaptiveRecheckForCurrentOwner()!.State);
            if(sourceChanged)host.SystemMonitoring=new SyntheticMonitor();
            else host.MonitoringClock=new ReplacementRecheckClock();
            Assert.Null(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
            Assert.Contains("Источник наблюдения или часы изменились",main.QuickMonitor.AdaptiveRecheckText);
            host.SystemMonitoring=originalSource;
            host.MonitoringClock=originalClock;
            Assert.Null(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
            Assert.Null(main.QuickMonitor.PersonalMemoryText);
            Assert.Contains("Подтверждено при применении: 2",main.QuickMonitor.PostActionText);
            await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
            var html=System.Net.WebUtility.HtmlDecode(File.ReadAllText(Assert.Single(host.Opened)));
            Assert.DoesNotContain("<h2>Повторная проверка настроек</h2>",html);
            Assert.Equal(2,host.MonitoringAnalyses);
            Assert.Equal(2,host.Journal.GetAll().Count);
            Assert.All(host.Journal.GetAll(),row=>{Assert.Equal(owner.Id,row.SessionId);Assert.False(row.RolledBack);});
            Assert.Single(host.Map[ChangeType.Display].Writes);
            Assert.Single(host.Map[ChangeType.Registry].Writes);
        }
        finally{main.QuickMonitor.Shutdown();}
    }

    [Fact]
    public async Task GetterFirstDriftThenExistingRefreshCancelsHeldReadEvenIfCancelCallbackThrows()
    {
        var (main,host)=Setup();
        var owner=await Review(main);
        var original=host.SystemMonitoring;
        var entered=new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.MonitoringAnalysisFixture=async ct=>
        {
            using var throwing=ct.Register(()=>throw new InvalidOperationException("fixture cancellation callback"));
            entered.TrySetResult(ct);
            try { await release.Task;return Analyze(FreshRead(host)); }
            finally { drained.TrySetResult(); }
        };
        var task=main.Strategy.ApplyCommand.ExecuteAsync(null);
        try
        {
            var readToken=await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(main.QuickMonitor.IsAdaptiveRechecking);
            host.SystemMonitoring=new SyntheticMonitor();
            Assert.False(main.QuickMonitor.IsAdaptiveRechecking); // getter first sticky invalidation
            Assert.False(readToken.IsCancellationRequested);
            Assert.False(main.QuickMonitor.ReviewPlanCommand.CanExecute(null));
            // Existing stale-plan command deliberately refreshes plan state without
            // starting another scan or granting a change. It must still cancel the read
            // after the getter already observed drift, even with a throwing callback.
            main.QuickMonitor.ReviewPlanCommand.Execute(null);
            Assert.True(readToken.IsCancellationRequested);
            Assert.False(drained.Task.IsCompleted);
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(owner,main.Session);
            Assert.Null(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
            Assert.Contains("Подтверждено при применении: 2",main.QuickMonitor.PostActionText);
            host.SystemMonitoring=original;
            release.TrySetResult();
            await drained.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
            Assert.Equal(2,host.MonitoringAnalyses);
            Assert.Equal(2,host.Journal.GetAll().Count);
            Assert.All(host.Journal.GetAll(),row=>Assert.False(row.RolledBack));
            Assert.Single(host.Map[ChangeType.Display].Writes);
            Assert.Single(host.Map[ChangeType.Registry].Writes);
        }
        finally
        {
            release.TrySetResult();
            main.QuickMonitor.Shutdown();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerReplacementOrShutdownCancelsHeldReadEvenIfCancelCallbackThrows(bool shutdown)
    {
        var (main,host)=Setup();
        var owner=await Review(main);
        var entered=new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.MonitoringAnalysisFixture=async ct=>
        {
            using var throwing=ct.Register(()=>throw new InvalidOperationException("fixture cancellation callback"));
            entered.TrySetResult(ct);
            try { await release.Task;return Analyze(FreshRead(host)); }
            finally { drained.TrySetResult(); }
        };
        var task=main.Strategy.ApplyCommand.ExecuteAsync(null);
        try
        {
            var readToken=await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(main.QuickMonitor.IsAdaptiveRechecking);
            var replacement=new TuneSession();
            if(shutdown)main.QuickMonitor.Shutdown();else main.Session=replacement;
            Assert.True(readToken.IsCancellationRequested);
            Assert.False(drained.Task.IsCompleted);
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            if(!shutdown)Assert.Same(replacement,main.Session);
            Assert.False(main.QuickMonitor.IsAdaptiveRechecking);
            Assert.Null(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
            release.TrySetResult();
            await drained.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
            Assert.Equal(2,host.MonitoringAnalyses);
            Assert.Equal(2,host.Journal.GetAll().Count);
            Assert.All(host.Journal.GetAll(),row=>{Assert.Equal(owner.Id,row.SessionId);Assert.False(row.RolledBack);});
            Assert.Single(host.Map[ChangeType.Display].Writes);
            Assert.Single(host.Map[ChangeType.Registry].Writes);
        }
        finally
        {
            release.TrySetResult();
            main.QuickMonitor.Shutdown();
        }
    }

    private sealed class TimeoutClock : TimeProvider
    {
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TimerCallback? _callback;
        private object? _state;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback; _state = state; Ready.TrySetResult();
            return new DummyTimer();
        }
        public void Expire() => _callback!(_state);
        private sealed class DummyTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task TimeoutDoesNotRetryAndLateProviderResultIsNeverPublished()
    {
        var (main, host) = Setup();
        var clock = new TimeoutClock();
        host.MonitoringClock = clock;
        await Review(main);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.MonitoringAnalysisFixture = async _ => { entered.TrySetResult(); await release.Task; return Analyze(FreshRead(host)); };
        var task = main.Strategy.ApplyCommand.ExecuteAsync(null);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await clock.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Expire();
        await task.WaitAsync(TimeSpan.FromSeconds(5));
        var receipt = Assert.IsType<AdaptiveRecheckReceipt>(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
        Assert.Equal(AdaptiveRecheckState.RecheckTimedOut, receipt.State);
        Assert.Null(receipt.RecheckedUtc);
        release.TrySetResult();
        await Task.Delay(50);
        Assert.Same(receipt, main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
        Assert.Equal(2, host.MonitoringAnalyses);
        Assert.Equal(2, host.Journal.GetAll().Count);
        main.QuickMonitor.Shutdown();
    }
}
