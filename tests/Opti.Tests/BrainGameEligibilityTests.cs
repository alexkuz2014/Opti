using System.Text.Json;
using Opti.Native;
using Opti.Workflow.Game;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

[Collection("BrainGameEligibilityLane")]
public sealed class BrainGameEligibilityTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static MonitoringSample Passive(double value = 95)
    {
        var s = MonitoringSample.Unknown();
        s[MonitoringMetric.CpuPercent] = MetricReading.Valid(value);
        return s;
    }

    private static MonitoringResult WindowResult(int attempted = 60, bool cancelled = false) =>
        new(MonitoringDuration.Minutes5,DateTimeOffset.UnixEpoch,DateTimeOffset.UnixEpoch.AddMinutes(5),
            TimeSpan.FromMinutes(5),Interval,60,attempted,60-attempted,cancelled,[]);
    private static BrainObservationResult BrainResult(MonitoringResult window, BrainObservationReason reason = BrainObservationReason.QualifiedSystemEvidence) =>
        new(reason,1,TimeSpan.FromMinutes(5),window,[],false);

    private static async Task<BrainGameEligibilityOutcome> Run(GameCpuFixture fixture, Action<int>? atSlot = null,
        CancellationToken runToken = default, CancellationToken ownerToken = default, bool confirm = true,
        Func<MonitoringResult,BrainObservationResult>? terminal = null)
    {
        using var observer = new BrainGameEligibilityObserver(fixture.Clock,fixture,runToken,ownerToken);
        var window = observer.BeginWindow(0);
        for (int i=0;i<60;i++)
        {
            fixture.Clock.Ticks=Interval.Ticks*i;
            atSlot?.Invoke(i);
            observer.ObserveAcceptedSlot(window,i,Passive(),fixture.Clock.GetTimestamp());
            if (observer.PendingRead is { } pending) await pending.WaitAsync(Deadline);
        }
        fixture.Clock.Ticks=TimeSpan.FromMinutes(5).Ticks;
        var result=WindowResult();
        observer.RecordWindowResult(window,result);
        if(confirm) observer.ConfirmAcceptedWindow(result);
        return observer.Complete(terminal?.Invoke(result) ?? BrainResult(result));
    }

    [Fact]
    public async Task ActualReadOnlyAdapterProducesAnonymousFreshCandidateAfterRepeatedQualifiedSameTargetSlots()
    {
        var f=new GameCpuFixture();
        var outcome=await Run(f,i=>f.Foreground=i>=56);
        var r=outcome.Receipt;
        Assert.Equal(BrainGameEligibilityState.CandidateObserved,r.State);
        Assert.Equal(60,r.PlannedSlots);
        Assert.Equal(60,r.ObservedPassiveSlots);
        Assert.Equal(60,r.CpuCoveredPassiveSlots);
        Assert.Equal(60,r.AttemptedNativeReads);
        Assert.Equal(4,r.ValidNativeSnapshots);
        Assert.Equal(56,r.UnavailableNativeReads);
        Assert.Equal(0,r.DiscardedNativeReads);
        Assert.Equal(0,r.OverlapSkippedSlots);
        Assert.Equal(BrainGameEligibilityRole.Paint,r.CandidateRole);
        Assert.Equal(3,r.ConsecutivePressureIntervals);
        Assert.Equal(95,r.MinimumTotalCpuPercent);
        Assert.Equal(20,r.MinimumBackgroundShareOfTotalCpuPercent);
        Assert.False(r.CanAuthorizeAction);
        Assert.False(r.CanMeasurePerformanceEffect);
        Assert.False(r.ProtectedWorkloadQualityKnown);
        Assert.Empty(f.Writes);
        Assert.Equal(0,f.Opens);
        Assert.Equal(0,f.Reviews);
        string json=JsonSerializer.Serialize(outcome);
        Assert.DoesNotContain("cs2",json,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ProcessId",json,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CreatedFileTime",json,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("2000000001",json);
        Assert.DoesNotContain("\"Candidate\":",json);
        using var candidate=Assert.IsType<BrainGameEligibilityReviewCapability>(outcome.Candidate);
        Assert.True(candidate.TryTakeForReview(out var game,out var target));
        Assert.Equal(f.Game,game);
        Assert.Equal(f.Identity,target);
        Assert.False(candidate.TryTakeForReview(out _,out _));
    }

    [Theory]
    [InlineData("foreground")]
    [InlineData("foregroundReuse")]
    [InlineData("optionalReuse")]
    [InlineData("ambiguous")]
    [InlineData("idle")]
    [InlineData("noGameCpu")]
    [InlineData("protected")]
    [InlineData("browser")]
    [InlineData("unknown")]
    [InlineData("late")]
    public async Task BrokenOrUnqualifiedFinalIntervalsCannotRetainCandidate(string scenario)
    {
        var f=new GameCpuFixture();
        var extra = new BackgroundFocusProcess(BackgroundFocusApp.Photos,2_000_000_003,33,1,300);
        var outcome=await Run(f,i=>
        {
            f.Foreground=true;
            if(i!=59)return;
            switch(scenario)
            {
                case "foreground": f.Foreground=false;break;
                case "foregroundReuse": f.Game=f.Game with { CreatedFileTime = 999 };break;
                case "optionalReuse": f.Identity=f.Identity with { CreatedFileTime = 999 };break;
                case "ambiguous": f.Modify=s=>s with { Background = [..s.Background,new(extra,s.At.Ticks*2)] };break;
                case "idle": f.Modify=s=>s with { IdleTicks = s.At.Ticks*2 };break;
                case "noGameCpu": f.Modify=s=>s with { GameTicks = 0 };break;
                case "protected": f.Game=f.Game with { Name="obs64" };break;
                case "browser": f.Game=f.Game with { Name="chrome" };break;
                case "unknown": f.Game=f.Game with { Name="unrecognized-game" };break;
                case "late": f.Modify=s=>{f.Clock.Ticks+=TimeSpan.FromMilliseconds(251).Ticks;return s;};break;
            }
        });
        Assert.Equal(BrainGameEligibilityState.NoCandidate,outcome.Receipt.State);
        Assert.Null(outcome.Receipt.CandidateRole);
        Assert.Null(outcome.Receipt.MinimumTotalCpuPercent);
        Assert.Null(outcome.Candidate);
        Assert.Empty(f.Writes);
        Assert.Equal(0,f.Opens);
        if(scenario=="late") Assert.Equal(1,outcome.Receipt.DiscardedNativeReads);
    }

    [Theory]
    [InlineData("twoEligible")]
    [InlineData("zeroCpu")]
    [InlineData("zeroOptional")]
    [InlineData("lowSystemCpu")]
    public async Task ConsistentlyAmbiguousOrZeroOrLowCpuNeverClaimsRepeatedPressure(string scenario)
    {
        var f=new GameCpuFixture();
        var extra = new BackgroundFocusProcess(BackgroundFocusApp.Photos,2_000_000_003,33,1,300);
        f.Modify=s=>scenario switch
        {
            "twoEligible" => s with { Background = [..s.Background,new(extra,s.At.Ticks*2)] },
            "zeroCpu" => s with { GameTicks=0 },
            "zeroOptional" => s with { Background=[new(f.Identity,0)] },
            "lowSystemCpu" => s with { IdleTicks=s.At.Ticks*5,GameTicks=s.At.Ticks*2 },
            _ => s
        };
        var r=await Run(f);
        Assert.Equal(BrainGameEligibilityState.NoCandidate,r.Receipt.State);
        Assert.Equal(60,r.Receipt.ValidNativeSnapshots);
        Assert.Null(r.Receipt.CandidateRole);
        Assert.Null(r.Candidate);
        Assert.Empty(f.Writes);
    }

    [Fact]
    public async Task SourceClockDiscontinuityResetsEvenIfRawCounterDeltasLookEligible()
    {
        var f=new GameCpuFixture();
        var r=await Run(f,i=>
        {
            if(i==59)f.Modify=s=>s with { At=s.At+TimeSpan.FromSeconds(1) };
        });
        Assert.Equal(60,r.Receipt.ValidNativeSnapshots);
        Assert.Equal(BrainGameEligibilityState.NoCandidate,r.Receipt.State);
        Assert.Null(r.Candidate);
    }

    [Fact]
    public async Task TimeGapAndMissingPassiveCpuDoNotTriggerNewReadOrRetainEarlierPressure()
    {
        var f=new GameCpuFixture();
        using var observer=new BrainGameEligibilityObserver(f.Clock,f,default,default);
        var w=observer.BeginWindow(0);
        for(int i=0;i<60;i++)
        {
            f.Clock.Ticks=Interval.Ticks*i;
            if(i==58) continue; // omitted slot invalidates the run
            var passive=i==59 ? MonitoringSample.Unknown() : Passive();
            observer.ObserveAcceptedSlot(w,i,passive,f.Clock.GetTimestamp());
            if(observer.PendingRead is { } p)await p.WaitAsync(Deadline);
        }
        f.Clock.Ticks=TimeSpan.FromMinutes(5).Ticks;
        var window = WindowResult(59);
        observer.RecordWindowResult(w,window);observer.ConfirmAcceptedWindow(window);
        var r=observer.Complete(BrainResult(window));
        Assert.Equal(BrainGameEligibilityState.NoCandidate,r.Receipt.State);
        Assert.Equal(59,r.Receipt.ObservedPassiveSlots);
        Assert.Equal(58,r.Receipt.CpuCoveredPassiveSlots);
        Assert.Equal(58,r.Receipt.AttemptedNativeReads);
        Assert.Null(r.Candidate);
        Assert.Equal(58,f.Samples);
    }

    [Fact]
    public async Task ExactAcceptedWindowAndOwnerLifetimeAreMandatoryAndCapabilityExpires()
    {
        var f=new GameCpuFixture();
        var unconfirmed=await Run(f,confirm:false);
        Assert.Equal(BrainGameEligibilityState.UnconfirmedWindow,unconfirmed.Receipt.State);
        Assert.Null(unconfirmed.Candidate);
        var wrongWindow=await Run(new GameCpuFixture(),terminal:_=>BrainResult(WindowResult()));
        Assert.Equal(BrainGameEligibilityState.UnconfirmedWindow,wrongWindow.Receipt.State);
        Assert.Null(wrongWindow.Candidate);
        using var owner=new CancellationTokenSource();
        var ending=await Run(new GameCpuFixture(),ownerToken:owner.Token);
        using var capability=Assert.IsType<BrainGameEligibilityReviewCapability>(ending.Candidate);
        owner.Cancel();
        Assert.False(capability.TryTakeForReview(out _,out _));
        var expiredFixture=new GameCpuFixture();
        var expired=await Run(expiredFixture);
        using var expiredCapability=Assert.IsType<BrainGameEligibilityReviewCapability>(expired.Candidate);
        expiredFixture.Clock.Ticks+=TimeSpan.FromSeconds(6).Ticks; // last native read was 5s before terminal
        Assert.False(expiredCapability.TryTakeForReview(out _,out _));
        using var run=new CancellationTokenSource();
        run.Cancel();
        var cancelled=await Run(new GameCpuFixture(),runToken:run.Token);
        Assert.Equal(BrainGameEligibilityState.Cancelled,cancelled.Receipt.State);
        Assert.Equal(0,cancelled.Receipt.AttemptedNativeReads);
        Assert.Null(cancelled.Candidate);
    }

    [Fact]
    public async Task ActualBlockedReadDoesNotBlockPassivePathAndLeaseSurvivesObserverDisposal()
    {
        using var f=new BlockedSource();
        var c=new GameCpuFixture.Timer();
        using var first=new BrainGameEligibilityObserver(c,f,default,default);
        var firstWindow=first.BeginWindow(0);
        var sample=Passive();
        first.ObserveAcceptedSlot(firstWindow,0,sample,0);
        var pending=Assert.IsAssignableFrom<Task>(first.PendingRead);
        try
        {
            await f.Started.Task.WaitAsync(Deadline);
            c.Ticks=Interval.Ticks;
            first.ObserveAcceptedSlot(firstWindow,1,sample,c.Ticks);
            Assert.Null(first.PendingRead);
            Assert.Equal(1,f.Calls);
            Assert.Equal(95,sample[MonitoringMetric.CpuPercent].Value);
            first.Dispose();
            using var next=new BrainGameEligibilityObserver(c,f,default,default);
            var nextWindow=next.BeginWindow(c.Ticks);
            next.ObserveAcceptedSlot(nextWindow,0,sample,c.Ticks);
            Assert.Null(next.PendingRead);
            Assert.Equal(1,f.Calls);
        }
        finally { f.Release.Set(); await pending.WaitAsync(Deadline); }
        // No callback can publish the old late result. Another already accepted slot can use the lane.
        var after=new GameCpuFixture();
        using var final=new BrainGameEligibilityObserver(after.Clock,after,default,default);
        var finalWindow=final.BeginWindow(0);
        final.ObserveAcceptedSlot(finalWindow,0,Passive(),0);
        await Assert.IsAssignableFrom<Task>(final.PendingRead).WaitAsync(Deadline);
        Assert.Equal(1,after.Samples);
    }

    private sealed class BlockedSource : IProcessControl, IDisposable
    {
        internal readonly TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim Release=new();
        internal int Calls;
        public IReadOnlyList<ProcInfo> List() => throw new InvalidOperationException("No broad enumeration");
        public GameCpuSnapshot? ReadGameCpu(Func<string,bool> isGame,bool includeTargets)
        {
            Interlocked.Increment(ref Calls);
            Started.TrySetResult(); Release.Wait();
            return null;
        }
        public void Dispose()=>Release.Dispose();
    }
}
