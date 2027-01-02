using Opti.Native;
using Opti.Workflow.Monitoring;
using System.ComponentModel;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    // One explicit navigation and one readback for a qualified current local review.
    // The existing evidence-link is reused; no setting is written, no effect measured.
    private sealed class PowerReadbackScope(BrainAdviceReceipt advice, PassportAcceptance passport,
        BrainHardwareReviewResult hardware, BrainObservationResult brain, BrainReliabilitySummary? overall,
        ReliabilityResult reliability, IReliabilityEvidenceService source, PageViewModel page,
        ActiveAcProcessorMaximum baseline)
    {
        public BrainAdviceReceipt Advice { get; } = advice;
        public PassportAcceptance Passport { get; } = passport;
        public BrainHardwareReviewResult Hardware { get; } = hardware;
        public BrainObservationResult Brain { get; } = brain;
        public BrainReliabilitySummary? Overall { get; } = overall;
        public ReliabilityResult Reliability { get; } = reliability;
        public IReliabilityEvidenceService Source { get; } = source;
        public PageViewModel Page { get; } = page;
        public ActiveAcProcessorMaximum Baseline { get; } = baseline;
        public bool Waiting, Lost, Consumed;
    }
    private PowerReadbackScope? _powerReadback;
    public string BrainHardwareSettingsLinkText => CurrentPowerReadback() is { Waiting: true }
        ? "Проверить лимит CPU" : "Открыть настройки Windows";

    private void ObservePowerReadbackContext(object? sender, PropertyChangedEventArgs e)
    {
        // Even a navigation/session round trip during a synchronous provider call
        // retires the receipt. Returning to the original page cannot revive it.
        if (_powerReadback is { } scope && (string.IsNullOrEmpty(e.PropertyName) ||
            e.PropertyName is nameof(MainViewModel.CurrentPage) or nameof(MainViewModel.Session)))
        {
            scope.Lost = true;
            scope.Waiting = false;
            NotifyBrainOutcome();
        }
    }

    private void ClearPowerReadback()
    {
        main.PropertyChanged -= ObservePowerReadbackContext;
        _powerReadback = null;
    }

    private PowerReadbackScope? CurrentPowerReadback()
    {
        if (_powerReadback is not { Lost: false, Consumed: false } scope) return null;
        if (PowerReadbackMatches(scope)) return scope;
        scope.Lost = true;
        return null;
    }

    private bool PowerReadbackMatches(PowerReadbackScope scope)
    {
        // Exact accepted monitoring and reliability owners, not just a profile
        // that happens to contain the same GUID. The existing advice age checks
        // both wall and monotonic time and no expired review can be resurrected.
        return !IsTrialActive && !IsAdaptiveRechecking && !_shutdown &&
            _lastDecision?.StabilityStop == false &&
            ReferenceEquals(main.CurrentPage, scope.Page) &&
            ReferenceEquals(_brainAdviceReceipt, scope.Advice) &&
            ReferenceEquals(CurrentBrainHardwareAdvice(), scope.Hardware) &&
            ReferenceEquals(_acceptedPassport, scope.Passport) &&
            scope.Passport.Matches(_lastMonitoring, main.Session, main.Services.SystemMonitoring) &&
            ReferenceEquals(_brainObservation, scope.Brain) &&
            ReferenceEquals(_brainOverallReliability, scope.Overall) &&
            scope.Overall?.HasEarlierStabilityCue != true && scope.Overall?.Coverage != BrainReliabilityCoverage.Invalid &&
            ReferenceEquals(_lastReliability, scope.Reliability) &&
            ReferenceEquals(main.Services.ReliabilityEvidence, scope.Source) &&
            ReferenceEquals(_pageFileReliabilityReadSource, scope.Source) &&
            scope.Advice.Profile.Power is { OnAcPower: true, AcMaxProcessorState: int old } p &&
            old == scope.Baseline.Percent && Guid.TryParse(p.ActiveSchemeGuid, out var guid) && guid == scope.Baseline.Scheme;
    }

    private PowerReadbackScope? BeginPowerReadback()
    {
        if (CurrentBrainHardwareAdvice() is not { NextStep: BrainHardwareNextStep.ReviewAcPowerConfiguration,
                SettingsPage: BrainHardwareSettingsPage.PowerOverview,
                Context: { OnAcPower: true, PowerWindow: BrainPowerWindowSource.AllSampledAc,
                    AcProcessorMaximumPercent: >= 1 and < 100 } ctx } review ||
            _brainAdviceReceipt is not { } advice || _acceptedPassport is not { } passport ||
            advice.Profile.Power is not { AcMaxProcessorState: int before } power || before != ctx.AcProcessorMaximumPercent ||
            !Guid.TryParse(power.ActiveSchemeGuid, out var scheme) || scheme == Guid.Empty ||
            _brainObservation is not { } brain || _lastReliability is not { } reliability ||
            _pageFileReliabilityReadSource is not { } source) return null;
        var scope = new PowerReadbackScope(advice, passport, review, brain, _brainOverallReliability, reliability, source,
            main.CurrentPage, new(scheme, before));
        if (!PowerReadbackMatches(scope)) return null;

        _powerReadback = scope;
        main.PropertyChanged += ObservePowerReadbackContext;
        var observed = ReadAcMaximum();
        if (!ReferenceEquals(CurrentPowerReadback(), scope))
        {
            scope.Lost = true;
            return scope;
        }
        // A missing provider preserves the existing navigation-only route.
        // A known changed baseline is not a qualified current recommendation.
        if (observed is null)
        {
            ClearPowerReadback();
            return null;
        }
        if (observed != scope.Baseline)
        {
            scope.Lost = true;
            main.ShowMessage("Лимит CPU или схема питания уже изменились. Для новой проверки откройте «Ускорить».", error: false);
        }
        return scope;
    }

    private ActiveAcProcessorMaximum? ReadAcMaximum()
    {
        try
        {
            var value = main.Services.ReadCurrentAcProcessorMaximum();
            return value is { Scheme: var scheme, Percent: >= 0 and <= 100 } && scheme != Guid.Empty ? value : null;
        }
        catch (Exception) { return null; }
    }

    private void FinishPowerSettingsRequest(PowerReadbackScope scope, LocalReportOpenResult opened)
    {
        if (opened != LocalReportOpenResult.Requested || !ReferenceEquals(CurrentPowerReadback(), scope))
        {
            scope.Lost = true;
            NotifyBrainOutcome();
            return;
        }
        scope.Waiting = true;
        NotifyBrainOutcome();
        main.ShowMessage("Запрошены настройки питания. Если решите изменить лимит CPU, вернитесь и проверьте значение. Opti ничего не меняет.");
    }

    private void CompletePowerReadback()
    {
        if (CurrentPowerReadback() is not { Waiting: true } scope)
        { NotifyBrainOutcome(); return; }
        // Disable reentrant calls during the direct read. Scope loss is checked
        // afterwards before anything is published. A readback is not a fix.
        scope.Waiting = false;
        var observed = ReadAcMaximum();
        if (!ReferenceEquals(CurrentPowerReadback(), scope))
        {
            scope.Lost = true;
            NotifyBrainOutcome();
            return;
        }
        scope.Consumed = true;
        NotifyBrainOutcome();
        if (observed is not { } after || after.Scheme != scope.Baseline.Scheme || after.Percent is < 0 or > 100)
            main.ShowMessage("Не удалось подтвердить лимит CPU от сети в той же схеме питания. Настройки Opti не менял.");
        else if (after.Percent == scope.Baseline.Percent)
            main.ShowMessage($"Лимит CPU от сети остался {after.Percent}%. Настройки Opti не менял.");
        else
            main.ShowMessage($"В той же схеме лимит CPU от сети изменился: {scope.Baseline.Percent}% → {after.Percent}%. Частота CPU и FPS не измерены.");
    }
}
