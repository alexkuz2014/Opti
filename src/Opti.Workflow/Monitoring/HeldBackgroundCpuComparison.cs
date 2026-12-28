using Opti.Native;
using Opti.Workflow.Game;

namespace Opti.Workflow.Monitoring;

public enum HeldCpuComparisonState { Unknown, ObservedEndpointDeltas }

/// <summary>A bounded endpoint counter difference, not continuous target or effect evidence.
/// Shares use all active logical CPUs as denominator, not per-core or summed GPU percentages.</summary>
public sealed record HeldCpuShareInterval(double Seconds, double SystemBusyPercent,
    double GameShareOfTotalCpuPercent, double OptionalShareOfTotalCpuPercent);

public sealed record HeldCpuComparisonReceipt(HeldCpuComparisonState State,
    BrainGameEligibilityRole? Role = null, HeldCpuShareInterval? Before = null, HeldCpuShareInterval? After = null)
{
    public bool ContinuousForegroundActivityProven => false;
    public bool ProtectedWorkloadQualityKnown => false;
    public bool CanClaimPerformanceEffect => false;
    public bool CanAuthorizeAction => false;
}

/// <summary>Pure descriptive comparison of two disjoint short CPU intervals on the very same
/// borrowed target lease, clock, target/game lifetimes and single-group active CPU capacity.
/// Does not implement action, consent, retry, restore, protected-app or frame-quality policies.</summary>
internal static class HeldBackgroundCpuComparison
{
    internal static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(3),
        MaxInterval = TimeSpan.FromSeconds(10), MaxDurationMismatch = TimeSpan.FromMilliseconds(500),
        MaxGap = TimeSpan.FromSeconds(10), MaxTotal = TimeSpan.FromSeconds(30);
    private static readonly HeldCpuComparisonReceipt Unknown = new(HeldCpuComparisonState.Unknown);

    internal static HeldCpuComparisonReceipt Review(HeldBackgroundCpuSample? beforeStart,
        HeldBackgroundCpuSample? beforeEnd, HeldBackgroundCpuSample? afterStart, HeldBackgroundCpuSample? afterEnd)
    {
        if (beforeStart is null || beforeEnd is null || afterStart is null || afterEnd is null) return Unknown;
        if (!beforeStart.HasSameReadScope(beforeEnd) || !beforeStart.HasSameReadScope(afterStart) ||
            !beforeStart.HasSameReadScope(afterEnd) || beforeStart.Efficiency != BackgroundEfficiency.SystemManaged ||
            beforeEnd.Efficiency != BackgroundEfficiency.SystemManaged || afterStart.Efficiency != BackgroundEfficiency.EcoQoS ||
            afterEnd.Efficiency != BackgroundEfficiency.EcoQoS ||
            !Valid(beforeStart) || !Valid(beforeEnd) || !Valid(afterStart) || !Valid(afterEnd)) return Unknown;

        var gap = afterStart.At - beforeEnd.At;
        var total = afterEnd.At - beforeStart.At;
        // The policy transition isn't a measured interval; never count transition time or
        // tolerate counter rollback/replacement between the separately observed endpoints.
        if (gap <= TimeSpan.Zero || gap > MaxGap || total <= TimeSpan.Zero || total > MaxTotal ||
            !Monotonic(beforeEnd, afterStart)) return Unknown;
        var before = Interval(beforeStart, beforeEnd);
        var after = Interval(afterStart, afterEnd);
        if (before is null || after is null ||
            Math.Abs(before.Seconds - after.Seconds) > MaxDurationMismatch.TotalSeconds) return Unknown;

        var role = beforeStart.Target.App switch
        {
            BackgroundFocusApp.Paint => BrainGameEligibilityRole.Paint,
            BackgroundFocusApp.Photos => BrainGameEligibilityRole.Photos,
            _ => (BrainGameEligibilityRole?)null
        };
        return role is null ? Unknown : new(HeldCpuComparisonState.ObservedEndpointDeltas, role, before, after);
    }

    private static bool Valid(HeldBackgroundCpuSample s) =>
        s.At >= TimeSpan.Zero && s.LogicalProcessors is >= 1 and <= 64 && s.TotalTicks > 0 &&
        s.IdleTicks >= 0 && s.IdleTicks <= s.TotalTicks && s.GameTicks >= 0 && s.TargetTicks >= 0 &&
        s.Target.IsValid && BackgroundThrottler.KnownGames.Contains(s.Game.Name,StringComparer.OrdinalIgnoreCase) &&
        s.Game.ProcessId > 0 && s.Game.ProcessId != Environment.ProcessId && s.Game.ProcessId != s.Target.ProcessId &&
        s.Game.CreatedFileTime > 0 && s.Game.SessionId == s.Target.SessionId && s.Game.Window != 0 && s.Game.Window != s.Target.Window;

    private static bool Monotonic(HeldBackgroundCpuSample a, HeldBackgroundCpuSample b) =>
        b.At > a.At && b.TotalTicks >= a.TotalTicks && b.IdleTicks >= a.IdleTicks &&
        b.GameTicks >= a.GameTicks && b.TargetTicks >= a.TargetTicks;

    private static HeldCpuShareInterval? Interval(HeldBackgroundCpuSample a, HeldBackgroundCpuSample b)
    {
        var elapsed = b.At - a.At;
        if (elapsed < MinInterval || elapsed > MaxInterval || !Monotonic(a,b)) return null;
        long total = b.TotalTicks - a.TotalTicks, idle = b.IdleTicks - a.IdleTicks,
            game = b.GameTicks - a.GameTicks, optional = b.TargetTicks - a.TargetTicks;
        double expected = (double)elapsed.Ticks * a.LogicalProcessors;
        // Allow limited OS accounting granularity/endpoint skew, but not a mismatched denominator,
        // suspension/reset or use of current CPU count for an unrelated clock/capacity.
        if (total <= 0 || total < expected * .85 || total > expected * 1.15 || idle > total ||
            game <= 0 || optional <= 0 || game > total - idle || optional > total - idle - game) return null;
        // Zero optional/game delta could mean the workload ended or paused. Do NOT infer relief
        // or a comparable active workload from zero; keep the pair unknown conservatively.
        return new(elapsed.TotalSeconds, 100d * (total - idle) / total, 100d * game / total, 100d * optional / total);
    }
}
