using Opti.Measure.Stats;
using Opti.Native;

namespace Opti.Workflow.Adaptive;

/// <summary>Resource-only acceptance for a bounded approved EcoQoS trial. Reuses the existing
/// AdaptiveFrameAcceptance protected workload/metric/thermal vocabulary, not its frame verdict.
/// No fabricated frame observations, capture authentication or permission to write.</summary>
internal static class ClosedLoopResourceAcceptance
{
    internal static readonly TimeSpan MinimumWindow = TimeSpan.FromSeconds(6);
    internal static readonly TimeSpan MaximumWindow = TimeSpan.FromSeconds(12);
    internal const int MinimumIntervals = 3;
    private static readonly AdaptiveProtectedWorkload KnownRoles = AdaptiveProtectedWorkload.ActiveBrowser |
        AdaptiveProtectedWorkload.RemoteControl | AdaptiveProtectedWorkload.AudioPlayback | AdaptiveProtectedWorkload.Recording |
        AdaptiveProtectedWorkload.Streaming | AdaptiveProtectedWorkload.ActiveDownloads;

    private static bool SafeDate(DateTimeOffset t) => t.Offset == TimeSpan.Zero && t.Year is >= 2000 and <= 2100;
    private static bool Percentage(double x) => double.IsFinite(x) && x >= 0 && x <= 100;

    internal static bool ValidWindow(ClosedLoopResourceWindow? w, ClosedLoopTrialScope scope, ClosedLoopObservationStage stage,
        BackgroundEfficiency setting, TimeProvider clock)
    {
        if (w is null || !ReferenceEquals(w.Scope, scope) || w.Stage != stage || w.CaptureId == Guid.Empty ||
            w.WorkloadKey == Guid.Empty || w.QualityKey == Guid.Empty || w.HeldReadSourceKey == Guid.Empty || !SafeDate(w.StartedUtc) || !SafeDate(w.EndedUtc) ||
            w.EndedUtc <= w.StartedUtc || w.EndedUtc > clock.GetUtcNow() || w.StartedTick >= w.EndedTick || w.EndedTick > clock.GetTimestamp() ||
            w.CoveredIntervals is < MinimumIntervals or > 24 || w.MissingIntervals != 0 || w.TargetSetting != setting ||
            !w.IndependentHeldRead || !w.SameSceneAndQualityVerified || !w.ForegroundContinuityVerified ||
            !w.PowerContinuousVerified || w.OnAcPower is null || w.ThermalState != AdaptiveThermalState.IndependentlyCheckedNoThrottle ||
            !w.ProtectedScopeVerified || !w.ProtectedContinuityVerified || !w.TargetDisjointFromProtectedVerified ||
            !w.OtherAppsUnchangedVerified || (w.ProtectedWorkloads & ~KnownRoles) != 0 ||
            !Percentage(w.SystemBusyPercent) || !Percentage(w.GameSharePercent) || !Percentage(w.TargetSharePercent) ||
            w.GameSharePercent + w.TargetSharePercent > w.SystemBusyPercent + 0.01 || w.GameSharePercent < 1)
            return false;
        try
        {
            var elapsed = clock.GetElapsedTime(w.StartedTick, w.EndedTick);
            if (elapsed < MinimumWindow || elapsed > MaximumWindow ||
                (w.EndedUtc - w.StartedUtc - elapsed).Duration() > TimeSpan.FromSeconds(1)) return false;
            return ProtectedRows(w) is not null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OverflowException or NullReferenceException)
        { return false; }
    }

    internal static bool SameContext(ClosedLoopResourceWindow a, ClosedLoopResourceWindow b) =>
        ReferenceEquals(a.Scope,b.Scope) && a.HeldReadSourceKey == b.HeldReadSourceKey &&
        a.WorkloadKey == b.WorkloadKey && a.QualityKey == b.QualityKey &&
        a.OnAcPower == b.OnAcPower && a.ProtectedWorkloads == b.ProtectedWorkloads;

    internal static bool OrderedIndependent(ClosedLoopResourceWindow a, ClosedLoopResourceWindow b) =>
        a.CaptureId != b.CaptureId && a.EndedUtc <= b.StartedUtc && a.EndedTick <= b.StartedTick;

    // These are actual accepted monotonic brackets, not intended durations or
    // nominal counts. Percentages/rates from different observation spans or
    // interval counts are not a fair paired trial. No resampling/truncation.
    private static bool SameSampling(ClosedLoopResourceWindow a, ClosedLoopResourceWindow b) =>
        a.CoveredIntervals == b.CoveredIntervals && a.MissingIntervals == b.MissingIntervals &&
        a.EndedTick > a.StartedTick && b.EndedTick > b.StartedTick &&
        (decimal)a.EndedTick - a.StartedTick == (decimal)b.EndedTick - b.StartedTick;

    internal static bool ValidBaseline(ClosedLoopBaseline? baseline, ClosedLoopTrialScope scope, TimeProvider clock)
    {
        if (baseline is null || !baseline.ScopeLost.CanBeCanceled || baseline.ScopeLost.IsCancellationRequested ||
            !ValidWindow(baseline.First, scope, ClosedLoopObservationStage.BaselineFirst, BackgroundEfficiency.SystemManaged, clock) ||
            !ValidWindow(baseline.Second, scope, ClosedLoopObservationStage.BaselineSecond, BackgroundEfficiency.SystemManaged, clock)) return false;
        var a = baseline.First; var b = baseline.Second; var accepted = scope.Admission.Final;
        if (!SameContext(a,b) || !SameSampling(a,b) || !OrderedIndependent(a,b) || a.StartedUtc < accepted.StartedUtc ||
            b.EndedUtc > accepted.EndedUtc || accepted.EndedUtc - b.EndedUtc > TimeSpan.FromSeconds(30) ||
            clock.GetUtcNow() - b.EndedUtc > TimeSpan.FromMinutes(2) ||
            a.SystemBusyPercent < 95 || b.SystemBusyPercent < 95 || a.TargetSharePercent < 10 || b.TargetSharePercent < 10 ||
            Math.Abs(a.SystemBusyPercent - b.SystemBusyPercent) > 3 || Math.Abs(a.TargetSharePercent - b.TargetSharePercent) > 2 ||
            Math.Abs(a.GameSharePercent - b.GameSharePercent) > 2) return false;
        // Stable baseline protection metrics are deliberately conservative; unequal inputs require a new observation.
        var ar = ProtectedRows(a); var br = ProtectedRows(b);
        return ar is not null && br is not null && ar.Count == br.Count && ar.All(p => br.TryGetValue(p.Key,out var value) &&
            Math.Abs(value - p.Value) <= Math.Max(0.001, Math.Abs(p.Value) * 0.02));
    }

    // Stop immediately on a demonstrated loss of context/protected quality after a window;
    // do not wait for the second pair while a temporary policy is active.
    internal static bool SafeObservedContext(ClosedLoopBaseline baseline, ClosedLoopResourceWindow observed)
    {
        var reference = observed.Stage == ClosedLoopObservationStage.CandidateSecond ? baseline.Second : baseline.First;
        return SameContext(reference,observed) && SameSampling(reference,observed) &&
            OrderedIndependent(baseline.Second,observed) && observed.CaptureId != baseline.First.CaptureId &&
            ProtectedNoRegression(reference,observed) &&
            observed.GameSharePercent+2>=reference.GameSharePercent &&
            (observed.Stage!=ClosedLoopObservationStage.Retention ||
             (SameContext(baseline.Second,observed) && SameSampling(baseline.Second,observed) && ProtectedNoRegression(baseline.Second,observed) &&
              observed.GameSharePercent+2>=baseline.Second.GameSharePercent));
    }

    internal static ClosedLoopTrialEffect Compare(ClosedLoopBaseline baseline, ClosedLoopResourceWindow? first,
        ClosedLoopResourceWindow? second, ClosedLoopTrialScope scope, TimeProvider clock)
    {
        if (!ValidWindow(first,scope,ClosedLoopObservationStage.CandidateFirst,BackgroundEfficiency.EcoQoS,clock) ||
            !ValidWindow(second,scope,ClosedLoopObservationStage.CandidateSecond,BackgroundEfficiency.EcoQoS,clock))
            return ClosedLoopTrialEffect.RegressionOrQualityUnconfirmed;
        var a = baseline.First; var b = baseline.Second; var x = first!; var y = second!;
        if (!SameContext(a,x) || !SameContext(b,y) || !SameSampling(a,b) || !SameSampling(a,x) || !SameSampling(b,y) ||
            !OrderedIndependent(b,x) || !OrderedIndependent(x,y) ||
            new[] {a.CaptureId,b.CaptureId,x.CaptureId,y.CaptureId}.Distinct().Count()!=4 ||
            !ProtectedNoRegression(a,x) || !ProtectedNoRegression(b,y) ||
            x.GameSharePercent+2<a.GameSharePercent || y.GameSharePercent+2<b.GameSharePercent)
            return ClosedLoopTrialEffect.RegressionOrQualityUnconfirmed;
        return Relief(a,x) && Relief(b,y) ? ClosedLoopTrialEffect.RepeatedResourceRelief : ClosedLoopTrialEffect.Inconclusive;
    }

    internal static bool RetentionStillQualified(ClosedLoopBaseline baseline, ClosedLoopResourceWindow first,
        ClosedLoopResourceWindow second, ClosedLoopResourceWindow? retained, ClosedLoopTrialScope scope, TimeProvider clock)
    {
        if (!ValidWindow(retained,scope,ClosedLoopObservationStage.Retention,BackgroundEfficiency.EcoQoS,clock)) return false;
        var r = retained!;
        return SameContext(baseline.First,r) && SameContext(baseline.Second,r) &&
            SameSampling(baseline.First,r) && SameSampling(baseline.Second,r) && OrderedIndependent(second,r) &&
            new[]{baseline.First.CaptureId,baseline.Second.CaptureId,first.CaptureId,second.CaptureId,r.CaptureId}.Distinct().Count()==5 &&
            Relief(baseline.First,r) && Relief(baseline.Second,r) && ProtectedNoRegression(baseline.First,r) &&
            ProtectedNoRegression(baseline.Second,r) && r.GameSharePercent+2>=Math.Max(baseline.First.GameSharePercent,baseline.Second.GameSharePercent);
    }

    // Fixed conservative resource objective in the same scene: repeated system CPU busy-time relief
    // AND target share reduction, not simply disappearance, a lower target share alone, or measured FPS.
    private static bool Relief(ClosedLoopResourceWindow baseline, ClosedLoopResourceWindow candidate) =>
        baseline.SystemBusyPercent - candidate.SystemBusyPercent >= 5 && baseline.TargetSharePercent - candidate.TargetSharePercent >= 3;

    private static HashSet<AdaptiveAuxMetric> Required(AdaptiveProtectedWorkload flags)
    {
        var required=new HashSet<AdaptiveAuxMetric>();
        if (flags.HasFlag(AdaptiveProtectedWorkload.ActiveBrowser)) required.Add(AdaptiveAuxMetric.ProtectedBrowserResponseMs);
        if (flags.HasFlag(AdaptiveProtectedWorkload.RemoteControl)) required.UnionWith([AdaptiveAuxMetric.RemoteControlInputLatencyMs,
            AdaptiveAuxMetric.RemoteControlUpdateRateHz,AdaptiveAuxMetric.ProtectedNetworkRttMs,AdaptiveAuxMetric.ProtectedNetworkLossPercent]);
        if (flags.HasFlag(AdaptiveProtectedWorkload.AudioPlayback)) required.Add(AdaptiveAuxMetric.ProtectedAudioGlitchesPerMinute);
        if ((flags & (AdaptiveProtectedWorkload.Recording | AdaptiveProtectedWorkload.Streaming)) != 0)
            required.UnionWith([AdaptiveAuxMetric.ObsRenderLagFramesPerMinute,AdaptiveAuxMetric.ObsEncodeLagFramesPerMinute]);
        if (flags.HasFlag(AdaptiveProtectedWorkload.Streaming)) required.UnionWith([AdaptiveAuxMetric.ObsNetworkDroppedFramesPerMinute,AdaptiveAuxMetric.ObsDeliveredBitrateKbps,
                AdaptiveAuxMetric.ProtectedNetworkLossPercent]);
        if (flags.HasFlag(AdaptiveProtectedWorkload.ActiveDownloads)) required.Add(AdaptiveAuxMetric.ProtectedDownloadThroughputMbps);
        return required;
    }

    private static bool HigherBetter(AdaptiveAuxMetric metric) => metric is AdaptiveAuxMetric.RemoteControlUpdateRateHz or
        AdaptiveAuxMetric.ObsDeliveredBitrateKbps or AdaptiveAuxMetric.ProtectedDownloadThroughputMbps;
    // Bounds align with AdaptiveFrameAcceptance's protected auxiliaries, with positive rate required
    // for an actively declared task (a known zero throughput is not a successful protected service).
    private static bool ValidProtectedValue(AdaptiveAuxMetric metric,double v) => double.IsFinite(v) && (metric switch
    {
        AdaptiveAuxMetric.ProtectedBrowserResponseMs or AdaptiveAuxMetric.RemoteControlInputLatencyMs or
            AdaptiveAuxMetric.ProtectedNetworkRttMs => v is >0 and <=60_000,
        AdaptiveAuxMetric.RemoteControlUpdateRateHz => v is >0 and <=1000,
        AdaptiveAuxMetric.ObsDeliveredBitrateKbps => v is >0 and <=1_000_000_000,
        AdaptiveAuxMetric.ProtectedDownloadThroughputMbps => v is >0 and <=1_000_000,
        AdaptiveAuxMetric.ProtectedNetworkLossPercent => v is >=0 and <=100,
        AdaptiveAuxMetric.ProtectedAudioGlitchesPerMinute or AdaptiveAuxMetric.ObsRenderLagFramesPerMinute or
            AdaptiveAuxMetric.ObsEncodeLagFramesPerMinute or AdaptiveAuxMetric.ObsNetworkDroppedFramesPerMinute => v is >=0 and <=60_000,
        _ => false,
    });

    private static Dictionary<AdaptiveAuxMetric,double>? ProtectedRows(ClosedLoopResourceWindow w)
    {
        var required=Required(w.ProtectedWorkloads);
        if (w.ProtectedMetrics is not { Count: <= 16 } rows || rows.Count != required.Count) return null;
        var result=new Dictionary<AdaptiveAuxMetric,double>();
        for (int i=0;i<rows.Count;i++)
        {
            var m=rows[i];
            if (m is null || !required.Contains(m.Metric) || m.Value is not double v ||
                !ValidProtectedValue(m.Metric,v) || !result.TryAdd(m.Metric,v)) return null;
        }
        return result;
    }

    private static bool ProtectedNoRegression(ClosedLoopResourceWindow baseline, ClosedLoopResourceWindow candidate)
    {
        var a=ProtectedRows(baseline);var b=ProtectedRows(candidate);
        return a is not null && b is not null && a.Count==b.Count && a.All(p => b.TryGetValue(p.Key,out var v) &&
            (HigherBetter(p.Key) ? v>=p.Value : v<=p.Value));
    }
}
