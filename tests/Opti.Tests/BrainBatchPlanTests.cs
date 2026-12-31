using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Analysis.Collectors;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;
using Opti.Workflow.Adaptive;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class BrainBatchPlanTests
{
    private static DiagnosticDecisionInput SingleGameInput(bool brain = true)
    {
        var input = AdaptiveCandidatePolicyTests.ConfigInput(mutate: p =>
        {
            var known = TestProfiles.Load("laptop-optimus");
            p.Gpus = known.Gpus; p.Hybrid = known.Hybrid; p.Displays = known.Displays;
            p.Device = known.Device; p.Power = known.Power;
            p.Games = [new GameInfo { Name = "SYNTHETIC-PRIVATE-GAME", Launcher = GameLauncher.Steam,
                InstallDir = @"D:\Games\Example", Executables = [@"D:\Games\Example\game.exe"] }];
        });
        input.Configuration!.ActualAnalysis.Timings.Add(new("Игры", TimeSpan.FromSeconds(1), null));
        return input with { Configuration = input.Configuration with { BrainReviewOnly = brain } };
    }

    [Fact]
    public void SeparateCompatibleGpuAndGameModeRowsAreExplicitOnlyAndPathIsNotExported()
    {
        var input = SingleGameInput();
        var evaluation = AdaptiveCandidatePolicy.Evaluate(input);
        var candidate = Assert.Single(evaluation.ConfigurationCandidates, c => c.FixId == FixIds.GpuPrefDgpu);
        Assert.Equal(DiagnosticEvidenceStrength.ObservedStaticSnapshot, candidate.Evidence.Strength);
        var batch = BrainBatchPlan.Prepare(evaluation, input);
        Assert.Equal(new[] { FixIds.GameModeOn, FixIds.GpuPrefDgpu }, batch.ReviewFixIds);
        Assert.False(batch.CanApplyAutomatically);
        Assert.False(batch.EffectMeasured);
        Assert.DoesNotContain("SYNTHETIC-PRIVATE-GAME", System.Text.Json.JsonSerializer.Serialize(evaluation));
        Assert.DoesNotContain("game.exe", System.Text.Json.JsonSerializer.Serialize(batch));
        Assert.DoesNotContain(FixIds.GpuPrefDgpu, BrainBatchPlan.Prepare(evaluation, input, [FixIds.GpuPrefDgpu]).ReviewFixIds);
        Assert.DoesNotContain(AdaptiveCandidatePolicy.Evaluate(SingleGameInput(brain: false)).ConfigurationCandidates, c => c.FixId == FixIds.GpuPrefDgpu);
    }

    [Theory]
    [InlineData("changed-target")]
    [InlineData("existing-auto")]
    [InlineData("existing-power")]
    [InlineData("existing-fps")]
    [InlineData("battery")]
    [InlineData("unknown-launcher")]
    [InlineData("protected-app")]
    [InlineData("multiple-files")]
    [InlineData("multiple-games")]
    public void ExactReviewedGpuTargetAndExistingIntentCannotBeExpanded(string change)
    {
        var input = SingleGameInput();
        var evaluation = AdaptiveCandidatePolicy.Evaluate(input);
        Assert.Contains(evaluation.ConfigurationCandidates, c => c.FixId == FixIds.GpuPrefDgpu);
        var p = input.CurrentProfile!;
        var game = p.Games.Single();
        switch (change)
        {
            case "changed-target": game.Executables = [@"D:\Games\Example\other.exe"]; break;
            case "existing-auto": game.ExeGpuPreferences[game.Executables.Single()] = 0; break;
            case "existing-power": game.ExeGpuPreferences[game.Executables.Single()] = 1; break;
            case "existing-fps": game.ExeGpuPreferences[game.Executables.Single()] = 2; break;
            case "battery": p.Power.OnAcPower = false; break;
            case "unknown-launcher": game.Launcher = GameLauncher.Unknown; break;
            case "protected-app": game.Executables = [@"D:\Games\Example\chrome.exe"]; break;
            case "multiple-files": game.Executables.Add(@"D:\Games\Example\other.exe"); break;
            case "multiple-games": p.Games.Add(new GameInfo { Name = "other", Launcher = GameLauncher.Steam,
                InstallDir = @"D:\Games\Other", Executables = [@"D:\Games\Other\other.exe"] }); break;
        }
        var batch = BrainBatchPlan.Prepare(evaluation, input);
        Assert.DoesNotContain(FixIds.GpuPrefDgpu, batch.ReviewFixIds);
    }

    [Theory]
    [InlineData("complete", true)]
    [InlineData("unassigned", false)]
    [InlineData("partial", false)]
    [InlineData("alias-root", false)]
    [InlineData("duplicate-file", false)]
    public void OneEligibleGameAmongOthersRequiresEveryOtherChoiceAndUnambiguousScope(string caseName, bool offered)
    {
        var input = SingleGameInput();
        var p = input.CurrentProfile!;
        const string otherExe = @"D:\Games\Other\other.exe", second = @"D:\Games\Other\second.exe";
        var other = new GameInfo { Name = "Other synthetic", Launcher = GameLauncher.Epic,
            InstallDir = @"D:\Games\Other", Executables = [otherExe, second],
            ExeGpuPreferences = new() { [otherExe] = 1, [second] = 0 } };
        if (caseName == "unassigned") other.ExeGpuPreferences.Clear();
        if (caseName == "partial") other.ExeGpuPreferences.Remove(second);
        if (caseName == "alias-root")
        {
            other.InstallDir = @"D:\Games\Example";
            other.Executables = [@"D:\Games\Example\other.exe"];
            other.ExeGpuPreferences = new() { [other.Executables[0]] = 1 };
        }
        if (caseName == "duplicate-file")
        {
            other.Executables.Add(otherExe.ToUpperInvariant());
        }
        p.Games.Add(other);
        var evaluation = AdaptiveCandidatePolicy.Evaluate(input);
        var batch = BrainBatchPlan.Prepare(evaluation, input);
        Assert.Equal(offered, batch.ReviewFixIds.Contains(FixIds.GpuPrefDgpu));
        Assert.False(batch.CanApplyAutomatically);
        Assert.False(batch.EffectMeasured);
        Assert.DoesNotContain("other.exe", System.Text.Json.JsonSerializer.Serialize(batch));
        if (offered)
        {
            Assert.Equal(p.Games[0].Executables[0], BrainGpuPreferenceTarget.ReviewPath(p, input.Configuration!.ExistingPlan.Goal));
            Assert.Equal(1, other.ExeGpuPreferences[otherExe]);
            Assert.Equal(0, other.ExeGpuPreferences[second]);
        }
    }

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
