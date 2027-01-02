using Opti.Analysis;
using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.ViewModels;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class PersistentHomeStartupOwnershipTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("opti-persistent-home-owned-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        private long _ticks;
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan span) { Now += span; _ticks += span.Ticks; }
    }

    private sealed class Monitor(Clock clock) : IMonitoringService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public async Task<MonitoringResult> RunAsync(MonitoringDuration duration,
            IProgress<MonitoringProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Assert.Equal(MonitoringDuration.Minutes5, duration);
            Interlocked.Increment(ref Calls);
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            var elapsed = TimeSpan.FromMinutes((int)duration);
            clock.Advance(elapsed);
            var slots = (int)duration * 12;
            return new(duration, clock.Now-elapsed, clock.Now, elapsed, TimeSpan.FromSeconds(5), slots, slots, 0, false,
                Enum.GetValues<MonitoringMetric>().Select(m =>
                {
                    if (m == MonitoringMetric.GpuUtilizationPercent)
                        return new MonitoringMetricSummary(m, MonitoringAvailability.Unavailable, 0, slots, 0, 0, null,null,null,0);
                    double v = m switch { MonitoringMetric.MemoryUsedPercent => 90,
                        MonitoringMetric.CpuPercent => 46, MonitoringMetric.CommitUsedPercent => 62, _ => 0 };
                    return new(m, MonitoringAvailability.Available, slots, 0, 0, 0, v,v,v,100);
                }).ToArray());
        }
    }

    [Theory]
    [InlineData("analyzed")]
    [InlineData("brain-history")]
    [InlineData("applied")]
    [InlineData("rolled-back")]
    [InlineData("failed")]
    [InlineData("reboot")]
    [InlineData("interrupted")]
    [InlineData("drift")]
    public async Task ReopenedOwnerKeepsPersistentPrimaryWithoutOverwritingHistory(string state)
    {
        var clock = new Clock();
        var provider = new Monitor(clock);
        var host = new ViewModelTests.FakeServices(_dir,"desktop-rtx",_=>throw new InvalidOperationException("No benchmark."))
        {
            MonitoringClock = clock, SystemMonitoring = provider,
            ReturnMonitoringAnalysis = true,
            MonitoringAnalysisFixture = _ => throw new InvalidOperationException("Synthetic failed follow-up cannot replace old owner.")
        };
        // Two independent persisted records; initializing the real Home must select
        // the latest open owner, and starting observation must not overwrite either.
        var older = new TuneSession { CreatedAt=clock.Now.AddDays(-1), Profile=host.Profile, Stage=SessionStage.Closed };
        host.Workflow.Store.Save(older);
        var saved = new TuneSession
        {
            CreatedAt=clock.Now, Profile=host.Profile,
            MonitoringReviewOnly=state=="brain-history", BrainReviewOnly=state=="brain-history",
            Stage=state switch { "applied" or "rolled-back" or "failed" => SessionStage.Applied,
                "reboot" => SessionStage.AwaitingReboot, _=>SessionStage.Analyzed },
            Outcome=state=="rolled-back" ? SessionOutcome.RolledBack : SessionOutcome.Unknown,
            AppliedAt=state is "applied" or "rolled-back" or "failed" or "reboot" ? clock.Now : null,
            RebootRequired=state=="reboot", AutomaticApplyPending=state=="interrupted"
        };
        if (state=="failed") saved.FailedFixes.Add("synthetic failure");
        host.Workflow.Store.Save(saved);
        if (state=="drift")
        {
            var hags=Targets.Reg(HagsAbFix.Key,"HwSchMode");
            host.Journal.Append(new ChangeRecord { SessionId=saved.Id, FixId=FixIds.HagsAb, Type=ChangeType.Registry,
                Target=hags, Before=StateValue.DWord(1), After=StateValue.DWord(2) });
            host.Map[ChangeType.Registry].Seed(hags,StateValue.DWord(1));
            host.Journal.Append(new ChangeRecord { SessionId=saved.Id, FixId=FixIds.PowerSchemePerf, Type=ChangeType.PowerSetting,
                Target="fixture-unreadable", Before=StateValue.Str("original"), After=StateValue.Str("applied") });
        }
        var savedPath=host.Workflow.Store.PathOf(saved.Id);
        var oldPath=host.Workflow.Store.PathOf(older.Id);
        var savedBytes=File.ReadAllBytes(savedPath);
        var oldBytes=File.ReadAllBytes(oldPath);
        var recorded=host.Journal.GetAll().Select(r=>r.Id).Order().ToArray();
        bool settled=state is "analyzed" or "brain-history";
        int consents=0;
        host.Confirm=(_,copy)=> { consents++; Assert.Contains(settled?"Предыдущая сессия останется в истории":"Только наблюдение",copy); return Task.FromResult(true); };
        var main = new MainViewModel(host);
        try
        {
            await main.InitializeAsync();
            Assert.Same(main.Home,main.CurrentPage);
            var owner=Assert.IsType<TuneSession>(main.Session);
            Assert.Equal(saved.Id,owner.Id);
            Assert.NotSame(saved,owner); // actual persisted re-open, not an in-memory assignment
            Assert.Equal(savedBytes,File.ReadAllBytes(savedPath));
            Assert.False(main.QuickMonitor.HasReviewPlan);
            var primary=Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
            Assert.Equal("Ускорить",primary.Title);
            Assert.True(main.Home.ExecutePrimaryCommand.CanExecute(primary));
            var next=main.Home.NextAction;
            var work=main.Home.ExecutePrimaryCommand.ExecuteAsync(primary);
            await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(main.QuickMonitor.IsRunning);
            Assert.False(main.Home.ExecutePrimaryCommand.CanExecute(primary));
            if(next is not null)
            {
                Assert.False(main.Home.ExecuteNextCommand.CanExecute(next));
                await main.Home.ExecuteNextCommand.ExecuteAsync(next);
                Assert.Same(main.Home,main.CurrentPage);
            }
            Assert.Same(owner,main.Session);
            provider.Release.TrySetResult();
            await work.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1,consents);
            Assert.Equal(1,provider.Calls);
            Assert.Equal(settled?1:0,host.MonitoringAnalyses); // the permitted read failed; old owner remains exact
            Assert.Same(owner,main.Session);
            Assert.Same(main.Home,main.CurrentPage);
            Assert.True(main.QuickMonitor.HasResult,main.QuickMonitor.StatusText);
            Assert.False(main.QuickMonitor.HasReviewPlan);
            Assert.False(main.QuickMonitor.ReviewPlanCommand.CanExecute(null));
            Assert.Equal("Ускорить",main.Home.PrimaryAction!.Title);
            Assert.True(main.Home.ExecutePrimaryCommand.CanExecute(main.Home.PrimaryAction));
            Assert.Equal(savedBytes,File.ReadAllBytes(savedPath));
            Assert.Equal(oldBytes,File.ReadAllBytes(oldPath));
            Assert.Equal(2,host.Workflow.Store.All().Count);
            Assert.Equal(recorded,host.Journal.GetAll().Select(r=>r.Id).Order().ToArray());
            Assert.All(host.Journal.GetAll(),r=>Assert.False(r.RolledBack));
            Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
            Assert.False(host.Restarted);
            Assert.Empty(host.Opened);
            if (state=="reboot")
            {
                Assert.False(main.Home.ShowSecondarySessionAction); // no duplicate continuation button
                var continuation=Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.NextAction);
                Assert.Equal("Как продолжить",continuation.Title);
                Assert.True(main.Home.ExecuteNextCommand.CanExecute(continuation));
                await main.Home.ExecuteNextCommand.ExecuteAsync(continuation);
                Assert.IsType<ApplyViewModel>(main.CurrentPage);
                Assert.Same(owner,main.Session);
                Assert.Equal(savedBytes,File.ReadAllBytes(savedPath));
                Assert.Equal(oldBytes,File.ReadAllBytes(oldPath));
                Assert.False(host.Restarted);
            }
        }
        finally { provider.Release.TrySetResult(); main.QuickMonitor.Shutdown(); main.Game.Shutdown(); }
    }

    [Fact]
    public async Task UnreadableStartupStillAllowsOnlyIndependentObservationAndKeepsSavedFiles()
    {
        var clock=new Clock(); var provider=new Monitor(clock);
        var host=new ViewModelTests.FakeServices(_dir,"desktop-rtx",_=>throw new InvalidOperationException("No benchmark."))
        {
            MonitoringClock=clock, SystemMonitoring=provider,
            MonitoringAnalysisFixture=_=>throw new InvalidOperationException("No new plan during recovery.")
        };
        host.Confirm=(_,copy)=> { Assert.Contains("Только наблюдение",copy); return Task.FromResult(true); };
        var saved=new TuneSession { Profile=host.Profile, Stage=SessionStage.AwaitingReboot, RebootRequired=true };
        host.Workflow.Store.Save(saved);
        var path=host.Workflow.Store.PathOf(saved.Id); var bytes=File.ReadAllBytes(path);
        var interrupted=host.Workflow.Store.PathOf("fixture-incomplete")+".tmp";
        File.WriteAllText(interrupted,"owned test pending bytes");
        var unfinished=File.ReadAllBytes(interrupted);
        var main=new MainViewModel(host);
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(()=>main.InitializeAsync());
            Assert.NotNull(main.Home.HistoryIssue);
            Assert.Null(main.Session);
            var card=Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
            Assert.Equal("Ускорить",card.Title);
            Assert.True(main.Home.ExecutePrimaryCommand.CanExecute(card));
            var work=main.Home.ExecutePrimaryCommand.ExecuteAsync(card);
            await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            provider.Release.TrySetResult();
            await work.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(main.Session);
            Assert.Same(main.Home,main.CurrentPage);
            Assert.NotNull(main.Home.HistoryIssue);
            Assert.True(main.QuickMonitor.HasResult,main.QuickMonitor.StatusText);
            Assert.False(main.QuickMonitor.HasReviewPlan);
            Assert.Equal(0,host.MonitoringAnalyses);
            Assert.Equal(bytes,File.ReadAllBytes(path));
            Assert.Equal(unfinished,File.ReadAllBytes(interrupted));
            Assert.Single(host.Workflow.Store.All());
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
            Assert.False(host.Restarted);
            Assert.Equal("Ускорить",main.Home.PrimaryAction!.Title);
        }
        finally { provider.Release.TrySetResult(); main.QuickMonitor.Shutdown(); main.Game.Shutdown(); }
    }

}
