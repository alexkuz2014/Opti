using System.Threading.Channels;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.ViewModels;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

/// <summary>Whole user routes with deterministic local owned fixtures. No production
/// native target, real setting, real frame, browser, network or effect claim.</summary>
public sealed class CoreLoopHomeEndToEndTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("opti-core-loop-e2e-").FullName;
    public void Dispose() => Directory.Delete(_root, true);
    private static readonly TimeSpan Deadline=TimeSpan.FromSeconds(15);
    private static readonly string GameMode=Targets.Reg(@"HKCU\Software\Microsoft\GameBar", "AutoGameModeEnabled");

    private sealed class Clock : TimeProvider
    {
        private readonly DateTimeOffset _epoch = DateTimeOffset.UtcNow.AddMinutes(-5);
        private long _ticks, _realStart;
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        public override long GetTimestamp()
        {
            var start=Interlocked.Read(ref _realStart);
            return Interlocked.Read(ref _ticks)+(start==0?0:global::System.Diagnostics.Stopwatch.GetElapsedTime(start).Ticks);
        }
        // The actual workflow records Apply against wall clock. Freeze only the
        // synthetic five-minute observation, then align both clocks to real elapsed
        // time for approval and independent post-write freshness validation.
        internal void StartRealtime()
        {
            Interlocked.Exchange(ref _ticks,Math.Max(Interlocked.Read(ref _ticks),(DateTimeOffset.UtcNow-_epoch).Ticks));
            Interlocked.Exchange(ref _realStart,global::System.Diagnostics.Stopwatch.GetTimestamp());
        }
        public override DateTimeOffset GetUtcNow()=>_epoch.AddTicks(GetTimestamp());
        internal Task Delay(TimeSpan elapsed,CancellationToken token)
        { token.ThrowIfCancellationRequested(); Advance(elapsed); return Task.CompletedTask; }
        internal void Advance(TimeSpan by)=>Interlocked.Add(ref _ticks,by.Ticks);
    }

    private static MonitoringSample Sample(bool pressure)
    {
        var sample=MonitoringSample.Unknown();
        sample.PowerSource=PowerSourceReading.Ac;
        sample[MonitoringMetric.CpuPercent]=MetricReading.Valid(pressure?95:45);
        sample[MonitoringMetric.MemoryUsedPercent]=MetricReading.Valid(pressure?95:55);
        sample[MonitoringMetric.MemoryAvailableMiB]=MetricReading.Valid(pressure?512:8192);
        sample[MonitoringMetric.CommitUsedPercent]=MetricReading.Valid(pressure?95:55);
        sample[MonitoringMetric.MemoryPagesInputPerSecond]=MetricReading.Valid(pressure?24:0);
        sample[MonitoringMetric.DiskReadOperationsPerSecond]=MetricReading.Valid(pressure?21:0);
        if(pressure) sample[MonitoringMetric.DiskAverageReadLatencyMilliseconds]=MetricReading.Valid(28);
        return sample;
    }

    private sealed class LegacyMonitor(Clock clock,bool invalid=false) : IMonitoringService
    {
        public int Calls;
        public async Task<MonitoringResult> RunAsync(MonitoringDuration duration,IProgress<MonitoringProgress>? progress=null,CancellationToken cancellationToken=default)
        {
            Assert.Equal(MonitoringDuration.Minutes5,duration);
            Calls++;
            var result=await new MonitoringRunner(clock,clock.Delay).RunAsync(duration,
                ()=>Task.FromResult(Sample(false)),progress,cancellationToken);
            return result with { CongestionRadar=invalid?new CongestionRadarSummary([]):null };
        }
    }

    private sealed class Events : IReliabilityEvidenceService
    {
        public Task<ReliabilityResult> ReadAsync(DateTimeOffset start,DateTimeOffset end,CancellationToken cancellationToken=default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new ReliabilityResult(end,start,end,Enum.GetValues<ReliabilitySource>()
                .Select(s=>new ReliabilitySourceSummary(s,ReliabilityQueryState.CompleteRetained,[])).ToArray()));
        }
    }

    private static void Configure(SystemProfile p,bool gameMode)
    {
        p.Os.Build=22621; p.Os.PendingReboot=false;
        p.Device.IsLaptop=false; p.Device.FormFactorUnverified=false;
        p.Thermals.ThrottleObserved=false; p.Power.OnAcPower=true;
        p.Graphics.GameModeEnabled=gameMode; p.Graphics.WindowedOptimizationsEnabled=false;
        p.Graphics.VrrOptimizationsEnabled=true;
        p.Displays=[new(){DeviceName="owned-display",Width=1920,Height=1080,CurrentHz=60,MaxHzAtCurrentResolution=120,VrrSupported=true}];
        TestProfiles.CaptureSyntheticCurrentDisplays(p); p.CollectorErrors.Clear();
    }

    private (MainViewModel Main,ViewModelTests.FakeServices Host,LegacyMonitor Monitor,TuneSession Prior,byte[] Bytes,string Path) Make(
        string condition="settled",bool disagreeReadback=false)
    {
        var clock=new Clock(); var monitor=new LegacyMonitor(clock,condition=="invalid-window");
        var host=new ViewModelTests.FakeServices(_root,"desktop-rtx",_=>throw new InvalidOperationException("No benchmark."))
        { MonitoringClock=clock,SystemMonitoring=monitor,ReliabilityEvidence=new Events() };
        Configure(host.Profile,false);
        host.Map[ChangeType.Registry].Seed(GameMode,StateValue.DWord(0));
        var prior=new TuneSession { CreatedAt=clock.GetUtcNow().AddDays(-1), Profile=host.Profile, Stage=SessionStage.Analyzed };
        if(condition=="settled-compared") { prior.Stage=SessionStage.Compared; prior.Outcome=SessionOutcome.NoEffect; }
        if(condition=="adverse") { prior.Stage=SessionStage.Compared; prior.Outcome=SessionOutcome.Worse; prior.AppliedAt=clock.GetUtcNow().AddHours(-1); }
        if(condition=="unknown") { prior.Stage=SessionStage.Compared; prior.Outcome=SessionOutcome.Unknown; }
        if(condition=="pending") prior.AutomaticApplyPending=true;
        host.Workflow.Store.Save(prior);
        if(condition=="active-journal")
        {
            var hags=Targets.Reg(HagsAbFix.Key,"HwSchMode");
            host.Journal.Append(new ChangeRecord { SessionId=prior.Id, FixId=FixIds.HagsAb, Type=ChangeType.Registry,
                Target=hags,Before=StateValue.DWord(1),After=StateValue.DWord(2) });
            // No drift; an otherwise matching active journal still blocks fresh scope.
            host.Map[ChangeType.Registry].Seed(hags,StateValue.DWord(2));
        }
        var path=host.Workflow.Store.PathOf(prior.Id); var bytes=File.ReadAllBytes(path);
        host.MonitoringAnalysisFixture=_=>
        {
            var profile=TestProfiles.Load("desktop-rtx");
            if(disagreeReadback && host.MonitoringAnalyses>1)
                host.Map[ChangeType.Registry].Seed(GameMode,StateValue.DWord(0)); // external owned fixture change, not an Opti write
            bool mode=host.Map[ChangeType.Registry].Read(GameMode)==StateValue.DWord(1);
            Configure(profile,mode);
            profile.CollectedAt=clock.GetUtcNow();
            var analysis=SystemAnalyzer.FromProfile(profile);
            analysis.Timings.AddRange(new[]{"Windows","Видеокарты и экраны","Графические настройки Windows","Игры"}
                .Select(name=>new CollectorTiming(name,TimeSpan.FromMilliseconds(20),null)));
            return Task.FromResult<AnalysisResult?>(analysis);
        };
        return(new MainViewModel(host),host,monitor,prior,bytes,path);
    }

    private static HomeViewModel.PrimaryActionCard Primary(MainViewModel main)
    {
        Assert.Same(main.Home,main.CurrentPage);
        var card=Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
        Assert.Equal("Ускорить",card.Title); Assert.True(main.Home.ExecutePrimaryCommand.CanExecute(card)); return card;
    }

    private static void NoWrites(ViewModelTests.FakeServices host)
    {
        Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
        Assert.False(host.Restarted);
    }

    [Theory]
    [InlineData("settled",false)]
    [InlineData("settled-compared",true)]
    public async Task ReopenedReadOnlyOrSettledOwnerCanReenterFreshReviewAndOnlyExplicitApplyAndRestoreWrite(string priorKind,bool disagreeReadback)
    {
        var (main,host,monitor,prior,before,path)=Make(priorKind,disagreeReadback);
        try
        {
            await main.InitializeAsync();
            var old=Assert.IsType<TuneSession>(main.Session); Assert.Equal(prior.Id,old.Id); Assert.NotSame(prior,old);
            int consent=0;
            host.Confirm=(_,copy)=>
            {
                consent++; Assert.Same(old,main.Session); Assert.Equal(before,File.ReadAllBytes(path));
                Assert.Contains("Предыдущая сессия",copy); Assert.Contains("отдельн",copy,StringComparison.OrdinalIgnoreCase);
                Assert.Empty(host.Journal.GetAll()); NoWrites(host); return Task.FromResult(true);
            };
            var primary=Primary(main);
            await main.Home.ExecutePrimaryCommand.ExecuteAsync(primary).WaitAsync(Deadline);
            Assert.Equal(1,consent); Assert.Equal(1,monitor.Calls); Assert.Equal(1,host.MonitoringAnalyses);
            var fresh=Assert.IsType<TuneSession>(main.Session);
            Assert.NotSame(old,fresh); Assert.NotEqual(old.Id,fresh.Id); Assert.True(fresh.BrainReviewOnly);
            Assert.Equal(before,File.ReadAllBytes(path)); Assert.Equal(2,host.Workflow.Store.All().Count);
            Assert.True(main.QuickMonitor.HasReviewPlan); Assert.Same(main.Strategy,main.CurrentPage);
            Assert.Empty(host.Journal.GetAll()); NoWrites(host);
            var fix=Assert.Single(main.Strategy.Fixes,f=>f.Id==FixIds.GameModeOn);
            foreach(var row in main.Strategy.Fixes) row.IsSelected=ReferenceEquals(row,fix);
            ((Clock)host.MonitoringClock).StartRealtime();
            // A declined setting confirmation is not permission to write.
            host.Confirm=(_,_)=>Task.FromResult(false);
            await main.Strategy.ApplyCommand.ExecuteAsync(null).WaitAsync(Deadline);
            Assert.Same(main.Strategy,main.CurrentPage); Assert.Empty(host.Journal.GetAll()); NoWrites(host);
            host.Confirm=(_,_)=>Task.FromResult(true);
            await main.Strategy.ApplyCommand.ExecuteAsync(null).WaitAsync(Deadline);
            var page=Assert.IsType<ApplyViewModel>(main.CurrentPage);
            Assert.Same(fresh,main.Session); Assert.Equal(before,File.ReadAllBytes(path));
            var journal=Assert.Single(host.Journal.GetAll());
            Assert.Equal(fresh.Id,journal.SessionId); Assert.Equal(FixIds.GameModeOn,journal.FixId);
            Assert.Equal(StateValue.DWord(0),journal.Before); Assert.Equal(StateValue.DWord(1),journal.After);
            Assert.Equal(StateValue.DWord(disagreeReadback?0u:1u),host.Map[ChangeType.Registry].Read(GameMode));
            Assert.Single(host.Map[ChangeType.Registry].Writes);
            Assert.All(host.Map.Where(x=>x.Key!=ChangeType.Registry),x=>Assert.Empty(x.Value.Writes));
            var receipt=Assert.IsType<AdaptiveRecheckReceipt>(main.QuickMonitor.AdaptiveRecheckForCurrentOwner());
            Assert.Equal(disagreeReadback?AdaptiveRecheckState.SettingsDiffer:AdaptiveRecheckState.VerifiedSettingsOnly,receipt.State);
            Assert.False(receipt.CanClaimPerformanceEffect||receipt.CanKeepAutomatically||receipt.CanRollbackAutomatically);
            Assert.Equal(2,host.MonitoringAnalyses); Assert.Equal(1,monitor.Calls);
            Assert.Contains(receipt.SummaryText,main.QuickMonitor.AdaptiveRecheckText);
            // Existing actual report export retains settings-only/unknown effect evidence.
            main.NavigateToCommand.Execute(main.Nav[0]); Assert.Equal("Ускорить",main.Home.PrimaryAction!.Title);
            await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null).WaitAsync(Deadline);
            string htmlPath=Assert.Single(host.Opened); Assert.True(MonitoringHtmlFile.CanRequestOpen(host.ReportsDir,htmlPath));
            var html=File.ReadAllText(htmlPath);
            Assert.Contains("Повторная проверка настроек",html,StringComparison.OrdinalIgnoreCase);
            Assert.Contains(disagreeReadback?"Обнаружено отличие настроек":"Настройки подтверждены",html,StringComparison.OrdinalIgnoreCase);
            Assert.Contains("эффект",html,StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("owned-display",html,StringComparison.Ordinal);
            Assert.Single(host.Map[ChangeType.Registry].Writes);
#if DEV
            var dev=Assert.Single(host.DevMonitoringReceipts);
            Assert.Same(main.QuickMonitor.BrainObservation?.LastWindow,dev.Result);
            Assert.NotNull(dev.Analysis);
#endif
            // Explicit existing scoped rollback is the sole subsequent setting write
            // on unchanged custody. An externally changed target must be skipped,
            // never overwritten or declared restored.
            main.Navigate(page);
            await page.RollbackCommand.ExecuteAsync(null).WaitAsync(Deadline);
            Assert.Equal(StateValue.DWord(0),host.Map[ChangeType.Registry].Read(GameMode));
            Assert.Equal(disagreeReadback?1:2,host.Map[ChangeType.Registry].Writes.Count);
            Assert.Equal(!disagreeReadback,Assert.Single(host.Journal.GetAll()).RolledBack);
            Assert.Equal(before,File.ReadAllBytes(path)); Assert.False(host.Restarted);
        }
        finally { main.QuickMonitor.Shutdown(); main.Game.Shutdown(); }
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("active-journal")]
    [InlineData("unknown")]
    [InlineData("adverse")]
    [InlineData("invalid-window")]
    [InlineData("decline")]
    [InlineData("owner-roundtrip")]
    public async Task BlockedOrUnqualifiedRepeatCannotSilentlyAcquireNewReview(string condition)
    {
        var (main,host,monitor,prior,before,path)=Make(condition);
        try
        {
            await main.InitializeAsync();
            var old=Assert.IsType<TuneSession>(main.Session); Assert.Equal(prior.Id,old.Id);
            var journalBefore=host.Journal.GetAll().Select(x=>(x.Id,x.RolledBack,x.Before,x.After)).ToArray();
            host.Confirm=(_,_)=>
            {
                if(condition=="owner-roundtrip")
                { main.Session=new TuneSession{Profile=host.Profile}; main.Session=old; }
                return Task.FromResult(condition!="decline");
            };
            await main.Home.ExecutePrimaryCommand.ExecuteAsync(Primary(main)).WaitAsync(Deadline);
            Assert.Same(old,main.Session); Assert.Same(main.Home,main.CurrentPage);
            Assert.Equal(before,File.ReadAllBytes(path)); Assert.Single(host.Workflow.Store.All());
            Assert.Equal(journalBefore,host.Journal.GetAll().Select(x=>(x.Id,x.RolledBack,x.Before,x.After)).ToArray());
            Assert.False(main.QuickMonitor.HasReviewPlan); Assert.Equal(0,host.MonitoringAnalyses);
            Assert.False(main.QuickMonitor.ReviewPlanCommand.CanExecute(null)); NoWrites(host);
            Assert.Equal("Ускорить",main.Home.PrimaryAction!.Title);
            if(condition=="decline") Assert.Equal(0,monitor.Calls);
            else if(condition!="owner-roundtrip") Assert.Equal(1,monitor.Calls);
        }
        finally { main.QuickMonitor.Shutdown(); main.Game.Shutdown(); }
    }

    [Fact]
    public async Task EarlierSavedOwnerChangesDuringConsentInvalidateFreshReviewEvenWithoutSafetyFlagChange()
    {
        var (main,host,monitor,prior,before,path)=Make();
        var earlier=new TuneSession { CreatedAt=prior.CreatedAt.AddDays(-1), Profile=host.Profile,
            Stage=SessionStage.Closed, Outcome=SessionOutcome.NoEffect };
        host.Workflow.Store.Save(earlier);
        var otherPath=host.Workflow.Store.PathOf(earlier.Id);
        var otherBefore=File.ReadAllBytes(otherPath);
        byte[]? changed=null;
        try
        {
            await main.InitializeAsync();
            var old=Assert.IsType<TuneSession>(main.Session); Assert.Equal(prior.Id,old.Id);
            host.Confirm=(_,copy)=>
            {
                Assert.Contains("Предыдущая сессия",copy);
                earlier.SelectedFixIds.Add(FixIds.GameModeOn); // owned fixture history mutation only
                host.Workflow.Store.Save(earlier); changed=File.ReadAllBytes(otherPath);
                return Task.FromResult(true);
            };
            await main.Home.ExecutePrimaryCommand.ExecuteAsync(Primary(main)).WaitAsync(Deadline);
            Assert.NotNull(changed); Assert.False(otherBefore.AsSpan().SequenceEqual(changed));
            Assert.Equal(changed,File.ReadAllBytes(otherPath)); Assert.Equal(before,File.ReadAllBytes(path));
            Assert.Equal(2,host.Workflow.Store.All().Count); Assert.Same(old,main.Session); Assert.Same(main.Home,main.CurrentPage);
            Assert.Equal(1,monitor.Calls); Assert.Equal(0,host.MonitoringAnalyses);
            Assert.False(main.QuickMonitor.HasReviewPlan); Assert.False(main.QuickMonitor.ReviewPlanCommand.CanExecute(null));
            Assert.Empty(host.Journal.GetAll()); NoWrites(host); Assert.Empty(host.Opened);
        }
        finally { main.QuickMonitor.Shutdown(); main.Game.Shutdown(); }
    }

    private sealed class BackgroundMonitor(Clock clock) : IMonitoringService
    {
        internal sealed record Window(TaskCompletionSource<string> Result,TaskCompletionSource Completed);
        internal Channel<Window> Started { get; }=Channel.CreateUnbounded<Window>();
        internal int Calls;
        public async Task<MonitoringResult> RunAsync(MonitoringDuration duration,IProgress<MonitoringProgress>? progress=null,CancellationToken cancellationToken=default)
        {
            Assert.Equal(MonitoringDuration.Minutes5,duration);
            if(Interlocked.Increment(ref Calls)>1) clock.Advance(TimeSpan.FromSeconds(5));
            var window=new Window(new(TaskCreationOptions.RunContinuationsAsynchronously),new(TaskCreationOptions.RunContinuationsAsynchronously));
            Started.Writer.TryWrite(window);
            try
            {
                string outcome=await window.Result.Task.WaitAsync(cancellationToken);
                var result=await new MonitoringRunner(clock,clock.Delay).RunAsync(duration,
                    ()=>Task.FromResult(Sample(outcome=="pressure")),progress,cancellationToken);
                if(outcome=="invalid") result=result with{AttemptedSamples=61};
                return result;
            }
            finally { window.Completed.TrySetResult(); }
        }
        internal Task<Window> NextAsync()=>Started.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
    }

    private static async Task UntilAsync(Func<bool> ready)
    {
        using var limit=new CancellationTokenSource(Deadline);
        while(!ready()) await Task.Delay(10,limit.Token);
    }

    [Fact]
    public async Task ActualBackgroundLoopPublishesRepeatedThenUnconfirmedPressureAndNeverAuthorizesAction()
    {
        var clock=new Clock(); var provider=new BackgroundMonitor(clock);
        var host=new ViewModelTests.FakeServices(_root,"desktop-rtx",_=>throw new InvalidOperationException("No benchmark."))
        { SystemMonitoring=provider, MonitoringClock=clock,
          Confirm=(_,_)=>throw new InvalidOperationException("Background observation is not consent.") };
        var main=new MainViewModel(host); var quick=main.QuickMonitor;
        try
        {
            // Actual startup entry, not a direct recurrence reducer call.
            await main.InitializeAsync(quick.StartStartupObservation);
            var a=await provider.NextAsync(); a.Result.TrySetResult("pressure"); await a.Completed.Task.WaitAsync(Deadline);
            await UntilAsync(()=>quick.RecentFlightRecorderContextForBrain() is not null);
            Assert.Null(quick.RecentFlightRecorderRecurrenceForBrain());
            var b=await provider.NextAsync(); b.Result.TrySetResult("pressure"); await b.Completed.Task.WaitAsync(Deadline);
            await UntilAsync(()=>quick.RecentFlightRecorderRecurrenceForBrain() is { } receipt && receipt.ConsecutiveWindows>=2);
            var repeated=quick.RecentFlightRecorderRecurrenceForBrain()!;
            Assert.Equal(PassivePressureRecurrenceState.RepeatedAcrossWindows,repeated.State);
            Assert.False(repeated.CanAuthorizeAction||repeated.CanClaimCause||repeated.HasTargetFrameEvidence);
            Assert.True(quick.OpenFlightRecorderSummaryCommand.CanExecute(null));
            quick.OpenFlightRecorderSummaryCommand.Execute(null);
            await UntilAsync(()=>quick.StartupObservationSummary?.Contains("последовательных",StringComparison.Ordinal)==true);
            Assert.Contains(repeated.Summary,quick.StartupObservationSummary);
            Assert.False(quick.RecentFlightRecorderContextForBrain()!.CanAuthorizeAction);
            quick.OpenFlightRecorderSummaryCommand.Execute(null);
            var c=await provider.NextAsync(); c.Result.TrySetResult("low"); await c.Completed.Task.WaitAsync(Deadline);
            await UntilAsync(()=>quick.RecentFlightRecorderRecurrenceForBrain() is { } receipt && receipt.State==PassivePressureRecurrenceState.LastCoveredWindowNotConfirmed);
            quick.OpenFlightRecorderSummaryCommand.Execute(null);
            await UntilAsync(()=>quick.StartupObservationSummary?.Contains("не подтвердил повторение",StringComparison.Ordinal)==true);
            Assert.Contains("Это не доказательство улучшения",quick.StartupObservationSummary,StringComparison.Ordinal);
            Assert.False(quick.RecentFlightRecorderContextForBrain()!.CanAuthorizeAction);
            quick.OpenFlightRecorderSummaryCommand.Execute(null);
            var d=await provider.NextAsync(); d.Result.TrySetResult("invalid"); await d.Completed.Task.WaitAsync(Deadline);
            await UntilAsync(()=>quick.RecentFlightRecorderRecurrenceForBrain() is null);
            quick.PauseStartupObservationCommand.Execute(null);
            Assert.Null(quick.RecentFlightRecorderRecurrenceForBrain());
            Assert.Null(quick.RecentFlightRecorderContextForBrain());
            Assert.True(quick.HasFlightRecorderHistory);
            Assert.Null(main.Session); Assert.False(quick.HasResult); Assert.False(quick.HasReviewPlan);
            Assert.Equal(0,host.MonitoringAnalyses); Assert.Empty(host.Journal.GetAll()); NoWrites(host); Assert.Empty(host.Opened);
#if DEV
            Assert.Empty(host.DevMonitoringReceipts);
#endif
        }
        finally { quick.Shutdown(); main.Game.Shutdown(); }
    }

}
