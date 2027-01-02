using CommunityToolkit.Mvvm.Input;
using Opti.Core.Profile;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Dev;
using System.ComponentModel;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    private sealed class GameDvrReadbackScope(BrainAdviceReceipt advice, PassportAcceptance passport,
        BrainObservationResult brain, BrainReliabilitySummary? overall, ReliabilityResult reliability,
        IReliabilityEvidenceService source, DiagnosticDecisionResult decision)
    {
        public BrainAdviceReceipt Advice { get; } = advice;
        public PassportAcceptance Passport { get; } = passport;
        public BrainObservationResult Brain { get; } = brain;
        public BrainReliabilitySummary? Overall { get; } = overall;
        public ReliabilityResult Reliability { get; } = reliability;
        public IReliabilityEvidenceService Source { get; } = source;
        public DiagnosticDecisionResult Decision { get; } = decision;
        public bool Waiting, Lost, Consumed;
    }
    private GameDvrReadbackScope? _gameDvrReadback;

    private BrainAdviceReceipt? CurrentGameDvrAdvice()
    {
        if (_brainAdviceReceipt is not { } receipt || CurrentBrainHardwareAdvice() is null ||
            !receipt.Profile.Graphics.HasLocalGameDvrConfiguredHint ||
            !main.CanPrepareMonitoringPlan(receipt.Owner) || IsAdaptiveRechecking || IsTrialActive ||
            _lastDecision is not { StabilityStop: false } decision ||
            _brainOverallReliability?.HasEarlierStabilityCue == true ||
            _brainOverallReliability?.Coverage == BrainReliabilityCoverage.Invalid ||
            _lastMonitoring is not { } window ||
            _acceptedPassport is not { } passport ||
            !passport.Matches(window, main.Session, main.Services.SystemMonitoring) ||
            _brainObservation is null || _lastReliability is null || _pageFileReliabilityReadSource is null ||
            !ReferenceEquals(main.Services.ReliabilityEvidence, _pageFileReliabilityReadSource)) return null;
        // DEC provides only measured, covered, active-write or CPU evidence for the
        // exact accepted window. Neither metric attributes contention to Windows capture.
        bool pressure = decision.NextSteps.SelectMany(s => s.Evidence).Any(e =>
            e.Source == DiagnosticEvidenceSource.PassiveMonitoring &&
            e.Strength is DiagnosticEvidenceStrength.ObservedCoveredWindow or DiagnosticEvidenceStrength.RepeatedIndependentWindows &&
            e.FromUtc == window.StartedUtc && e.ToUtc == window.EndedUtc &&
            (e.Reason == DiagnosticDecisionReason.HighMeanCpu && e.Metric == MonitoringMetric.CpuPercent ||
             e.Reason == DiagnosticDecisionReason.ActiveDiskLatency && e.Metric == MonitoringMetric.DiskAverageWriteLatencyMilliseconds));
        return pressure ? receipt : null;
    }

    private void ObserveGameDvrReadbackContext(object? sender, PropertyChangedEventArgs e)
    {
        if (_gameDvrReadback is { } scope && (string.IsNullOrEmpty(e.PropertyName) ||
            e.PropertyName is nameof(MainViewModel.CurrentPage) or nameof(MainViewModel.Session)))
        {
            scope.Lost = true;
            scope.Waiting = false;
            NotifyBrainOutcome();
        }
    }

    private void ClearGameDvrReadback()
    {
        main.PropertyChanged -= ObserveGameDvrReadbackContext;
        _gameDvrReadback = null;
    }

    private GameDvrReadbackScope? CurrentGameDvrReadback()
    {
        if (_gameDvrReadback is not { Lost: false, Consumed: false } scope) return null;
        if (ReferenceEquals(CurrentGameDvrAdvice(), scope.Advice) &&
            ReferenceEquals(_acceptedPassport, scope.Passport) &&
            ReferenceEquals(_brainObservation, scope.Brain) &&
            ReferenceEquals(_brainOverallReliability, scope.Overall) &&
            ReferenceEquals(_lastReliability, scope.Reliability) &&
            ReferenceEquals(main.Services.ReliabilityEvidence, scope.Source) &&
            ReferenceEquals(_lastDecision, scope.Decision)) return scope;
        scope.Lost = true;
        return null;
    }

    private bool CanOpenGameDvrSettings() => !_gameDvrConsentPending &&
        (_gameDvrReadback is not null ? CurrentGameDvrReadback() is { Waiting: true } :
         CurrentGameDvrAdvice() is { } receipt && !ReferenceEquals(_gameDvrRequestedReceipt, receipt));
    public bool HasGameDvrSettings => CanOpenGameDvrSettings();
    public string GameDvrSettingsLinkText => CurrentGameDvrReadback() is { Waiting: true }
        ? "Проверить настройку записи" : "Проверить фоновую запись Windows";

    private GameDvrConfigurationObservation? ReadGameDvrConfiguration()
    {
        try
        {
            var value = main.Services.ReadCurrentGameDvrConfiguration();
            return value is { IsComplete: true } ? value : null;
        }
        catch (Exception) { return null; }
    }

    [RelayCommand(CanExecute = nameof(CanOpenGameDvrSettings))]
    private async Task OpenGameDvrSettingsAsync()
    {
        if (!CanOpenGameDvrSettings() || CurrentGameDvrAdvice() is not { } receipt) { NotifyBrainOutcome(); return; }
        _gameDvrConsentPending = true;
        int contextChanged = 0;
        PropertyChangedEventHandler observeContext = (_, change) =>
        {
            if (string.IsNullOrEmpty(change.PropertyName) || change.PropertyName is nameof(MainViewModel.CurrentPage) or nameof(MainViewModel.Session))
                Interlocked.Exchange(ref contextChanged, 1);
        };
        main.PropertyChanged += observeContext;
        try
        {
            NotifyBrainOutcome();
            if (Volatile.Read(ref contextChanged) != 0 || !ReferenceEquals(CurrentGameDvrAdvice(), receipt)) return;
            if (_gameDvrReadback is not null)
            {
                if (CurrentGameDvrReadback() is not { Waiting: true } pending) return;
                pending.Waiting = false;
                var observed = ReadGameDvrConfiguration();
                if (Volatile.Read(ref contextChanged) != 0 || !ReferenceEquals(CurrentGameDvrReadback(), pending)) return;
                pending.Consumed = true;
                string result = observed switch
                {
                    { HistoricalOnlyDisabled: true } => "Подтверждена настройка: фоновая запись 1 → 0. Прочие два значения не изменились. Работа записи и эффект не измерены.",
                    { AllEnabled: true } => "Настройка фоновой записи осталась включена. Эффект не измерен.",
                    null => "Не удалось подтвердить настройку записи. Эффект неизвестен.",
                    _ => "Изменились и другие значения записи. Проверьте параметры Windows. Эффект неизвестен."
                };
                main.ShowMessage(result);
                return;
            }
            bool agreed = await main.Services.ConfirmAsync("Проверить фоновую запись Windows?",
                "Если вам нужны недавние игровые клипы, нажмите «Нет». Если запись последних моментов не нужна и текущая запись Windows завершена и сохранена, нажмите «Да». Несохранённый буфер может исчезнуть при ручном отключении. В параметрах Windows изменяйте только запись последних моментов. Opti ничего не выключает и не меняет OBS.");
            if (!agreed || Volatile.Read(ref contextChanged) != 0 || !ReferenceEquals(CurrentGameDvrAdvice(), receipt)) return;

            _gameDvrRequestedReceipt = receipt;
            var scope = new GameDvrReadbackScope(receipt, _acceptedPassport!, _brainObservation!, _brainOverallReliability,
                _lastReliability!, _pageFileReliabilityReadSource!, _lastDecision!);
            _gameDvrReadback = scope;
            main.PropertyChanged += ObserveGameDvrReadbackContext;
            var baseline = ReadGameDvrConfiguration();
            if (Volatile.Read(ref contextChanged) != 0 || !ReferenceEquals(CurrentGameDvrReadback(), scope)) return;
            if (baseline is not { AllEnabled: true })
            {
                scope.Consumed = true;
                main.ShowMessage("Исходное значение записи изменилось или неизвестно. Параметры не открыты.");
                return;
            }
            LocalReportOpenResult opened = main.Services.RequestOpenGameDvrSettings();
            if (Volatile.Read(ref contextChanged) != 0 || !ReferenceEquals(CurrentGameDvrReadback(), scope)) return;
            if (opened != LocalReportOpenResult.Requested)
            {
                scope.Consumed = true;
                main.ShowMessage("Не удалось открыть параметры записи Windows. Настройки не изменены.", error: true, issue: DevUiIssueCode.ExternalNavigationFailed);
            }
            else
            {
                scope.Waiting = true;
                main.ShowMessage("После ручного изменения вернитесь и проверьте настройку записи. Opti ничего не меняет.");
            }
        }
        catch (Exception)
        {
            if (_gameDvrReadback is { } failed) failed.Consumed = true;
            if (!_shutdown && Volatile.Read(ref contextChanged) == 0)
                main.ShowMessage("Не удалось подтвердить или открыть параметры записи Windows. Opti настройки не меняет.", error: true, issue: DevUiIssueCode.ExternalNavigationFailed);
        }
        finally
        {
            main.PropertyChanged -= observeContext;
            _gameDvrConsentPending = false;
            NotifyBrainOutcome();
        }
    }
}
