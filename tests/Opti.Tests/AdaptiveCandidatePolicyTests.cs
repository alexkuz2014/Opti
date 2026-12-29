using System.Text.Json;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Core.Stutter;
using Opti.Fixes.Catalog;
using Opti.Measure.Capture;
using Opti.Workflow.Adaptive;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class AdaptiveCandidatePolicyTests
{
    private static readonly DateTimeOffset End = new(2031, 2, 3, 4, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = End.AddSeconds(40);

    private static MonitoringMetricSummary Row(MonitoringMetric metric, double value, int valid = 60) =>
        new(metric, valid == 60 ? MonitoringAvailability.Available : MonitoringAvailability.Partial,
            valid, 0, 60 - valid, 0, value, value, value, 100d * valid / 60);

    private static MonitoringResult Observe(params MonitoringMetricSummary[] overrides) =>
        new(MonitoringDuration.Minutes5, End.AddMinutes(-5), End, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5),
            60, 60, 0, false, Enum.GetValues<MonitoringMetric>().Select(m => overrides.FirstOrDefault(r => r.Metric == m) ??
                (m == MonitoringMetric.GpuUtilizationPercent
                    ? new(m, MonitoringAvailability.Unavailable, 0, 60, 0, 0, null, null, null, 0)
                    : Row(m, m switch { MonitoringMetric.CpuPercent => 45, MonitoringMetric.MemoryUsedPercent => 60,
                        MonitoringMetric.CommitUsedPercent => 50, _ => 0 }))).ToArray());

    private static ReliabilityResult Events(MonitoringResult window, params ReliabilitySourceSummary[] overrides) =>
        new(window.EndedUtc, window.StartedUtc, window.EndedUtc, Enum.GetValues<ReliabilitySource>()
            .Select(s => overrides.FirstOrDefault(r => r.Source == s) ?? new(s, ReliabilityQueryState.CompleteRetained, [])).ToArray());

    internal static DiagnosticDecisionInput ConfigInput(UserGoal goal = UserGoal.MaxFps, Action<SystemProfile>? mutate = null,
        MonitoringResult? supplied = null)
    {
        var o = supplied ?? Observe();
        var p = new SystemProfile { Label = "SYNTHETIC-PRIVATE-PROFILE", CollectedAt = End.AddSeconds(10),
            Os = new() { Build = 22621 }, Graphics = new() { GameModeEnabled = false, WindowedOptimizationsEnabled = false, VrrOptimizationsEnabled = true },
            Displays = [new() { DeviceName = "SYNTHETIC-PRIVATE-DISPLAY", Width = 1920, Height = 1080, CurrentHz = 60,
                MaxHzAtCurrentResolution = 120, VrrSupported = true }] };
        TestProfiles.CaptureSyntheticCurrentDisplays(p);
        mutate?.Invoke(p);
        var a = SystemAnalyzer.FromProfile(p);
        a.Timings.AddRange(new[] { "Windows", "Видеокарты и экраны", "Графические настройки Windows" }
            .Select(c => new CollectorTiming(c, TimeSpan.FromSeconds(1), null)));
        var plan = new StrategyEngine(FixCatalog.All()).Build(p, a.Findings, goal);
        return new(o, Events(o), p, Now, DiagnosticDecisionScope.CurrentLocalConfigurationReview, new(a, plan, End.AddSeconds(20)));
    }

    private static void NoTrial(AdaptiveCandidateEvaluation result)
    {
        Assert.Empty(result.PerformanceTrialCandidates);
        Assert.False(result.CanApplyAutomatically);
        Assert.False(result.HasNativeFrameEvidence);
        Assert.False(result.Decision.CanApplyAutomatically);
    }

    [Fact]
    public void ActualCanonicalMismatchesBecomeDistinctConfigurationReviewsOnly()
    {
        var input = ConfigInput();
        var result = AdaptiveCandidatePolicy.Evaluate(input);
        Assert.Equal(AdaptiveConfigurationState.QualifiedForReview, result.ConfigurationState);
        Assert.Equal(new[] { FixIds.DisplayMaxHz, FixIds.GameModeOn }, result.ConfigurationCandidates.Select(c => c.FixId));
        Assert.Equal(new[] { FixIds.DisplayMaxHz, FixIds.GameModeOn, FixIds.WindowedOptimizations }, result.Decision.ReviewCandidates.Select(c => c.FixId));
        Assert.Equal(new(AdaptiveMechanism.WindowedPresentation, AdaptiveWithheldReason.WindowedTargetCompatibilityUnverified),
            Assert.Single(result.WithheldConfiguration));
        var display = result.ConfigurationCandidates[0];
        Assert.Equal(AdaptiveCandidateScope.OneDisplayCurrentResolution, display.Scope);
        Assert.Equal(AdaptiveCandidateReason.ConfirmedDisplayHzMismatch, display.Reason);
        Assert.Equal(60, display.ObservedHz);
        Assert.Equal(120, display.ProposedHz);
        Assert.Contains("не замер кадров игры", display.Explanation);
        var game = result.ConfigurationCandidates[1];
        Assert.Equal(AdaptiveCandidateScope.WindowsGameSetting, game.Scope);
        Assert.Equal(AdaptiveCandidateReason.GameModeExplicitOff, game.Reason);
        Assert.Null(game.ObservedHz);
        Assert.IsType<DisplayMaxHzFix>(FixCatalog.Find(display.FixId));
        Assert.IsType<GameModeOnFix>(FixCatalog.Find(game.FixId));
        Assert.All(result.ConfigurationCandidates, c =>
        {
            Assert.Equal(AdaptiveCandidateKind.ConfigurationCorrection, c.Kind);
            Assert.False(c.EffectMeasured);
            Assert.True(c.RequiresExplicitConfirmation);
            Assert.True(c.RequiresVerifiedReadbackAndRollback);
            Assert.Equal(DiagnosticEvidenceStrength.ConfirmedSettingMismatch, c.Evidence.Strength);
            Assert.True(AutoFixPolicy.IsUnattended(input.Configuration!.ExistingPlan.Fixes.Single(p => p.Fix.Id == c.FixId)));
        });
        Assert.Equal(AdaptiveTrialUnavailableReason.SystemWideCountersOnly, result.TrialUnavailableReason);
        NoTrial(result);
        Assert.DoesNotContain("SYNTHETIC-PRIVATE", JsonSerializer.Serialize(result));
        Assert.False(input.CurrentProfile!.Graphics.GameModeEnabled);
        Assert.Equal(60, input.CurrentProfile.Displays.Single().CurrentHz);
    }

    [Theory]
    [InlineData(DiagnosticDecisionScope.Unknown)]
    [InlineData(DiagnosticDecisionScope.SystemMonitorAll)]
    [InlineData(DiagnosticDecisionScope.ImportedReport)]
    [InlineData(DiagnosticDecisionScope.SelectedTargetWithoutNativeEvidence)]
    public void PassiveAndOtherScopesNeverAddAConfigurationOffer(DiagnosticDecisionScope scope)
    {
        var result = AdaptiveCandidatePolicy.Evaluate(ConfigInput() with { Scope = scope });
        Assert.Equal(AdaptiveConfigurationState.SeparateLocalReviewRequired, result.ConfigurationState);
        Assert.Empty(result.ConfigurationCandidates);
        NoTrial(result);
    }

    [Theory]
    [InlineData("old")]
    [InlineData("partial")]
    [InlineData("cancelled")]
    [InlineData("failed-collector")]
    [InlineData("missing-stability-coverage")]
    public void UncertainConfigurationReceiptDoesNotQualify(string issue)
    {
        var input = ConfigInput();
        switch (issue)
        {
            case "old": input.CurrentProfile!.CollectedAt = End.AddMinutes(-1); break;
            case "partial": input = input with { Observation = Observe(Row(MonitoringMetric.CpuPercent, 90, 59)) }; break;
            case "cancelled": input = input with { Observation = input.Observation! with { Cancelled = true } }; break;
            case "failed-collector": input.CurrentProfile!.CollectorErrors.Add("SYNTHETIC-PRIVATE-COLLECTOR"); break;
            case "missing-stability-coverage": input = input with { Reliability = null }; break;
        }
        var result = AdaptiveCandidatePolicy.Evaluate(input);
        Assert.Empty(result.ConfigurationCandidates);
        NoTrial(result);
        Assert.DoesNotContain("SYNTHETIC-PRIVATE", JsonSerializer.Serialize(result));
    }

    [Theory]
    [InlineData("already-on")]
    [InlineData("unknown")]
    [InlineData("unchecked")]
    [InlineData("ambiguous-display")]
    public void AlreadyAppliedAmbiguousOrUnselectedSettingsDoNotEnterAdaptiveSubset(string issue)
    {
        var input = ConfigInput();
        if (issue == "already-on") input.CurrentProfile!.Graphics.GameModeEnabled = true;
        if (issue == "unknown") input.CurrentProfile!.Graphics.GameModeEnabled = null;
        if (issue == "unchecked") input.Configuration!.ExistingPlan.Fixes.Single(p => p.Fix.Id == FixIds.GameModeOn).Selected = false;
        if (issue == "ambiguous-display") input.CurrentProfile!.Displays.Add(new() { DeviceName = "SYNTHETIC-OTHER", Width = 1920, Height = 1080, CurrentHz = 60, MaxHzAtCurrentResolution = 120 });
        var result = AdaptiveCandidatePolicy.Evaluate(input);
        Assert.DoesNotContain(result.ConfigurationCandidates, c => c.FixId == (issue == "ambiguous-display" ? FixIds.DisplayMaxHz : FixIds.GameModeOn));
        NoTrial(result);
    }

    [Fact]
    public void QuietBatteryAndThermalConditionsNeverRaisePowerDemandByAdaptiveDefault()
    {
        foreach (var input in new[]
        {
            ConfigInput(UserGoal.QuietCool),
            ConfigInput(mutate: p => { p.Device.IsLaptop = true; p.Power.OnAcPower = false; }),
            ConfigInput(mutate: p => { p.Device.FormFactorUnverified = true; p.Power.OnAcPower = null; }),
        })
        {
            var result = AdaptiveCandidatePolicy.Evaluate(input);
            Assert.DoesNotContain(result.ConfigurationCandidates, c => c.Mechanism == AdaptiveMechanism.DisplayRefresh);
            Assert.Contains(result.WithheldConfiguration, c => c.Reason == AdaptiveWithheldReason.DisplayPowerOrComfortChoice);
            NoTrial(result);
        }
        var thermal = AdaptiveCandidatePolicy.Evaluate(ConfigInput(mutate: p => p.Thermals.ThrottleObserved = true));
        Assert.Equal(AdaptiveConfigurationState.ThermalReviewRequired, thermal.ConfigurationState);
        Assert.Empty(thermal.ConfigurationCandidates);
        var reboot = AdaptiveCandidatePolicy.Evaluate(ConfigInput(mutate: p => p.Os.PendingReboot = true));
        Assert.Equal(AdaptiveConfigurationState.RestartPending, reboot.ConfigurationState);
        Assert.Empty(reboot.ConfigurationCandidates);
    }

    [Fact]
    public void StabilityAndMeasuredSystemPressureYieldMeasurementNotBlindResourcesTweaks()
    {
        var input = ConfigInput();
        var diskEvent = new ReliabilitySourceSummary(ReliabilitySource.Disk, ReliabilityQueryState.CompleteRetained,
            [new(7, 1, 1, 1, End.AddSeconds(-30))]);
        var unstable = AdaptiveCandidatePolicy.Evaluate(input with { Reliability = Events(input.Observation!, diskEvent) });
        Assert.Equal(AdaptiveConfigurationState.StabilityReviewRequired, unstable.ConfigurationState);
        Assert.Equal(AdaptiveTrialUnavailableReason.StabilityReviewRequired, unstable.TrialUnavailableReason);
        Assert.Equal(DiagnosticDecisionStep.ReviewStabilityFirst, unstable.NextMeasurementSteps[0]);
        Assert.Empty(unstable.ConfigurationCandidates);
        NoTrial(unstable);
        var pressure = Observe(Row(MonitoringMetric.CpuPercent, 90), Row(MonitoringMetric.MemoryUsedPercent, 92),
            Row(MonitoringMetric.CommitUsedPercent, 95), Row(MonitoringMetric.MemoryPagesInputPerSecond, 40),
            Row(MonitoringMetric.DiskReadOperationsPerSecond, 50), Row(MonitoringMetric.DiskAverageReadLatencyMilliseconds, 40));
        var pass = AdaptiveCandidatePolicy.Evaluate(new(pressure, Events(pressure), null, Now, DiagnosticDecisionScope.SystemMonitorAll));
        Assert.Contains(DiagnosticDecisionStep.CheckCpuAndBackground, pass.NextMeasurementSteps);
        Assert.Contains(DiagnosticDecisionStep.CheckMemoryAndCommit, pass.NextMeasurementSteps);
        Assert.Empty(pass.ConfigurationCandidates);
        NoTrial(pass);
    }

    [Theory]
    [InlineData(FramePacingOrigin.OfflineReplay, AdaptiveTrialUnavailableReason.OfflineReplayOnly)]
    [InlineData(FramePacingOrigin.NormalizedEtwPresentCalls, AdaptiveTrialUnavailableReason.NativeCaptureNotReleased)]
    public void EvenCompleteDeclaredCadenceCannotUnlockAFrameTrialOrWindowedCandidate(FramePacingOrigin origin, AdaptiveTrialUnavailableReason reason)
    {
        var clock = new FramePacingClock(1, 1000);
        var stream = new ReplayStreamIdentity(new(10001, 20002), ReplayPresentSource.DxgiPresentCall, 30003);
        var range = new FramePacingRange(clock, 1000, 2000);
        var quality = new FramePacingCaptureQuality(true, true, 0, 0, 0,
            new(ReplayEnd.Exhausted, ReplayConfirmation.Confirmed, ReplayConfirmation.Confirmed, 0));
        var evidence = FramePacingAnalyzer.Analyze(new(origin, ReplayMode.Game, stream, range, quality,
            new(FramePacingLongRule.StrictAbove33Ms), [new(stream, range, FramePacingActivity.ActiveFocused)],
            Enumerable.Range(0, 20).Select(i => new FramePacingObservation(stream, clock, 1000 + i * 40, i)).ToArray()));
        Assert.Equal(FramePacingStatus.CompleteObserved, evidence.Status);
        var candidate = AdaptiveCandidatePolicy.Evaluate(ConfigInput(), evidence);
        Assert.Equal(reason, candidate.TrialUnavailableReason);
        Assert.DoesNotContain(candidate.ConfigurationCandidates, c => c.FixId == FixIds.WindowedOptimizations);
        Assert.Contains(candidate.WithheldConfiguration, c => c.Reason == AdaptiveWithheldReason.WindowedTargetCompatibilityUnverified);
        NoTrial(candidate);
    }

    [Fact]
    public void CancelledEvaluationDoesNotPublishEvenAReadOnlyReview()
    {
        Assert.ThrowsAny<OperationCanceledException>(() => AdaptiveCandidatePolicy.Evaluate(ConfigInput(), cancellationToken: new(true)));
    }
}
