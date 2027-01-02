using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;

namespace Opti.Workflow.Monitoring;

// Source-only decision prototype. No native capture, game/OBS connection, process identity
// authority, driver changes or application mutation. Exact future source must mint receipts.
internal sealed class PassiveGraphicsScope : IDisposable
{
    private readonly object owner;
    private readonly object adapter;
    private readonly object target;
    private readonly object obs;
    private readonly object workload;
    private readonly object? remote;
    private int retired;
    internal PassiveGraphicsScope(object owner,object adapter,object target,object obs,object workload,object? remote)
    {
        this.owner=owner??throw new ArgumentNullException(nameof(owner));
        this.adapter=adapter??throw new ArgumentNullException(nameof(adapter));
        this.target=target??throw new ArgumentNullException(nameof(target));
        this.obs=obs??throw new ArgumentNullException(nameof(obs));
        this.workload=workload??throw new ArgumentNullException(nameof(workload));this.remote=remote;
    }
    internal bool Owns(object exactOwner)=>Volatile.Read(ref retired)==0&&ReferenceEquals(owner,exactOwner);
    internal bool Matches(PassiveGraphicsWindow w)=>Volatile.Read(ref retired)==0&&ReferenceEquals(w.Scope,this)&&
        ReferenceEquals(w.Adapter,adapter)&&ReferenceEquals(w.Target,target)&&ReferenceEquals(w.Obs,obs)&&
        ReferenceEquals(w.Workload,workload)&&ReferenceEquals(w.Remote,remote);
    public void Dispose()=>Interlocked.Exchange(ref retired,1);
    public override string ToString()=>"Local graphics headroom scope";
}

// All identities/source claims and raw observations are private and nonserializable.
// The future adapter must bind the exact monotonic interval/target/adapter, OBS session,
// and protected workload independently: booleans alone are not native proof.
internal sealed record PassiveGraphicsWindow(
    [property:JsonIgnore] PassiveGraphicsScope Scope,
    [property:JsonIgnore] object Adapter,[property:JsonIgnore] object Target,
    [property:JsonIgnore] object Obs,[property:JsonIgnore] object Workload,[property:JsonIgnore] object? Remote,
    [property:JsonIgnore] long StartTick,[property:JsonIgnore] long EndTick,[property:JsonIgnore] long Frequency,
    [property:JsonIgnore] int ExpectedSlots,[property:JsonIgnore] IReadOnlyList<double?> RenderEnginePercent,
    [property:JsonIgnore] int FrameCount,[property:JsonIgnore] double DisplayedFps,
    [property:JsonIgnore] double FrameP95Ms,[property:JsonIgnore] double FrameP99Ms,
    [property:JsonIgnore] long ObsRenderedStart,[property:JsonIgnore] long ObsRenderedEnd,
    [property:JsonIgnore] long ObsRenderSkippedStart,[property:JsonIgnore] long ObsRenderSkippedEnd,
    [property:JsonIgnore] long ObsOutputSkippedStart,[property:JsonIgnore] long ObsOutputSkippedEnd,
    [property:JsonIgnore] bool ObsOutputActive,[property:JsonIgnore] bool ExactSameOutput,
    [property:JsonIgnore] int? KnownGameLimitFps,[property:JsonIgnore] bool KnownLimiterAvailable,
    [property:JsonIgnore] bool KnownGameExplicitlyUnlimited,
    [property:JsonIgnore] bool QualifiedTargetFrames,[property:JsonIgnore] bool QualifiedSameAdapterEngine,
    [property:JsonIgnore] bool QualifiedLocalObsStats,[property:JsonIgnore] bool ExplicitTargetBudgetPressure,
    [property:JsonIgnore] bool DriverOrThermalFault,
    [property:JsonIgnore] double? ProtectedRemoteP95Ms,[property:JsonIgnore] bool QualifiedRemoteQuality)
{
    public override string ToString()=>"Private graphics interval";
}

internal enum PassiveGraphicsDecision { Unconfirmed, NoSustainedRenderContention, OtherBottleneckNeedsReview, RenderContentionCandidate, KeepCurrentLimit }
internal enum PassiveGraphicsResult { Unconfirmed, NoComparableBenefit, ProtectedQualityRegressed, CandidateBenefitObserved }

// Only bounded detached evidence. No identities, path, raw GPU/OBS sample series or native authority.
internal sealed record PassiveGraphicsRecommendation(PassiveGraphicsDecision Decision,int? SuggestedLimitFps,
    double? ObservedRenderSkipsPerMinute,double? SaturatedSlotPercent)
{
    internal bool CanApplyAutomatically=>false;
    internal bool CanClaimCause=>false;
    internal bool CanClaimFpsIncrease=>false;
}
internal sealed record PassiveGraphicsRecheck(PassiveGraphicsResult Result)
{
    internal bool CanKeepAutomatically=>false;
    internal bool CanRollbackAutomatically=>false;
    internal bool CanClaimFpsIncrease=>false;
}

internal static class PassiveGraphicsHeadroom
{
    private sealed record Summary(double Seconds,double RenderSkipsPerMinute,double OutputSkipsPerMinute,double Saturation,double FrameRate);
    private static bool Finite(double n,double min,double max)=>double.IsFinite(n)&&n>=min&&n<=max;
    private static Summary? Summarize(PassiveGraphicsScope scope,PassiveGraphicsWindow? w)
    {
        if(w is null||!scope.Matches(w)||w.Frequency<=0||w.StartTick<0||w.EndTick<=w.StartTick||
            !w.QualifiedTargetFrames||!w.QualifiedSameAdapterEngine||!w.QualifiedLocalObsStats||
            !w.ObsOutputActive||!w.ExactSameOutput||
            !Finite(w.DisplayedFps,10,1000)||!Finite(w.FrameP95Ms,0.1,1000)||!Finite(w.FrameP99Ms,w.FrameP95Ms,10000)||
            w.FrameCount<300||w.FrameCount>120000||
            w.RenderEnginePercent is null||w.ExpectedSlots is <30 or >120||w.RenderEnginePercent.Count!=w.ExpectedSlots||
            w.RenderEnginePercent.Any(n=>n.HasValue&&!Finite(n.Value,0,100))||
            w.ObsRenderedStart<0||w.ObsRenderedEnd<=w.ObsRenderedStart||
            w.ObsRenderSkippedStart<0||w.ObsRenderSkippedEnd<w.ObsRenderSkippedStart||
            w.ObsOutputSkippedStart<0||w.ObsOutputSkippedEnd<w.ObsOutputSkippedStart)
            return null;
        var seconds=(w.EndTick-w.StartTick)/(double)w.Frequency;
        if(!Finite(seconds,30,120)||Math.Abs(seconds-w.ExpectedSlots)>2||!Finite(w.FrameCount/seconds,10,1000)||
            Math.Abs(w.FrameCount/seconds-w.DisplayedFps)>Math.Max(2,w.DisplayedFps*0.05))return null;
        var known=w.RenderEnginePercent.Count(n=>n.HasValue);
        if(known<(int)Math.Ceiling(w.ExpectedSlots*0.9))return null;
        // Count unknown samples against saturation, never silently make them zero or ignore coverage.
        var saturation=100.0*w.RenderEnginePercent.Count(n=>n>=90)/w.ExpectedSlots;
        var renderSkipped=w.ObsRenderSkippedEnd-w.ObsRenderSkippedStart;
        var outputSkipped=w.ObsOutputSkippedEnd-w.ObsOutputSkippedStart;
        var rendered=w.ObsRenderedEnd-w.ObsRenderedStart;
        if(rendered>120000||renderSkipped>120000||outputSkipped>120000)return null;
        // Rates per minute, NOT skipped percentage: OBS's render/output counters have separate domains.
        return new(seconds,60.0*renderSkipped/seconds,60.0*outputSkipped/seconds,saturation,w.DisplayedFps);
    }

    internal static PassiveGraphicsRecommendation Recommend(object owner,PassiveGraphicsScope scope,PassiveGraphicsWindow window,int minimumDesiredFps)
    {
        if(scope is null||!scope.Owns(owner)||minimumDesiredFps is <30 or >1000||Summarize(scope,window) is not {} s)
            return new(PassiveGraphicsDecision.Unconfirmed,null,null,null);
        PassiveGraphicsRecommendation Decision(PassiveGraphicsDecision value,int? cap=null)=>new(value,cap,
            Math.Round(s.RenderSkipsPerMinute,2),Math.Round(s.Saturation,1));
        if(window.ExplicitTargetBudgetPressure||window.DriverOrThermalFault||s.OutputSkipsPerMinute>3)
            return Decision(PassiveGraphicsDecision.OtherBottleneckNeedsReview);
        if(s.Saturation<80||s.RenderSkipsPerMinute<6)
            return Decision(PassiveGraphicsDecision.NoSustainedRenderContention);
        // Only a supported game-local limit, never enforce VSync/display refresh or global driver setting.
        // Leave current explicit limit intact unless user separately approves a narrower experiment.
        if(!window.KnownLimiterAvailable||
            window.KnownGameExplicitlyUnlimited&&window.KnownGameLimitFps.HasValue||
            !window.KnownGameExplicitlyUnlimited&&(window.KnownGameLimitFps is not int known||
                known is <30 or >1000||s.FrameRate>known*1.05))
            return Decision(PassiveGraphicsDecision.Unconfirmed);
        // A verified, explicitly unlimited in-game setting is distinct from unknown.
        var current=window.KnownGameLimitFps;
        // Target 10% below observed sustained cadence, rounded down to five; reject >15% loss
        // vs observed or below the explicit floor. No claim that this creates exactly 10% GPU headroom.
        int candidate=(int)(Math.Floor(Math.Min(s.FrameRate*0.90,current is int cap?cap-5:1000)/5)*5);
        if(candidate<minimumDesiredFps||candidate<s.FrameRate*0.85||current is int capNow&&candidate>=capNow)
            return Decision(PassiveGraphicsDecision.KeepCurrentLimit);
        return Decision(PassiveGraphicsDecision.RenderContentionCandidate,candidate);
    }

    internal static PassiveGraphicsRecheck Verify(object owner,PassiveGraphicsScope scope,PassiveGraphicsWindow before,
        PassiveGraphicsWindow after,int minimumDesiredFps,int actualApprovedLimit)
    {
        if(scope is null||!scope.Owns(owner)||before is null||after is null||
            Recommend(owner,scope,before,minimumDesiredFps).SuggestedLimitFps!=actualApprovedLimit||
            Summarize(scope,before) is not {} b||Summarize(scope,after) is not {} a||
            before.Frequency!=after.Frequency||after.StartTick<before.EndTick||
            (after.StartTick-before.EndTick)/(double)after.Frequency>300||
            Math.Abs(a.Seconds-b.Seconds)>5||!after.KnownLimiterAvailable||after.KnownGameExplicitlyUnlimited||after.KnownGameLimitFps!=actualApprovedLimit||
            after.ExplicitTargetBudgetPressure||after.DriverOrThermalFault||
            after.DisplayedFps>actualApprovedLimit*1.05)
            return new(PassiveGraphicsResult.Unconfirmed);
        // Protected remote quality must be observed when that active role is present. Never infer
        // that remote remained useful from process survival or OBS metrics.
        if(before.Remote is not null&&(!before.QualifiedRemoteQuality||!after.QualifiedRemoteQuality||
            before.ProtectedRemoteP95Ms is not double oldRemote||after.ProtectedRemoteP95Ms is not double newRemote||
            !Finite(oldRemote,0.1,10000)||!Finite(newRemote,0.1,10000)))
            return new(PassiveGraphicsResult.Unconfirmed);
        if(after.DisplayedFps<minimumDesiredFps||a.OutputSkipsPerMinute>b.OutputSkipsPerMinute+1||
            after.FrameP99Ms>before.FrameP99Ms*1.05||
            (before.Remote is not null&&after.ProtectedRemoteP95Ms>before.ProtectedRemoteP95Ms*1.10))
            return new(PassiveGraphicsResult.ProtectedQualityRegressed);
        // A cap can trade average FPS for fewer tail spikes: require independent OBS render
        // and game p99 improvements, not just lower GPU use. This is association, not causal proof.
        if(a.RenderSkipsPerMinute>b.RenderSkipsPerMinute*0.5||after.FrameP99Ms>before.FrameP99Ms*0.90||
            a.Saturation>=b.Saturation||after.FrameP95Ms>before.FrameP95Ms*1.05)
            return new(PassiveGraphicsResult.NoComparableBenefit);
        return new(PassiveGraphicsResult.CandidateBenefitObserved);
    }
}
