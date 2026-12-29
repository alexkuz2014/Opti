using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Fixes.Backends;
using Opti.ViewModels;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class AdaptiveSettingRecheckRouteTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("opti-adaptive-recheck-").FullName;
    public void Dispose() => Directory.Delete(_root, true);
    private const string DisplayName = "PRIVATE-FIXTURE-DISPLAY";
    private static readonly string DisplayTarget = Targets.DisplayRefresh(DisplayName);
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
        a.Timings.AddRange(new[] { "Windows", "Видеокарты и экраны", "Графические настройки Windows" }
            .Select(name => new CollectorTiming(name, TimeSpan.FromMilliseconds(20), null)));
        return a;
    }

    private static SystemProfile FreshRead(ViewModelTests.FakeServices host)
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
        return profile;
    }

    private (MainViewModel Main, ViewModelTests.FakeServices Host) Setup()
    {
        var host = new ViewModelTests.FakeServices(_root, "desktop-rtx", _ => 16)
        { SystemMonitoring = new SyntheticMonitor(), ReliabilityEvidence = new SyntheticReliability() };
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
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public override DateTimeOffset GetUtcNow() => epoch.AddTicks(ticks);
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

    private async Task<(MainViewModel Main, ViewModelTests.FakeServices Host, TuneSession Owner)> ReviewBrain()
    {
        var (main, host) = Setup();
        var clock = new BrainClock(DateTimeOffset.UtcNow.AddMinutes(-5));
        host.MonitoringClock = clock;
        host.SystemMonitoring = new LegacyBrainMonitor(clock);
        host.Profile.Os.PendingReboot = false;
        host.Profile.Thermals.ThrottleObserved = false;
        host.Profile.Device.IsLaptop = false;
        host.Profile.Device.FormFactorUnverified = false;
        host.Profile.Power.OnAcPower = true;
        host.Profile.Graphics.WindowedOptimizationsEnabled = false;
        host.MonitoringAnalysisFixture = _ =>
        {
            var profile = host.MonitoringAnalyses == 1 ? host.Profile : FreshRead(host);
            profile.CollectedAt = clock.GetUtcNow();
            return Task.FromResult<AnalysisResult?>(Analyze(profile));
        };
        await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
        var owner = Assert.IsType<TuneSession>(main.Session);
        Assert.True(owner.MonitoringReviewOnly);
        Assert.True(main.QuickMonitor.HasReviewPlan);
        Assert.True(owner.BrainReviewOnly);
        Assert.Contains("Игровой режим Windows выключен", main.QuickMonitor.PlanText);
        Assert.Contains("ничего не изменено", main.QuickMonitor.PlanText);
        main.QuickMonitor.ReviewPlanCommand.Execute(null);
        Assert.Same(main.Strategy, main.CurrentPage);
        Assert.Contains("FPS игры не измерен", main.Strategy.MeasurementText);
        Assert.Contains("A/B-проверка необязательна", main.Strategy.MeasurementText);
        Assert.Equal(new[] { FixIds.GameModeOn }, main.Strategy.SelectedFixes().Select(f => f.Id));
        Assert.Single(main.Strategy.Fixes);
        Assert.Empty(main.Strategy.OptionalFixes);
        Assert.Empty(main.Strategy.AbFixes);
        Assert.Empty(host.Journal.GetAll());
        return (main, host, owner);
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
        Assert.Throws<InvalidOperationException>(() => host.Workflow.Apply(restored, [game]));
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
        else Assert.Equal(AdaptiveSettingApplyState.NoWrite, receipt.Settings.Single(r => r.Kind == AdaptiveSettingKind.DisplayRefresh).ApplyState);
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
