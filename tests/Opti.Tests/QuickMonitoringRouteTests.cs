using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Registry;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Core.Strategy;
using Opti.ViewModels;
using Opti.Workflow.Sessions;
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
        public Func<MonitoringDuration, bool, MonitoringResult> Fixture { get; set; } = (duration, cancelled) => Observation(duration, cancelled);
        public async Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            Started.TrySetResult(duration);
            var cancelled = false;
            try { await Release.Task.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { cancelled = true; }
            return Fixture(duration, cancelled);
        }
    }
    private sealed class Evidence : IReliabilityEvidenceService
    {
        public int Calls;
        public Func<DateTimeOffset, DateTimeOffset, IReadOnlyList<ReliabilitySourceSummary>> Rows { get; set; } =
            (_, end) => CompleteEvents(new ReliabilitySourceSummary(ReliabilitySource.ResourceExhaustion,
                ReliabilityQueryState.CompleteRetained, [new(2004, 3, 2, 1, end)]));
        public Task<ReliabilityResult> ReadAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new ReliabilityResult(end, start, end, Rows(start, end)));
        }
    }

    private static IReadOnlyList<ReliabilitySourceSummary> CompleteEvents(params ReliabilitySourceSummary[] overrides) =>
        Enum.GetValues<ReliabilitySource>().Select(s => overrides.FirstOrDefault(r => r.Source == s) ??
            new(s, ReliabilityQueryState.CompleteRetained, [])).ToArray();

    private static MonitoringResult Observation(MonitoringDuration duration, bool cancelled = false, DateTimeOffset? ended = null)
    {
        var elapsed = TimeSpan.FromMinutes(cancelled ? 1 : (int)duration);
        var end = ended ?? DateTimeOffset.UtcNow;
        int expected = (int)duration * 12, attempted = cancelled ? 12 : expected;
        return new(duration, end - elapsed, end, elapsed, TimeSpan.FromSeconds(5), expected,
            attempted, 0, cancelled, Enum.GetValues<MonitoringMetric>().Select(m =>
            {
                if (m == MonitoringMetric.GpuUtilizationPercent)
                    return new MonitoringMetricSummary(m, MonitoringAvailability.Unavailable, 0, attempted, 0, 0, null,null,null,0);
                double number = m switch { MonitoringMetric.MemoryUsedPercent => 90,
                    MonitoringMetric.CpuPercent => 46, MonitoringMetric.CommitUsedPercent => 62, _ => 0 };
                return new(m, cancelled ? MonitoringAvailability.Partial : MonitoringAvailability.Available,
                    attempted, 0, 0, 0, number, number, number, 100d * attempted / expected);
            }).ToArray());
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public long Ticks { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan duration) { Now += duration; Ticks += duration.Ticks; }
    }

    private static AnalysisResult FreshAnalysis(ViewModelTests.FakeServices host, Clock clock)
    {
        host.Profile.CollectedAt = clock.Now;
        host.Profile.CollectorErrors.Clear();
        host.Profile.Os.Build = 22621;
        host.Profile.Graphics.GameModeEnabled = false;
        host.Profile.Graphics.WindowedOptimizationsEnabled = true;
        host.Profile.Graphics.VrrOptimizationsEnabled = true;
        host.Profile.Displays = [new DisplayInfo { DeviceName = "fixture-display", Width = 1920, Height = 1080,
            CurrentHz = 60, MaxHzAtCurrentResolution = 120, VrrSupported = true }];
        TestProfiles.CaptureSyntheticCurrentDisplays(host.Profile);
        var a = SystemAnalyzer.FromProfile(host.Profile);
        a.Timings.AddRange(new[] { "Windows", "Видеокарты и экраны", "Графические настройки Windows" }
            .Select(name => new CollectorTiming(name, TimeSpan.FromMilliseconds(10), null)));
        return a;
    }

    private (MainViewModel Main, ViewModelTests.FakeServices Host, Monitor Monitor, Clock Clock) Context(string variant = "desktop-rtx")
    {
        var clock = new Clock();
        var monitor = new Monitor { Fixture = (duration, cancelled) => Observation(duration, cancelled, clock.Now) };
        var host = new ViewModelTests.FakeServices(_dir, variant, _ => 16)
        {
            SystemMonitoring = monitor, ReliabilityEvidence = new Evidence(), MonitoringClock = clock,
            Confirm = (_, _) => throw new InvalidOperationException("Scanning must not ask for action confirmation."),
        };
        host.MonitoringAnalysisFixture = _ => Task.FromResult<AnalysisResult?>(FreshAnalysis(host, clock));
        return (new MainViewModel(host), host, monitor, clock);
    }

    private static async Task Complete(MainViewModel main, Monitor monitor)
    {
        var work = main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
        await monitor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        monitor.Release.TrySetResult();
        await work.WaitAsync(TimeSpan.FromSeconds(5));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AttentionPrimaryRunsOnlyIndependentBrainAndPreservesOriginalOwnerEvenIfDriftClears(bool clearDuringRun)
    {
        var (main, host, monitor, clock) = Context();
        // Brain qualifies the actual requested UTC and monotonic interval, not
        // fabricated five-minute summaries returned by an unchanged fake clock.
        monitor.Fixture = (duration,cancelled) =>
        {
            clock.Advance(TimeSpan.FromMinutes(cancelled ? 1 : (int)duration));
            return Observation(duration,cancelled,clock.Now);
        };
        var owner = new TuneSession { Profile = host.Profile, Stage = SessionStage.Analyzed };
        host.Workflow.Store.Save(owner);
        main.Session = owner;
        var path = host.Workflow.Store.PathOf(owner.Id);
        var original = File.ReadAllBytes(path);
        string hags = Targets.Reg(HagsAbFix.Key, "HwSchMode");
        const string unreadable = "fixture-unreadable";
        host.Journal.Append(new ChangeRecord { SessionId=owner.Id, FixId=FixIds.HagsAb, Type=ChangeType.Registry,
            Target=hags, Before=StateValue.DWord(1), After=StateValue.DWord(2) });
        host.Journal.Append(new ChangeRecord { SessionId=owner.Id, FixId=FixIds.PowerSchemePerf, Type=ChangeType.PowerSetting,
            Target=unreadable, Before=StateValue.Str("original"), After=StateValue.Str("applied") });
        host.Map[ChangeType.Registry].Seed(hags, StateValue.DWord(1));
        main.Home.CheckDrift();
        int reads=0, consents=0;
        host.MonitoringAnalysisFixture = _ => { reads++; return Task.FromResult<AnalysisResult?>(null); };
        host.Confirm = (_, copy) => { consents++; Assert.Contains("Только наблюдение",copy); return Task.FromResult(true); };
        try
        {
            Assert.True(main.Home.HasDriftChanges);
            Assert.Contains("Не удалось проверить настроек: 1",main.Home.DriftText);
            Assert.True(main.Home.RestoreDriftCommand.CanExecute(null));
            Assert.False(main.Home.MaximumCommand.CanExecute(null));
            var card = Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
            Assert.Equal("Ускорить",card.Title);
            Assert.Contains("без изменений",card.Hint);
            Assert.True(main.Home.ExecutePrimaryCommand.CanExecute(card));
            var task = main.Home.ExecutePrimaryCommand.ExecuteAsync(card);
            Assert.Equal(MonitoringDuration.Minutes5,await monitor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(main.QuickMonitor.IsRunning);
            if (clearDuringRun)
            {
                host.Map[ChangeType.Registry].Seed(hags,StateValue.DWord(2));
                host.Map[ChangeType.PowerSetting].Seed(unreadable,StateValue.Str("applied"));
                main.Home.CheckDrift();
                Assert.False(main.Home.HasDriftChanges);
                Assert.Null(main.Home.DriftText);
            }
            monitor.Release.TrySetResult();
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1,consents);
            Assert.Equal(1,monitor.Calls);
            Assert.Equal(0,reads);
            Assert.Same(owner,main.Session);
            Assert.Equal(original,File.ReadAllBytes(path));
            Assert.Same(main.Home,main.CurrentPage);
            Assert.True(main.QuickMonitor.HasResult, main.QuickMonitor.StatusText);
            Assert.Equal(1,Assert.IsType<BrainObservationResult>(main.QuickMonitor.BrainObservation).CompletedWindows);
            Assert.False(main.QuickMonitor.HasReviewPlan);
            Assert.False(main.QuickMonitor.ReviewPlanCommand.CanExecute(null));
            Assert.Contains("сессия сохранена",main.QuickMonitor.PlanText);
            Assert.Equal(2,host.Journal.GetAll().Count);
            Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
            if (!clearDuringRun)
            {
                Assert.Equal("Ускорить",main.Home.PrimaryAction!.Title);
                Assert.True(main.Home.RestoreDriftCommand.CanExecute(null));
                main.Home.OpenHistoryCommand.Execute(null);
                Assert.Same(main.History,main.CurrentPage);
                Assert.Same(owner,main.Session);
            }
        }
        finally { monitor.Release.TrySetResult(); main.QuickMonitor.Shutdown(); }
    }

    [Fact]
    public async Task AttentionPrimaryDuringPendingRebootPreservesContinuationAndNeverRestarts()
    {
        var (main, host, monitor, clock) = Context();
        // Brain qualifies the actual requested UTC and monotonic interval, not
        // fabricated five-minute summaries returned by an unchanged fake clock.
        monitor.Fixture = (duration,cancelled) =>
        {
            clock.Advance(TimeSpan.FromMinutes(cancelled ? 1 : (int)duration));
            return Observation(duration,cancelled,clock.Now);
        };
        var owner = new TuneSession { Profile=host.Profile, Stage=SessionStage.AwaitingReboot, RebootRequired=true };
        host.Workflow.Store.Save(owner);
        main.Session=owner;
        var file=host.Workflow.Store.PathOf(owner.Id);
        var original=File.ReadAllBytes(file);
        int reads=0;
        host.MonitoringAnalysisFixture=_=>{ reads++; return Task.FromResult<AnalysisResult?>(null); };
        host.Confirm=(_,copy)=>{ Assert.Contains("Только наблюдение",copy); return Task.FromResult(true); };
        try
        {
            Assert.False(main.Home.CanStartNewSession);
            var card=Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
            Assert.Equal("Ускорить",card.Title);
            Assert.False(main.Home.ShowSecondarySessionAction);
            var before=Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.NextAction);
            Assert.Equal("Как продолжить",before.Title);
            Assert.True(main.Home.ExecuteNextCommand.CanExecute(before));
            var task=main.Home.ExecutePrimaryCommand.ExecuteAsync(card);
            await monitor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            monitor.Release.TrySetResult();
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0,reads);
            Assert.Same(owner,main.Session);
            Assert.Equal(original,File.ReadAllBytes(file));
            Assert.False(host.Restarted);
            Assert.False(main.QuickMonitor.HasReviewPlan);
            Assert.True(main.QuickMonitor.HasResult, main.QuickMonitor.StatusText);
            Assert.Equal(1,Assert.IsType<BrainObservationResult>(main.QuickMonitor.BrainObservation).CompletedWindows);
            Assert.Empty(host.Journal.GetAll());
            var after=Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.NextAction);
            Assert.Equal("Как продолжить",after.Title);
            Assert.True(main.Home.ExecuteNextCommand.CanExecute(after));
            await main.Home.ExecuteNextCommand.ExecuteAsync(after);
            Assert.IsType<ApplyViewModel>(main.CurrentPage);
            Assert.Same(owner,main.Session);
            Assert.Equal(original,File.ReadAllBytes(file));
            Assert.False(host.Restarted);
        }
        finally { monitor.Release.TrySetResult(); main.QuickMonitor.Shutdown(); }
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

    [Fact]
    public async Task ReanalysisWhilePassiveObservationIsRunningKeepsCurrentReportAndExplainsWait()
    {
        var (main, host, monitor, _) = Context();
        var owner = new TuneSession { Profile = host.Profile };
        main.Session = owner;
        var work = main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
        try
        {
            await monitor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            main.NavigateToCommand.Execute(main.Nav[1]);
            Assert.Same(main.Analysis, main.CurrentPage);
            Assert.True(main.Analysis.ReanalyzeCommand.CanExecute(null));
            await main.Analysis.ReanalyzeCommand.ExecuteAsync(null);
            Assert.Same(main.Analysis, main.CurrentPage);
            Assert.Same(owner, main.Session);
            Assert.Contains("Сначала завершите текущую проверку", main.Toast);
            Assert.True(main.QuickMonitor.IsRunning);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
        }
        finally
        {
            main.QuickMonitor.StopCommand.Execute(null);
            monitor.Release.TrySetResult();
            await work.WaitAsync(TimeSpan.FromSeconds(5));
        }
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
        var (main, host, monitor, _) = Context();
        var registryBefore = host.Map[ChangeType.Registry].Snapshot().OrderBy(k => k.Key).ToList();
        await Complete(main, monitor);
        Assert.Equal(1, host.MonitoringAnalyses);
        Assert.Same(main.Home, main.CurrentPage);
        var session = Assert.IsType<Opti.Workflow.Sessions.TuneSession>(main.Session);
        Assert.Equal(Opti.Workflow.Sessions.SessionStage.Analyzed, session.Stage);
        Assert.Empty(session.AppliedFixIds);
        Assert.Empty(session.SelectedFixIds);
        Assert.False(session.AutoMode);
        Assert.False(host.Restarted);
        Assert.Contains("Ничего не изменено", main.QuickMonitor.PlanText);
        Assert.True(session.MonitoringReviewOnly);
        Assert.True(host.Workflow.Store.Load(session.Id)!.MonitoringReviewOnly);
        Assert.True(main.QuickMonitor.HasReviewPlan);
        Assert.True(main.QuickMonitor.ReviewPlanCommand.CanExecute(null));
        var ids = main.QuickMonitor.ReviewedDefaultFixIds!;
        Assert.Equal(2, ids.Count);
        Assert.Contains(FixIds.DisplayMaxHz, ids);
        Assert.Contains(FixIds.GameModeOn, ids);
        Assert.Contains(host.Workflow.BuildPlan(session).Fixes, p => AutoFixPolicy.IsUnattended(p) && !ids.Contains(p.Fix.Id));
        Assert.Contains("Следующий шаг", main.QuickMonitor.ResultText);
        Assert.Empty(host.Journal.GetAll());
        Assert.Equal(registryBefore, host.Map[ChangeType.Registry].Snapshot().OrderBy(k => k.Key).ToList());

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
        Assert.True(ids.SetEquals(main.Strategy.SelectedFixes().Select(f => f.Id)));
        var manual = main.Strategy.OptionalFixes.First();
        manual.IsSelected = true;
        main.Navigate(main.Home);
        main.Navigate(main.Strategy);
        Assert.True(main.Strategy.Fixes.Single(f => f.Id == manual.Id).IsSelected);
        Assert.Empty(host.Journal.GetAll());
        main.QuickMonitor.Shutdown();
    }

    [Theory]
    [InlineData("stability")]
    [InlineData("missing-reliability")]
    [InlineData("incomplete-coverage")]
    [InlineData("no-analysis-receipt")]
    [InlineData("misaligned-clock")]
    public async Task InsufficientOrStabilityEvidenceLeavesMonitorSessionReviewOnlyWithNoDefaults(string issue)
    {
        var (main, host, monitor, clock) = Context();
        switch (issue)
        {
            case "stability":
                host.ReliabilityEvidence = new Evidence { Rows = (_, end) =>
                    CompleteEvents(new ReliabilitySourceSummary(ReliabilitySource.Hardware, ReliabilityQueryState.PartialLimit,
                        [new(17, 1, 1, 1, end)])) }; break;
            case "missing-reliability": host.ReliabilityEvidence = null; break;
            case "incomplete-coverage":
                monitor.Fixture = (d, c) =>
                {
                    var r = Observation(d, c, clock.Now);
                    return r with { Metrics = r.Metrics.Select(m => m.Metric == MonitoringMetric.CpuPercent ?
                        m with { Availability = MonitoringAvailability.Partial, ValidSamples = 40, UnknownSamples = 20, CoveragePercent = 100d * 40 / 60 } : m).ToArray() };
                }; break;
            case "no-analysis-receipt":
                host.MonitoringAnalysisFixture = _ => { var a = FreshAnalysis(host, clock); a.Timings.Clear(); return Task.FromResult<AnalysisResult?>(a); }; break;
            case "misaligned-clock":
                monitor.Fixture = (d, c) => Observation(d, c, clock.Now) with { StartedUtc = clock.Now.AddMinutes(-4) }; break;
        }
        await Complete(main, monitor);
        var s = Assert.IsType<TuneSession>(main.Session);
        Assert.True(s.MonitoringReviewOnly);
        Assert.Contains(host.Workflow.BuildPlan(s).Fixes, AutoFixPolicy.IsUnattended); // base plan has real choices, DEC overrides only defaults
        Assert.Empty(main.QuickMonitor.ReviewedDefaultFixIds!);
        Assert.False(main.QuickMonitor.HasReviewPlan);
        Assert.False(main.QuickMonitor.ReviewPlanCommand.CanExecute(null));
        if (issue == "stability") Assert.Contains("Сначала проверьте стабильность", main.QuickMonitor.PlanText);
        else Assert.Contains("Нет свежих подтверждённых", main.QuickMonitor.PlanText);
        main.Navigate(main.Strategy); // side menu cannot resurrect broad defaults
        Assert.Empty(main.Strategy.SelectedFixes());
        Assert.NotEmpty(main.Strategy.OptionalFixes);
        Assert.False(main.Strategy.ApplyCommand.CanExecute(null));
        // Explicit independent analysis remains the ordinary path, not a transfer of candidate IDs.
        main.Navigate(main.Home);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        var manual = Assert.IsType<TuneSession>(main.Session);
        Assert.False(manual.MonitoringReviewOnly);
        Assert.Null(main.QuickMonitor.ReviewedDefaultFixIdsFor(manual));
        Assert.Empty(main.QuickMonitor.ReviewedDefaultFixIdsFor(s)!);
        Assert.Empty(host.Journal.GetAll());
        main.QuickMonitor.Shutdown();
    }

    [Theory]
    [InlineData("elapsed")]
    [InlineData("backward")]
    [InlineData("jump")]
    [InlineData("mutated-profile")]
    [InlineData("reloaded-owner")]
    public async Task ReceiptExpiresOrInvalidatesAndNeverRevivesOnSameOrRestoredSession(string issue)
    {
        var (main, host, monitor, clock) = Context();
        await Complete(main, monitor);
        var session = Assert.IsType<TuneSession>(main.Session);
        var originalTime = clock.Now;
        var originalTicks = clock.Ticks;
        Assert.NotEmpty(main.QuickMonitor.ReviewedDefaultFixIds!);
        main.QuickMonitor.ReviewPlanCommand.Execute(null);
        Assert.NotEmpty(main.Strategy.SelectedFixes());
        switch (issue)
        {
            case "elapsed": clock.Advance(TimeSpan.FromMinutes(3)); break;
            case "backward": clock.Now = originalTime.AddSeconds(-1); break;
            case "jump": clock.Now = originalTime.AddSeconds(12); break;
            case "mutated-profile": session.Profile!.Graphics.GameModeEnabled = true; break;
            case "reloaded-owner": main.Session = host.Workflow.Store.Load(session.Id); break;
        }
        Assert.Empty(main.QuickMonitor.ReviewedDefaultFixIds!);
        Assert.False(main.QuickMonitor.HasReviewPlan);
        Assert.False(main.Strategy.ApplyCommand.CanExecute(null));
        clock.Now = originalTime;
        clock.Ticks = originalTicks;
        session.Profile!.Graphics.GameModeEnabled = false;
        main.Session = session;
        Assert.Empty(main.QuickMonitor.ReviewedDefaultFixIds!);
        main.Navigate(main.Home);
        main.Navigate(main.Strategy);
        Assert.Empty(main.Strategy.SelectedFixes());
        Assert.Empty(host.Journal.GetAll());
        main.QuickMonitor.Shutdown();
    }

    [Fact]
    public async Task RestoredMonitoringOriginHasNoReceiptButLegacySessionRemainsOrdinary()
    {
        var (main, host, monitor, _) = Context();
        await Complete(main, monitor);
        var s = Assert.IsType<TuneSession>(main.Session);
        var second = new MainViewModel(host) { Session = host.Workflow.Store.Load(s.Id) };
        Assert.True(second.Session!.MonitoringReviewOnly);
        Assert.Empty(second.QuickMonitor.ReviewedDefaultFixIds!);
        second.Navigate(second.Strategy);
        Assert.Empty(second.Strategy.SelectedFixes());
        var ordinary = host.Workflow.StartSession(SystemAnalyzer.FromProfile(host.Profile), UserGoal.MaxFps);
        Assert.DoesNotContain("monitoringReviewOnly", File.ReadAllText(host.Workflow.Store.PathOf(ordinary.Id)), StringComparison.OrdinalIgnoreCase);
        second.Session = host.Workflow.Store.Load(ordinary.Id);
        Assert.False(second.Session!.MonitoringReviewOnly);
        Assert.Null(second.QuickMonitor.ReviewedDefaultFixIds);
        second.Navigate(second.Strategy);
        Assert.NotEmpty(second.Strategy.SelectedFixes());
        main.QuickMonitor.Shutdown();
        second.QuickMonitor.Shutdown();
    }

    [Fact]
    public async Task NewCancelledScanCannotLeaveOldDefaultsOrPublishLateAnalysis()
    {
        var (main, host, monitor, _) = Context();
        await Complete(main, monitor);
        var session = Assert.IsType<TuneSession>(main.Session);
        Assert.NotEmpty(main.QuickMonitor.ReviewedDefaultFixIds!);
        var second = new Monitor();
        host.SystemMonitoring = second;
        var next = main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(main.QuickMonitor.ReviewedDefaultFixIds!);
        main.QuickMonitor.StopCommand.Execute(null);
        await next.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(session, main.Session);
        Assert.Empty(main.QuickMonitor.ReviewedDefaultFixIds!);
        Assert.False(main.QuickMonitor.HasReviewPlan);
        // No late result can resurrect the earlier configuration review.
        second.Release.TrySetResult();
        Assert.Empty(main.QuickMonitor.ReviewedDefaultFixIds!);
        Assert.Empty(host.Journal.GetAll());
        main.QuickMonitor.Shutdown();
    }

    [Fact]
    public async Task StopDuringPendingStaticAnalysisDiscardsLateResultWithoutCreatingReview()
    {
        var (main, host, monitor, clock) = Context();
        var collecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.MonitoringAnalysisFixture = async _ =>
        {
            collecting.TrySetResult();
            await release.Task; // Simulates a provider that finishes after cancellation.
            return FreshAnalysis(host, clock);
        };
        var task = main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
        await monitor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        monitor.Release.TrySetResult();
        await collecting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        main.QuickMonitor.StopCommand.Execute(null);
        release.TrySetResult();
        await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(main.Session);
        Assert.False(main.QuickMonitor.HasReviewPlan);
        Assert.Null(main.QuickMonitor.ReviewedDefaultFixIds);
        Assert.Contains("остановлена", main.QuickMonitor.StatusText);
        Assert.Empty(host.Journal.GetAll());
        main.QuickMonitor.Shutdown();
    }

    [Fact]
    public async Task CurrentExclusionPolicyIntersectsTheReceiptWithoutCreatingNewCandidates()
    {
        var (main, host, monitor, _) = Context();
        await Complete(main, monitor);
        Assert.Contains(FixIds.GameModeOn, main.QuickMonitor.ReviewedDefaultFixIds!);
        host.Settings.ExcludedFixIds.Add(FixIds.GameModeOn);
        var current = main.QuickMonitor.ReviewedDefaultFixIds!;
        Assert.DoesNotContain(FixIds.GameModeOn, current);
        Assert.Contains(FixIds.DisplayMaxHz, current);
        main.QuickMonitor.ReviewPlanCommand.Execute(null);
        Assert.True(current.SetEquals(main.Strategy.SelectedFixes().Select(f => f.Id)));
        main.QuickMonitor.Shutdown();
    }

    [Fact]
    public async Task ExpiryNotifiesUiAndDisablesStaleStrategyWithoutImplicitlyChangingSelections()
    {
        var (main, host, monitor, clock) = Context();
        await Complete(main, monitor);
        main.QuickMonitor.ReviewPlanCommand.Execute(null);
        Assert.True(main.Strategy.ApplyCommand.CanExecute(null));
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        main.QuickMonitor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(QuickMonitorViewModel.HasReviewPlan) && !main.QuickMonitor.HasReviewPlan)
                notified.TrySetResult();
        };
        clock.Advance(TimeSpan.FromMinutes(3));
        await notified.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(main.QuickMonitor.HasReviewPlan);
        Assert.Contains("Нет свежих", main.QuickMonitor.PlanText);
        Assert.False(main.Strategy.ApplyCommand.CanExecute(null));
        Assert.Empty(host.Journal.GetAll());
        main.QuickMonitor.Shutdown();
    }

    [Theory]
    [InlineData(LocalReportOpenResult.Failed)]
    [InlineData(LocalReportOpenResult.NotAccepted)]
    [InlineData(LocalReportOpenResult.Unavailable)]
    public async Task HtmlSaveSucceededEvenWhenRequestedOpenIsNotAccepted(LocalReportOpenResult openResult)
    {
        var monitor = new Monitor();
        var host = new ViewModelTests.FakeServices(_dir, "laptop-optimus", _ => 16)
        {
            SystemMonitoring = monitor, MonitoringReportOpenResult = openResult,
        };
        var main = new MainViewModel(host);
        var work = main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
        await monitor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        monitor.Release.SetResult();
        await work.WaitAsync(TimeSpan.FromSeconds(5));
        await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
        Assert.Empty(host.Opened);
        Assert.Contains("HTML сохранён, но открыть его не удалось", main.Toast);
        Assert.Single(Directory.GetFiles(Path.Combine(host.ReportsDir, "monitoring"), "*.html"));
        Assert.Empty(host.Journal.GetAll());
    }

    [Fact]
    public async Task HtmlFailedSaveDoesNotClaimSavedOrRequestOpen()
    {
        var monitor = new Monitor();
        var host = new ViewModelTests.FakeServices(_dir, "laptop-optimus", _ => 16) { SystemMonitoring = monitor };
        File.WriteAllText(host.ReportsDir, "blocked fixture");
        var main = new MainViewModel(host);
        var work = main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
        await monitor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        monitor.Release.SetResult();
        await work.WaitAsync(TimeSpan.FromSeconds(5));
        await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
        Assert.Empty(host.Opened);
        Assert.Contains("Не удалось сохранить подробный HTML", main.Toast);
        Assert.Equal("blocked fixture", File.ReadAllText(host.ReportsDir));
        Assert.Empty(host.Journal.GetAll());
    }

    [Fact]
    public void NoService_NoMonitorAction()
    {
        var main = new MainViewModel(new ViewModelTests.FakeServices(_dir, "laptop-optimus", _ => 16));
        Assert.False(main.QuickMonitor.CanStart);
        Assert.False(main.QuickMonitor.StartQuickCommand.CanExecute(null));
    }
}
