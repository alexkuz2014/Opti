using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;
using Opti.Workflow.Monitoring;

namespace Opti.Workflow.Adaptive;

public enum BrainBatchDisposition { ExplicitBatchReview, SeparateLocalReview, Excluded }
public enum BrainBatchReason
{
    CurrentIndependentConfiguration, IntentPreserved, ReviewExpiredOrChanged, DuplicateOrConflict,
    UnsupportedOrUnguided, SeparateRiskOrRestart, NeedsChoice, CompatibilityUnverified,
}
public enum BrainBatchTarget { CurrentDisplayRefresh, WindowsGameMode, SingleGameGpuPreference }

/// <summary>Fixed review metadata only. No target path, process identifier, executor or effect claim.</summary>
public sealed record BrainBatchRow(AdaptiveMechanism Mechanism, string FixId,
    BrainBatchDisposition Disposition, BrainBatchReason Reason, BrainBatchTarget? Target = null,
    DiagnosticDecisionEvidence? Evidence = null, int? ObservedHz = null, int? ProposedHz = null);

/// <summary>A bounded, independent settings batch for explicit review only. The caller must keep
/// existing owner/digest/monotonic review custody and exact user confirmation before guarded Apply.
/// Nothing here changes settings, assigns resources to processes or proves a performance effect.</summary>
public sealed class BrainBatchPlan
{
    private BrainBatchPlan(IEnumerable<BrainBatchRow> rows)
    {
        Rows = Array.AsReadOnly(rows.ToArray());
        ReviewFixIds = Array.AsReadOnly(Rows.Where(r => r.Disposition == BrainBatchDisposition.ExplicitBatchReview)
            .Select(r => r.FixId).ToArray());
    }

    public IReadOnlyList<BrainBatchRow> Rows { get; }
    public IReadOnlyList<string> ReviewFixIds { get; }
    public bool CanApplyAutomatically => false;
    public bool EffectMeasured => false;
    public bool RequiresExplicitConfirmation => ReviewFixIds.Count != 0;
    public bool RequiresGuardedReadbackAndRollback => ReviewFixIds.Count != 0;

    // Explicit, closed footprints. A future catalog type must gain its own reviewed evidence,
    // target/category/dependency and protected-app analysis here before earning a batch row.
    // Current admitted settings do not launch, terminate, suspend, trim or reassign processes.
    private sealed record Footprint(Type Type, string Id, BrainBatchTarget Target, FixCategory Category, int Rank);
    private static Footprint? Describe(AdaptiveMechanism m) => m switch
    {
        AdaptiveMechanism.WindowsGameMode => new(typeof(GameModeOnFix), FixIds.GameModeOn,
            BrainBatchTarget.WindowsGameMode, FixCategory.GameSettings, 1),
        AdaptiveMechanism.SingleGameGpuPreference => new(typeof(GpuPreferenceDgpuFix), FixIds.GpuPrefDgpu,
            BrainBatchTarget.SingleGameGpuPreference, FixCategory.GpuAssignment, 2),
        AdaptiveMechanism.DisplayRefresh => new(typeof(DisplayMaxHzFix), FixIds.DisplayMaxHz,
            BrainBatchTarget.CurrentDisplayRefresh, FixCategory.Display, 0),
        _ => null,
    };

    /// <summary>Re-evaluate against the current exact local analysis/profile/plan and intersect with
    /// the original review. Never expand a previously reviewed batch, even if a new mismatch is found.
    /// The separate owner/digest/monotonic receipt must still be checked in the UI;
    /// this function does not establish process/session identity or live Windows state.</summary>
    public static BrainBatchPlan Prepare(AdaptiveCandidateEvaluation reviewed, DiagnosticDecisionInput currentInput,
        IReadOnlyCollection<string>? preserveFixIds = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        ArgumentNullException.ThrowIfNull(currentInput);
        cancellationToken.ThrowIfCancellationRequested();
        if (preserveFixIds is { Count: > 128 } ||
            reviewed.ConfigurationCandidates is not { Count: <= AdaptiveCandidatePolicy.MaximumConfigurationCandidates } ||
            reviewed.WithheldConfiguration is not { Count: <= 8 })
            return new([]);
        var preserved = new HashSet<string>(preserveFixIds ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var rows = new List<BrainBatchRow>();
        var candidates = reviewed.ConfigurationCandidates
            .Where(c => c is not null).GroupBy(c => c.Mechanism).ToArray();
        var current = AdaptiveCandidatePolicy.Evaluate(currentInput, cancellationToken: cancellationToken);
        var plan = currentInput.Configuration?.ExistingPlan;
        var seenTargets = new HashSet<BrainBatchTarget>();
        var seenCategories = new HashSet<FixCategory>();

        foreach (var group in candidates.OrderBy(g => Describe(g.Key)?.Rank ?? int.MaxValue))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var footprint = Describe(group.Key);
            if (footprint is null) continue; // unknown mechanism is not executable or a user-visible raw ID
            BrainBatchRow Row(BrainBatchDisposition disposition, BrainBatchReason reason, AdaptiveCandidate? c = null) =>
                new(group.Key, footprint.Id, disposition, reason, footprint.Target, c?.Evidence, c?.ObservedHz, c?.ProposedHz);
            if (group.Count() != 1)
            { rows.Add(Row(BrainBatchDisposition.Excluded, BrainBatchReason.DuplicateOrConflict)); continue; }
            var original = group.Single();
            if (preserved.Contains(footprint.Id))
            { rows.Add(Row(BrainBatchDisposition.Excluded, BrainBatchReason.IntentPreserved)); continue; }
            // The current display backend reads refresh Hz only. A matching Hz does not
            // establish current topology, adapter, resolution or mode depth, so the
            // configuration mismatch is a separate manual review, not a Brain batch action.
            if (group.Key == AdaptiveMechanism.DisplayRefresh)
            { rows.Add(Row(BrainBatchDisposition.SeparateLocalReview, BrainBatchReason.CompatibilityUnverified)); continue; }
            if (reviewed.ConfigurationState != AdaptiveConfigurationState.QualifiedForReview || reviewed.Decision.StabilityStop ||
                current.ConfigurationState != AdaptiveConfigurationState.QualifiedForReview || current.Decision.StabilityStop ||
                plan?.Fixes is not { Count: <= 128 } || plan.Excluded is not { Count: <= 128 })
            { rows.Add(Row(BrainBatchDisposition.Excluded, BrainBatchReason.ReviewExpiredOrChanged)); continue; }
            // Never call arbitrary IFix metadata/apply. Only exact known sealed implementations.
            var matches = plan.Fixes.Where(p => p?.Fix?.GetType() == footprint.Type).Take(2).ToArray();
            if (matches.Length > 1)
            { rows.Add(Row(BrainBatchDisposition.Excluded, BrainBatchReason.DuplicateOrConflict)); continue; }
            if (matches is not [var selected] || !selected.Selected ||
                plan.Excluded.Any(e => e?.FixId is { } id && string.Equals(id, footprint.Id, StringComparison.OrdinalIgnoreCase)))
            { rows.Add(Row(BrainBatchDisposition.Excluded, BrainBatchReason.ReviewExpiredOrChanged)); continue; }
            var fix = selected.Fix;
            if (fix.Id != footprint.Id || fix.Category != footprint.Category || fix.TouchesBcd ||
                fix.Evidence == EvidenceLevel.Hypothesis)
            { rows.Add(Row(BrainBatchDisposition.Excluded, BrainBatchReason.UnsupportedOrUnguided)); continue; }
            if (fix.NeedsUserChoice)
            { rows.Add(Row(BrainBatchDisposition.SeparateLocalReview, BrainBatchReason.NeedsChoice)); continue; }
            if (fix.RequiresReboot || fix.RequiresAbTest || fix.Risk != RiskLevel.Safe)
            { rows.Add(Row(BrainBatchDisposition.SeparateLocalReview, BrainBatchReason.SeparateRiskOrRestart)); continue; }
            var matchesCurrent = current.ConfigurationCandidates.Where(c => c.Mechanism == group.Key).Take(2).ToArray();
            if (!AutoFixPolicy.IsUnattended(selected) || matchesCurrent is not [var now] ||
                original.FixId != footprint.Id || now.FixId != footprint.Id ||
                original.Kind != now.Kind || original.Scope != now.Scope || original.Reason != now.Reason ||
                original.Evidence != now.Evidence || original.ObservedHz != now.ObservedHz || original.ProposedHz != now.ProposedHz ||
                !string.Equals(original.ExactTarget, now.ExactTarget, StringComparison.Ordinal))
            { rows.Add(Row(BrainBatchDisposition.Excluded, BrainBatchReason.ReviewExpiredOrChanged)); continue; }
            if (!seenTargets.Add(footprint.Target) || !seenCategories.Add(footprint.Category))
            { rows.Add(Row(BrainBatchDisposition.Excluded, BrainBatchReason.DuplicateOrConflict)); continue; }
            rows.Add(Row(BrainBatchDisposition.ExplicitBatchReview, BrainBatchReason.CurrentIndependentConfiguration, now));
        }
        // Windowed/Vrr is a known combined global setting, NOT a qualified action:
        // no current game/API/VRR compatibility receipt. Keep it separate, never a batch ID.
        if (reviewed.WithheldConfiguration.Any(w => w?.Mechanism == AdaptiveMechanism.WindowedPresentation &&
            w.Reason == AdaptiveWithheldReason.WindowedTargetCompatibilityUnverified))
            rows.Add(new(AdaptiveMechanism.WindowedPresentation, FixIds.WindowedOptimizations,
                BrainBatchDisposition.SeparateLocalReview, BrainBatchReason.CompatibilityUnverified));
        return new(rows);
    }
}
