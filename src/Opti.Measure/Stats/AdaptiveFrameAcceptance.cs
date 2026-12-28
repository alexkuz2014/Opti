using System.Text.Json.Serialization;
using Opti.Core.Stutter;
using Opti.Measure.Capture;

namespace Opti.Measure.Stats;

// This is a measurement/evidence policy, not capture authentication, a native reader, or an action executor.
public enum AdaptiveCaptureOrigin { Unknown, DirectOwnedEtwGame, DirectVerifiedPresentMonGame, Imported, Synthetic, OfflineReplay }
public enum AdaptiveTimingKind { Unknown, PresentCallIntervals, RenderedFrameIntervals, DisplayedFrameIntervals, GeneratedOrMixed }
public enum AdaptiveGenerationState { Unknown, ConfirmedNotGenerated, GeneratedOrMixed }
public enum AdaptiveThermalState { Unknown, IndependentlyCheckedNoThrottle, ThrottleObserved }
public enum AdaptiveTrialKind { SameQuality = 1, GameReserve, GraphicsQualityTradeoff }
public enum AdaptiveFrameVerdict { NotComparable, Inconclusive, NoVerifiedImprovement, RepeatedPacingImprovement, RepeatedSubmissionRateImprovement, RegressionConcern }
public enum AdaptiveMetricVerdict { Inconclusive, WithinNoise, RepeatedImprovement, PossibleRegression, RepeatedRegression }
public enum AdaptiveTrialAdvice { RestoreOnlyIfOwned, ReviewObservedEffectThenSeparateConsent }
public enum AdaptiveAuxScope { Unknown, ExactTarget, WholeSystem, ApprovedBackgroundGroup, ProtectedWorkload }
[Flags]
public enum AdaptiveProtectedWorkload { None=0, ActiveBrowser=1, RemoteControl=2, AudioPlayback=4, Recording=8, Streaming=16, ActiveDownloads=32 }
public enum AdaptiveAuxMetric
{
    CpuPeakCelsius, GpuPeakCelsius, CpuPackageWatts, GpuPackageWatts, PcLatencyMs, ForegroundResponseMs,
    AudioGlitchesPerMinute, NetworkRttMs, NetworkLossPercent, BackgroundPrivateResidentMiB, BackgroundPrivateCommitMiB,
    SystemPagesInputPerSecond, DiskReadOpsPerSecond, DiskWriteOpsPerSecond, DiskReadLatencyMs, DiskWriteLatencyMs,
    ProtectedBrowserResponseMs, RemoteControlInputLatencyMs, RemoteControlUpdateRateHz,
    ProtectedNetworkRttMs, ProtectedNetworkLossPercent, ProtectedAudioGlitchesPerMinute,
    ObsRenderLagFramesPerMinute, ObsEncodeLagFramesPerMinute, ObsNetworkDroppedFramesPerMinute, ObsDeliveredBitrateKbps,
    ProtectedDownloadThroughputMbps,
}
public enum AdaptiveAuxStatus { Unknown, DescriptiveOnly, WithinReviewThreshold, PossibleRegression, NoOperations }
public enum AdaptiveIntervalMetric { MeanSubmissionRateHz, SlowestOnePercentSubmissionRateHz, P95IntervalMs, P99IntervalMs }

[Flags]
public enum AdaptiveFrameIssue
{
    None=0, InvalidSeries=1<<0, InputLimit=1<<1, ScopeOrOrigin=1<<2, TargetIdentity=1<<3, SessionOrClock=1<<4,
    SourceCoverage=1<<5, InvalidTiming=1<<6, ConditionsChanged=1<<7, WorkloadUnconfirmed=1<<8,
    QualityOrGenerationUnconfirmed=1<<9, ReusedOrOverlapping=1<<10, InvalidRun=1<<11,
    ThermalConcern=1<<12, BaselineNoise=1<<13, FrameRegression=1<<14, AuxiliaryUnknown=1<<15,
    AuxiliaryMismatch=1<<16, AuxiliaryRegression=1<<17, PowerOrThermalCoverageUnknown=1<<18,
    ProtectedWorkloadUnknown=1<<19, ProtectedWorkloadChanged=1<<20,
}

/// <summary>Local receipt asserted by an independent exact acquisition owner. Not a proof minted from MeasurementRun labels.
/// No current product adapter is qualified to construct a positive native receipt; this gate does not change that.</summary>
public sealed record AdaptiveWindowEvidence
{
    [JsonIgnore] public Guid SessionId { get; init; }
    [JsonIgnore] public Guid CaptureId { get; init; }
    [JsonIgnore] public Guid WorkloadId { get; init; }
    [JsonIgnore] public Guid QualitySettingsId { get; init; }
    public ReplayMode Mode { get; init; }
    [JsonIgnore] public ReplayStreamIdentity? Target { get; init; }
    [JsonIgnore] public FramePacingRange MeasuredRange { get; init; }
    [JsonIgnore] public long WarmupStartTick { get; init; }
    public AdaptiveCaptureOrigin Origin { get; init; }
    public AdaptiveTimingKind Timing { get; init; }
    public AdaptiveGenerationState Generation { get; init; }
    public FramePacingQualification Qualification { get; init; }
    public bool IndependentCapture { get; init; }
    public bool LifetimeVerifiedThroughDrain { get; init; }
    public bool WholeWindowFocusedAndCovered { get; init; }
    public bool WarmupCompleted { get; init; }
    public bool ExactWorkloadAndQualityVerified { get; init; }
    [JsonIgnore] public FramePacingIngressSourceReport SourceReport { get; init; }
    public AdaptiveThermalState ThermalState { get; init; }
    public bool? AcPowerContinuous { get; init; }
    // A real owner must continuously verify the same active task set and its quality configuration.
    // Unknown never means no active tasks. The opaque group/settings IDs are local only.
    public AdaptiveProtectedWorkload? ProtectedWorkloads { get; init; }
    [JsonIgnore] public Guid? ProtectedGroupId { get; init; }
    [JsonIgnore] public Guid? ProtectedQualitySettingsId { get; init; }
    public bool ProtectedWorkloadContinuityVerified { get; init; }
    [JsonIgnore] public Guid? ApprovedBackgroundGroupId { get; init; }
    public bool BackgroundGroupContinuityVerified { get; init; }
    public bool BackgroundGroupDisjointFromProtectedVerified { get; init; }
}

/// <summary>Independently measured aggregate over the exact window. Absent/partial/scope mismatch is unknown,
/// never a zero. Group memory is private resident/private commit, not reclaimable memory.</summary>
public sealed record AdaptiveAuxObservation(AdaptiveAuxMetric Metric, double? Value,
    [property:JsonIgnore] Guid CaptureId, [property:JsonIgnore] FramePacingRange Range,
    AdaptiveAuxScope Scope, [property:JsonIgnore] ReplayProcessIdentity? Target,
    [property:JsonIgnore] Guid? ScopeGroupId, FramePacingQualification Qualification, bool Complete);
public sealed record AdaptiveFrameWindow([property:JsonIgnore] MeasurementRun? Run,
    [property:JsonIgnore] AdaptiveWindowEvidence? Evidence, [property:JsonIgnore] IReadOnlyList<AdaptiveAuxObservation>? Auxiliary = null);
public sealed record AdaptiveFramePair(AdaptiveFrameWindow? Baseline, AdaptiveFrameWindow? Candidate);
public sealed record AdaptiveFrameTrial([property:JsonIgnore] Guid SessionId, AdaptiveTrialKind Kind,
    [property:JsonIgnore] IReadOnlyList<AdaptiveFramePair>? Pairs, [property:JsonIgnore] Guid? ApprovedBackgroundGroupId = null,
    AdaptiveProtectedWorkload? ExpectedProtectedWorkloads = null, [property:JsonIgnore] Guid? ProtectedGroupId = null);

public sealed record AdaptiveMetricReceipt(AdaptiveIntervalMetric Metric, double Baseline, double Candidate,
    double BaselineSpreadPercent, double CandidateSpreadPercent, double MinimumPairedGainPercent, double MaximumPairedGainPercent,
    AdaptiveMetricVerdict Verdict);
public sealed record AdaptiveAuxReceipt(AdaptiveAuxMetric Metric, AdaptiveAuxStatus Status, double? Baseline, double? Candidate);

/// <summary>Only bounded aggregate comparison. Does not confer provenance or authority to write/retain a setting.</summary>
public sealed class AdaptiveFrameResult
{
    internal AdaptiveFrameResult(AdaptiveFrameVerdict verdict, AdaptiveFrameIssue issues, AdaptiveTrialAdvice advice,
        int pairs, IReadOnlyList<AdaptiveMetricReceipt> metrics, IReadOnlyList<AdaptiveAuxReceipt> auxiliary,
        bool highUpsideRate, bool coreGuardsComplete)
    {
        (Verdict, Issues, Advice, Pairs, MinimumPairedSubmissionGainAtLeast50Percent, CoreTradeoffGuardsComplete) =
            (verdict, issues, advice, pairs, highUpsideRate, coreGuardsComplete);
        Metrics = Array.AsReadOnly(metrics.ToArray());
        Auxiliary = Array.AsReadOnly(auxiliary.ToArray());
    }
    public AdaptiveFrameVerdict Verdict { get; }
    public AdaptiveFrameIssue Issues { get; }
    public AdaptiveTrialAdvice Advice { get; }
    public int Pairs { get; }
    public AdaptiveTimingKind Timing => Metrics.Count > 0 ? AdaptiveTimingKind.PresentCallIntervals : AdaptiveTimingKind.Unknown;
    public IReadOnlyList<AdaptiveMetricReceipt> Metrics { get; }
    public IReadOnlyList<AdaptiveAuxReceipt> Auxiliary { get; }
    public bool MinimumPairedSubmissionGainAtLeast50Percent { get; }
    public bool CoreTradeoffGuardsComplete { get; }
    /// <summary>Conditional measurement review only, not a native effect or consent.</summary>
    public bool NetBenefitReviewEligible => Advice==AdaptiveTrialAdvice.ReviewObservedEffectThenSeparateConsent;
    // This policy cannot independently authenticate an acquisition claim, classify display/rendered/generated frames,
    // verify physical quality or authorize actions. Positive metrics are conditional on the supplied qualified receipt.
    public bool IsNativeCaptureAuthenticated => false;
    public bool CanClaimPerformanceEffect => false;
    public bool CanClaimNetBenefit => false;
    public bool IsDisplayedFrameEvidence => false;
    public bool IsRenderedFrameEvidence => false;
    public bool CanKeepAutomatically => false;
    public bool CanRollbackAutomatically => false;
    public bool CanAuthorizeAction => false;
}

public static class AdaptiveFrameAcceptance
{
    public const int MinimumPairs=2, MaximumPairs=4, MaximumFramesPerWindow=50_000;
    public const double MinimumWindowSeconds=15, MaximumWindowSeconds=120, MinimumWarmupSeconds=3, MaximumWarmupSeconds=60;
    private const AdaptiveProtectedWorkload AllProtected=AdaptiveProtectedWorkload.ActiveBrowser|AdaptiveProtectedWorkload.RemoteControl|
        AdaptiveProtectedWorkload.AudioPlayback|AdaptiveProtectedWorkload.Recording|AdaptiveProtectedWorkload.Streaming|AdaptiveProtectedWorkload.ActiveDownloads;
    private const double Meaningful=0.03, MaximumSpread=0.15;
    private const double MaximumTrialSeconds=30*60;
    private static readonly AdaptiveAuxMetric[] AuxMetrics=Enum.GetValues<AdaptiveAuxMetric>();
    private static readonly HashSet<string> Helpers=new(StringComparer.OrdinalIgnoreCase)
        { "dwm","explorer","obs64","discord","steamwebhelper","msedgewebview2","chrome","msedge","firefox","Opti","Opti.Dev","presentmon" };

    internal sealed record Frozen(AdaptiveWindowEvidence Evidence, RunConditions Conditions, MeasurementRun Run,
        IReadOnlyDictionary<MetricId,double> Values, IReadOnlyDictionary<AdaptiveAuxMetric,double> Aux, AdaptiveFrameIssue AuxiliaryIssues);

    public static AdaptiveFrameResult Evaluate(AdaptiveFrameTrial? trial)
    {
        if (trial?.SessionId is not { } session || session==Guid.Empty ||
            trial.Pairs is not { Count: >=MinimumPairs and <=MaximumPairs } pairs ||
            trial.Kind is not (AdaptiveTrialKind.SameQuality or AdaptiveTrialKind.GameReserve or AdaptiveTrialKind.GraphicsQualityTradeoff))
            return Rejected(AdaptiveFrameIssue.InvalidSeries);
        // Intentional preset/upscaling or frame-generation changes require separately qualified quality/display/latency
        // evidence; ordinary same-quality Present intervals cannot rank that tradeoff.
        if (trial.Kind==AdaptiveTrialKind.GraphicsQualityTradeoff)
            return Rejected(AdaptiveFrameIssue.QualityOrGenerationUnconfirmed);
        if (trial.Kind==AdaptiveTrialKind.GameReserve &&
            (trial.ApprovedBackgroundGroupId is null || trial.ApprovedBackgroundGroupId==Guid.Empty))
            return Rejected(AdaptiveFrameIssue.AuxiliaryMismatch);

        if (trial.ExpectedProtectedWorkloads is { } protectedSet && (protectedSet & ~AllProtected)!=AdaptiveProtectedWorkload.None ||
            trial.Kind==AdaptiveTrialKind.GameReserve && trial.ProtectedGroupId is { } protectedGroup && protectedGroup==trial.ApprovedBackgroundGroupId)
            return Rejected(AdaptiveFrameIssue.ProtectedWorkloadChanged);
        int pairCount=pairs.Count;
        if(pairCount is <MinimumPairs or >MaximumPairs) return Rejected(AdaptiveFrameIssue.InputLimit);
        var before=new Frozen[pairCount]; var after=new Frozen[pairCount];
        var seen=new HashSet<Guid>(); var seenRuns=new HashSet<MeasurementRun>(ReferenceEqualityComparer.Instance);
        AdaptiveFrameIssue issues=AdaptiveFrameIssue.None;
        for (int i=0;i<pairCount;i++)
        {
            var pair=pairs[i];
            if (pair is null) return Rejected(AdaptiveFrameIssue.InvalidSeries);
            foreach (var w in new[] { pair.Baseline,pair.Candidate })
                if (w?.Run is not { } run || !seenRuns.Add(run))
                    return Rejected(AdaptiveFrameIssue.ReusedOrOverlapping);
            if (!TryFreeze(session,pair.Baseline,trial.ApprovedBackgroundGroupId,out var b,out var bi))
                return Rejected(bi);
            if (!TryFreeze(session,pair.Candidate,trial.ApprovedBackgroundGroupId,out var a,out var ai))
                return Rejected(ai);
            before[i]=b!; after[i]=a!;
            if (!seen.Add(b!.Evidence.CaptureId) || !seen.Add(a!.Evidence.CaptureId))
                return Rejected(AdaptiveFrameIssue.ReusedOrOverlapping);
            issues|=b.AuxiliaryIssues|a.AuxiliaryIssues;
        }
        var all=before.Concat(after).ToArray();
        var comparisonIssue=CheckComparable(all);
        if (comparisonIssue!=AdaptiveFrameIssue.None) return Rejected(comparisonIssue);
        if (Comparer.CheckConditions(before.Select(x=>x.Run).ToArray(),after.Select(x=>x.Run).ToArray()).Any())
            return Rejected(AdaptiveFrameIssue.ConditionsChanged);

        var metrics=new[]
        {
            CompareMetric(AdaptiveIntervalMetric.MeanSubmissionRateHz,MetricId.AvgFps,true,before,after),
            CompareMetric(AdaptiveIntervalMetric.SlowestOnePercentSubmissionRateHz,MetricId.Low1Fps,true,before,after),
            CompareMetric(AdaptiveIntervalMetric.P95IntervalMs,MetricId.FrameTimeP95,false,before,after),
            CompareMetric(AdaptiveIntervalMetric.P99IntervalMs,MetricId.FrameTimeP99,false,before,after),
        };
        bool noisy=metrics.Any(x=>x.BaselineSpreadPercent>100*MaximumSpread || x.CandidateSpreadPercent>100*MaximumSpread);
        bool regress=metrics.Any(x=>x.Verdict is AdaptiveMetricVerdict.PossibleRegression or AdaptiveMetricVerdict.RepeatedRegression);
        if (noisy) issues|=AdaptiveFrameIssue.BaselineNoise;
        if (regress) issues|=AdaptiveFrameIssue.FrameRegression;
        var verdict=regress ? AdaptiveFrameVerdict.RegressionConcern : noisy ? AdaptiveFrameVerdict.Inconclusive
            : metrics[0].Verdict==AdaptiveMetricVerdict.RepeatedImprovement ? AdaptiveFrameVerdict.RepeatedSubmissionRateImprovement
            : metrics.Skip(1).Any(x=>x.Verdict==AdaptiveMetricVerdict.RepeatedImprovement) ? AdaptiveFrameVerdict.RepeatedPacingImprovement
            : AdaptiveFrameVerdict.NoVerifiedImprovement;

        var auxiliary=AuxMetrics.Select(metric=>CompareAux(metric,before,after)).ToArray();
        if (auxiliary.Any(x=>x.Status==AdaptiveAuxStatus.Unknown)) issues|=AdaptiveFrameIssue.AuxiliaryUnknown;
        if (auxiliary.Any(x=>x.Status==AdaptiveAuxStatus.PossibleRegression)) issues|=AdaptiveFrameIssue.AuxiliaryRegression;
        bool thermalPower=all.All(w=>w.Evidence.ThermalState==AdaptiveThermalState.IndependentlyCheckedNoThrottle && w.Evidence.AcPowerContinuous==true);
        if (!thermalPower) issues|=AdaptiveFrameIssue.PowerOrThermalCoverageUnknown;
        bool Covered(AdaptiveAuxMetric metric)=>auxiliary.Any(x=>x.Metric==metric && x.Status!=AdaptiveAuxStatus.Unknown);
        // Input latency is not interval time. Power draw and focused response are actual distinct signals.
        bool core=thermalPower && Covered(AdaptiveAuxMetric.PcLatencyMs) &&
            (Covered(AdaptiveAuxMetric.CpuPackageWatts)||Covered(AdaptiveAuxMetric.GpuPackageWatts)) &&
            !issues.HasFlag(AdaptiveFrameIssue.AuxiliaryMismatch) && !issues.HasFlag(AdaptiveFrameIssue.AuxiliaryRegression);
        if (trial.Kind==AdaptiveTrialKind.GameReserve)
            core &= Covered(AdaptiveAuxMetric.BackgroundPrivateResidentMiB) && Covered(AdaptiveAuxMetric.BackgroundPrivateCommitMiB) &&
                Covered(AdaptiveAuxMetric.SystemPagesInputPerSecond) && Covered(AdaptiveAuxMetric.ForegroundResponseMs) &&
                Covered(AdaptiveAuxMetric.DiskReadOpsPerSecond) && Covered(AdaptiveAuxMetric.DiskWriteOpsPerSecond) &&
                Covered(AdaptiveAuxMetric.DiskReadLatencyMs) && Covered(AdaptiveAuxMetric.DiskWriteLatencyMs);
        bool protectedKnown=ProtectedCoverageKnown(trial.ExpectedProtectedWorkloads,trial.ProtectedGroupId,all);
        bool protectedGuard=protectedKnown && ProtectedMetricsCovered(trial.ExpectedProtectedWorkloads!.Value,Covered);
        if (!protectedKnown) issues|=AdaptiveFrameIssue.ProtectedWorkloadUnknown;
        else if (!protectedGuard) issues|=AdaptiveFrameIssue.AuxiliaryUnknown;
        core &= protectedGuard;
        if (!core) issues|=AdaptiveFrameIssue.AuxiliaryUnknown;
        var advice=core && verdict is (AdaptiveFrameVerdict.RepeatedSubmissionRateImprovement or AdaptiveFrameVerdict.RepeatedPacingImprovement)
            ? AdaptiveTrialAdvice.ReviewObservedEffectThenSeparateConsent : AdaptiveTrialAdvice.RestoreOnlyIfOwned;
        // Ambitious descriptive threshold for the submission rate only; never stated as FPS or ability to keep.
        bool highUpside=verdict==AdaptiveFrameVerdict.RepeatedSubmissionRateImprovement &&
            metrics[0].MinimumPairedGainPercent>=50 && metrics[0].Candidate*(1-metrics[0].CandidateSpreadPercent/100.0)
                >=1.5*metrics[0].Baseline*(1+metrics[0].BaselineSpreadPercent/100.0);
        return new(verdict,issues,advice,pairCount,metrics,auxiliary,highUpside,core);
    }

    private static AdaptiveFrameResult Rejected(AdaptiveFrameIssue issue) => new(AdaptiveFrameVerdict.NotComparable,issue,
        AdaptiveTrialAdvice.RestoreOnlyIfOwned,0,[],AuxMetrics.Select(m=>new AdaptiveAuxReceipt(m,AdaptiveAuxStatus.Unknown,null,null)).ToArray(),false,false);

    internal static bool TryFreeze(Guid session,AdaptiveFrameWindow? window,Guid? group,out Frozen? frozen,out AdaptiveFrameIssue issue)
    {
        frozen=null; issue=AdaptiveFrameIssue.None;
        if (window?.Run is not { } run || window.Evidence is not { } e) {issue=AdaptiveFrameIssue.InvalidRun; return false;}
        if (session==Guid.Empty || e.SessionId!=session || e.CaptureId==Guid.Empty || !ValidRange(e.MeasuredRange))
            {issue=AdaptiveFrameIssue.SessionOrClock;return false;}
        if (e.Mode!=ReplayMode.Game || e.Origin is not (AdaptiveCaptureOrigin.DirectOwnedEtwGame or AdaptiveCaptureOrigin.DirectVerifiedPresentMonGame)
            || e.Timing!=AdaptiveTimingKind.PresentCallIntervals || e.Qualification!=FramePacingQualification.QualifiedByIndependentSource)
            {issue=AdaptiveFrameIssue.ScopeOrOrigin;return false;}
        if (e.Target is not {IsValid:true} target || !e.LifetimeVerifiedThroughDrain)
            {issue=AdaptiveFrameIssue.TargetIdentity;return false;}
        if (!e.IndependentCapture || !e.WholeWindowFocusedAndCovered || !QualifiedSource(e.SourceReport,target.Process))
            {issue=AdaptiveFrameIssue.SourceCoverage;return false;}
        if (e.WorkloadId==Guid.Empty || !e.ExactWorkloadAndQualityVerified)
            {issue=AdaptiveFrameIssue.WorkloadUnconfirmed;return false;}
        if (e.QualitySettingsId==Guid.Empty || e.Generation!=AdaptiveGenerationState.ConfirmedNotGenerated)
            {issue=AdaptiveFrameIssue.QualityOrGenerationUnconfirmed;return false;}
        if (group is { } approved && approved!=Guid.Empty &&
            (e.ApprovedBackgroundGroupId!=approved || !e.BackgroundGroupContinuityVerified ||
             !e.BackgroundGroupDisjointFromProtectedVerified || e.ProtectedGroupId==approved))
            {issue=AdaptiveFrameIssue.ProtectedWorkloadChanged;return false;}
        if (e.ThermalState==AdaptiveThermalState.ThrottleObserved || run.ThermalThrottled)
            {issue=AdaptiveFrameIssue.ThermalConcern;return false;}
        if (!Enum.IsDefined(e.ThermalState)) {issue=AdaptiveFrameIssue.SourceCoverage;return false;}
        var conditions=run.Conditions;
        var expectedSource=e.Origin==AdaptiveCaptureOrigin.DirectOwnedEtwGame?"ETW":"PresentMon";
        if (!string.Equals(run.Source,expectedSource,StringComparison.OrdinalIgnoreCase) || conditions is null ||
            !ValidProcess(conditions.ProcessName) || !BoundedText(conditions.Scenario,256))
            {issue=AdaptiveFrameIssue.ScopeOrOrigin;return false;}
        if (conditions.RequestedDurationSec is not (>=MinimumWindowSeconds and <=MaximumWindowSeconds) ||
            conditions.WarmupSec is not (>=MinimumWarmupSeconds and <=MaximumWarmupSeconds) || !e.WarmupCompleted ||
            e.WarmupStartTick<0 || e.WarmupStartTick>e.MeasuredRange.StartTick)
            {issue=AdaptiveFrameIssue.InvalidTiming;return false;}
        double duration=Seconds(e.MeasuredRange);
        double warmup=(e.MeasuredRange.StartTick-e.WarmupStartTick)/(double)e.MeasuredRange.Clock.Frequency;
        if (!double.IsFinite(duration) || !double.IsFinite(warmup) ||
            Math.Abs(duration-conditions.RequestedDurationSec.Value)>conditions.RequestedDurationSec.Value*0.10 ||
            Math.Abs(warmup-conditions.WarmupSec.Value)>Math.Max(.25,conditions.WarmupSec.Value*.10))
            {issue=AdaptiveFrameIssue.InvalidTiming;return false;}
        if (conditions.Width is not (>0 and <=16384) || conditions.Height is not (>0 and <=16384) ||
            conditions.RefreshHz is not (>0 and <=1000) || !BoundedText(conditions.DisplayDevice,128) ||
            conditions.OnAcPower!=true || !Guid.TryParse(conditions.PowerScheme,out var scheme) || scheme==Guid.Empty)
            {issue=AdaptiveFrameIssue.ConditionsChanged;return false;}
        if (run.Warnings is not { Count:0 } || run.FrameTimesMs is not { Count:>=300 and <=MaximumFramesPerWindow } frames)
            {issue=AdaptiveFrameIssue.InvalidRun;return false;}
        // The owner must supply a completed run, never a concurrently written list. Copy once under a hard cap
        // and validate the detached data, never mutate the original or emit its labels/raw frame intervals.
        var count=frames.Count;
        if(count is <300 or >MaximumFramesPerWindow){issue=AdaptiveFrameIssue.InputLimit;return false;}
        double[] copied=new double[count];
        try {for(int i=0;i<count;i++) copied[i]=frames[i];}
        catch(ArgumentException) {issue=AdaptiveFrameIssue.InvalidRun;return false;}
        if (copied.Length!=count || frames.Count!=count || copied.Length>MaximumFramesPerWindow ||
            copied.Any(x=>!double.IsFinite(x)||x<.001||x>60_000))
            {issue=AdaptiveFrameIssue.InvalidRun;return false;}
        var detached=new MeasurementRun {Label="AFE", Source=expectedSource, Conditions=conditions,
            FrameTimesMs=new(copied), Warnings=[]};
        if (!BaselineEvidence.IsUsable(detached) || Math.Abs(detached.DurationSec-duration)>duration*.10)
            {issue=AdaptiveFrameIssue.InvalidTiming;return false;}
        var values=Metrics.ComputeAll(copied);
        if (values.Values.Any(v=>!double.IsFinite(v)) || values[MetricId.AvgFps]<=0 ||
            values[MetricId.Low1Fps]<=0 || values[MetricId.FrameTimeP95]<=0 || values[MetricId.FrameTimeP99]<=0)
            {issue=AdaptiveFrameIssue.InvalidRun;return false;}
        var aux=ReadAux(window.Auxiliary,e,group,out var auxIssue);
        frozen=new(e,conditions,detached,values,aux,auxIssue);
        return true;
    }

    internal static AdaptiveFrameIssue CheckComparable(IReadOnlyList<Frozen> all)
    {
        if (all.Count==0) return AdaptiveFrameIssue.InvalidSeries;
        var first=all[0]; long previous=first.Evidence.WarmupStartTick;
        foreach(var row in all)
        {
            var e=row.Evidence;
            if (e.SessionId!=first.Evidence.SessionId || e.MeasuredRange.Clock!=first.Evidence.MeasuredRange.Clock)
                return AdaptiveFrameIssue.SessionOrClock;
            if (e.Target!=first.Evidence.Target) return AdaptiveFrameIssue.TargetIdentity;
            if (e.Origin!=first.Evidence.Origin || e.Timing!=first.Evidence.Timing) return AdaptiveFrameIssue.ScopeOrOrigin;
            if (e.WorkloadId!=first.Evidence.WorkloadId) return AdaptiveFrameIssue.WorkloadUnconfirmed;
            if (e.QualitySettingsId!=first.Evidence.QualitySettingsId || e.Generation!=first.Evidence.Generation)
                return AdaptiveFrameIssue.QualityOrGenerationUnconfirmed;
            if (e.ProtectedWorkloads!=first.Evidence.ProtectedWorkloads || e.ProtectedGroupId!=first.Evidence.ProtectedGroupId ||
                e.ProtectedQualitySettingsId!=first.Evidence.ProtectedQualitySettingsId ||
                e.ApprovedBackgroundGroupId!=first.Evidence.ApprovedBackgroundGroupId)
                return AdaptiveFrameIssue.ProtectedWorkloadChanged;
            if (row.Conditions!=first.Conditions) return AdaptiveFrameIssue.ConditionsChanged;
            if (e.WarmupStartTick<previous || e.MeasuredRange.StartTick<previous) return AdaptiveFrameIssue.ReusedOrOverlapping;
            previous=e.MeasuredRange.EndTick;
        }
        if ((previous-first.Evidence.WarmupStartTick)/(double)first.Evidence.MeasuredRange.Clock.Frequency>MaximumTrialSeconds)
            return AdaptiveFrameIssue.InputLimit;
        return AdaptiveFrameIssue.None;
    }

    private static bool QualifiedSource(FramePacingIngressSourceReport report,ReplayProcessIdentity target)
    {
        var q=report.Acquisition;
        return q.SourceEnabled==true && q.ClockContinuous==true && q.ProviderEventsLost==0 &&
            q.RealTimeBuffersLost==0 && q.ConsumerDrops==0 && report.LogBuffersLost==0 &&
            q.Completion.End==ReplayEnd.Exhausted && q.Completion.Stop==ReplayConfirmation.Confirmed &&
            q.Completion.Drain==ReplayConfirmation.Confirmed && q.Completion.SourceDroppedObservations==0 &&
            report.FinalProcessIdentity==target && report.ActivitySourceConfirmed==true;
    }
    internal static bool ValidRange(FramePacingRange range)=>range.Clock.IsValid && range.Clock.Frequency<=10_000_000_000L &&
        range.StartTick>=0 && range.EndTick>range.StartTick;
    internal static double Seconds(FramePacingRange r)=>(r.EndTick-r.StartTick)/(double)r.Clock.Frequency;
    private static bool BoundedText(string? value,int maximum)=>!string.IsNullOrWhiteSpace(value)&&value.Length<=maximum;
    private static bool ValidProcess(string? name)
    {
        if (!BoundedText(name,128) || name!.IndexOfAny(['/','\\',':','?','*','"'])>=0) return false;
        var normalized=name.Trim();
        if (normalized.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)) normalized=normalized[..^4];
        return normalized.Length>0 && !Helpers.Contains(normalized) && !normalized.StartsWith("pid ",StringComparison.OrdinalIgnoreCase);
    }

    private static AdaptiveMetricReceipt CompareMetric(AdaptiveIntervalMetric metric,MetricId id,bool higher,Frozen[] before,Frozen[] after)
    {
        var b=before.Select(w=>w.Values[id]).ToArray(); var a=after.Select(w=>w.Values[id]).ToArray();
        var bm=b.Average(); var am=a.Average();
        var bs=(b.Max()-b.Min())/bm; var @as=(a.Max()-a.Min())/am;
        var noise=Math.Max(Meaningful,Math.Max(bs,@as));
        var gains=b.Zip(a,(x,y)=>(higher?y-x:x-y)/x).ToArray();
        bool separatedBetter=higher?a.Min()>b.Max():a.Max()<b.Min();
        bool separatedWorse=higher?a.Max()<b.Min():a.Min()>b.Max();
        var verdict=gains.Max() < -noise && separatedWorse ? AdaptiveMetricVerdict.RepeatedRegression
            : gains.Min() < -Meaningful ? AdaptiveMetricVerdict.PossibleRegression
            : bs>MaximumSpread || @as>MaximumSpread ? AdaptiveMetricVerdict.Inconclusive
            : gains.Min()>noise && separatedBetter ? AdaptiveMetricVerdict.RepeatedImprovement : AdaptiveMetricVerdict.WithinNoise;
        return new(metric,bm,am,100*bs,100*@as,100*gains.Min(),100*gains.Max(),verdict);
    }

    private static Dictionary<AdaptiveAuxMetric,double> ReadAux(IReadOnlyList<AdaptiveAuxObservation>? input,
        AdaptiveWindowEvidence evidence,Guid? group,out AdaptiveFrameIssue issues)
    {
        issues=AdaptiveFrameIssue.None;
        var values=new Dictionary<AdaptiveAuxMetric,double>();
        if (input is null) return values;
        if (input.Count>AuxMetrics.Length) {issues=AdaptiveFrameIssue.AuxiliaryMismatch;return values;}
        var seen=new HashSet<AdaptiveAuxMetric>();
        foreach(var row in input)
        {
            if (row is null||!Enum.IsDefined(row.Metric)||!seen.Add(row.Metric))
            {issues|=AdaptiveFrameIssue.AuxiliaryMismatch; if(row is not null)values.Remove(row.Metric);continue;}
            if (row.CaptureId!=evidence.CaptureId || row.Range!=evidence.MeasuredRange ||
                row.Qualification!=FramePacingQualification.QualifiedByIndependentSource || !row.Complete || !AuxScopeMatches(row,evidence,group))
            {issues|=AdaptiveFrameIssue.AuxiliaryMismatch;continue;}
            if(row.Value is not { } value) continue; // explicit unknown
            if (!ValidAuxValue(row.Metric,value)) {issues|=AdaptiveFrameIssue.AuxiliaryMismatch;continue;}
            values.Add(row.Metric,value);
        }
        // Latency without positive I/O is not an observed latency. Preserve actual zero rates separately.
        foreach(var (latency,ops) in new[] {(AdaptiveAuxMetric.DiskReadLatencyMs,AdaptiveAuxMetric.DiskReadOpsPerSecond),
            (AdaptiveAuxMetric.DiskWriteLatencyMs,AdaptiveAuxMetric.DiskWriteOpsPerSecond)})
            if(values.ContainsKey(latency)&&(!values.TryGetValue(ops,out var count)||count<=0))
            {values.Remove(latency);issues|=AdaptiveFrameIssue.AuxiliaryMismatch;}
        return values;
    }
    private static bool AuxScopeMatches(AdaptiveAuxObservation row,AdaptiveWindowEvidence e,Guid? group)
        => row.Metric switch
        {
            AdaptiveAuxMetric.BackgroundPrivateResidentMiB or AdaptiveAuxMetric.BackgroundPrivateCommitMiB=>
                row.Scope==AdaptiveAuxScope.ApprovedBackgroundGroup && group is not null && group!=Guid.Empty &&
                row.ScopeGroupId==group && row.Target is null,
            AdaptiveAuxMetric.ProtectedBrowserResponseMs or AdaptiveAuxMetric.RemoteControlInputLatencyMs or
            AdaptiveAuxMetric.RemoteControlUpdateRateHz or AdaptiveAuxMetric.ProtectedNetworkRttMs or AdaptiveAuxMetric.ProtectedNetworkLossPercent or
            AdaptiveAuxMetric.ProtectedAudioGlitchesPerMinute or AdaptiveAuxMetric.ObsRenderLagFramesPerMinute or
            AdaptiveAuxMetric.ObsEncodeLagFramesPerMinute or AdaptiveAuxMetric.ObsNetworkDroppedFramesPerMinute or
            AdaptiveAuxMetric.ObsDeliveredBitrateKbps or AdaptiveAuxMetric.ProtectedDownloadThroughputMbps=>
                row.Scope==AdaptiveAuxScope.ProtectedWorkload && e.ProtectedGroupId is { } protectedGroup && protectedGroup!=Guid.Empty &&
                row.ScopeGroupId==protectedGroup && row.Target is null && e.ProtectedWorkloadContinuityVerified &&
                ProtectedMetricApplies(row.Metric,e.ProtectedWorkloads),
            AdaptiveAuxMetric.PcLatencyMs or AdaptiveAuxMetric.ForegroundResponseMs=>
                row.Scope==AdaptiveAuxScope.ExactTarget && row.Target==e.Target!.Value.Process && row.ScopeGroupId is null,
            _=>row.Scope==AdaptiveAuxScope.WholeSystem && row.Target is null && row.ScopeGroupId is null,
        };
    private static bool ProtectedMetricApplies(AdaptiveAuxMetric metric,AdaptiveProtectedWorkload? workload)
    {
        if(workload is not { } tasks) return false;
        return metric switch
        {
            AdaptiveAuxMetric.ProtectedBrowserResponseMs=>tasks.HasFlag(AdaptiveProtectedWorkload.ActiveBrowser),
            AdaptiveAuxMetric.RemoteControlInputLatencyMs or AdaptiveAuxMetric.RemoteControlUpdateRateHz=>tasks.HasFlag(AdaptiveProtectedWorkload.RemoteControl),
            AdaptiveAuxMetric.ProtectedAudioGlitchesPerMinute=>tasks.HasFlag(AdaptiveProtectedWorkload.AudioPlayback),
            AdaptiveAuxMetric.ObsRenderLagFramesPerMinute or AdaptiveAuxMetric.ObsEncodeLagFramesPerMinute=>
                (tasks&(AdaptiveProtectedWorkload.Recording|AdaptiveProtectedWorkload.Streaming))!=0,
            AdaptiveAuxMetric.ObsNetworkDroppedFramesPerMinute or AdaptiveAuxMetric.ObsDeliveredBitrateKbps=>tasks.HasFlag(AdaptiveProtectedWorkload.Streaming),
            AdaptiveAuxMetric.ProtectedNetworkRttMs or AdaptiveAuxMetric.ProtectedNetworkLossPercent=>
                (tasks&(AdaptiveProtectedWorkload.RemoteControl|AdaptiveProtectedWorkload.Streaming|AdaptiveProtectedWorkload.ActiveDownloads))!=0,
            AdaptiveAuxMetric.ProtectedDownloadThroughputMbps=>tasks.HasFlag(AdaptiveProtectedWorkload.ActiveDownloads),
            _=>false,
        };
    }
    private static bool ValidAuxValue(AdaptiveAuxMetric metric,double v)
    {
        if(!double.IsFinite(v))return false;
        return metric switch
        {
            AdaptiveAuxMetric.CpuPeakCelsius or AdaptiveAuxMetric.GpuPeakCelsius=>v is >=-20 and <=150,
            AdaptiveAuxMetric.CpuPackageWatts or AdaptiveAuxMetric.GpuPackageWatts=>v is >0 and <=2000,
            AdaptiveAuxMetric.PcLatencyMs or AdaptiveAuxMetric.ForegroundResponseMs or AdaptiveAuxMetric.NetworkRttMs or
            AdaptiveAuxMetric.ProtectedBrowserResponseMs or AdaptiveAuxMetric.RemoteControlInputLatencyMs or
            AdaptiveAuxMetric.ProtectedNetworkRttMs=>v is >0 and <=60_000,
            AdaptiveAuxMetric.RemoteControlUpdateRateHz=>v is >=0 and <=1000,
            AdaptiveAuxMetric.ObsDeliveredBitrateKbps=>v is >=0 and <=1_000_000_000,
            AdaptiveAuxMetric.ProtectedDownloadThroughputMbps=>v is >=0 and <=1_000_000,
            AdaptiveAuxMetric.DiskReadLatencyMs or AdaptiveAuxMetric.DiskWriteLatencyMs=>v is >=0 and <=60_000,
            AdaptiveAuxMetric.NetworkLossPercent or AdaptiveAuxMetric.ProtectedNetworkLossPercent=>v is >=0 and <=100,
            AdaptiveAuxMetric.AudioGlitchesPerMinute or AdaptiveAuxMetric.ProtectedAudioGlitchesPerMinute or
            AdaptiveAuxMetric.ObsRenderLagFramesPerMinute or AdaptiveAuxMetric.ObsEncodeLagFramesPerMinute or
            AdaptiveAuxMetric.ObsNetworkDroppedFramesPerMinute=>v is >=0 and <=60_000,
            AdaptiveAuxMetric.BackgroundPrivateResidentMiB or AdaptiveAuxMetric.BackgroundPrivateCommitMiB=>v is >=0 and <=16_777_216,
            AdaptiveAuxMetric.SystemPagesInputPerSecond or AdaptiveAuxMetric.DiskReadOpsPerSecond or AdaptiveAuxMetric.DiskWriteOpsPerSecond=>v is >=0 and <=100_000_000,
            _=>false,
        };
    }
    internal static bool ProtectedCoverageKnown(AdaptiveProtectedWorkload? expected,Guid? group,IReadOnlyList<Frozen> all)
    {
        if (expected is not { } workloads || (workloads&~AllProtected)!=AdaptiveProtectedWorkload.None||all.Count==0)
            return false;
        if (workloads==AdaptiveProtectedWorkload.None)
            return group is null && all.All(w=>w.Evidence.ProtectedWorkloads==workloads &&
                w.Evidence.ProtectedWorkloadContinuityVerified && w.Evidence.ProtectedGroupId is null &&
                w.Evidence.ProtectedQualitySettingsId is null);
        return group is { } id && id!=Guid.Empty && all.All(w=>w.Evidence.ProtectedWorkloads==workloads &&
            w.Evidence.ProtectedGroupId==group && w.Evidence.ProtectedWorkloadContinuityVerified &&
            w.Evidence.ProtectedQualitySettingsId is { } quality && quality!=Guid.Empty &&
            quality==all[0].Evidence.ProtectedQualitySettingsId);
    }
    internal static bool ProtectedMetricsCovered(AdaptiveProtectedWorkload workloads,Func<AdaptiveAuxMetric,bool> covered)
    {
        bool Need(AdaptiveProtectedWorkload flag,params AdaptiveAuxMetric[] metrics)=>!workloads.HasFlag(flag)||metrics.All(covered);
        return Need(AdaptiveProtectedWorkload.ActiveBrowser,AdaptiveAuxMetric.ProtectedBrowserResponseMs) &&
            Need(AdaptiveProtectedWorkload.RemoteControl,AdaptiveAuxMetric.RemoteControlInputLatencyMs,
                AdaptiveAuxMetric.RemoteControlUpdateRateHz,AdaptiveAuxMetric.ProtectedNetworkRttMs,AdaptiveAuxMetric.ProtectedNetworkLossPercent) &&
            Need(AdaptiveProtectedWorkload.AudioPlayback,AdaptiveAuxMetric.ProtectedAudioGlitchesPerMinute) &&
            Need(AdaptiveProtectedWorkload.Recording,AdaptiveAuxMetric.ObsRenderLagFramesPerMinute,AdaptiveAuxMetric.ObsEncodeLagFramesPerMinute) &&
            Need(AdaptiveProtectedWorkload.Streaming,AdaptiveAuxMetric.ObsRenderLagFramesPerMinute,AdaptiveAuxMetric.ObsEncodeLagFramesPerMinute,
                AdaptiveAuxMetric.ObsNetworkDroppedFramesPerMinute,AdaptiveAuxMetric.ObsDeliveredBitrateKbps,
                AdaptiveAuxMetric.ProtectedNetworkLossPercent) &&
            Need(AdaptiveProtectedWorkload.ActiveDownloads,AdaptiveAuxMetric.ProtectedDownloadThroughputMbps);
    }
    private static AdaptiveAuxReceipt CompareAux(AdaptiveAuxMetric metric,Frozen[] before,Frozen[] after)
    {
        var all=before.Concat(after).ToArray();
        var ops=metric switch { AdaptiveAuxMetric.DiskReadLatencyMs=>AdaptiveAuxMetric.DiskReadOpsPerSecond,
            AdaptiveAuxMetric.DiskWriteLatencyMs=>AdaptiveAuxMetric.DiskWriteOpsPerSecond, _=>(AdaptiveAuxMetric?)null };
        if (ops is { } op && all.All(w=>w.Aux.TryGetValue(op,out var rate)&&rate==0))
            return new(metric,AdaptiveAuxStatus.NoOperations,null,null);
        if (all.Any(w=>!w.Aux.ContainsKey(metric))) return new(metric,AdaptiveAuxStatus.Unknown,null,null);
        var b=before.Select(w=>w.Aux[metric]).ToArray();var a=after.Select(w=>w.Aux[metric]).ToArray();
        if (metric is AdaptiveAuxMetric.BackgroundPrivateResidentMiB or AdaptiveAuxMetric.BackgroundPrivateCommitMiB
            or AdaptiveAuxMetric.DiskReadOpsPerSecond or AdaptiveAuxMetric.DiskWriteOpsPerSecond)
            return new(metric,AdaptiveAuxStatus.DescriptiveOnly,b.Average(),a.Average());
        // Review thresholds flag possible adverse tradeoffs, not safety claims or sensor-calibrated limits.
        static double Margin(AdaptiveAuxMetric m,double baseline)=>m switch
        {
            AdaptiveAuxMetric.CpuPeakCelsius or AdaptiveAuxMetric.GpuPeakCelsius=>2,
            AdaptiveAuxMetric.CpuPackageWatts or AdaptiveAuxMetric.GpuPackageWatts=>Math.Max(5,baseline*.05),
            AdaptiveAuxMetric.AudioGlitchesPerMinute or AdaptiveAuxMetric.ProtectedAudioGlitchesPerMinute or
            AdaptiveAuxMetric.ObsRenderLagFramesPerMinute or AdaptiveAuxMetric.ObsEncodeLagFramesPerMinute or
            AdaptiveAuxMetric.ObsNetworkDroppedFramesPerMinute=>0,
            AdaptiveAuxMetric.NetworkLossPercent or AdaptiveAuxMetric.ProtectedNetworkLossPercent=>.1,
            AdaptiveAuxMetric.SystemPagesInputPerSecond=>Math.Max(1,baseline*.10),
            _=>Math.Max(.5,baseline*.05),
        };
        bool higherBetter=metric is AdaptiveAuxMetric.RemoteControlUpdateRateHz or AdaptiveAuxMetric.ObsDeliveredBitrateKbps or
            AdaptiveAuxMetric.ProtectedDownloadThroughputMbps;
        bool adverse=b.Zip(a,(x,y)=>(higherBetter?x-y:y-x)>Margin(metric,x)).Any(x=>x);
        return new(metric,adverse?AdaptiveAuxStatus.PossibleRegression:AdaptiveAuxStatus.WithinReviewThreshold,b.Average(),a.Average());
    }
}
