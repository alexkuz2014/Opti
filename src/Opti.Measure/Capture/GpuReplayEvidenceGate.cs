using Opti.Core.Stutter;

namespace Opti.Measure.Capture;

/// <summary>Only a coarse offline fixture summary; never a source of native comparisons or actions.</summary>
public sealed class GpuReplayEvidenceResult
{
    internal GpuReplayEvidenceResult(GpuReplayConclusion conclusion, GpuReplayIssue issues, GpuReplayMemoryKind requestedMemoryKind,
        int examinedWindows, int reportedPressureWindows, int independentlyAlignedWindows)
        => (Conclusion, Issues, RequestedMemoryKind, ExaminedWindows, ReportedPressureWindows, IndependentlyAlignedWindows)
            = (conclusion, issues, requestedMemoryKind, examinedWindows, reportedPressureWindows, independentlyAlignedWindows);

    public string Kind => "opti-offline-gpu-evidence";
    public GpuReplayConclusion Conclusion { get; }
    public GpuReplayIssue Issues { get; }
    /// <summary>Classification of the declared fixture domain, not confirmation of the native adapter.</summary>
    public GpuReplayMemoryKind RequestedMemoryKind { get; }
    public int ExaminedWindows { get; }
    /// <summary>Candidate windows with a matched reported pressure pair, not unique operations/durations or proof of alignment.</summary>
    public int ReportedPressureWindows { get; }
    public int IndependentlyAlignedWindows { get; }
    public bool IsComparable => false;
    public bool IsNativeEvidence => false;
}

/// <summary>Bounded, serial evaluation of already normalized synthetic fixtures. No collection, process lookup or changes.</summary>
public static class GpuReplayEvidenceGate
{
    public const int MaximumWindows = 256;
    public const int MaximumBudgetSnapshots = 16_384;
    public const int MaximumResidencyOperations = 16_384;
    // These are gaps in corroboration, not corrupt/unknown evidence. The latter never qualifies even for Possible.
    private const GpuReplayIssue SoftIssues = GpuReplayIssue.SymptomBelowPolicy | GpuReplayIssue.PressureNotObserved
        | GpuReplayIssue.PressureNotBracketed | GpuReplayIssue.ResidencyNotAligned;

    public static GpuReplayEvidenceResult Evaluate(GpuReplayRequest request, IReadOnlyList<GpuReplayWindow>? windows)
    {
        ArgumentNullException.ThrowIfNull(request);
        var issues = GpuReplayIssue.None;
        int examined = 0, pressureWindows = 0, aligned = 0;
        GpuReplayMemoryKind kind = request.RenderMemoryDomain?.Kind ?? GpuReplayMemoryKind.Unknown;
        GpuReplayEvidenceResult Result(GpuReplayConclusion conclusion) => new(conclusion, issues, kind, examined, pressureWindows, aligned);

        if (request.Mode == ReplayMode.MonitorAll)
        {
            // No target, even when a caller mistakenly supplies a targeted window or budget.
            kind = GpuReplayMemoryKind.Unknown;
            issues = GpuReplayIssue.MonitorAll;
            return Result(GpuReplayConclusion.InsufficientEvidence);
        }
        if (request.Mode is not (ReplayMode.Game or ReplayMode.Application) || request.Policy is not { } policy
            || policy.PressureRule != GpuReplayPressureRule.CurrentUsageAbovePositiveBudget
            || !ValidRange(request.Capture) || Duration(request.Capture) / (decimal)request.Capture.Clock.Frequency > CaptureReplayCollector.MaximumWindowSeconds
            || policy.MinimumSymptomTicks <= 0 || policy.MinimumSymptomTicks > Duration(request.Capture)
            || policy.MaxWindows is < 1 or > MaximumWindows || policy.MaxBudgetSnapshots is < 1 or > MaximumBudgetSnapshots
            || policy.MaxResidencyOperations is < 1 or > MaximumResidencyOperations)
        {
            issues = GpuReplayIssue.InvalidRequest;
            return Result(GpuReplayConclusion.InsufficientEvidence);
        }
        if (request.SelectedStream is not { IsValid: true }) issues |= GpuReplayIssue.TargetUnverified;
        if (kind == GpuReplayMemoryKind.Unknown) issues |= GpuReplayIssue.MemoryDomainUnverified;
        if (issues != GpuReplayIssue.None) return Result(GpuReplayConclusion.InsufficientEvidence);
        if (windows is null || windows.Count == 0)
        {
            issues = GpuReplayIssue.InvalidWindow;
            return Result(GpuReplayConclusion.InsufficientEvidence);
        }
        int windowCount = windows.Count;
        if (windowCount < 0 || windowCount > policy.MaxWindows)
        {
            issues = GpuReplayIssue.InputLimit;
            return Result(GpuReplayConclusion.InsufficientEvidence);
        }
        // Preflight finite input limits before examining any evidence (trusted, immutable normalized lists only).
        var selected = new (GpuReplayWindow? Window, int BudgetCount, int ResidencyCount)[windowCount];
        int budgetTotal = 0, residencyTotal = 0;
        for (int i = 0; i < windowCount; i++)
        {
            var row = windows[i];
            int budgets = row?.Budgets?.Count ?? 0, operations = row?.Residency?.Count ?? 0;
            if (budgets < 0 || operations < 0 || budgets > policy.MaxBudgetSnapshots - budgetTotal
                || operations > policy.MaxResidencyOperations - residencyTotal)
            {
                issues = GpuReplayIssue.InputLimit;
                return Result(GpuReplayConclusion.InsufficientEvidence);
            }
            budgetTotal += budgets;
            residencyTotal += operations;
            selected[i] = (row, budgets, operations);
        }

        ReplayStreamIdentity stream = request.SelectedStream!.Value;
        GpuReplayMemoryDomain domain = request.RenderMemoryDomain!.Value;
        long latestWindowEnd = request.Capture.StartTick;
        var operationIdentities = new HashSet<ulong>();
        foreach (var row in selected)
        {
            examined++;
            if (row.Window is not { } window) { issues |= GpuReplayIssue.InvalidWindow; continue; }
            var local = RangeIssue(window.Range, request.Capture);
            if (local != GpuReplayIssue.None) { issues |= local; continue; }
            if (window.Range.StartTick < latestWindowEnd) local |= GpuReplayIssue.OverlappingOrRegressingWindow;
            latestWindowEnd = Math.Max(latestWindowEnd, window.Range.EndTick);

            GpuReplayTime? symptom = null;
            if (window.Symptom is not { } observation || observation.Kind != GpuReplaySymptomKind.ConsecutivePresentInterval)
                local |= GpuReplayIssue.InvalidSymptom;
            else
            {
                if (observation.Stream != stream) local |= GpuReplayIssue.TargetUnverified;
                if (observation.Context != GpuReplayContext.ActiveFocused) local |= GpuReplayIssue.ContextUnverified;
                var range = RangeIssue(observation.Time, window.Range);
                local |= range;
                if (range == GpuReplayIssue.None)
                {
                    symptom = observation.Time;
                    if (Duration(observation.Time) < policy.MinimumSymptomTicks) local |= GpuReplayIssue.SymptomBelowPolicy;
                }
            }
            if (window.Render is not { } render || render.Role != GpuReplayAdapterRole.VerifiedRender
                || render.Stream != stream || render.Adapter != domain.Adapter || render.Architecture != domain.Architecture)
                local |= GpuReplayIssue.RenderUnverified;
            else
            {
                var renderRangeIssue = RangeIssue(render.ObservedRange, request.Capture);
                local |= renderRangeIssue;
                if (renderRangeIssue != GpuReplayIssue.None || render.ObservedRange.StartTick > window.Range.StartTick
                    || render.ObservedRange.EndTick < window.Range.EndTick) local |= GpuReplayIssue.RenderUnverified;
            }
            local |= CheckCoverage(window.FrameCoverage, request.Capture, window.Range);
            local |= CheckCoverage(window.BudgetCoverage, request.Capture, window.Range);
            local |= CheckCoverage(window.ResidencyCoverage, request.Capture, window.Range);
            local |= CheckCoverage(window.AlternativeCoverage, request.Capture, window.Range);
            local |= CheckAlternatives(window.Alternatives);

            int matchedBudgetCount = 0, pressureCount = 0;
            long earliestPressure = long.MaxValue, latestPressure = -1, latestBudgetTick = -1;
            var budgetPairs = new Dictionary<long, bool?>();
            for (int i = 0; i < row.BudgetCount; i++)
            {
                var budget = window.Budgets![i];
                // A genuine self, other-process or adapter-wide observation is not target pressure, even with matching IDs/values.
                if (budget.Scope is GpuReplayScope.CollectorSelf or GpuReplayScope.OtherProcess or GpuReplayScope.AdapterAggregate) continue;
                if (budget.Scope != GpuReplayScope.TargetProcess || budget.Origin != GpuReplayBudgetOrigin.TargetProcessBudgetQuery
                    || budget.Process != stream.Process || budget.Domain != domain)
                { local |= GpuReplayIssue.BudgetMismatch; continue; }
                if (budget.Clock != window.Range.Clock) { local |= GpuReplayIssue.ClockMismatch; continue; }
                if (budget.Tick is not { } tick || tick < window.Range.StartTick || tick >= window.Range.EndTick)
                { local |= GpuReplayIssue.InvalidWindow; continue; }
                if (tick < latestBudgetTick) local |= GpuReplayIssue.TimelineRegression;
                latestBudgetTick = Math.Max(latestBudgetTick, tick);
                bool? pressure = null;
                if (budget.CurrentUsageBytes is not { } usage || budget.BudgetBytes is not > 0)
                    local |= GpuReplayIssue.InvalidBudget;
                else
                    // This fixture rule compares byte counts directly; no division, capacity or percentage threshold.
                    pressure = usage > budget.BudgetBytes.Value;
                // Duplicated observations cannot supply even a reported pressure sample, regardless of order/agreement.
                if (!budgetPairs.TryAdd(tick, pressure))
                {
                    local |= GpuReplayIssue.DuplicateBudget;
                    budgetPairs[tick] = null;
                }
            }
            foreach (var (tick, pressure) in budgetPairs)
            {
                if (pressure is null) continue;
                matchedBudgetCount++;
                if (!pressure.Value) continue;
                pressureCount++;
                earliestPressure = Math.Min(earliestPressure, tick);
                latestPressure = Math.Max(latestPressure, tick);
            }
            if (matchedBudgetCount == 0) local |= GpuReplayIssue.TargetBudgetMissing;
            else if (pressureCount == 0) local |= GpuReplayIssue.PressureNotObserved;
            else
            {
                pressureWindows++;
                if (pressureCount != matchedBudgetCount) local |= GpuReplayIssue.MixedPressure;
            }

            bool overlappingResidency = false, bracketedResidency = false;
            long latestResidencyStart = -1;
            for (int i = 0; i < row.ResidencyCount; i++)
            {
                var operation = window.Residency![i];
                if (operation.Scope is GpuReplayScope.CollectorSelf or GpuReplayScope.OtherProcess or GpuReplayScope.AdapterAggregate) continue;
                if (operation.Scope != GpuReplayScope.TargetProcess || operation.Stream != stream || operation.Domain != domain)
                { local |= GpuReplayIssue.ResidencyMismatch; continue; }
                var operationRangeIssue = RangeIssue(operation.Time, window.Range);
                local |= operationRangeIssue;
                if (operation.OperationIdentity == 0 || operation.State != GpuReplayResidencyState.ObservedCompleted
                    || operation.Kind is not (GpuReplayResidencyKind.Paging or GpuReplayResidencyKind.Demotion or GpuReplayResidencyKind.Eviction))
                { local |= GpuReplayIssue.ResidencyUnverified; continue; }
                if (operationRangeIssue != GpuReplayIssue.None) continue;
                if (operation.Time.StartTick < latestResidencyStart) local |= GpuReplayIssue.TimelineRegression;
                latestResidencyStart = Math.Max(latestResidencyStart, operation.Time.StartTick);
                if (!operationIdentities.Add(operation.OperationIdentity)) { local |= GpuReplayIssue.DuplicateResidency; continue; }
                if (symptom is not { } frame || !Overlap(frame, operation.Time)) continue;
                overlappingResidency = true;
                // Both the recorded symptom and the operation must be bounded by two distinct positive budget snapshots.
                // This does not claim that a sampled value persisted continuously between these two times.
                if (earliestPressure <= Math.Min(frame.StartTick, operation.Time.StartTick)
                    && latestPressure >= Math.Max(frame.EndTick, operation.Time.EndTick)) bracketedResidency = true;
            }
            if (!overlappingResidency) local |= GpuReplayIssue.ResidencyNotAligned;
            if (pressureCount > 0 && !bracketedResidency) local |= GpuReplayIssue.PressureNotBracketed;
            if (local == GpuReplayIssue.None && overlappingResidency && bracketedResidency && pressureCount >= 2)
                aligned++;
            issues |= local;
        }
        // Never cherry-pick reliable windows out of an unresolved trace, conflicting sample, or unchecked alternatives.
        if ((issues & ~SoftIssues) != 0)
        {
            // A globally unresolved timeline/source cannot certify independence of locally plausible windows.
            aligned = 0;
            return Result(GpuReplayConclusion.InsufficientEvidence);
        }
        if (pressureWindows == 0) return Result(GpuReplayConclusion.InsufficientEvidence);
        return Result(issues == GpuReplayIssue.None && aligned >= 2
            ? GpuReplayConclusion.RepeatedAlignedReplayEvidence : GpuReplayConclusion.PossibleReportedPressure);
    }

    private static bool ValidRange(GpuReplayTime range) => range.Clock.IsValid && range.StartTick >= 0 && range.EndTick > range.StartTick;
    private static long Duration(GpuReplayTime range) => range.EndTick - range.StartTick;
    private static GpuReplayIssue RangeIssue(GpuReplayTime actual, GpuReplayTime outer)
    {
        if (actual.Clock != outer.Clock) return GpuReplayIssue.ClockMismatch;
        return !ValidRange(actual) || actual.StartTick < outer.StartTick || actual.EndTick > outer.EndTick
            ? GpuReplayIssue.InvalidWindow : GpuReplayIssue.None;
    }

    private static bool Overlap(GpuReplayTime a, GpuReplayTime b) => a.StartTick < b.EndTick && b.StartTick < a.EndTick;

    private static GpuReplayIssue CheckCoverage(GpuReplayCoverage? report, GpuReplayTime capture, GpuReplayTime window)
    {
        if (report is not { } coverage) return GpuReplayIssue.CoverageUnconfirmed | GpuReplayIssue.ContinuityUnconfirmed | GpuReplayIssue.SourceLossUnknown;
        var issue = RangeIssue(coverage.Range, capture);
        if (coverage.State != GpuReplayCoverageState.Complete || coverage.Range.StartTick > window.StartTick || coverage.Range.EndTick < window.EndTick
            || coverage.Completion.End != ReplayEnd.Exhausted || coverage.Completion.Stop != ReplayConfirmation.Confirmed
            || coverage.Completion.Drain != ReplayConfirmation.Confirmed) issue |= GpuReplayIssue.CoverageUnconfirmed;
        if (coverage.Continuity != GpuReplayContinuity.ContinuousInFixture) issue |= GpuReplayIssue.ContinuityUnconfirmed;
        if (coverage.Completion.SourceDroppedObservations is not >= 0) issue |= GpuReplayIssue.SourceLossUnknown;
        else if (coverage.Completion.SourceDroppedObservations > 0) issue |= GpuReplayIssue.SourceReportedLoss;
        return issue;
    }

    private static GpuReplayIssue CheckAlternatives(GpuReplayAlternatives alternatives)
    {
        var issue = GpuReplayIssue.None;
        foreach (var state in new[] { alternatives.Cpu, alternatives.SystemMemory, alternatives.DiskOrIo,
            alternatives.ShaderOrLoading, alternatives.ThermalOrPower, alternatives.FocusTransition })
        {
            if (state == GpuReplayAlternativeState.CompetingSignalObserved) issue |= GpuReplayIssue.CompetingAlternative;
            else if (state != GpuReplayAlternativeState.CheckedNotObserved) issue |= GpuReplayIssue.AlternativeUnverified;
        }
        return issue;
    }
}
