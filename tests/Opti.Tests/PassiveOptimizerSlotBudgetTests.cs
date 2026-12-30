using Opti.Workflow.Adaptive;

namespace Opti.Tests;

public sealed class PassiveOptimizerSlotBudgetTests
{
    private sealed class Clock : TimeProvider
    {
        private long ticks;
        internal long Frequency=TimeSpan.TicksPerSecond;
        internal bool FailNextTimer,FailNextTimestamp;
        internal double AdvanceAfterNextRead;
        public override long TimestampFrequency=>Frequency;
        public override long GetTimestamp()
        {
            if(FailNextTimestamp){FailNextTimestamp=false;throw new InvalidOperationException("fixture clock");}
            long result=ticks;
            if(AdvanceAfterNextRead!=0){double delta=AdvanceAfterNextRead;AdvanceAfterNextRead=0;Advance(delta);}
            return result;
        }
        public override ITimer CreateTimer(TimerCallback callback,object? state,TimeSpan dueTime,TimeSpan period)
        {
            if(FailNextTimer){FailNextTimer=false;throw new InvalidOperationException("fixture timer");}
            return base.CreateTimer(callback,state,dueTime,period);
        }
        internal void Advance(double seconds)=>ticks+=TimeSpan.FromSeconds(seconds).Ticks;
        // Real timeout cancellation is exercised separately by using TimeProvider.System.
    }
    private static PassiveOptimizerSample Slot(Clock c,int sequence,double? cpu=20,double? commit=30,
        double? available=8192,double? queue=0,double? readOps=0,double? writeOps=0,
        double? readLatency=null,double? writeLatency=null) =>
        new(sequence,c.GetTimestamp(),cpu,commit,available,queue,readOps,writeOps,readLatency,writeLatency);
    private static (Clock clock,PassiveOptimizerSlotBudget budget) Warm(double cpu=20)
    {
        var c=new Clock(); var b=new PassiveOptimizerSlotBudget(c);
        for(int i=0;i<3;i++){ b.Observe(Slot(c,i,cpu)); if(i!=2)c.Advance(5); }
        return(c,b);
    }

    [Fact]
    public void ForecastDefersRisingPressureBeforeActualThreshold()
    {
        var c=new Clock(); var b=new PassiveOptimizerSlotBudget(c);
        b.Observe(Slot(c,0,20));c.Advance(5);b.Observe(Slot(c,1,40));c.Advance(5);
        b.Observe(Slot(c,2,60)); // current CPU 60, adverse predicted >65.
        Assert.Equal(PassiveOptimizerOutcome.PredictedContention,b.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.ComputeChunk));
    }

    [Fact]
    public void SeparateHysteresisForDiskAndCompute()
    {
        var(c,b)=Warm(60);
        Assert.Equal(PassiveOptimizerOutcome.Completed,b.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.ComputeChunk));
        Assert.Equal(PassiveOptimizerOutcome.PredictedContention,b.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.DiskChunk));
        c.Advance(5);b.Observe(Slot(c,3,20));
        Assert.Equal(PassiveOptimizerOutcome.Warming,b.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.DiskChunk));
        c.Advance(5);b.Observe(Slot(c,4));c.Advance(5);b.Observe(Slot(c,5));
        Assert.Equal(PassiveOptimizerOutcome.Completed,b.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.DiskChunk));
    }

    [Fact]
    public void ReplayGapAndStalenessNeverGrantPermission()
    {
        var(c,b)=Warm(); c.Advance(5.1);
        Assert.Equal(PassiveOptimizerOutcome.UnknownOrStale,b.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.ComputeChunk));
        b.Observe(Slot(c,4));
        Assert.Equal(PassiveOptimizerOutcome.Warming,b.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.ComputeChunk));
        b.Observe(Slot(c,4));
        Assert.Equal(PassiveOptimizerOutcome.UnknownOrStale,b.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.ComputeChunk));
        c.Advance(5);b.Observe(Slot(c,5));
        Assert.Equal(PassiveOptimizerOutcome.Warming,b.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.ComputeChunk));
    }

    [Fact]
    public async Task UnknownLatencyUnderActiveIoAndInvalidNumbersNeverRun()
    {
        var(c,b)=Warm();c.Advance(5);b.Observe(Slot(c,3,readOps:1,readLatency:null));
        int calls=0;
        var r=await b.TryRunAsync<string>(PassiveOptimizerOwnWork.DiskChunk,_=>{calls++;return Task.FromResult<string?>("x");},default);
        Assert.Equal(PassiveOptimizerOutcome.UnknownOrStale,r.Outcome);Assert.Equal(0,calls);
        c.Advance(5);b.Observe(Slot(c,4,cpu:double.NaN));
        Assert.Equal(PassiveOptimizerOutcome.UnknownOrStale,b.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.ComputeChunk));
    }

    [Fact]
    public async Task PressureRevokesActualOwnedCallbackAndLeaseDrainsBeforeNext()
    {
        var(c,b)=Warm();
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drain=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken workerToken=default;
        var running=b.TryRunAsync<string>(PassiveOptimizerOwnWork.ComputeChunk,async ct=>{
            workerToken=ct;entered.SetResult();await drain.Task;return "late";
        },default);
        await entered.Task;
        c.Advance(5);b.Observe(Slot(c,3,95));
        Assert.True(workerToken.IsCancellationRequested);
        var busy=await b.TryRunAsync<string>(PassiveOptimizerOwnWork.ComputeChunk,_=>throw new Exception("must not run"),default);
        Assert.Equal(PassiveOptimizerOutcome.Busy,busy.Outcome);
        drain.SetResult();
        var result=await running;
        Assert.Equal(PassiveOptimizerOutcome.Cancelled,result.Outcome);Assert.Null(result.Value);
        Assert.Equal(PassiveOptimizerOutcome.PredictedContention,b.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.ComputeChunk));
    }

    [Fact]
    public async Task CompletedAndOverBudgetOwnCallsHaveSeparateReceipts()
    {
        var(c,b)=Warm();
        var result=await b.TryRunAsync<string>(PassiveOptimizerOwnWork.ComputeChunk,_=>Task.FromResult<string?>("done"),default);
        Assert.Equal(PassiveOptimizerOutcome.Completed,result.Outcome);Assert.Equal("done",result.Value);
        var duplicate=await b.TryRunAsync<string>(PassiveOptimizerOwnWork.ComputeChunk,_=>throw new Exception("no second grant"),default);
        Assert.Equal(PassiveOptimizerOutcome.SlotConsumed,duplicate.Outcome);
        c.Advance(5);b.Observe(Slot(c,3));
        var slow=await b.TryRunAsync<string>(PassiveOptimizerOwnWork.ComputeChunk,_=>{
            c.Advance(.251);return Task.FromResult<string?>("discard");
        },default);
        Assert.Equal(PassiveOptimizerOutcome.Exceeded,slow.Outcome);Assert.Null(slow.Value);
    }

    [Fact]
    public async Task TimerSetupFailureConsumesSlotAndReleasesLease()
    {
        var(c,b)=Warm();c.FailNextTimer=true;int calls=0;
        var failed=await b.TryRunAsync<string>(PassiveOptimizerOwnWork.ComputeChunk,_=>{calls++;return Task.FromResult<string?>("x");},default);
        Assert.Equal(PassiveOptimizerOutcome.Failed,failed.Outcome);Assert.Equal(0,calls);
        var duplicate=await b.TryRunAsync<string>(PassiveOptimizerOwnWork.DiskChunk,_=>throw new Exception("no catchup"),default);
        Assert.Equal(PassiveOptimizerOutcome.SlotConsumed,duplicate.Outcome);
        c.Advance(5);b.Observe(Slot(c,3));
        var next=await b.TryRunAsync<string>(PassiveOptimizerOwnWork.DiskChunk,_=>{calls++;return Task.FromResult<string?>("done");},default);
        Assert.Equal(PassiveOptimizerOutcome.Completed,next.Outcome);Assert.Equal(1,calls);
    }

    [Fact]
    public async Task ProviderExceptionClearsLeaseAndClockChangesFailClosed()
    {
        var(c,b)=Warm();
        var failed=await b.TryRunAsync<string>(PassiveOptimizerOwnWork.ComputeChunk,_=>{
            c.FailNextTimestamp=true;return Task.FromResult<string?>("discard");
        },default);
        Assert.Equal(PassiveOptimizerOutcome.UnknownOrStale,failed.Outcome);Assert.Null(failed.Value);
        Assert.Equal(PassiveOptimizerOutcome.UnknownOrStale,b.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.ComputeChunk));
        c.Advance(5);b.Observe(Slot(c,3));
        Assert.Equal(PassiveOptimizerOutcome.UnknownOrStale,b.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.ComputeChunk));
        var(d,e)=Warm();d.Frequency++;
        Assert.Equal(PassiveOptimizerOutcome.UnknownOrStale,e.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.ComputeChunk));
        d.Frequency--;d.Advance(5);e.Observe(Slot(d,3));
        Assert.Equal(PassiveOptimizerOutcome.UnknownOrStale,e.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.ComputeChunk));
        var(f,g)=Warm();f.Advance(-1);
        Assert.Equal(PassiveOptimizerOutcome.UnknownOrStale,g.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.ComputeChunk));
    }

    [Fact]
    public async Task FinalReceiptUsesOneTimestampForBothDecisionAndElapsed()
    {
        var(c,b)=Warm();
        var result=await b.TryRunAsync<string>(PassiveOptimizerOwnWork.ComputeChunk,_=>{
            c.Advance(.249);c.AdvanceAfterNextRead=.002;return Task.FromResult<string?>("done");
        },default);
        Assert.Equal(PassiveOptimizerOutcome.Completed,result.Outcome);
        Assert.Equal("done",result.Value);
        Assert.Equal(249d,result.ElapsedMilliseconds!.Value,precision:6);
        var(d,e)=Warm();
        var delayed=await e.TryRunAsync<string>(PassiveOptimizerOwnWork.ComputeChunk,_=>{
            d.Advance(.251);return Task.FromResult<string?>("discard");
        },default);
        Assert.Equal(PassiveOptimizerOutcome.Exceeded,delayed.Outcome);
        Assert.Equal(251d,delayed.ElapsedMilliseconds!.Value,precision:6);
        Assert.Null(delayed.Value);
        var(f,g)=Warm();
        var regressed=await g.TryRunAsync<string>(PassiveOptimizerOwnWork.ComputeChunk,_=>{
            f.Advance(-.001);return Task.FromResult<string?>("discard");
        },default);
        Assert.Equal(PassiveOptimizerOutcome.UnknownOrStale,regressed.Outcome);
        Assert.Null(regressed.ElapsedMilliseconds);Assert.Null(regressed.Value);
    }

    [Fact]
    public void FutureSampleOrActiveDiskLatencyPressureIsNeverIdle()
    {
        var(c,b)=Warm(); c.Advance(5);
        b.Observe(Slot(c,3,readOps:150,readLatency:35));
        Assert.Equal(PassiveOptimizerOutcome.PredictedContention,b.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.DiskChunk));
        b.Observe(Slot(c,4) with { ObservedAt=c.GetTimestamp()+TimeSpan.TicksPerSecond });
        Assert.Equal(PassiveOptimizerOutcome.UnknownOrStale,b.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.DiskChunk));
    }

    [Fact]
    public void HistoricalBatchOnlyLatestNeedsFreshnessAndNeverGrantsActualLease()
    {
        var c=new Clock();var b=new PassiveOptimizerSlotBudget(c);
        var a=Slot(c,10);c.Advance(5);var middle=Slot(c,11);c.Advance(5);var last=Slot(c,12);
        Assert.Equal(PassiveOptimizerOutcome.Completed,b.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.DiskChunk,[a,middle,last]));
        Assert.Equal(PassiveOptimizerOutcome.UnknownOrStale,b.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.DiskChunk));
        Assert.Equal(PassiveOptimizerOutcome.UnknownOrStale,b.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.DiskChunk,[a,middle,last with {Sequence=14}]));
        Assert.Equal(PassiveOptimizerOutcome.Warming,b.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.DiskChunk,[a with {CpuPercent=95},middle,last]));
        c.Advance(5.1);
        Assert.Equal(PassiveOptimizerOutcome.UnknownOrStale,b.CanAdmitExistingQuietLease(PassiveOptimizerOwnWork.DiskChunk,[a,middle,last]));
    }

    private static PassiveOptimizerActionEvidence Consent(PassiveOptimizerAction action=PassiveOptimizerAction.ExistingGameMode) =>
        new(action,true,true,true,true,true,false,true,true,true);
    private static PassiveOptimizerEffectEvidence Frame(PassiveOptimizerComparisonScope scope,long start,long end,
        double p95=20,double audio=0,double dropped=0) =>
        new(scope,40,start,end,scope.Clock.TimestampFrequency,5000,true,true,true,p95,audio,dropped,5,10);
    private sealed class TrialFixture
    {
        internal readonly Clock Clock=new();
        internal readonly object Owner=new();
        internal readonly PassiveOptimizerComparisonScope Scope;
        internal readonly PassiveOptimizerEffectEvidence Before;
        internal readonly PassiveOptimizerActionTrial Trial;
        internal readonly PassiveOptimizerActionReadback Written;
        internal readonly long AfterStart;
        internal TrialFixture(bool staleBefore=false)
        {
            Scope=new(Owner,PassiveOptimizerAction.ExistingGameMode,Clock);
            long start=Clock.GetTimestamp();Clock.Advance(195);
            Before=Frame(Scope,start,Clock.GetTimestamp());
            if(staleBefore)Clock.Advance(11);
            Trial=PassiveOptimizerActionTrial.Review(Owner,Scope,Consent(),Before)!;
            Clock.Advance(1);Written=new(Scope,Clock.GetTimestamp(),true,true,true,false);
            Clock.Advance(1);AfterStart=Clock.GetTimestamp();Clock.Advance(195);
        }
        internal PassiveOptimizerEffectEvidence After(double p95=16,double audio=0) =>
            Frame(Scope,AfterStart,AfterStart+195*TimeSpan.TicksPerSecond,p95,audio);
        internal PassiveOptimizerActionDecision Resolve(PassiveOptimizerEffectEvidence? after) => Trial.Resolve(Owner,Written,after);
    }

    [Fact]
    public void ExactConsentAndKnownIntentRequiredForExternalReview()
    {
        object owner=new();var clock=new Clock();
        var scope=new PassiveOptimizerComparisonScope(owner,PassiveOptimizerAction.ExistingGameMode,clock);
        Assert.Null(PassiveOptimizerActionTrial.Review(owner,scope,Consent() with {ExplicitLocalConsent=false},null));
        Assert.Null(PassiveOptimizerActionTrial.Review(owner,scope,Consent() with {ConflictingAction=true},null));
        Assert.Null(PassiveOptimizerActionTrial.Review(owner,scope,Consent() with {BaselineIntentPreserved=false},null));
        var gpuScope=new PassiveOptimizerComparisonScope(owner,PassiveOptimizerAction.ExistingSingleGameGpuPreference,clock);
        Assert.Null(PassiveOptimizerActionTrial.Review(owner,gpuScope,Consent(PassiveOptimizerAction.ExistingSingleGameGpuPreference) with {ExistingChoiceAbsent=false},null));
        Assert.Null(PassiveOptimizerActionTrial.Review(owner,scope,Consent(PassiveOptimizerAction.ExistingSingleGameGpuPreference),null));
        Assert.Null(PassiveOptimizerActionTrial.Review(new(),scope,Consent(),null));
    }

    [Fact]
    public void FasterFrameCannotTradeProtectedQualityOrClaimUnknownFps()
    {
        var harmful=new TrialFixture();
        Assert.Equal(PassiveOptimizerActionDecision.OfferOwnedRollback,harmful.Resolve(harmful.After(12,audio:1)));
        var harmWithoutFrames=new TrialFixture();
        Assert.Equal(PassiveOptimizerActionDecision.OfferOwnedRollback,harmWithoutFrames.Resolve(harmWithoutFrames.After(12,audio:1) with {TargetFramesQualified=false}));
        var unknown=new TrialFixture();
        Assert.Equal(PassiveOptimizerActionDecision.SettingsOnly,unknown.Resolve(unknown.After(12) with {TargetFramesQualified=false}));
        var unknownQuality=new TrialFixture();
        Assert.Equal(PassiveOptimizerActionDecision.SettingsOnly,unknownQuality.Resolve(unknownQuality.After(12) with {ProtectedQualityQualified=false}));
        var improved=new TrialFixture();
        Assert.Equal(PassiveOptimizerActionDecision.KeepObservedBenefit,improved.Resolve(improved.After(16)));
        Assert.Equal(PassiveOptimizerActionDecision.Withhold,improved.Resolve(improved.After(16)));
    }

    [Fact]
    public void ChangedOwnerOrDriftNeverSuggestsRollback()
    {
        var fixture=new TrialFixture();
        Assert.Equal(PassiveOptimizerActionDecision.Withhold,fixture.Trial.Resolve(new(),fixture.Written,fixture.After(40)));
        Assert.Equal(PassiveOptimizerActionDecision.Withhold,fixture.Trial.Resolve(fixture.Owner,fixture.Written with {DriftObserved=true},fixture.After(40)));
        var foreign=new TrialFixture();
        Assert.Equal(PassiveOptimizerActionDecision.Withhold,foreign.Trial.Resolve(foreign.Owner,foreign.Written with {Scope=fixture.Scope},foreign.After(40)));
    }

    [Fact]
    public void ExactScopeCannotBeReplayedOrCopiedToAnotherAction()
    {
        var fixture=new TrialFixture();
        Assert.Null(PassiveOptimizerActionTrial.Review(fixture.Owner,fixture.Scope,Consent(),fixture.Before));
        var copied=new TrialFixture();
        Assert.Equal(PassiveOptimizerActionDecision.SettingsOnly,copied.Resolve(copied.After() with {Scope=fixture.Scope}));
        var other=new PassiveOptimizerComparisonScope(fixture.Owner,PassiveOptimizerAction.ExistingSingleGameGpuPreference,fixture.Clock);
        Assert.Null(PassiveOptimizerActionTrial.Review(fixture.Owner,other,Consent(),fixture.Before));
    }

    [Fact]
    public void ChronologyAndCadenceCannotBeReplayedOrOverlapped()
    {
        var stale=new TrialFixture();stale.Clock.Advance(11);
        Assert.Equal(PassiveOptimizerActionDecision.SettingsOnly,stale.Resolve(stale.After()));
        var staleBefore=new TrialFixture(staleBefore:true);
        Assert.Equal(PassiveOptimizerActionDecision.SettingsOnly,staleBefore.Resolve(staleBefore.After()));
        var overlap=new TrialFixture();
        Assert.Equal(PassiveOptimizerActionDecision.SettingsOnly,overlap.Resolve(overlap.After() with {StartTick=overlap.Before.EndTick}));
        var beforeApply=new TrialFixture();
        Assert.Equal(PassiveOptimizerActionDecision.SettingsOnly,beforeApply.Resolve(beforeApply.After() with {StartTick=beforeApply.Written.AppliedAt}));
        var cadence=new TrialFixture();
        Assert.Equal(PassiveOptimizerActionDecision.SettingsOnly,cadence.Resolve(cadence.After() with {CadenceMilliseconds=1000}));
        var frequency=new TrialFixture();
        Assert.Equal(PassiveOptimizerActionDecision.SettingsOnly,frequency.Resolve(frequency.After() with {Frequency=1}));
        var future=new TrialFixture();
        Assert.Equal(PassiveOptimizerActionDecision.SettingsOnly,future.Resolve(future.After() with {EndTick=future.Clock.GetTimestamp()+1}));
        var shortWindow=new TrialFixture();
        Assert.Equal(PassiveOptimizerActionDecision.SettingsOnly,shortWindow.Resolve(shortWindow.After() with {StartTick=shortWindow.Clock.GetTimestamp()-TimeSpan.TicksPerSecond}));
        var oldReadback=new TrialFixture();
        Assert.Equal(PassiveOptimizerActionDecision.Withhold,oldReadback.Trial.Resolve(oldReadback.Owner,oldReadback.Written with {AppliedAt=0},oldReadback.After()));
    }
    [Fact]
    public void ActionTrialRejectsUnboundedReviewAndAfterGap()
    {
        var c=new Clock();object owner=new();
        var scope=new PassiveOptimizerComparisonScope(owner,PassiveOptimizerAction.ExistingGameMode,c);
        c.Advance(195);
        var trial=PassiveOptimizerActionTrial.Review(owner,scope,Consent(),Frame(scope,0,c.GetTimestamp()))!;
        c.Advance(301);long applied=c.GetTimestamp();c.Advance(1);long start=c.GetTimestamp();c.Advance(195);
        Assert.Equal(PassiveOptimizerActionDecision.Withhold,trial.Resolve(owner,new(scope,applied,true,true,true,false),Frame(scope,start,c.GetTimestamp(),16)));
        var d=new Clock();var other=new PassiveOptimizerComparisonScope(owner,PassiveOptimizerAction.ExistingGameMode,d);
        d.Advance(195);
        var later=PassiveOptimizerActionTrial.Review(owner,other,Consent(),Frame(other,0,d.GetTimestamp()))!;
        d.Advance(1);long update=d.GetTimestamp();d.Advance(301);long laterStart=d.GetTimestamp();d.Advance(195);
        Assert.Equal(PassiveOptimizerActionDecision.SettingsOnly,later.Resolve(owner,new(other,update,true,true,true,false),Frame(other,laterStart,d.GetTimestamp(),16)));
    }
}
