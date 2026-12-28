using System.Text.Json;
using Opti.Core.Profile;
using Opti.Core.Stutter;
using Opti.Measure.Capture;
using Opti.Measure.Stats;

namespace Opti.Tests;

/// <summary>Invented bounded receipts exercise deterministic policy, not native evidence or actual FPS.</summary>
public sealed class AdaptiveFrameAcceptanceTests
{
    internal static readonly Guid Session=Guid.Parse("11111111-1111-1111-1111-111111111111");
    internal static readonly Guid Workload=Guid.Parse("22222222-2222-2222-2222-222222222222");
    internal static readonly Guid Quality=Guid.Parse("33333333-3333-3333-3333-333333333333");
    internal static readonly Guid ProtectedGroup=Guid.Parse("44444444-4444-4444-4444-444444444444");
    internal static readonly Guid ProtectedQuality=Guid.Parse("55555555-5555-5555-5555-555555555555");
    internal static readonly Guid ReserveGroup=Guid.Parse("66666666-6666-6666-6666-666666666666");
    internal static readonly string Scheme="77777777-7777-7777-7777-777777777777";
    internal static readonly ReplayStreamIdentity Target=new(new(12345,67890),ReplayPresentSource.DxgiPresentCall,789);
    internal static readonly FramePacingClock Clock=new(3,1000);
    internal const AdaptiveProtectedWorkload Heavy=AdaptiveProtectedWorkload.ActiveBrowser|AdaptiveProtectedWorkload.RemoteControl|
        AdaptiveProtectedWorkload.AudioPlayback|AdaptiveProtectedWorkload.Recording|AdaptiveProtectedWorkload.Streaming|AdaptiveProtectedWorkload.ActiveDownloads;

    internal static AdaptiveFrameWindow Window(int ordinal,double ms=10,AdaptiveProtectedWorkload tasks=AdaptiveProtectedWorkload.None,
        bool reserve=false)
    {
        var first=5000L+ordinal*30_000L;
        var evidence=new AdaptiveWindowEvidence
        {
            SessionId=Session,CaptureId=Guid.NewGuid(),WorkloadId=Workload,QualitySettingsId=Quality,Mode=ReplayMode.Game,
            Target=Target,MeasuredRange=new(Clock,first,first+20_000),WarmupStartTick=first-5000,
            Origin=AdaptiveCaptureOrigin.DirectOwnedEtwGame,Timing=AdaptiveTimingKind.PresentCallIntervals,
            Generation=AdaptiveGenerationState.ConfirmedNotGenerated,Qualification=FramePacingQualification.QualifiedByIndependentSource,
            IndependentCapture=true,LifetimeVerifiedThroughDrain=true,WholeWindowFocusedAndCovered=true,WarmupCompleted=true,
            ExactWorkloadAndQualityVerified=true,
            SourceReport=new(new(true,true,0,0,0,new(ReplayEnd.Exhausted,ReplayConfirmation.Confirmed,ReplayConfirmation.Confirmed,0)),
                0,Target.Process,true),
            ThermalState=AdaptiveThermalState.IndependentlyCheckedNoThrottle,AcPowerContinuous=true,
            ProtectedWorkloads=tasks,ProtectedGroupId=tasks==0?null:ProtectedGroup,
            ProtectedQualitySettingsId=tasks==0?null:ProtectedQuality,ProtectedWorkloadContinuityVerified=true,
            ApprovedBackgroundGroupId=reserve?ReserveGroup:null,BackgroundGroupContinuityVerified=reserve,
            BackgroundGroupDisjointFromProtectedVerified=reserve,
        };
        var run=new MeasurementRun {Label="private-fixture-label",Source="ETW",
            Conditions=new(){ProcessName="SyntheticGame",Scenario="private-fixture-scene",RequestedDurationSec=20,WarmupSec=5,
                Width=1920,Height=1080,RefreshHz=144,DisplayDevice="private-fixture-display",OnAcPower=true,PowerScheme=Scheme},
            FrameTimesMs=Enumerable.Repeat(ms,(int)Math.Round(20_000/ms)).ToList()};
        var aux=new List<AdaptiveAuxObservation>
        {
            Sample(evidence,AdaptiveAuxMetric.PcLatencyMs,25,AdaptiveAuxScope.ExactTarget),
            Sample(evidence,AdaptiveAuxMetric.CpuPackageWatts,60),
            Sample(evidence,AdaptiveAuxMetric.CpuPeakCelsius,65),
            Sample(evidence,AdaptiveAuxMetric.GpuPeakCelsius,67),
        };
        if(tasks.HasFlag(AdaptiveProtectedWorkload.ActiveBrowser)) aux.Add(Sample(evidence,AdaptiveAuxMetric.ProtectedBrowserResponseMs,20,AdaptiveAuxScope.ProtectedWorkload));
        if(tasks.HasFlag(AdaptiveProtectedWorkload.RemoteControl))
        {
            aux.Add(Sample(evidence,AdaptiveAuxMetric.RemoteControlInputLatencyMs,25,AdaptiveAuxScope.ProtectedWorkload));
            aux.Add(Sample(evidence,AdaptiveAuxMetric.RemoteControlUpdateRateHz,30,AdaptiveAuxScope.ProtectedWorkload));
            aux.Add(Sample(evidence,AdaptiveAuxMetric.ProtectedNetworkRttMs,20,AdaptiveAuxScope.ProtectedWorkload));
        }
        if((tasks&(AdaptiveProtectedWorkload.RemoteControl|AdaptiveProtectedWorkload.Streaming))!=0)
            aux.Add(Sample(evidence,AdaptiveAuxMetric.ProtectedNetworkLossPercent,0,AdaptiveAuxScope.ProtectedWorkload));
        if(tasks.HasFlag(AdaptiveProtectedWorkload.AudioPlayback))
            aux.Add(Sample(evidence,AdaptiveAuxMetric.ProtectedAudioGlitchesPerMinute,0,AdaptiveAuxScope.ProtectedWorkload));
        if((tasks&(AdaptiveProtectedWorkload.Recording|AdaptiveProtectedWorkload.Streaming))!=0)
        {
            aux.Add(Sample(evidence,AdaptiveAuxMetric.ObsRenderLagFramesPerMinute,0,AdaptiveAuxScope.ProtectedWorkload));
            aux.Add(Sample(evidence,AdaptiveAuxMetric.ObsEncodeLagFramesPerMinute,0,AdaptiveAuxScope.ProtectedWorkload));
        }
        if(tasks.HasFlag(AdaptiveProtectedWorkload.Streaming))
        {
            aux.Add(Sample(evidence,AdaptiveAuxMetric.ObsNetworkDroppedFramesPerMinute,0,AdaptiveAuxScope.ProtectedWorkload));
            aux.Add(Sample(evidence,AdaptiveAuxMetric.ObsDeliveredBitrateKbps,6000,AdaptiveAuxScope.ProtectedWorkload));
        }
        if(tasks.HasFlag(AdaptiveProtectedWorkload.ActiveDownloads))
            aux.Add(Sample(evidence,AdaptiveAuxMetric.ProtectedDownloadThroughputMbps,20,AdaptiveAuxScope.ProtectedWorkload));
        if(reserve)
        {
            aux.Add(Sample(evidence,AdaptiveAuxMetric.BackgroundPrivateResidentMiB,800,AdaptiveAuxScope.ApprovedBackgroundGroup));
            aux.Add(Sample(evidence,AdaptiveAuxMetric.BackgroundPrivateCommitMiB,1000,AdaptiveAuxScope.ApprovedBackgroundGroup));
            aux.Add(Sample(evidence,AdaptiveAuxMetric.SystemPagesInputPerSecond,0));
            aux.Add(Sample(evidence,AdaptiveAuxMetric.DiskReadOpsPerSecond,10));
            aux.Add(Sample(evidence,AdaptiveAuxMetric.DiskWriteOpsPerSecond,0));
            aux.Add(Sample(evidence,AdaptiveAuxMetric.DiskReadLatencyMs,2));
            aux.Add(Sample(evidence,AdaptiveAuxMetric.ForegroundResponseMs,10,AdaptiveAuxScope.ExactTarget));
        }
        return new(run,evidence,aux);
    }
    private static AdaptiveAuxObservation Sample(AdaptiveWindowEvidence e,AdaptiveAuxMetric metric,double value,
        AdaptiveAuxScope scope=AdaptiveAuxScope.WholeSystem)=>new(metric,value,e.CaptureId,e.MeasuredRange,scope,
        scope==AdaptiveAuxScope.ExactTarget?e.Target!.Value.Process:null,
        scope==AdaptiveAuxScope.ProtectedWorkload?e.ProtectedGroupId:scope==AdaptiveAuxScope.ApprovedBackgroundGroup?e.ApprovedBackgroundGroupId:null,
        FramePacingQualification.QualifiedByIndependentSource,true);
    internal static AdaptiveFrameTrial Trial(double afterMs=6.25,AdaptiveProtectedWorkload tasks=AdaptiveProtectedWorkload.None,bool reserve=false)
        =>new(Session,reserve?AdaptiveTrialKind.GameReserve:AdaptiveTrialKind.SameQuality,
            [new(Window(0,10,tasks,reserve),Window(2,afterMs,tasks,reserve)),new(Window(1,10,tasks,reserve),Window(3,afterMs,tasks,reserve))],
            reserve?ReserveGroup:null,tasks,tasks==0?null:ProtectedGroup);
    private static AdaptiveFrameTrial Modify(AdaptiveFrameTrial t,Func<AdaptiveFrameWindow,AdaptiveFrameWindow> after,int index=0)
        =>t with {Pairs=t.Pairs!.Select((p,i)=>i==index?p with {Candidate=after(p.Candidate!)}:p).ToArray()};
    private static AdaptiveFrameTrial AfterAll(AdaptiveFrameTrial t,Func<AdaptiveFrameWindow,AdaptiveFrameWindow> transform)
        =>t with {Pairs=t.Pairs!.Select(p=>p with {Candidate=transform(p.Candidate!)}).ToArray()};
    private static AdaptiveFrameWindow Aux(AdaptiveFrameWindow w,AdaptiveAuxMetric metric,double? value)
        =>w with {Auxiliary=w.Auxiliary!.Where(x=>x.Metric!=metric||value.HasValue)
            .Select(x=>x.Metric==metric?x with{Value=value}:x).ToArray()};
    private static AdaptiveFrameWindow Evidence(AdaptiveFrameWindow w,Func<AdaptiveWindowEvidence,AdaptiveWindowEvidence> f)
        =>w with {Evidence=f(w.Evidence!)};
    private static void Rejected(AdaptiveFrameTrial t,AdaptiveFrameIssue issue)
    {
        var result=AdaptiveFrameAcceptance.Evaluate(t);
        Assert.Equal(AdaptiveFrameVerdict.NotComparable,result.Verdict);
        Assert.True(result.Issues.HasFlag(issue),result.Issues.ToString());
        Assert.Empty(result.Metrics);Assert.False(result.NetBenefitReviewEligible);
        Assert.Equal(AdaptiveTrialAdvice.RestoreOnlyIfOwned,result.Advice);
        Assert.False(result.CanAuthorizeAction||result.CanKeepAutomatically||result.CanRollbackAutomatically);
    }

    [Fact]
    public void RepeatedLargeSubmissionGainIsDescriptiveNotNativeFPSOrPermission()
    {
        var result=AdaptiveFrameAcceptance.Evaluate(Trial());
        Assert.Equal(AdaptiveFrameVerdict.RepeatedSubmissionRateImprovement,result.Verdict);
        Assert.Equal(100,result.Metrics[0].Baseline,8);Assert.Equal(160,result.Metrics[0].Candidate,8);
        Assert.True(result.MinimumPairedSubmissionGainAtLeast50Percent);
        Assert.Equal(AdaptiveTimingKind.PresentCallIntervals,result.Timing);
        Assert.True(result.NetBenefitReviewEligible);
        Assert.False(result.IsNativeCaptureAuthenticated||result.IsRenderedFrameEvidence||result.IsDisplayedFrameEvidence||
            result.CanClaimPerformanceEffect||result.CanClaimNetBenefit||result.CanAuthorizeAction||result.CanKeepAutomatically||result.CanRollbackAutomatically);
        Assert.Equal(AdaptiveTrialAdvice.ReviewObservedEffectThenSeparateConsent,result.Advice);
        var json=JsonSerializer.Serialize(result);
        foreach(var forbidden in new[]{"private-fixture","SyntheticGame",Session.ToString(),Target.Process.Pid.ToString()})
            Assert.DoesNotContain(forbidden,json);
    }

    [Fact]
    public void HeavyConcurrentWorkCannotBeSacrificedForHigherGameSubmissionRate()
    {
        var t=Trial(tasks:Heavy);
        Assert.True(AdaptiveFrameAcceptance.Evaluate(t).NetBenefitReviewEligible);
        // Same invented scene and rate, but actual protected-task measurements degrade.
        t=AfterAll(t,w=>Aux(Aux(Aux(Aux(Aux(w,AdaptiveAuxMetric.RemoteControlInputLatencyMs,50),
            AdaptiveAuxMetric.RemoteControlUpdateRateHz,12),AdaptiveAuxMetric.ObsEncodeLagFramesPerMinute,15),
            AdaptiveAuxMetric.ProtectedAudioGlitchesPerMinute,1),AdaptiveAuxMetric.ProtectedDownloadThroughputMbps,4));
        var result=AdaptiveFrameAcceptance.Evaluate(t);
        Assert.Equal(AdaptiveFrameVerdict.RepeatedSubmissionRateImprovement,result.Verdict);
        Assert.True(result.Issues.HasFlag(AdaptiveFrameIssue.AuxiliaryRegression));
        Assert.False(result.NetBenefitReviewEligible);
        Assert.Equal(AdaptiveTrialAdvice.RestoreOnlyIfOwned,result.Advice);
        foreach(var metric in new[]{AdaptiveAuxMetric.RemoteControlInputLatencyMs,AdaptiveAuxMetric.RemoteControlUpdateRateHz,
            AdaptiveAuxMetric.ObsEncodeLagFramesPerMinute,AdaptiveAuxMetric.ProtectedAudioGlitchesPerMinute,AdaptiveAuxMetric.ProtectedDownloadThroughputMbps})
            Assert.Equal(AdaptiveAuxStatus.PossibleRegression,result.Auxiliary.Single(x=>x.Metric==metric).Status);
    }

    [Fact]
    public void UnknownProtectedWorkloadOrQualityIsNotAClaimOfNetBenefit()
    {
        var t=Trial(tasks:Heavy);
        var missing=AdaptiveFrameAcceptance.Evaluate(Modify(t,w=>Aux(w,AdaptiveAuxMetric.ObsDeliveredBitrateKbps,null)));
        Assert.False(missing.NetBenefitReviewEligible);Assert.True(missing.Issues.HasFlag(AdaptiveFrameIssue.AuxiliaryUnknown));
        var unknown=AdaptiveFrameAcceptance.Evaluate(t with {ExpectedProtectedWorkloads=null,ProtectedGroupId=null});
        Assert.False(unknown.NetBenefitReviewEligible);Assert.True(unknown.Issues.HasFlag(AdaptiveFrameIssue.ProtectedWorkloadUnknown));
        Rejected(Modify(t,w=>Evidence(w,e=>e with {ProtectedQualitySettingsId=Guid.NewGuid()})),AdaptiveFrameIssue.ProtectedWorkloadChanged);
        var noLatency=AdaptiveFrameAcceptance.Evaluate(Modify(Trial(),w=>Aux(w,AdaptiveAuxMetric.PcLatencyMs,null)));
        Assert.False(noLatency.NetBenefitReviewEligible);
        Assert.Equal(AdaptiveAuxStatus.Unknown,noLatency.Auxiliary.Single(x=>x.Metric==AdaptiveAuxMetric.PcLatencyMs).Status);
    }

    [Fact]
    public void ReserveRequiresDisjointApprovedGroupAndDoesNotCallPrivateResidentReclaimable()
    {
        var t=Trial(tasks:Heavy,reserve:true);
        var ok=AdaptiveFrameAcceptance.Evaluate(t);
        Assert.True(ok.NetBenefitReviewEligible);
        Assert.Equal(AdaptiveAuxStatus.NoOperations,ok.Auxiliary.Single(x=>x.Metric==AdaptiveAuxMetric.DiskWriteLatencyMs).Status);
        t=AfterAll(t,w=>Aux(Aux(w,AdaptiveAuxMetric.BackgroundPrivateResidentMiB,250),AdaptiveAuxMetric.SystemPagesInputPerSecond,100));
        var result=AdaptiveFrameAcceptance.Evaluate(t);
        Assert.False(result.NetBenefitReviewEligible);
        Assert.Equal(AdaptiveAuxStatus.DescriptiveOnly,result.Auxiliary.Single(x=>x.Metric==AdaptiveAuxMetric.BackgroundPrivateResidentMiB).Status);
        Assert.Equal(AdaptiveAuxStatus.PossibleRegression,result.Auxiliary.Single(x=>x.Metric==AdaptiveAuxMetric.SystemPagesInputPerSecond).Status);
        Rejected(Trial(tasks:Heavy,reserve:true) with{ApprovedBackgroundGroupId=ProtectedGroup},AdaptiveFrameIssue.ProtectedWorkloadChanged);
        Rejected(Modify(Trial(tasks:Heavy,reserve:true),w=>Evidence(w,e=>e with{BackgroundGroupDisjointFromProtectedVerified=false})),
            AdaptiveFrameIssue.ProtectedWorkloadChanged);
    }

    [Fact]
    public void HigherAverageWithWorseTailCannotBeKept()
    {
        var t=AfterAll(Trial(),w=>{w.Run!.FrameTimesMs.Clear();w.Run.FrameTimesMs.AddRange(Enumerable.Repeat(5.0,3000));
            w.Run.FrameTimesMs.AddRange(Enumerable.Repeat(100.0,50));return w;});
        var r=AdaptiveFrameAcceptance.Evaluate(t);
        Assert.True(r.Metrics[0].Candidate>r.Metrics[0].Baseline);
        Assert.Equal(AdaptiveFrameVerdict.RegressionConcern,r.Verdict);
        Assert.False(r.NetBenefitReviewEligible);Assert.True(r.Issues.HasFlag(AdaptiveFrameIssue.FrameRegression));
        Assert.Equal(AdaptiveTrialAdvice.RestoreOnlyIfOwned,r.Advice);
    }

    [Fact]
    public void NoiseAndNoChangeAreNotImprovement()
    {
        var t=Trial();
        t=t with {Pairs=[t.Pairs![0],t.Pairs[1] with {Baseline=Window(1,12.5)}]};
        var noisy=AdaptiveFrameAcceptance.Evaluate(t);
        Assert.Equal(AdaptiveFrameVerdict.Inconclusive,noisy.Verdict);Assert.True(noisy.Issues.HasFlag(AdaptiveFrameIssue.BaselineNoise));
        Assert.False(noisy.NetBenefitReviewEligible);
        Assert.Equal(AdaptiveFrameVerdict.NoVerifiedImprovement,AdaptiveFrameAcceptance.Evaluate(Trial(10)).Verdict);
    }

    [Theory]
    [InlineData(AdaptiveCaptureOrigin.Imported)]
    [InlineData(AdaptiveCaptureOrigin.Synthetic)]
    [InlineData(AdaptiveCaptureOrigin.OfflineReplay)]
    [InlineData(AdaptiveCaptureOrigin.Unknown)]
    public void LabelsAloneOrImportedSyntheticOriginNeverQualify(AdaptiveCaptureOrigin origin)
        =>Rejected(Modify(Trial(),w=>Evidence(w,e=>e with{Origin=origin})),AdaptiveFrameIssue.ScopeOrOrigin);
    [Theory]
    [InlineData(AdaptiveTimingKind.RenderedFrameIntervals)]
    [InlineData(AdaptiveTimingKind.DisplayedFrameIntervals)]
    [InlineData(AdaptiveTimingKind.GeneratedOrMixed)]
    [InlineData(AdaptiveTimingKind.Unknown)]
    public void ExistingMeasurementIntervalsCannotBecomeOtherTimingKinds(AdaptiveTimingKind timing)
        =>Rejected(Modify(Trial(),w=>Evidence(w,e=>e with{Timing=timing})),AdaptiveFrameIssue.ScopeOrOrigin);

    [Fact]
    public void ExactIdentityClockLossWarmupQualityAndIndependentWindowsAreAllRequired()
    {
        var t=Trial();
        Rejected(Modify(t,w=>Evidence(w,e=>e with{Mode=ReplayMode.MonitorAll})),AdaptiveFrameIssue.ScopeOrOrigin);
        Rejected(Modify(t,w=>Evidence(w,e=>e with{Target=new(new(0,67890),Target.Source,Target.StreamToken)})),AdaptiveFrameIssue.TargetIdentity);
        Rejected(Modify(t,w=>Evidence(w,e=>e with{Target=new(new(Target.Process.Pid,999),Target.Source,Target.StreamToken),
            SourceReport=e.SourceReport with {FinalProcessIdentity=new(Target.Process.Pid,999)}})),AdaptiveFrameIssue.TargetIdentity);
        Rejected(Modify(t,w=>Evidence(w,e=>e with{SessionId=Guid.NewGuid()})),AdaptiveFrameIssue.SessionOrClock);
        Rejected(Modify(t,w=>Evidence(w,e=>e with{MeasuredRange=e.MeasuredRange with {Clock=new(4,1000)}})),AdaptiveFrameIssue.SessionOrClock);
        Rejected(Modify(t,w=>Evidence(w,e=>e with{WorkloadId=Guid.NewGuid()})),AdaptiveFrameIssue.WorkloadUnconfirmed);
        Rejected(Modify(t,w=>Evidence(w,e=>e with{QualitySettingsId=Guid.NewGuid()})),AdaptiveFrameIssue.QualityOrGenerationUnconfirmed);
        Rejected(Modify(t,w=>Evidence(w,e=>e with{Generation=AdaptiveGenerationState.GeneratedOrMixed})),AdaptiveFrameIssue.QualityOrGenerationUnconfirmed);
        Rejected(t with {Kind=AdaptiveTrialKind.GraphicsQualityTradeoff},AdaptiveFrameIssue.QualityOrGenerationUnconfirmed);
        Rejected(Modify(t,w=>Evidence(w,e=>e with{WarmupCompleted=false})),AdaptiveFrameIssue.InvalidTiming);
        Rejected(Modify(t,w=>Evidence(w,e=>e with{WholeWindowFocusedAndCovered=false})),AdaptiveFrameIssue.SourceCoverage);
        Rejected(Modify(t,w=>Evidence(w,e=>e with{IndependentCapture=false})),AdaptiveFrameIssue.SourceCoverage);
        Rejected(Modify(t,w=>Evidence(w,e=>e with{SourceReport=e.SourceReport with {LogBuffersLost=null}})),AdaptiveFrameIssue.SourceCoverage);
        Rejected(Modify(t,w=>Evidence(w,e=>e with{SourceReport=e.SourceReport with {Acquisition=e.SourceReport.Acquisition with{ConsumerDrops=1}}})),AdaptiveFrameIssue.SourceCoverage);
        Rejected(Modify(t,w=>Evidence(w,e=>e with{SourceReport=e.SourceReport with {Acquisition=e.SourceReport.Acquisition with{Completion=e.SourceReport.Acquisition.Completion with{Drain=ReplayConfirmation.Unreported}}}})),AdaptiveFrameIssue.SourceCoverage);
        Rejected(Modify(t,w=>Evidence(w,e=>e with{CaptureId=t.Pairs![0].Baseline!.Evidence!.CaptureId})),AdaptiveFrameIssue.ReusedOrOverlapping);
        Rejected(Modify(t,w=>Evidence(w,e=>e with{MeasuredRange=new(Clock,35000,55000),WarmupStartTick=30000})),AdaptiveFrameIssue.ReusedOrOverlapping);
        Rejected(t with {Pairs=[t.Pairs![0]]},AdaptiveFrameIssue.InvalidSeries);
    }

    [Fact]
    public void InvalidRunNoPartialMetricsOrHelperNameFallback()
    {
        var t=Trial();
        Rejected(Modify(t,w=>{w.Run!.Warnings.Add("partial");return w;}),AdaptiveFrameIssue.InvalidRun);
        Rejected(Modify(Trial(),w=>{w.Run!.FrameTimesMs[0]=0;return w;}),AdaptiveFrameIssue.InvalidRun);
        Rejected(Modify(Trial(),w=>{w.Run!.FrameTimesMs.Clear();return w;}),AdaptiveFrameIssue.InvalidRun);
        Rejected(Modify(Trial(),w=>{w.Run!.Source="Opti.Bench";return w;}),AdaptiveFrameIssue.ScopeOrOrigin);
        Rejected(Modify(Trial(),w=>w with {Run=new MeasurementRun{Label="helper",Source="ETW",Conditions=w.Run!.Conditions with{ProcessName="steamwebhelper.exe"},FrameTimesMs=w.Run.FrameTimesMs}}),
            AdaptiveFrameIssue.ScopeOrOrigin);
        Rejected(Modify(Trial(),w=>Evidence(w,e=>e with{ThermalState=AdaptiveThermalState.ThrottleObserved})),AdaptiveFrameIssue.ThermalConcern);
    }
}

public sealed class AdaptiveHardwareRouteDoctorTests
{
    private static readonly GpuReplayAdapterNode Integrated=new(0x101,0), Discrete=new(0x202,0);
    private static AdaptiveRouteWindow Route(AdaptiveFrameWindow w,bool actualDiscrete=false)=>new()
    {
        CaptureId=w.Evidence!.CaptureId,Target=AdaptiveFrameAcceptanceTests.Target,Range=w.Evidence.MeasuredRange,
        RenderAdapter=actualDiscrete?Discrete:Integrated,RenderArchitecture=actualDiscrete?GpuReplayArchitecture.Discrete:GpuReplayArchitecture.Uma,
        RenderRole=GpuReplayAdapterRole.VerifiedRender,Qualification=FramePacingQualification.QualifiedByIndependentSource,ContinuousExactRenderBinding=true,
        ThermalLimit=AdaptiveRouteSignal.IndependentlyCheckedNotObserved,PowerLimit=AdaptiveRouteSignal.IndependentlyCheckedNotObserved,
        GpuPipelineLimited=AdaptiveRouteSignal.IndependentlyCheckedNotObserved,CpuCompeting=AdaptiveRouteSignal.IndependentlyCheckedNotObserved,
        SystemMemoryPressure=AdaptiveRouteSignal.IndependentlyCheckedNotObserved,DiskOrIoPressure=AdaptiveRouteSignal.IndependentlyCheckedNotObserved,
        ShaderOrLoading=AdaptiveRouteSignal.IndependentlyCheckedNotObserved,ObsSoftwareEncodingContention=AdaptiveRouteSignal.IndependentlyCheckedNotObserved,
        EligibleInactiveBrowserMemoryPressure=AdaptiveRouteSignal.IndependentlyCheckedNotObserved,
        TargetLocalResidencyPressure=AdaptiveRouteSignal.IndependentlyCheckedNotObserved,
    };
    private static AdaptiveHardwareRouteRequest Request(bool discrete=false,AdaptiveProtectedWorkload tasks=AdaptiveProtectedWorkload.None)
    {
        var windows=new[]{AdaptiveFrameAcceptanceTests.Window(0,tasks:tasks),AdaptiveFrameAcceptanceTests.Window(1,tasks:tasks)};
        var profile=new SystemProfile {Os=new(){Build=26200},Power=new(){OnAcPower=true,ActiveSchemeGuid=AdaptiveFrameAcceptanceTests.Scheme,PowerModeOverlay="Balanced"},
            Gpus=[new(){Luid="0000000000000101",Vendor=GpuVendor.Intel,IsIntegrated=true,DrivesDisplay=true},
                new(){Luid="0000000000000202",Vendor=GpuVendor.Nvidia,IsIntegrated=false,DrivesDisplay=false}]};
        return new(AdaptiveFrameAcceptanceTests.Session,profile,new(AdaptiveFrameAcceptanceTests.Clock,0,55_000),
            FramePacingQualification.QualifiedByIndependentSource,windows,windows.Select(w=>Route(w,discrete)).ToArray(),
            new(){WindowsPerAppGraphicsVerified=true,GpuPreference=AdaptiveGpuPreference.Unassigned,VerifiedHighPerformanceAdapter=Discrete},
            tasks,tasks==0?null:AdaptiveFrameAcceptanceTests.ProtectedGroup);
    }
    private static AdaptiveHardwareRouteRequest Routes(AdaptiveHardwareRouteRequest r,Func<AdaptiveRouteWindow,AdaptiveRouteWindow> map)
        =>r with {Routes=r.Routes!.Select(map).ToArray()};
    private static void NoGrant(AdaptiveHardwareRouteResult r)=>Assert.False(r.CanAuthorizeAction||r.GainPredicted||r.IsNativeCaptureAuthenticated);

    [Fact]
    public void ExactRenderMismatchOffersOfficialPerAppRouteAndFreshSessionNotGenericPreferenceOverride()
    {
        var r=AdaptiveHardwareRouteDoctor.Evaluate(Request());
        Assert.Equal(AdaptiveRouteAction.ReviewWindowsPerAppHighPerformance,r.NextAction);
        Assert.True(r.Options[0].NeedsNewComparableSession);
        Assert.True(r.Options[0].Tradeoffs.HasFlag(AdaptiveRouteTradeoff.GameRestart));NoGrant(r);
        // Connected internal display is on iGPU even while actual game renders on dGPU.
        var alreadyDiscrete=AdaptiveHardwareRouteDoctor.Evaluate(Request(discrete:true));
        Assert.Equal(AdaptiveRouteAction.CollectExactRouteEvidence,alreadyDiscrete.NextAction);
        var outputOnly=AdaptiveHardwareRouteDoctor.Evaluate(Routes(Request(),x=>x with{RenderRole=GpuReplayAdapterRole.OutputOnly}));
        Assert.Equal(AdaptiveRouteIssue.RenderNotVerified,outputOnly.Issues);
        var known=Request();known.Inventory!.Gpus.Add(known.Inventory.Gpus[0]);
        Assert.Equal(AdaptiveRouteIssue.InventoryUnknown,AdaptiveHardwareRouteDoctor.Evaluate(known).Issues);
    }

    [Fact]
    public void ThermalEvidenceOverridesPerformanceOptionsAndPowerRequiresKnownCompatibleConditions()
    {
        var r=AdaptiveHardwareRouteDoctor.Evaluate(Routes(Request(),x=>x with{ThermalLimit=AdaptiveRouteSignal.IndependentlyObserved}));
        Assert.Equal(AdaptiveRouteAction.ReviewThermalCondition,r.NextAction);NoGrant(r);
        var unknown=AdaptiveHardwareRouteDoctor.Evaluate(Routes(Request(),x=>x with{ThermalLimit=AdaptiveRouteSignal.Unknown}));
        Assert.Equal(AdaptiveRouteAction.CollectExactRouteEvidence,unknown.NextAction);
        var req=Routes(Request(discrete:true),x=>x with{PowerLimit=AdaptiveRouteSignal.IndependentlyObserved});
        r=AdaptiveHardwareRouteDoctor.Evaluate(req with{Controls=req.Controls! with{WindowsPowerModeVerified=true}});
        Assert.Equal(AdaptiveRouteAction.ReviewWindowsPowerMode,r.NextAction);NoGrant(r);
    }

    [Fact]
    public void ActualTargetBracketedLocalPressureMaySuggestManualTextureReviewButCapacityOrSelfCannot()
    {
        var req=Routes(Request(discrete:true),x=>x with{TargetLocalResidencyPressure=AdaptiveRouteSignal.IndependentlyObserved,
            LocalMemory=new(GpuReplayScope.TargetProcess,x.Target.Process,x.RenderAdapter,GpuReplayArchitecture.Discrete,GpuReplaySegment.Local,
                GpuReplayBudgetOrigin.TargetProcessBudgetQuery,x.Range,2UL<<30,1UL<<30,2,true,FramePacingQualification.QualifiedByIndependentSource)});
        req=req with{Controls=req.Controls! with{GameTextureControlVerified=true,UserAllowsQualityTradeoffReview=true}};
        var result=AdaptiveHardwareRouteDoctor.Evaluate(req);
        Assert.Equal(AdaptiveRouteAction.ReviewInGameTextureQuality,result.NextAction);
        Assert.True(result.Options[0].NeedsSeparateQualityReview);NoGrant(result);
        var self=Routes(req,x=>x with{LocalMemory=x.LocalMemory! with{Scope=GpuReplayScope.CollectorSelf,Origin=GpuReplayBudgetOrigin.CollectorSelfBudgetQuery}});
        Assert.Equal(AdaptiveRouteAction.CollectExactRouteEvidence,AdaptiveHardwareRouteDoctor.Evaluate(self).NextAction);
        var capacity=Routes(req,x=>x with{LocalMemory=null});
        Assert.Equal(AdaptiveRouteAction.CollectExactRouteEvidence,AdaptiveHardwareRouteDoctor.Evaluate(capacity).NextAction);
        var pipeline=Routes(Request(discrete:true),x=>x with{GpuPipelineLimited=AdaptiveRouteSignal.IndependentlyObserved});
        result=AdaptiveHardwareRouteDoctor.Evaluate(pipeline with{Controls=pipeline.Controls! with{GameQualityUpscalerVerified=true,UserAllowsQualityTradeoffReview=true}});
        Assert.Equal(AdaptiveRouteAction.ReviewInGameQualityUpscaler,result.NextAction);Assert.True(result.Options[0].NeedsSeparateQualityReview);
    }

    [Fact]
    public void HeavyProtectedWorkloadsYieldSpecificObsOrChromeOfficialReviewButNoUnknownNetBenefit()
    {
        var req=Routes(Request(discrete:true,tasks:AdaptiveFrameAcceptanceTests.Heavy),x=>x with{
            ObsSoftwareEncodingContention=AdaptiveRouteSignal.IndependentlyObserved,CpuCompeting=AdaptiveRouteSignal.IndependentlyObserved});
        req=req with{Controls=req.Controls! with{ObsSoftwareEncoderVerified=true,ObsHardwareEncoderAndOutputCompatibilityVerified=true}};
        var result=AdaptiveHardwareRouteDoctor.Evaluate(req);
        Assert.Equal(AdaptiveRouteAction.ReviewObsHardwareEncoder,result.NextAction);
        Assert.True(result.Options[0].NeedsSeparateQualityReview);NoGrant(result);
        // If a task's baseline metric is missing, the same manual option is only a contingent next review.
        var missing=req with{Baseline=req.Baseline!.Select(w=>w with{Auxiliary=w.Auxiliary!.Where(x=>x.Metric!=AdaptiveAuxMetric.RemoteControlInputLatencyMs).ToArray()}).ToArray()};
        var incomplete=AdaptiveHardwareRouteDoctor.Evaluate(missing);
        Assert.Equal(AdaptiveRouteAction.CollectProtectedWorkloadBaseline,incomplete.NextAction);NoGrant(incomplete);
        var competing=Routes(req,x=>x with{GpuPipelineLimited=AdaptiveRouteSignal.IndependentlyObserved});
        Assert.Equal(AdaptiveRouteAction.CollectExactRouteEvidence,AdaptiveHardwareRouteDoctor.Evaluate(competing).NextAction);
        var chrome=Routes(Request(discrete:true,tasks:AdaptiveFrameAcceptanceTests.Heavy),x=>x with{
            EligibleInactiveBrowserMemoryPressure=AdaptiveRouteSignal.IndependentlyObserved,SystemMemoryPressure=AdaptiveRouteSignal.IndependentlyObserved});
        result=AdaptiveHardwareRouteDoctor.Evaluate(chrome with{Controls=chrome.Controls! with{
            ChromeMemorySaverAvailable=true,EligibleInactiveTabsAndActiveExclusionsReviewed=true}});
        Assert.Equal(AdaptiveRouteAction.ReviewChromeInactiveTabMemorySaver,result.NextAction);
        Assert.True(result.Options[0].Tradeoffs.HasFlag(AdaptiveRouteTradeoff.InactiveTabsReload));NoGrant(result);
    }
}
