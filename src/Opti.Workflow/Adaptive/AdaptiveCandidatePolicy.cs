using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Core.Stutter;
using Opti.Fixes.Catalog;
using Opti.Measure.Capture;
using Opti.Workflow.Monitoring;

namespace Opti.Workflow.Adaptive;

public enum AdaptiveCandidateKind { ConfigurationCorrection, PerformanceTrial }
public enum AdaptiveMechanism { DisplayRefresh, WindowsGameMode, WindowedPresentation, SingleGameGpuPreference }
public enum AdaptiveCandidateScope { OneDisplayCurrentResolution, WindowsGameSetting, OneDiscoveredGamePreference }
public enum AdaptiveCandidateReason { ConfirmedDisplayHzMismatch, GameModeExplicitOff, SingleGamePreferenceNotSet }
public enum AdaptiveConfigurationState
{
    QualifiedForReview, NoQualifiedMismatch, SeparateLocalReviewRequired, StabilityReviewRequired,
    RestartPending, ThermalReviewRequired,
}
public enum AdaptiveWithheldReason
{
    WindowedTargetCompatibilityUnverified, DisplayPowerOrComfortChoice, CatalogOrSnapshotChanged, UnsupportedWindows,
}
public enum AdaptiveTrialUnavailableReason
{
    StabilityReviewRequired, ImportedReportOnly, SystemWideCountersOnly, OfflineReplayOnly,
    TargetFrameReceiptMissing, TargetFrameReceiptIncomplete, NativeCaptureNotReleased,
}

/// <summary>Review-only data. It cannot apply a fix, identify a process or authorize changing an OS setting.</summary>
public sealed class AdaptiveCandidate
{
    internal AdaptiveCandidate(AdaptiveMechanism mechanism, AdaptiveCandidateScope scope, AdaptiveCandidateReason reason,
        DiagnosticDecisionEvidence evidence, int? observedHz = null, int? proposedHz = null, string? exactTarget = null)
        => (Mechanism, Scope, Reason, Evidence, ObservedHz, ProposedHz, ExactTarget) = (mechanism, scope, reason, evidence, observedHz, proposedHz, exactTarget);

    public AdaptiveMechanism Mechanism { get; }
    public AdaptiveCandidateKind Kind => AdaptiveCandidateKind.ConfigurationCorrection;
    public AdaptiveCandidateScope Scope { get; }
    public AdaptiveCandidateReason Reason { get; }
    public DiagnosticDecisionEvidence Evidence { get; }
    public int? ObservedHz { get; }
    public int? ProposedHz { get; }
    internal string? ExactTarget { get; } // Never exported or shown as a report identity.
    public string FixId => Mechanism switch
    {
        AdaptiveMechanism.DisplayRefresh => FixIds.DisplayMaxHz,
        AdaptiveMechanism.WindowsGameMode => FixIds.GameModeOn,
        AdaptiveMechanism.SingleGameGpuPreference => FixIds.GpuPrefDgpu,
        _ => "",
    };
    public string Title => Mechanism switch
    {
        AdaptiveMechanism.DisplayRefresh => "Проверить частоту обновления экрана",
        AdaptiveMechanism.WindowsGameMode => "Проверить игровой режим Windows",
        AdaptiveMechanism.SingleGameGpuPreference => "Предпочтение GPU для одной обнаруженной игры",
        _ => "",
    };
    public string Explanation => Mechanism switch
    {
        AdaptiveMechanism.DisplayRefresh => $"При текущем разрешении один экран работает на {ObservedHz} Гц, поддерживает {ProposedHz} Гц. Более высокая частота может увеличить расход энергии. Это настройка экрана, не замер кадров игры и не подтверждение ускорения.",
        AdaptiveMechanism.WindowsGameMode => "Игровой режим подтверждён как выключенный. Можно рассмотреть его включение отдельно; влияние зависит от игры и фоновой нагрузки. Это общая настройка Windows, не индивидуальный эксперимент над игрой.",
        AdaptiveMechanism.SingleGameGpuPreference => "В снимке не найден явный выбор GPU для одного обнаруженного файла игры. Это не сбой и не доказательство использования встроенной видеокарты. По вашему выбору Opti проверит отсутствие настройки напрямую и задаст предпочтение высокой производительности; игру нужно запустить заново вручную, прирост FPS не доказан.",
        _ => "",
    };
    public bool RequiresExplicitConfirmation => true;
    public bool RequiresVerifiedReadbackAndRollback => true;
    public bool EffectMeasured => false;
}

public sealed record AdaptiveWithheldConfiguration(AdaptiveMechanism Mechanism, AdaptiveWithheldReason Reason)
{
    public string Explanation => Reason switch
    {
        AdaptiveWithheldReason.WindowedTargetCompatibilityUnverified => "Нужны подтверждённые сведения о выбранной игре, её режиме окна и DirectX 10/11, а также совместимости VRR. Общее значение Windows не подтверждает совместимость конкретной игры.",
        AdaptiveWithheldReason.DisplayPowerOrComfortChoice => "Частоту экрана могли снизить ради питания, нагрева или тишины. В адаптивный план изменение не включено.",
        AdaptiveWithheldReason.CatalogOrSnapshotChanged => "Текущее значение или состав известного исправления не подтверждены. Повторите отдельную проверку.",
        AdaptiveWithheldReason.UnsupportedWindows => "Поддерживаемая версия Windows не подтверждена.",
        _ => "Проверка недоступна.",
    };
}

/// <summary>One DEC result plus a narrower Adaptive review subset. None of these fields is an apply permission.</summary>
public sealed class AdaptiveCandidateEvaluation
{
    internal AdaptiveCandidateEvaluation(DiagnosticDecisionResult decision, AdaptiveConfigurationState configurationState,
        IReadOnlyList<AdaptiveCandidate> configurationCandidates, IReadOnlyList<AdaptiveWithheldConfiguration> withheldConfiguration,
        AdaptiveTrialUnavailableReason trialUnavailableReason, IReadOnlyList<DiagnosticDecisionStep> nextMeasurementSteps)
        => (Decision, ConfigurationState, ConfigurationCandidates, WithheldConfiguration, TrialUnavailableReason, NextMeasurementSteps) =
            (decision, configurationState, configurationCandidates, withheldConfiguration, trialUnavailableReason, nextMeasurementSteps);

    public DiagnosticDecisionResult Decision { get; }
    public AdaptiveConfigurationState ConfigurationState { get; }
    public IReadOnlyList<AdaptiveCandidate> ConfigurationCandidates { get; }
    public IReadOnlyList<AdaptiveWithheldConfiguration> WithheldConfiguration { get; }
    public AdaptiveTrialUnavailableReason TrialUnavailableReason { get; }
    public IReadOnlyList<DiagnosticDecisionStep> NextMeasurementSteps { get; }
    public string TrialUnavailableText => TrialUnavailableReason switch
    {
        AdaptiveTrialUnavailableReason.StabilityReviewRequired => "Сначала проверьте стабильность ПК. Эксперимент с производительностью недоступен.",
        AdaptiveTrialUnavailableReason.ImportedReportOnly => "Импортированный отчёт — не исходный подтверждённый замер выбранной игры. Эксперимент недоступен.",
        AdaptiveTrialUnavailableReason.SystemWideCountersOnly => "Системные счётчики не измеряют кадры игры. Для A/B нужен независимый замер той же игровой сцены; встроенная запись кадров пока недоступна.",
        AdaptiveTrialUnavailableReason.OfflineReplayOnly => "Офлайн-повтор описывает предоставленные интервалы, а не работу текущей игры. Эксперимент недоступен.",
        AdaptiveTrialUnavailableReason.TargetFrameReceiptMissing => "Нет подтверждённого замера выбранной игры. Встроенная запись кадров пока недоступна.",
        AdaptiveTrialUnavailableReason.TargetFrameReceiptIncomplete => "Данные кадров неполны или не сопоставимы. Встроенный эксперимент пока недоступен.",
        _ => "Нативная запись кадров и управляемый эксперимент ещё не подтверждены на Windows. Ничего не изменено.",
    };

    // No new release flag, caller-supplied trust boolean, action object or performance estimate.
    public IReadOnlyList<AdaptiveCandidate> PerformanceTrialCandidates => Array.Empty<AdaptiveCandidate>();
    public bool CanApplyAutomatically => false;
    public bool HasNativeFrameEvidence => false;
}

/// <summary>
/// Real bounded candidate selection for the Adaptive review. The ordinary DEC is the only diagnosis/ranking source;
/// its existing UI/apply receipt remains distinct. This policy adds no collector, backend, permission or trial executor.
/// </summary>
public static class AdaptiveCandidatePolicy
{
    public const int MaximumConfigurationCandidates = 3;
    private const int MaximumMeasurementSteps = 4;

    public static AdaptiveCandidateEvaluation Evaluate(DiagnosticDecisionInput input, FramePacingEvidence? frames = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        var decision = DiagnosticDecisionEngine.Evaluate(input);
        cancellationToken.ThrowIfCancellationRequested();
        var trialReason = TrialReason(input, frames, decision.StabilityStop);
        // Keep DEC's priority. An unavailable target-frame recorder is explained by TrialUnavailableText, not offered as a runnable tool.
        var next = Array.AsReadOnly(decision.NextSteps.Where(step => step.Step is not
                (DiagnosticDecisionStep.ReviewVerifiedConfiguration or DiagnosticDecisionStep.CaptureSelectedTargetFrames))
            .Select(step => step.Step).Distinct().Take(MaximumMeasurementSteps).ToArray());
        AdaptiveCandidateEvaluation Empty(AdaptiveConfigurationState state) =>
            new(decision, state, [], [], trialReason, next);
        if (decision.StabilityStop) return Empty(AdaptiveConfigurationState.StabilityReviewRequired);
        if (input.Scope != DiagnosticDecisionScope.CurrentLocalConfigurationReview || input.ImportedSummary is not null)
            return Empty(AdaptiveConfigurationState.SeparateLocalReviewRequired);
        if (decision.ReviewCandidates.Count == 0 || input.Configuration is not { ActualAnalysis: { } analysis, ExistingPlan: { } plan } ||
            input.CurrentProfile is not { } profile || !ReferenceEquals(analysis.Profile, profile))
            return Empty(AdaptiveConfigurationState.NoQualifiedMismatch);
        if (profile.Os?.PendingReboot == true) return Empty(AdaptiveConfigurationState.RestartPending);
        // An old unverified flag may conservatively postpone actions, but is not reported
        // as a component-level measurement. A high ACPI-zone snapshot also merits review.
        if (profile.Thermals?.ThrottleObserved == true || profile.Thermals?.ReportedAcpiZoneC() >= ThermalInfo.AcpiReviewC)
            return Empty(AdaptiveConfigurationState.ThermalReviewRequired);

        var candidates = new List<AdaptiveCandidate>(MaximumConfigurationCandidates);
        var withheld = new List<AdaptiveWithheldConfiguration>();
        foreach (var review in decision.ReviewCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (review.Fix)
            {
                case DiagnosticReviewFix.SingleGameGpuPreference:
                    if (BrainGpuPreferenceTarget.ReviewPath(profile, plan.Goal) is not { } target ||
                        !CanonicalReviewMatches(review, DiagnosticDecisionReason.SingleGameGpuPreferenceNotSet,
                            FixIds.GpuPrefDgpu, plan, profile, DiagnosticEvidenceStrength.ObservedStaticSnapshot))
                    { withheld.Add(new(AdaptiveMechanism.SingleGameGpuPreference, AdaptiveWithheldReason.CatalogOrSnapshotChanged)); break; }
                    candidates.Add(new(AdaptiveMechanism.SingleGameGpuPreference, AdaptiveCandidateScope.OneDiscoveredGamePreference,
                        AdaptiveCandidateReason.SingleGamePreferenceNotSet, review.Evidence, exactTarget: target));
                    break;
                case DiagnosticReviewFix.WindowedOptimizations:
                    // The existing fix is a combined global windowed/VRR correction. No current source attests the
                    // exact game's graphics API, window mode, display, or compatibility. Keep ordinary DEC unchanged.
                    withheld.Add(new(AdaptiveMechanism.WindowedPresentation, AdaptiveWithheldReason.WindowedTargetCompatibilityUnverified));
                    break;
                case DiagnosticReviewFix.DisplayMaxHz:
                    if (plan.Goal == UserGoal.QuietCool || profile.Device is null || profile.Power is null ||
                        ((profile.Device.IsLaptop || profile.Device.HasBattery || profile.Device.FormFactorUnverified) && profile.Power.OnAcPower != true))
                    { withheld.Add(new(AdaptiveMechanism.DisplayRefresh, AdaptiveWithheldReason.DisplayPowerOrComfortChoice)); break; }
                    if (!CanonicalReviewMatches(review, DiagnosticDecisionReason.ExplicitDisplayRefreshMismatch,
                            FixIds.DisplayMaxHz, plan, profile) || profile.Displays is not { Count: > 0 and <= 16 })
                    { withheld.Add(new(AdaptiveMechanism.DisplayRefresh, AdaptiveWithheldReason.CatalogOrSnapshotChanged)); break; }
                    var mismatches = profile.Displays.Where(d => d is not null &&
                        (long)d.MaxHzAtCurrentResolution - d.CurrentHz >= 2).Take(2).ToArray();
                    if (mismatches is not [var display] || !display.HasLocalCompatibleRefreshObservation || display.CompatibleRefreshMaximumHz is not int compatibleMax)
                    { withheld.Add(new(AdaptiveMechanism.DisplayRefresh, AdaptiveWithheldReason.CatalogOrSnapshotChanged)); break; }
                    candidates.Add(new(AdaptiveMechanism.DisplayRefresh, AdaptiveCandidateScope.OneDisplayCurrentResolution,
                        AdaptiveCandidateReason.ConfirmedDisplayHzMismatch, review.Evidence, display.CurrentHz, compatibleMax));
                    break;
                case DiagnosticReviewFix.GameModeOn:
                    if (profile.Os is not { Build: >= 15063 })
                    { withheld.Add(new(AdaptiveMechanism.WindowsGameMode, AdaptiveWithheldReason.UnsupportedWindows)); break; }
                    if (profile.Graphics?.GameModeEnabled != false || !CanonicalReviewMatches(review,
                            DiagnosticDecisionReason.ExplicitGameModeMismatch, FixIds.GameModeOn, plan, profile))
                    { withheld.Add(new(AdaptiveMechanism.WindowsGameMode, AdaptiveWithheldReason.CatalogOrSnapshotChanged)); break; }
                    candidates.Add(new(AdaptiveMechanism.WindowsGameMode, AdaptiveCandidateScope.WindowsGameSetting,
                        AdaptiveCandidateReason.GameModeExplicitOff, review.Evidence));
                    break;
            }
        }
        return new(decision, candidates.Count > 0 ? AdaptiveConfigurationState.QualifiedForReview : AdaptiveConfigurationState.NoQualifiedMismatch,
            Array.AsReadOnly(candidates.ToArray()), Array.AsReadOnly(withheld.ToArray()), trialReason, next);
    }

    private static bool CanonicalReviewMatches(DiagnosticReviewCandidate review, DiagnosticDecisionReason reason, string id,
        StrategyPlan plan, SystemProfile profile, DiagnosticEvidenceStrength strength = DiagnosticEvidenceStrength.ConfirmedSettingMismatch)
    {
        if (review.FixId != id || review.Evidence.Reason != reason || review.Evidence.Source != DiagnosticEvidenceSource.CurrentConfiguration ||
            review.Evidence.Strength != strength || plan.Fixes is not { Count: <= 128 } ||
            FixCatalog.Find(id) is not { } canonical || canonical.Id != id) return false;
        // Never invoke a supplied custom fix's Apply or applicability method. Exact known catalog implementation only.
        var matches = plan.Fixes.Where(row => row?.Fix?.GetType() == canonical.GetType()).Take(2).ToArray();
        if (matches is not [var selected] || !AutoFixPolicy.IsUnattended(selected)) return false;
        try { return canonical.IsApplicable(profile) && !canonical.IsAlreadyApplied(profile); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NullReferenceException or OverflowException) { return false; }
    }

    private static AdaptiveTrialUnavailableReason TrialReason(DiagnosticDecisionInput input, FramePacingEvidence? frames, bool stabilityStop)
    {
        if (stabilityStop) return AdaptiveTrialUnavailableReason.StabilityReviewRequired;
        if (input.Scope == DiagnosticDecisionScope.ImportedReport || input.ImportedSummary is not null) return AdaptiveTrialUnavailableReason.ImportedReportOnly;
        if (frames?.Mode == ReplayMode.MonitorAll || frames is null && input.Scope is
                (DiagnosticDecisionScope.SystemMonitorAll or DiagnosticDecisionScope.CurrentLocalConfigurationReview))
            return AdaptiveTrialUnavailableReason.SystemWideCountersOnly;
        if (frames is null) return AdaptiveTrialUnavailableReason.TargetFrameReceiptMissing;
        if (frames.ReportedOrigin == FramePacingOrigin.OfflineReplay) return AdaptiveTrialUnavailableReason.OfflineReplayOnly;
        if (frames.Status != FramePacingStatus.CompleteObserved || frames.Issues != FramePacingIssue.None || frames.EligibleIntervals <= 0)
            return AdaptiveTrialUnavailableReason.TargetFrameReceiptIncomplete;
        // Even a well-formed declared normalized source cannot attest owned native acquisition. Unconditionally
        // closed in this release; future changes to analyzer provenance must not silently enable trials.
        return AdaptiveTrialUnavailableReason.NativeCaptureNotReleased;
    }
}
