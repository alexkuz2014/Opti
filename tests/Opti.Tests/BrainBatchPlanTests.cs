using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;
using Opti.Workflow.Adaptive;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class BrainBatchPlanTests
{
    [Fact]
    public void OnlyLiveSupportedGameModeEntersBrainBatchWhileDisplayIsSeparateReview()
    {
        var input = AdaptiveCandidatePolicyTests.ConfigInput();
        var original = AdaptiveCandidatePolicy.Evaluate(input);
        var plan = BrainBatchPlan.Prepare(original, input);
        Assert.Equal(new[] { FixIds.GameModeOn }, plan.ReviewFixIds);
        Assert.Equal(1, plan.Rows.Count(r => r.Disposition == BrainBatchDisposition.ExplicitBatchReview));
        Assert.Equal(1, plan.Rows.Where(r => r.Disposition == BrainBatchDisposition.ExplicitBatchReview).Select(r => r.Target).Distinct().Count());
        Assert.Contains(plan.Rows, r => r.FixId == FixIds.DisplayMaxHz &&
            r.Disposition == BrainBatchDisposition.SeparateLocalReview && r.Reason == BrainBatchReason.CompatibilityUnverified);
        Assert.Contains(plan.Rows, r => r.FixId == FixIds.WindowedOptimizations &&
            r.Disposition == BrainBatchDisposition.SeparateLocalReview && r.Reason == BrainBatchReason.CompatibilityUnverified);
        Assert.False(plan.CanApplyAutomatically);
        Assert.False(plan.EffectMeasured);
        Assert.True(plan.RequiresExplicitConfirmation);
        Assert.True(plan.RequiresGuardedReadbackAndRollback);
        Assert.False(input.CurrentProfile!.Graphics.GameModeEnabled);
        Assert.Equal(60, input.CurrentProfile.Displays.Single().CurrentHz);
        Assert.DoesNotContain("SYNTHETIC-PRIVATE", System.Text.Json.JsonSerializer.Serialize(plan));
    }

    [Fact]
    public void UserPreservationAndDeselectionCannotBeOverridden()
    {
        var input = AdaptiveCandidatePolicyTests.ConfigInput();
        var original = AdaptiveCandidatePolicy.Evaluate(input);
        var plan = BrainBatchPlan.Prepare(original, input, [FixIds.GameModeOn.ToLowerInvariant()]);
        Assert.Empty(plan.ReviewFixIds);
        Assert.Contains(plan.Rows, r => r.FixId == FixIds.GameModeOn && r.Reason == BrainBatchReason.IntentPreserved);
        input.Configuration!.ExistingPlan.Fixes.Single(r => r.Fix.Id == FixIds.GameModeOn).Selected = false;
        plan = BrainBatchPlan.Prepare(original, input);
        Assert.Empty(plan.ReviewFixIds);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("pending-restart")]
    [InlineData("changed-hz")]
    [InlineData("changed-gamemode")]
    [InlineData("excluded")]
    [InlineData("duplicated")]
    public void CurrentReviewChangesCannotExpandOrRetainTheAffectedFix(string reason)
    {
        var input = AdaptiveCandidatePolicyTests.ConfigInput();
        var original = AdaptiveCandidatePolicy.Evaluate(input);
        string? onlyAffected = null;
        switch (reason)
        {
            case "expired": input = input with { EvaluatedAtUtc = input.EvaluatedAtUtc.AddMinutes(3) }; break;
            case "pending-restart": input.CurrentProfile!.Os.PendingReboot = true; break;
            case "changed-hz": input.CurrentProfile!.Displays.Single().CurrentHz = 100; onlyAffected = FixIds.DisplayMaxHz; break;
            case "changed-gamemode": input.CurrentProfile!.Graphics.GameModeEnabled = true; onlyAffected = FixIds.GameModeOn; break;
            case "excluded": input.Configuration!.ExistingPlan.Excluded.Add(new(FixIds.GameModeOn, "user", [])); onlyAffected = FixIds.GameModeOn; break;
            case "duplicated": input.Configuration!.ExistingPlan.Fixes.Add(new PlannedFix
            { Fix = new GameModeOnFix(), Selected = true, TriggeredBy = ["GAME_MODE_OFF"] }); onlyAffected = FixIds.GameModeOn; break;
        }
        var plan = BrainBatchPlan.Prepare(original, input);
        if (onlyAffected is null) Assert.Empty(plan.ReviewFixIds);
        else Assert.DoesNotContain(onlyAffected, plan.ReviewFixIds);
        Assert.False(plan.CanApplyAutomatically);
        Assert.False(plan.EffectMeasured);
    }

    [Fact]
    public void RecheckDoesNotAdmitNewlySelectedFixAndRejectsDuplicateReview()
    {
        var input = AdaptiveCandidatePolicyTests.ConfigInput();
        var game = input.Configuration!.ExistingPlan.Fixes.Single(r => r.Fix.Id == FixIds.GameModeOn);
        game.Selected = false;
        var original = AdaptiveCandidatePolicy.Evaluate(input);
        game.Selected = true;
        Assert.Empty(BrainBatchPlan.Prepare(original, input).ReviewFixIds);
        original = AdaptiveCandidatePolicy.Evaluate(input);
        var single = original.ConfigurationCandidates.Single(c => c.FixId == FixIds.GameModeOn);
        var duplicate = new AdaptiveCandidateEvaluation(original.Decision, original.ConfigurationState,
            [single, single], original.WithheldConfiguration, original.TrialUnavailableReason, original.NextMeasurementSteps);
        var refused = BrainBatchPlan.Prepare(duplicate, input);
        Assert.Empty(refused.ReviewFixIds);
        Assert.Contains(refused.Rows, r => r.Reason == BrainBatchReason.DuplicateOrConflict);
    }

    [Fact]
    public void UnreviewedBaselineRiskRestartAndProtectedAppActionsNeverJoinBatch()
    {
        var input = AdaptiveCandidatePolicyTests.ConfigInput();
        var original = AdaptiveCandidatePolicy.Evaluate(input);
        var blocked = new[] { FixIds.PageFileAuto, FixIds.MpoReset, FixIds.RegistryPerfDefaults, FixIds.RegistrySecurityDefaults,
            FixIds.BcdTimersReset, FixIds.HagsAb, FixIds.StartupDisable, FixIds.ObsNoAdmin, FixIds.NetAdapterPowerOff,
            FixIds.PowerSchemePerf, FixIds.PowerAcTuning, FixIds.GameDvrOff };
        foreach (var id in blocked)
        {
            if (FixCatalog.Find(id) is { } fix)
                input.Configuration!.ExistingPlan.Fixes.Add(new PlannedFix { Fix = fix, Selected = true });
        }
        var plan = BrainBatchPlan.Prepare(original, input);
        Assert.Equal(new[] { FixIds.GameModeOn }, plan.ReviewFixIds);
        Assert.All(plan.ReviewFixIds, id => Assert.DoesNotContain(id, blocked));
    }

    [Fact]
    public void StaleTypedEvidenceCannotEnterBatchEvenWhenMechanismStillQualifies()
    {
        var input = AdaptiveCandidatePolicyTests.ConfigInput();
        var original = AdaptiveCandidatePolicy.Evaluate(input);
        var game = original.ConfigurationCandidates.Single(c => c.FixId == FixIds.GameModeOn);
        var forged = new AdaptiveCandidate(game.Mechanism, game.Scope, game.Reason,
            game.Evidence with { ToUtc = game.Evidence.ToUtc?.AddSeconds(-1) });
        var mismatched = new AdaptiveCandidateEvaluation(original.Decision, original.ConfigurationState,
            [forged], original.WithheldConfiguration, original.TrialUnavailableReason, original.NextMeasurementSteps);
        var refused = BrainBatchPlan.Prepare(mismatched, input);
        Assert.Empty(refused.ReviewFixIds);
        Assert.Contains(refused.Rows, r => r.Reason == BrainBatchReason.ReviewExpiredOrChanged);
    }
}
