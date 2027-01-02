using System.Text.Json;
using Opti.Core.Stutter;
using Opti.Measure.Stats;
using Opti.Native;
using Opti.Workflow.Adaptive;
using Opti.Workflow.Adaptive.EcoQos;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Tests;

/// <summary>Actual coordinator and accepted Brain receipt route with deliberately inert ports.
/// No Windows process, real journal, policy write, timer, game or external service is invoked.</summary>
public sealed partial class ClosedLoopTrialCoordinatorTests
{
    private sealed class ManualClock : TimeProvider
    {
        private long _tick=TimeSpan.FromMinutes(10).Ticks;
        private static readonly DateTimeOffset Epoch=new(2032,4,5,0,0,0,TimeSpan.Zero);
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        public override long GetTimestamp()=>_tick;
        public override DateTimeOffset GetUtcNow()=>Epoch.AddTicks(_tick);
        internal void Advance(TimeSpan by)=>_tick+=by.Ticks;
        internal TimeSpan? LastTimerDue;
        public override ITimer CreateTimer(TimerCallback callback,object? state,TimeSpan dueTime,TimeSpan period)
        {
            LastTimerDue=dueTime;
            return base.CreateTimer(callback,state,dueTime,period);
        }
    }

    private static readonly AdaptiveProtectedWorkload Workloads=AdaptiveProtectedWorkload.ActiveBrowser|
        AdaptiveProtectedWorkload.RemoteControl|AdaptiveProtectedWorkload.AudioPlayback|AdaptiveProtectedWorkload.Recording|
        AdaptiveProtectedWorkload.Streaming|AdaptiveProtectedWorkload.ActiveDownloads;
    private static ClosedLoopProtectedMetric[] Metrics(bool regression=false)=>
    [new(AdaptiveAuxMetric.ProtectedBrowserResponseMs,200),new(AdaptiveAuxMetric.RemoteControlInputLatencyMs,regression?31:30),
     new(AdaptiveAuxMetric.RemoteControlUpdateRateHz,30),new(AdaptiveAuxMetric.ProtectedNetworkRttMs,20),new(AdaptiveAuxMetric.ProtectedNetworkLossPercent,0.1),
     new(AdaptiveAuxMetric.ProtectedAudioGlitchesPerMinute,0),new(AdaptiveAuxMetric.ObsRenderLagFramesPerMinute,0),
     new(AdaptiveAuxMetric.ObsEncodeLagFramesPerMinute,0),new(AdaptiveAuxMetric.ObsNetworkDroppedFramesPerMinute,0),
     new(AdaptiveAuxMetric.ObsDeliveredBitrateKbps,6000),new(AdaptiveAuxMetric.ProtectedDownloadThroughputMbps,20)];

    private sealed class FakeSource(ManualClock clock) : IClosedLoopObservationPort, IDisposable
    {
        private readonly Guid _scene=Guid.NewGuid(),_quality=Guid.NewGuid(),_heldRead=Guid.NewGuid();
        internal readonly CancellationTokenSource ScopeLost=new();
        public bool IsReady { get; set; }=true;
        internal bool MissingProtected, InvalidProtectedValue, ReusedBaseline, UnqualifiedPower, MissingTarget, Regression, NoRelief,
            MissingHeldRead, DifferentHeldPost, DifferentHeldRetention, BaselineUnequalSpan, BaselineUnequalIntervals;
        internal ClosedLoopObservationStage? UnequalSpanStage, UnequalIntervalsStage;
        internal TimeSpan AdvanceBeforeDeferredRead;
        internal int BaselineReads, CandidateReads, HoldReads;
        internal TaskCompletionSource<ClosedLoopResourceWindow?>? DeferredRead;
        internal ClosedLoopResourceWindow Make(ClosedLoopTrialScope scope,ClosedLoopObservationStage stage,
            DateTimeOffset start,DateTimeOffset end,long startTick,long endTick,bool post=false)
        {
            IReadOnlyList<ClosedLoopProtectedMetric> quality=Metrics(post&&Regression);
            if(MissingProtected) quality=quality.Where(m=>m.Metric!=AdaptiveAuxMetric.ProtectedNetworkLossPercent).ToArray();
            if(InvalidProtectedValue) quality=quality.Select(m=>m.Metric==AdaptiveAuxMetric.RemoteControlInputLatencyMs?m with {Value=1_000_000_000}:m).ToArray();
            return new(scope,stage,Guid.NewGuid(),_scene,_quality,start,end,startTick,endTick,4,0,
                post?BackgroundEfficiency.EcoQoS:BackgroundEfficiency.SystemManaged,
                IndependentHeldRead:true,SameSceneAndQualityVerified:true,ForegroundContinuityVerified:true,
                PowerContinuousVerified:!UnqualifiedPower,OnAcPower:true,ThermalState:AdaptiveThermalState.IndependentlyCheckedNoThrottle,
                ProtectedScopeVerified:true,ProtectedContinuityVerified:true,TargetDisjointFromProtectedVerified:true,
                OtherAppsUnchangedVerified:true,ProtectedWorkloads:Workloads,SystemBusyPercent:post?(NoRelief?97:88):98,
                GameSharePercent:25,TargetSharePercent:post?5:15,ProtectedMetrics:quality)
            { HeldReadSourceKey=MissingHeldRead?Guid.Empty:post&&(DifferentHeldPost||stage==ClosedLoopObservationStage.Retention&&DifferentHeldRetention)?Guid.NewGuid():_heldRead };
        }
        public ClosedLoopBaseline? TryReadAcceptedBaseline(ClosedLoopTrialScope scope)
        {
            BaselineReads++;var now=clock.GetUtcNow();var tick=clock.GetTimestamp();
            var a=Make(scope,ClosedLoopObservationStage.BaselineFirst,now.AddSeconds(-22),now.AddSeconds(-14),tick-22*TimeSpan.TicksPerSecond,tick-14*TimeSpan.TicksPerSecond);
            var b=Make(scope,ClosedLoopObservationStage.BaselineSecond,now.AddSeconds(-12),now.AddSeconds(-4),tick-12*TimeSpan.TicksPerSecond,tick-4*TimeSpan.TicksPerSecond);
            if(ReusedBaseline)b=b with{CaptureId=a.CaptureId};
            if(BaselineUnequalSpan)b=b with{StartedUtc=b.StartedUtc.AddSeconds(2),StartedTick=b.StartedTick+2*TimeSpan.TicksPerSecond};
            if(BaselineUnequalIntervals)b=b with{CoveredIntervals=b.CoveredIntervals+1};
            return new(a,b,ScopeLost.Token);
        }
        public ValueTask<ClosedLoopResourceWindow?> ObserveAsync(ClosedLoopTrialScope scope,ClosedLoopObservationStage stage,TimeSpan maximumDuration,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if(stage==ClosedLoopObservationStage.Retention)HoldReads++;else CandidateReads++;
            if(DeferredRead is { } deferred)
            {
                clock.Advance(AdvanceBeforeDeferredRead);
                return new ValueTask<ClosedLoopResourceWindow?>(deferred.Task); // ignores cancellation on purpose
            }
            if(MissingTarget)return ValueTask.FromResult<ClosedLoopResourceWindow?>(null); // never count a missing task as zero CPU
            Assert.InRange(maximumDuration,TimeSpan.FromSeconds(6),TimeSpan.FromSeconds(12));
            var start=clock.GetUtcNow();var tick=clock.GetTimestamp();clock.Advance(TimeSpan.FromSeconds(UnequalSpanStage==stage?6:8));
            var value=Make(scope,stage,start,clock.GetUtcNow(),tick,clock.GetTimestamp(),post:true);
            if(UnequalIntervalsStage==stage)value=value with{CoveredIntervals=value.CoveredIntervals+1};
            return ValueTask.FromResult<ClosedLoopResourceWindow?>(value);
        }
        public void Dispose()=>ScopeLost.Dispose();
    }

    private sealed class FakeLease(ManualClock clock,ForegroundGame game) : IEcoQosTrialLeasePort
    {
        private readonly EcoQosOwnerScope _owner=new(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),game.SessionId);
        private EcoQosLeaseHandle? _handle;
        internal int StartupReads, Reviews, Authorizations, Claims, Polls, Restores, Shutdowns;
        internal bool StartupPending, UnconfirmedApply, OriginalAlreadyObserved, RestoreUnconfirmed, WrongGame;
        internal GameReserveRecoveryTrigger? LastRestoreReason;
        internal TimeSpan ClaimedBudget;
        public EcoQosLeaseReceipt ReviewStartup()
        {
            StartupReads++;
            return StartupPending? new(EcoQosLeaseOutcome.RecoveryRequired,EcoQosLeaseReason.StartupIntentPending,PendingJournal:true):new(EcoQosLeaseOutcome.Idle);
        }
        public EcoQosLeaseReview? Review(BackgroundFocusProcess target,TimeSpan duration)
        {
            Reviews++;ClaimedBudget=duration;
            var identity=new ReplayProcessIdentity(WrongGame?game.ProcessId+1:game.ProcessId,game.CreatedFileTime);
            return new(target,new(_owner,identity,true,true),duration,clock.GetUtcNow(),clock.GetTimestamp());
        }
        public EcoQosLeaseConsent? Authorize(EcoQosLeaseReview review,bool explicitlyApproved)
        { Authorizations++;return explicitlyApproved?new(review,clock.GetUtcNow(),clock.GetTimestamp()):null; }
        private EcoQosLeaseReceipt Active()=>new(EcoQosLeaseOutcome.Active,IntentDurable:true,AppliedReadbackConfirmed:true,AppliedReceiptDurable:true,PendingJournal:true);
        public ValueTask<EcoQosLeaseStart> ClaimAndApplyAsync(EcoQosLeaseConsent consent,CancellationToken ct=default)
        {
            Claims++;Assert.Equal(TimeSpan.FromSeconds(60),consent.Review.Duration);
            if(UnconfirmedApply)return ValueTask.FromResult(new EcoQosLeaseStart(null,new(EcoQosLeaseOutcome.RecoveryRequired,EcoQosLeaseReason.ApplyUnconfirmed,IntentDurable:true,PendingJournal:true)));
            _handle=new(Guid.NewGuid(),clock.GetUtcNow().Add(consent.Review.Duration));
            return ValueTask.FromResult(new EcoQosLeaseStart(_handle,Active()));
        }
        public ValueTask<EcoQosLeaseReceipt> PollAsync(EcoQosLeaseHandle lease,GameReserveRecoveryTrigger trigger,CancellationToken ct=default)
        {
            Polls++;Assert.Same(lease,_handle);Assert.Equal(GameReserveRecoveryTrigger.ActiveForeground,trigger);
            if(OriginalAlreadyObserved)
            {
                _handle=null;
                return ValueTask.FromResult(new EcoQosLeaseReceipt(EcoQosLeaseOutcome.OriginalObserved,EcoQosLeaseReason.OriginalVerified,
                    trigger,IntentDurable:true,AppliedReadbackConfirmed:true,AppliedReceiptDurable:true,JournalRetired:true));
            }
            return ValueTask.FromResult(Active());
        }
        public ValueTask<EcoQosLeaseReceipt> RestoreAsync(EcoQosLeaseHandle lease,GameReserveRecoveryTrigger reason)
        {
            Restores++;Assert.Same(lease,_handle);LastRestoreReason=reason;_handle=null;
            return ValueTask.FromResult(RestoreUnconfirmed?
                new EcoQosLeaseReceipt(EcoQosLeaseOutcome.RecoveryRequired,EcoQosLeaseReason.RestoreUnconfirmed,reason,true,true,true,PendingJournal:true):
                new EcoQosLeaseReceipt(EcoQosLeaseOutcome.Restored,EcoQosLeaseReason.OriginalVerified,reason,true,true,true,true,true));
        }
        public ValueTask<EcoQosLeaseReceipt> ShutdownAsync()
        { Shutdowns++;return ValueTask.FromResult(new EcoQosLeaseReceipt(EcoQosLeaseOutcome.Idle)); }
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly ManualClock Clock=new();
        internal readonly CancellationTokenSource OwnerLifetime=new();
        internal readonly ForegroundGame Game=new("Synthetic-Game",900001,12345,1,(nint)101);
        internal readonly BackgroundFocusProcess Target=new(BackgroundFocusApp.Paint,900002,12346,1,(nint)102);
        internal readonly FakeLease Lease;
        internal readonly FakeSource Source;
        internal readonly ClosedLoopTrialCoordinator Coordinator;
        internal readonly ClosedLoopTrialAdmission Admission;
        internal int EligibilityTakes; internal bool OwnerCurrent=true;
        internal Fixture()
        {
            Lease=new(Clock,Game);Source=new(Clock);Coordinator=new(Lease,Source,Clock);
            Admission=NewAdmission(OwnerLifetime.Token);
        }
        internal ClosedLoopTrialAdmission NewAdmission(CancellationToken ownerLifetime)
        {
            var end=Clock.GetUtcNow();var start=end.AddMinutes(-5);
            var rows=Enum.GetValues<MonitoringMetric>().Select(m=>m==MonitoringMetric.GpuUtilizationPercent?
                new MonitoringMetricSummary(m,MonitoringAvailability.Unavailable,0,60,0,0,null,null,null,0):
                new MonitoringMetricSummary(m,MonitoringAvailability.Available,60,0,0,0,20,m==MonitoringMetric.CpuPercent?98:60,100,100)).ToArray();
            var final=new MonitoringResult(MonitoringDuration.Minutes5,start,end,TimeSpan.FromMinutes(5),TimeSpan.FromSeconds(5),60,60,0,false,rows);
            var reliability=new ReliabilityResult(end,start,end,Enum.GetValues<ReliabilitySource>().Select(s=>new ReliabilitySourceSummary(s,ReliabilityQueryState.CompleteRetained,[])).ToArray());
            var brain=new BrainObservationResult(BrainObservationReason.QualifiedSystemEvidence,1,TimeSpan.FromMinutes(5),final,[],false,start,end);
            var report=BrainMonitoringReport.Capture(brain,null,final,reliability,end)!;
            Assert.Equal(BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds,report.Quality);
            var decision=DiagnosticDecisionEngine.Evaluate(new(final,reliability,null,end,DiagnosticDecisionScope.SystemMonitorAll));
            return new(new object(),brain,final,reliability,report,decision,()=>OwnerCurrent,ownerLifetime,Take);
        }
        private bool Take(out ForegroundGame game,out BackgroundFocusProcess target)
        { EligibilityTakes++;game=Game;target=Target;return true; }
        internal ClosedLoopTrialOffer Offer()=>Assert.IsType<ClosedLoopTrialOffer>(Coordinator.Prepare(Admission));
        public void Dispose() { OwnerLifetime.Dispose();Source.Dispose(); }
    }

    [Fact]
    public void Production_unavailable_and_absent_comparator_do_not_consume_eligibility_or_touch_lease()
    {
        Assert.Null(ClosedLoopTrialCoordinator.CreateProduction());
        using var f=new Fixture();f.Source.IsReady=false;
        Assert.Null(f.Coordinator.Prepare(f.Admission));Assert.Null(f.Coordinator.CurrentOffer);
        Assert.Equal(0,f.EligibilityTakes);Assert.Equal(0,f.Lease.Reviews);Assert.Equal(0,f.Lease.Claims);
        Assert.Equal(ClosedLoopTrialPhase.Unavailable,f.Coordinator.Phase);
    }

    [Fact]
    public async Task Approved_exact_owner_two_independent_resource_pairs_and_one_bounded_hold_restore_once()
    {
        using var f=new Fixture();var offer=f.Offer();
        Assert.Same(offer,f.Coordinator.CurrentOffer);Assert.Equal(ClosedLoopTrialApp.Paint,offer.App);
        Assert.Equal(ClosedLoopTrialSetting.EcoQos,offer.Setting);Assert.Equal(60,offer.MaximumTrialSeconds);
        Assert.Equal(0,f.Lease.Claims);Assert.Equal(0,f.Source.CandidateReads);
        var result=await f.Coordinator.ApproveAsync(offer,true);
        Assert.Equal(ClosedLoopTrialOutcome.Completed,result.Outcome);Assert.Equal(ClosedLoopTrialEffect.RepeatedResourceRelief,result.Effect);
        Assert.Equal(ClosedLoopTrialRestoration.Restored,result.Restoration);Assert.True(result.ApplyReadbackConfirmed);
        Assert.True(result.RetainedWithinLease);Assert.Equal(2,result.ComparablePairs);Assert.False(result.PendingJournal);
        Assert.False(result.IsNativeEvidence||result.CanClaimFps||result.CanKeepAutomatically);
        Assert.Equal(1,f.Lease.Authorizations);Assert.Equal(1,f.Lease.Claims);Assert.Equal(1,f.Lease.Restores);
        Assert.Equal(2,f.Source.CandidateReads);Assert.Equal(1,f.Source.HoldReads);Assert.Equal(TimeSpan.FromSeconds(60),f.Lease.ClaimedBudget);
        Assert.False(f.Coordinator.IsActive);Assert.Null(f.Coordinator.CurrentOffer);Assert.Equal(ClosedLoopTrialPhase.Finished,f.Coordinator.Phase);
        Assert.DoesNotContain("Synthetic-Game",JsonSerializer.Serialize(offer));Assert.DoesNotContain("900002",JsonSerializer.Serialize(result));
        Assert.Equal(ClosedLoopTrialOutcome.NotStarted,(await f.Coordinator.ApproveAsync(offer,true)).Outcome);
        Assert.Null(f.Coordinator.Prepare(f.Admission));Assert.Equal(1,f.Lease.Claims);
        f.OwnerCurrent=false;Assert.Null(f.Coordinator.LastReceipt);
    }

    [Theory]
    [InlineData("result")][InlineData("fault")][InlineData("cancelled")]
    public async Task Undrained_comparison_blocks_fresh_owners_without_delaying_restoration(string completion)
    {
        using var f=new Fixture();
        using var nextOwner=new CancellationTokenSource();
        var oldRead=new TaskCompletionSource<ClosedLoopResourceWindow?>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Source.DeferredRead=oldRead;
        var offer=f.Offer();
        var end=f.Clock.GetUtcNow().AddSeconds(8);
        var lateValue=f.Source.Make(offer.Scope,ClosedLoopObservationStage.CandidateFirst,f.Clock.GetUtcNow(),end,
            f.Clock.GetTimestamp(),f.Clock.GetTimestamp()+TimeSpan.FromSeconds(8).Ticks,post:true);
        var active=f.Coordinator.ApproveAsync(offer,true);
        Assert.Equal(1,f.Source.CandidateReads);Assert.False(oldRead.Task.IsCompleted);
        var stopped=await f.Coordinator.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(stopped,await active.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(ClosedLoopTrialOutcome.Stopped,stopped!.Outcome);
        Assert.Equal(ClosedLoopTrialRestoration.Restored,stopped.Restoration);
        Assert.Equal(1,f.Lease.Restores);Assert.False(f.Coordinator.IsActive);
        Assert.False(oldRead.Task.IsCompleted);Assert.True(f.Source.IsReady);

        f.OwnerLifetime.Cancel();
        f.Clock.Advance(TimeSpan.FromMinutes(5));
        var next=f.NewAdmission(nextOwner.Token); // distinct, fresh, nonoverlapping accepted owner
        Assert.Null(f.Coordinator.LastReceipt);
        Assert.Null(f.Coordinator.Prepare(next));Assert.Null(f.Coordinator.CurrentOffer);
        Assert.Equal(1,f.EligibilityTakes);Assert.Equal(1,f.Source.BaselineReads);
        Assert.Equal(1,f.Lease.StartupReads);Assert.Equal(1,f.Lease.Claims);
        Assert.Equal(ClosedLoopTrialOutcome.NotStarted,(await f.Coordinator.ApproveAsync(offer,true)).Outcome);
        Assert.Equal(1,f.Lease.Restores);

        if(completion=="fault")oldRead.SetException(new InvalidOperationException("synthetic late read"));
        else if(completion=="cancelled")oldRead.SetCanceled();
        else oldRead.SetResult(lateValue);
        f.Source.DeferredRead=null;
        var fresh=Assert.IsType<ClosedLoopTrialOffer>(f.Coordinator.Prepare(next));
        Assert.Same(fresh,f.Coordinator.CurrentOffer);Assert.Null(f.Coordinator.LastReceipt);
        Assert.Equal(2,f.EligibilityTakes);Assert.Equal(2,f.Source.BaselineReads);
        Assert.Equal(1,f.Lease.Claims);Assert.Equal(1,f.Lease.Restores);
        Assert.Equal(ClosedLoopTrialOutcome.NotStarted,(await f.Coordinator.ApproveAsync(fresh,false)).Outcome);
        Assert.False(f.Coordinator.IsActive);Assert.Equal(1,f.Lease.Claims);
    }

    [Theory]
    [InlineData("missing-protected")][InlineData("invalid-quality")][InlineData("reused-window")][InlineData("power-unknown")][InlineData("missing-held-reader")]
    public void Missing_or_unqualified_baseline_never_offers_or_authorizes(string scenario)
    {
        using var f=new Fixture();
        if(scenario=="missing-protected")f.Source.MissingProtected=true;
        if(scenario=="invalid-quality")f.Source.InvalidProtectedValue=true;
        if(scenario=="reused-window")f.Source.ReusedBaseline=true;
        if(scenario=="power-unknown")f.Source.UnqualifiedPower=true;
        if(scenario=="missing-held-reader")f.Source.MissingHeldRead=true;
        Assert.Null(f.Coordinator.Prepare(f.Admission));Assert.Equal(0,f.Lease.Reviews);Assert.Equal(0,f.Lease.Claims);
        Assert.Null(f.Coordinator.Prepare(f.Admission));Assert.Equal(1,f.EligibilityTakes);
    }

    [Fact]
    public void Separate_owner_or_startup_pending_never_consumes_or_offers()
    {
        using var f=new Fixture();f.Lease.StartupPending=true;
        Assert.Null(f.Coordinator.Prepare(f.Admission));Assert.True(f.Coordinator.LastReceipt!.PendingJournal);
        Assert.Equal(0,f.EligibilityTakes);Assert.Equal(0,f.Lease.Reviews);Assert.Equal(0,f.Lease.Claims);
        using var other=new Fixture();other.Lease.WrongGame=true;
        Assert.Null(other.Coordinator.Prepare(other.Admission));Assert.Equal(1,other.Lease.Reviews);Assert.Equal(0,other.Lease.Claims);
    }

    [Theory]
    [InlineData("target-missing")][InlineData("protected-regression")][InlineData("target-only-not-relief")][InlineData("different-held-reader")]
    public async Task Post_action_unknown_or_resource_nongain_never_retains_and_restores(string scenario)
    {
        using var f=new Fixture();var offer=f.Offer();
        if(scenario=="target-missing")f.Source.MissingTarget=true;
        if(scenario=="protected-regression")f.Source.Regression=true;
        if(scenario=="target-only-not-relief")f.Source.NoRelief=true;
        if(scenario=="different-held-reader")f.Source.DifferentHeldPost=true;
        var result=await f.Coordinator.ApproveAsync(offer,true);
        Assert.Equal(ClosedLoopTrialRestoration.Restored,result.Restoration);Assert.False(result.RetainedWithinLease);
        Assert.Equal(scenario=="target-only-not-relief"?ClosedLoopTrialEffect.Inconclusive:ClosedLoopTrialEffect.RegressionOrQualityUnconfirmed,result.Effect);
        Assert.Equal(1,f.Lease.Restores);Assert.Equal(0,f.Source.HoldReads);Assert.False(result.CanClaimFps);
        Assert.Equal(scenario=="target-only-not-relief"?2:1,f.Source.CandidateReads);
    }

    [Theory]
    [InlineData(true)][InlineData(false)]
    public void UnequalActualBaselineSamplingCannotOfferAnAction(bool unequalSpan)
    {
        using var f=new Fixture();
        f.Source.BaselineUnequalSpan=unequalSpan;f.Source.BaselineUnequalIntervals=!unequalSpan;
        Assert.Null(f.Coordinator.Prepare(f.Admission));
        Assert.Equal(0,f.Lease.Reviews);Assert.Equal(0,f.Lease.Claims);
        Assert.Null(f.Coordinator.Prepare(f.Admission)); // exact failed admission consumed once
        Assert.Equal(1,f.Source.BaselineReads);
    }

    [Theory]
    [InlineData(2,true)]
    [InlineData(2,false)]
    [InlineData(3,true)]
    [InlineData(3,false)]
    [InlineData(4,true)]
    [InlineData(4,false)]
    public async Task UnequalActualSamplingCannotGrantRetentionOrCreditRelief(int stageValue,bool unequalSpan)
    {
        var stage=(ClosedLoopObservationStage)stageValue;
        using var f=new Fixture();var offer=f.Offer();
        if(unequalSpan)f.Source.UnequalSpanStage=stage;else f.Source.UnequalIntervalsStage=stage;
        var result=await f.Coordinator.ApproveAsync(offer,true);
        Assert.Equal(ClosedLoopTrialEffect.RegressionOrQualityUnconfirmed,result.Effect);
        Assert.False(result.RetainedWithinLease);Assert.Equal(ClosedLoopTrialRestoration.Restored,result.Restoration);
        Assert.Equal(stage==ClosedLoopObservationStage.CandidateFirst?1:2,f.Source.CandidateReads);
        Assert.Equal(stage==ClosedLoopObservationStage.Retention?1:0,f.Source.HoldReads);
        Assert.Equal(1,f.Lease.Claims);Assert.Equal(1,f.Lease.Restores);Assert.False(result.CanClaimFps);
        Assert.Null(f.Coordinator.Prepare(f.Admission)); // no replay/oscillating reapply
    }

    [Theory]
    [InlineData(4,8)][InlineData(12,0)]
    public async Task ActualTrialChargesSynchronousDispatchToSameObservationDeadline(int dispatchSeconds,int remainingSeconds)
    {
        using var f=new Fixture();var offer=f.Offer();
        var pending=new TaskCompletionSource<ClosedLoopResourceWindow?>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Source.DeferredRead=pending;f.Source.AdvanceBeforeDeferredRead=TimeSpan.FromSeconds(dispatchSeconds);
        var active=f.Coordinator.ApproveAsync(offer,true);
        try
        {
            if(remainingSeconds==0)
            {
                // No timer/wait and restoration can finish before a hostile read drains.
                Assert.True(active.IsCompleted);
                Assert.Null(f.Clock.LastTimerDue);
                var receipt=await active;
                Assert.Equal(ClosedLoopTrialEffect.RegressionOrQualityUnconfirmed,receipt.Effect);
                Assert.Equal(ClosedLoopTrialRestoration.Restored,receipt.Restoration);
            }
            else
            {
                Assert.False(active.IsCompleted);
                Assert.Equal(TimeSpan.FromSeconds(remainingSeconds),f.Clock.LastTimerDue);
                var stopped=await f.Coordinator.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(ClosedLoopTrialOutcome.Stopped,stopped!.Outcome);
                Assert.Equal(ClosedLoopTrialRestoration.Restored,stopped.Restoration);
            }
            Assert.False(pending.Task.IsCompleted);
            Assert.Equal(1,f.Source.CandidateReads);Assert.Equal(0,f.Source.HoldReads);Assert.Equal(1,f.Lease.Restores);
            Assert.Null(f.Coordinator.Prepare(f.Admission));
        }
        finally
        {
            // Baseline negative comparator must not leak a fake task/timer even if an assertion fails.
            if(!active.IsCompleted) await f.Coordinator.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            pending.TrySetResult(null);
            await active.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Different_reader_during_approved_hold_downgrades_effect_and_restores()
    {
        using var f=new Fixture();var offer=f.Offer();f.Source.DifferentHeldRetention=true;
        var result=await f.Coordinator.ApproveAsync(offer,true);
        Assert.Equal(ClosedLoopTrialEffect.RegressionOrQualityUnconfirmed,result.Effect);
        Assert.False(result.RetainedWithinLease);Assert.Equal(ClosedLoopTrialRestoration.Restored,result.Restoration);
        Assert.Equal(1,f.Lease.Restores);Assert.Equal(1,f.Source.HoldReads);
    }

    [Fact]
    public async Task Terminal_original_observed_is_not_second_restoration_and_unknown_apply_is_not_replayed()
    {
        using var a=new Fixture();a.Lease.OriginalAlreadyObserved=true;
        var original=await a.Coordinator.ApproveAsync(a.Offer(),true);
        Assert.Equal(ClosedLoopTrialRestoration.OriginalObserved,original.Restoration);Assert.Equal(0,a.Lease.Restores);
        Assert.Equal(0,a.Source.CandidateReads);Assert.False(original.PendingJournal);
        using var b=new Fixture();b.Lease.UnconfirmedApply=true;
        var unknown=await b.Coordinator.ApproveAsync(b.Offer(),true);
        Assert.Equal(ClosedLoopTrialOutcome.RecoveryRequired,unknown.Outcome);Assert.True(unknown.PendingJournal);
        Assert.Equal(0,b.Source.CandidateReads);Assert.Equal(0,b.Lease.Restores);Assert.Equal(1,b.Lease.Claims);
        Assert.Null(b.Coordinator.Prepare(b.Admission));Assert.Equal(1,b.Lease.Claims);
    }

    [Fact]
    public async Task Failed_restoration_never_turns_a_qualified_resource_receipt_into_success()
    {
        using var f=new Fixture();f.Lease.RestoreUnconfirmed=true;
        var result=await f.Coordinator.ApproveAsync(f.Offer(),true);
        Assert.Equal(ClosedLoopTrialOutcome.RecoveryRequired,result.Outcome);Assert.Equal(ClosedLoopTrialRestoration.Unconfirmed,result.Restoration);
        Assert.Equal(ClosedLoopTrialEffect.RegressionOrQualityUnconfirmed,result.Effect);Assert.True(result.PendingJournal);
        Assert.False(result.RetainedWithinLease);Assert.Equal(1,f.Lease.Restores);Assert.Null(f.Coordinator.Prepare(f.Admission));
        var shutdown=await f.Coordinator.ShutdownAsync();Assert.True(shutdown!.PendingJournal);Assert.Equal(1,f.Lease.Restores);
    }
}
