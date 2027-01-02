using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Dev;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;
using Opti.Core.Profile;

namespace Opti.ViewModels;

/// <summary>One opt-in, read-only Windows observation, shared across pages. No settings are applied.</summary>
public sealed partial class QuickMonitorViewModel(MainViewModel main) : ObservableObject
{
    private CancellationTokenSource? _active;
    private bool _shutdown;
    private MonitoringResult? _lastMonitoring;
    private ReliabilityResult? _lastReliability;
    private BrainMonitoringReport? _lastBrainReport;
    private MonitoringFindingsCounts? _lastFindings;
    private ProcessMemorySnapshot? _lastBrowserMemory;
    private TuneSession? _planSession;
    private readonly List<MonitoringResult> _priorWindows = new();
    private OwnProcessOwnerBinding? _ownProcessOwner;
    // Latch any unexpected owner/source change during this attempt. Only the existing
    // freshly registered monitoring-review owner may replace the original session, once.
    private sealed class OwnProcessOwnerBinding(TuneSession? owner, CancellationTokenSource active, IMonitoringService source)
    {
        private TuneSession? _owner = owner;
        private bool _transferred;
        public bool Lost { get; private set; }
        public bool Check(TuneSession? current, TuneSession? acceptedPlan, CancellationTokenSource? currentRun,
            IMonitoringService? currentSource, bool shutdown)
        {
            if (Lost || shutdown || !ReferenceEquals(active, currentRun) || !ReferenceEquals(source, currentSource))
                Lost = true;
            else if (!ReferenceEquals(current, _owner))
            {
                if (!_transferred && acceptedPlan is not null && ReferenceEquals(current, acceptedPlan))
                { _owner = current; _transferred = true; }
                else Lost = true;
            }
            return !Lost;
        }
    }
    private bool OwnProcessScopeCurrent() => _ownProcessOwner?.Check(main.Session, _planSession, _active,
        main.Services.SystemMonitoring, _shutdown) == true;
    public IReadOnlyList<int> BackgroundMinutes { get; } = Array.AsReadOnly(new[] { 20, 30, 60 });
    public bool CanStart => !_shutdown && !_brainConsentPending && !IsRunning && !IsTrialActive && main.Services.SystemMonitoring is not null;
    public bool HasResult => !string.IsNullOrEmpty(ResultText);
    public bool Available => main.Services.SystemMonitoring is not null;
    public bool HasReviewPlan => HasResult && !IsRunning && !IsTrialActive && !_shutdown && !main.Home.RequiresAttentionForNewPlan && ReferenceEquals(main.Session, _planSession) &&
        ReviewedDefaultFixIds is { Count: > 0 };
    internal void RefreshPlanState()
    {
        RefreshFlightRecorderContext();
        RefreshSteamCooperativeContext();
        RefreshChromeCooperativeContext();
        RefreshRustDeskCooperativeContext();
        RefreshPassportOwnership();
        ObserveReviewRunContext();
        RetireAttentionReview();
        RefreshAdaptiveRecheckOwnership();
        CancelPressureIfOwnerChanged();
        _ = OwnProcessScopeCurrent();
        RefreshBrainAdviceOwnership();
        if (_reviewReceipt is { } receipt && !ReferenceEquals(main.Session, receipt.Owner)) ClearReviewReceipt();
        RefreshReviewPlanText();
        OnPropertyChanged(nameof(HasReviewPlan));
        OnPropertyChanged(nameof(ReviewedDefaultFixIds));
        OnPropertyChanged(nameof(PostActionText));
        ReviewPlanCommand.NotifyCanExecuteChanged();
        main.Strategy.RefreshMonitoringReviewState();
        RefreshClosedLoopTrialPresentation();
    }
    [ObservableProperty] private string? _planText;
    public event EventHandler? ResultRequested;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(StartBackgroundCommand))] private int? _selectedBackgroundMinutes;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanStart)),
        NotifyCanExecuteChangedFor(nameof(StartQuickCommand), nameof(StartBackgroundCommand), nameof(StartBrainCommand), nameof(StopCommand))]
    private bool _isRunning;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(StopCommand))] private bool _isStopping;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _remainingText = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasResult)), NotifyCanExecuteChangedFor(nameof(OpenResultCommand), nameof(OpenHtmlCommand))]
    private string? _resultText;
    [ObservableProperty] private string? _detailText;

    partial void OnIsRunningChanged(bool value)
    {
        main.Home.OnMonitoringChanged();
        RefreshPlanState();
        OpenHtmlCommand.NotifyCanExecuteChanged();
    }

    private bool CanStartQuick() => CanStart;
    private bool CanStartBackground() => CanStart && SelectedBackgroundMinutes is 20 or 30 or 60;
    private bool CanStop() => IsRunning && !IsStopping;
    private bool CanOpenResult() => HasResult;
    private bool CanReviewPlan() => HasReviewPlan && !IsRunning;
    private bool CanOpenHtml() => !_shutdown && HasResult && _lastMonitoring is not null && !IsRunning && !IsTrialActive;

    [RelayCommand(CanExecute = nameof(CanStartQuick))]
    private Task StartQuickAsync() => RunAsync(MonitoringDuration.Minutes5);

    [RelayCommand(CanExecute = nameof(CanStartBackground))]
    private Task StartBackgroundAsync() => SelectedBackgroundMinutes is 20 or 30 or 60
        ? RunAsync((MonitoringDuration)SelectedBackgroundMinutes.Value) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        if (_active is null || IsStopping) return;
        IsStopping = true;
        StatusText = "Останавливаю проверку…";
        _active.Cancel();
    }

    [RelayCommand(CanExecute = nameof(CanOpenResult))]
    private void OpenResult()
    {
        if (!HasResult) return;
        if (main.CurrentPage != main.Home) main.NavigateToCommand.Execute(main.Nav[0]);
        if (main.CurrentPage == main.Home) ResultRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand(CanExecute = nameof(CanReviewPlan))]
    private void ReviewPlan()
    {
        // The existing Strategy page rebuilds its plan from the exact current session, checks freshness,
        // selects only unattended-policy candidates by default and requires explicit Apply confirmation.
        if (CanReviewPlan())
        {
            main.NavigateToCommand.Execute(main.Nav[2]);
            return;
        }
        // The freshness window can expire between UI rendering and command invocation.
        // Leave the actual owner/eligibility checks intact and make the recovery step clear.
        RefreshPlanState();
        if (!_shutdown)
            main.RecordUiIssue(DevUiIssueCode.ActionUnavailable);
            main.ShowMessage("Подтверждённый план больше недоступен. Начните новую проверку или откройте «Анализ» для ручного просмотра.");
    }

    [RelayCommand(CanExecute = nameof(CanOpenHtml))]
    private async Task OpenHtmlAsync()
    {
        if (!CanOpenHtml() || _lastMonitoring is not { } observation || _passportOpen is not null) return;
        RefreshPassportOwnership();
        // Keep the independent returned window/retained events usable even after owner drift.
        // Configuration inventory/findings/browser evidence are only from the exact accepted owner.
        var passport = _acceptedPassport;
        var owner = main.Session;
        var source = main.Services.SystemMonitoring;
        var reliability = _lastReliability;
        var brainReport = _lastBrainReport;
        var findings = passport is null ? null : _lastFindings;
        var browserMemory = passport is null ? null : _lastBrowserMemory;
        var postAction = PostActionForCurrentOwner();
        var adaptive = AdaptiveFeedbackReport.Capture(AdaptiveRecheckForCurrentOwner());
        var reportsDirectory = main.Services.ReportsDir;
        RefreshPassportOwnership();
        if (!CanOpenHtml() || !ReferenceEquals(_lastMonitoring, observation) || !ReferenceEquals(main.Session, owner) ||
            !ReferenceEquals(main.Services.SystemMonitoring, source) || !ReferenceEquals(_acceptedPassport, passport)) return;
        var scope = new PassportOpenScope(observation, owner, source, passport);
        _passportOpen = scope;
        try
        {
            string path;
            try
            {
                path = await Task.Run(() => MonitoringHtmlFile.Save(reportsDirectory, observation, reliability, findings,
                    browserMemory: browserMemory, postAction: postAction, adaptive: adaptive, brain: brainReport,
                    inventory: passport?.Inventory));
            }
            catch (Exception)
            {
                if (!_shutdown && ReferenceEquals(_lastMonitoring, observation))
                    main.ShowMessage("Не удалось сохранить подробный HTML в локальную папку отчётов. Сведения остаются в Opti.", error: true, issue: DevUiIssueCode.HtmlSaveFailed);
                return;
            }
            RefreshPassportOwnership();
            if (!scope.Check(_lastMonitoring, main.Session, main.Services.SystemMonitoring, _acceptedPassport, _shutdown) ||
                !string.Equals(reportsDirectory, main.Services.ReportsDir, StringComparison.Ordinal))
            {
                if (!_shutdown && ReferenceEquals(_lastMonitoring, observation))
                    main.ShowMessage("HTML сохранён локально, но контекст проверки изменился. Браузер не открыт.");
                return;
            }
            LocalReportOpenResult request;
            try { request = main.Services.RequestOpenMonitoringReport(path); }
            catch (Exception) { request = LocalReportOpenResult.Failed; }
            if (request == LocalReportOpenResult.Requested)
                main.ShowMessage("HTML сохранён. Запрос открытия передан браузеру.");
            else
                main.ShowMessage("HTML сохранён, но открыть его не удалось. Файл остаётся в локальной папке отчётов (monitoring).", error: true, issue: DevUiIssueCode.HtmlOpenFailed);
        }
        finally { if (ReferenceEquals(_passportOpen, scope)) _passportOpen = null; }
    }

    /// <summary>Closing Opti stops the in-process observer. Never keep sampling or publish after shutdown.</summary>
    public void Shutdown()
    {
        _shutdown = true;
        ShutdownPassport();
        main.StopQuietUpdateChecks();
        StopStartupObservationForShutdown();
        ShutdownClosedLoopTrial();
        ResetAdaptiveRecheck();
        ClearReviewReceipt();
        _active?.Cancel();
        RefreshPlanState();
        OnPropertyChanged(nameof(CanStart));
        StartQuickCommand.NotifyCanExecuteChanged();
        StartBackgroundCommand.NotifyCanExecuteChanged();
        StartBrainCommand.NotifyCanExecuteChanged();
    }

    private async Task RunAsync(MonitoringDuration duration, BrainObservationBudget? brain = null, IWorkloadResourceObservationService? workload = null, IGpuResourceObservationService? gpu = null,
        ISecurityEvidenceService? consentSecurity = null, IHardwareBehaviorSnapshotService? consentHardware = null, IIdleProcessObservationService? consentIdle = null, bool observationOnly = false)
    {
        if (!CanStart || _active is not null || main.Services.SystemMonitoring is not { } service) return;
        if (!main.CanBeginMonitoring())
        {
            main.RecordUiIssue(DevUiIssueCode.ActionUnavailable);
            main.ShowMessage("Сначала завершите текущую операцию Opti.");
            return;
        }

        var reviewRun = new ReviewRunBinding(service, main.Services.MonitoringClock);
        if (observationOnly || main.Home.RequiresAttentionForNewPlan) reviewRun.RetirePlan();
        using var cts = new CancellationTokenSource();
        _active = cts;
        _reviewRun = reviewRun;
        var originalSession = main.Session;
        BeginPassportRun(originalSession, cts, service);
        BeginClosedLoopTrialObservation();
        ClearReviewReceipt();
        _lastDecision = null;
        _lastObservationOnly = false;
        _brainMode = brain is not null;
        _brainObservation = null;
        _brainOverallReliability = null;
        _pageFileReliabilityReadSource = null;
        _brainEvaluation = null;
        ClearBrainAdvice();
        NotifyBrainOutcome();
        IsRunning = true;
        IsStopping = false;
        ResultText = DetailText = PlanText = null;
        _lastMonitoring = null;
        _lastReliability = null;
        _lastBrainReport = null;
        _lastFindings = null;
        _lastBrowserMemory = null;
        _planSession = null;
        _ownProcessOwner = brain is null ? null : new(originalSession, cts, service);
        ResetPostActionReceipts();
        RefreshPlanState();
        ProgressPercent = 0;
        RemainingText = Remaining(duration, TimeSpan.Zero);
        StatusText = "Проверяю ПК. Продолжайте пользоваться компьютером; окно можно свернуть.";
        // Only elapsed and counters are presented. Coalesce obsolete queued progress;
        // this has no authority over the final measurement or its accepted evidence.
        bool samplingComplete = false;
        using var progress = new ForegroundMonitoringProgress(duration, value =>
        {
            if (_shutdown || !ReferenceEquals(_active, cts) || IsStopping || samplingComplete || value.Duration != duration) return;
            var percent = Math.Clamp(value.Elapsed.TotalMinutes / (int)duration * 100, 0, 100);
            if (percent < ProgressPercent) return;
            ProgressPercent = percent;
            RemainingText = Remaining(duration, value.Elapsed);
        });
        try
        {
            using var startupHold = await SuspendStartupObservationAsync(cts.Token);
            if (startupHold is null)
            {
                if (!_shutdown && !cts.IsCancellationRequested)
                    StatusText = "Предыдущее наблюдение ещё освобождает источник. Повторите проверку позже.";
                return;
            }
            // A provider can invoke native, blocking counter APIs before yielding. Keep them off the dispatcher.
            MonitoringResult result;
            if (brain is not null)
            {
                int phase = 0;
                using var brainProgress = new BrainMonitoringUiProgress(brain.MaximumWindows, value =>
                {
                    if (_shutdown || !ReferenceEquals(_active, cts) || IsStopping || samplingComplete ||
                        value.WindowIndex < phase || value.WindowIndex < 1 || value.WindowIndex > brain.MaximumWindows) return;
                    if (value.WindowIndex != phase) { phase = value.WindowIndex; ProgressPercent = 0; }
                    StatusText = value.WindowIndex == 1 ? "Первичное наблюдение. Продолжайте играть и работать."
                        : $"Дополнительное окно {value.WindowIndex}. {BrainObservationPlanner.ReasonText(value.Reason)}";
                    if (value.WindowProgress is { } p)
                    {
                        var percent = Math.Clamp(p.Elapsed.TotalMinutes / 5 * 100, 0, 100);
                        if (percent < ProgressPercent) return;
                        ProgressPercent = percent;
                        RemainingText = $"Окно {phase} · " + Remaining(MonitoringDuration.Minutes5, p.Elapsed);
                    }
                });
                BrainObservationResult observed;
                if (service is IBrainPressureMonitoringService pressure && workload is not null &&
                    ReferenceEquals(main.Services.WorkloadResourceObservation, workload) &&
                    main.Services.OsBuild is > 0 and <= 100_000)
                {
                    using var ownerLifetime = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                    var binding = new PressureOwnerBinding(originalSession, cts, workload, ownerLifetime);
                    _pressureOwnerBinding = binding;
                    try
                    {
                        var pressureRequest = new BrainPressureCaptureRequest(workload, main.Services.OsBuild, ownerLifetime.Token);
                        observed = await Task.Run(() => pressure.RunBrainWithPressureAsync(brain, pressureRequest, brainProgress, cts.Token));
                        if (ownerLifetime.IsCancellationRequested || !ReferenceEquals(main.Session, originalSession) ||
                            !ReferenceEquals(main.Services.WorkloadResourceObservation, workload))
                            observed = observed.DiscardPressureCapture();
                    }
                    finally { if (ReferenceEquals(_pressureOwnerBinding, binding)) _pressureOwnerBinding = null; }
                }
                else observed = await Task.Run(() => service is IBrainMonitoringService adaptive
                    ? adaptive.RunBrainAsync(brain, brainProgress, cts.Token)
                    : BrainObservationFallback.RunSingleAsync(service, reviewRun.Clock, brainProgress, cts.Token));
                brainProgress.Dispose(); // retire queued work before terminal/outcome presentation
                if (_shutdown || !ReferenceEquals(_active, cts)) return;
                if (!OwnProcessScopeCurrent()) observed = observed.DiscardOwnProcessOverhead().DiscardGameEligibility();
                _brainObservation = observed;
                NotifyBrainOutcome();
                if (observed.LastWindow is not { } localResult)
                {
                    samplingComplete = true;
                    StatusText = observed.Summary;
                    return; // Do not invent a result or offer a configuration review when nothing completed.
                }
                result = localResult;
            }
            else result = await Task.Run(() => service.RunAsync(duration, progress, cts.Token));
            progress.Dispose(); // retire queued work before terminal/outcome presentation
            samplingComplete = true;
            if (_shutdown || !ReferenceEquals(_active, cts)) return;
            var stopped = result.Cancelled || cts.IsCancellationRequested || _brainObservation?.Reason is
                BrainObservationReason.Cancelled or BrainObservationReason.TimedOut or BrainObservationReason.ProviderUnavailable or BrainObservationReason.InvalidWindow;
            bool brainAllowsReview = !_brainMode || _brainObservation?.AllowsCurrentConfigurationReview == true;
            ReliabilityResult? reliability = null;
            if (!stopped && main.Services.ReliabilityEvidence is { } evidence)
            {
                ProgressPercent = 100;
                StatusText = "Наблюдение завершено. Проверяю журнал событий Windows…";
                RemainingText = "";
                // One fixed bounded metadata read after sampling. For a qualified extended run,
                // the same read counts exact last-window and wider interval scopes independently.
                try
                {
                    if (_brainObservation is { CompletedWindows: > 1, OverallStartedUtc: DateTimeOffset overall,
                        OverallEndedUtc: DateTimeOffset overallEnd } brainCompleted && overallEnd == result.EndedUtc &&
                        evidence is IBrainReliabilityEvidenceService dual)
                    {
                        var paired = await dual.ReadBrainAsync(overall, result.StartedUtc, result.EndedUtc, cts.Token);
                        if (_shutdown || !ReferenceEquals(_active, cts)) return;
                        reliability = paired.LastWindow;
                        _brainOverallReliability = BrainReliabilitySummary.Project(brainCompleted, paired, main.Services.MonitoringClock.GetUtcNow());
                        if (_brainOverallReliability.Coverage == BrainReliabilityCoverage.Invalid || _brainOverallReliability.HasEarlierStabilityCue)
                            brainAllowsReview = false;
                    }
                    else reliability = await evidence.ReadAsync(result.StartedUtc, result.EndedUtc, cts.Token);
                    if (reliability is not null && ReferenceEquals(main.Services.ReliabilityEvidence, evidence))
                        _pageFileReliabilityReadSource = evidence;
                }
                catch (Exception) { /* unavailable; monitoring still yields its independent result */ }
                if (_shutdown || !ReferenceEquals(_active, cts)) return;
                stopped = cts.IsCancellationRequested;
            }
            bool discardPressure = _brainObservation?.PressureCapture?.AttemptConsumed == true &&
                (stopped || !ReferenceEquals(main.Session, originalSession) || !ReferenceEquals(main.Services.WorkloadResourceObservation, workload));
            _lastMonitoring = result;
            _lastReliability = reliability;
            // Keep the original observation reference for the paired retained-event receipt;
            // excluding pressure must not invalidate that independent accepted scope.
            _lastBrainReport = BrainMonitoringReport.Capture(_brainObservation, _brainOverallReliability, result, reliability,
                main.Services.MonitoringClock.GetUtcNow(), includePressureResources: !discardPressure,
                includeOwnProcessOverhead: OwnProcessScopeCurrent(), includeGameEligibility: OwnProcessScopeCurrent() && !stopped,
                includePersistentPressure: OwnProcessScopeCurrent() && ReviewRunCurrent(reviewRun) && !stopped);
            if (discardPressure) _brainObservation = _brainObservation!.DiscardPressureCapture();
            ISecurityEvidenceService? acceptedSecuritySource = null;
            IHardwareBehaviorSnapshotService? acceptedHardwareSource = null;
            IIdleProcessObservationService? acceptedIdleProcessSource = null;
            if (_brainMode && !stopped && ReferenceEquals(main.Session, originalSession) && ReferenceEquals(main.Services.SystemMonitoring, service) && _lastBrainReport is { Quality: BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds } acceptedSecurityReport &&
                consentSecurity is { } securitySource && ReferenceEquals(main.Services.SecurityEvidence, securitySource) && OwnProcessScopeCurrent())
            {
                StatusText = "Читаю сводку безопасности Windows…";
                var security = await ReadSecurityForWindowAsync(securitySource, result, cts.Token);
                if (_shutdown || !ReferenceEquals(_active, cts)) return;
                stopped = cts.IsCancellationRequested;
                if (!stopped && ReferenceEquals(main.Session, originalSession) && ReferenceEquals(main.Services.SystemMonitoring, service) && ReferenceEquals(main.Services.SecurityEvidence, securitySource) &&
                    ReferenceEquals(_lastBrainReport, acceptedSecurityReport) && security is { } read)
                {
                    _lastBrainReport = acceptedSecurityReport.WithSecurityEvidence(read.Receipt, read.AcceptedUtc);
                    if (_lastBrainReport.SecurityEvidence is not null) acceptedSecuritySource = securitySource;
                }
            }

            if (_brainMode && !stopped && ReferenceEquals(main.Session, originalSession) && ReferenceEquals(main.Services.SystemMonitoring, service) &&
                _lastBrainReport is { Quality: BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds } acceptedHardwareReport &&
                consentHardware is { } hardwareSource && ReferenceEquals(main.Services.HardwareBehaviorSnapshot, hardwareSource) && OwnProcessScopeCurrent())
            {
                StatusText = "Читаю доступные аппаратные показания…";
                var receipt = await ReadHardwareBehaviorAsync(hardwareSource, result, cts.Token);
                if (_shutdown || !ReferenceEquals(_active, cts)) return;
                stopped = cts.IsCancellationRequested;
                if (!stopped && ReferenceEquals(main.Session, originalSession) && ReferenceEquals(main.Services.SystemMonitoring, service) &&
                    ReferenceEquals(main.Services.HardwareBehaviorSnapshot, hardwareSource) && ReferenceEquals(_lastBrainReport, acceptedHardwareReport) && receipt is { } read)
                {
                    _lastBrainReport = acceptedHardwareReport.WithHardwareBehavior(read);
                    if (_lastBrainReport.HardwareBehavior is not null) acceptedHardwareSource = hardwareSource;
                }
            }
            Opti.Analysis.AnalysisResult? acceptedAnalysis = null;
            if (!stopped && brainAllowsReview && MonitoringPlanAllowed && ReviewRunCurrent(reviewRun) && main.CanPrepareMonitoringPlan(originalSession))
            {
                StatusText = "Проверяю текущие настройки ПК…";
                RemainingText = "";
                var prepared = await main.Home.ReadMonitoringPlanAsync(originalSession, cts.Token, brainReviewOnly: _brainMode);
                if (_shutdown || !ReferenceEquals(_active, cts)) return;
                stopped = cts.IsCancellationRequested;
                if (!stopped && prepared is { } plan && ReferenceEquals(main.Session, plan.Session)
                    && ReferenceEquals(_planSession, plan.Session))
                {
                    acceptedAnalysis = plan.Analysis;
                    _lastBrowserMemory = acceptedAnalysis.Profile.Memory.ProcessMemory;
                    CapturePassportAnalysis(result, plan.Session, acceptedAnalysis, service);
                }
            }

            // The original owner may intentionally become this run's accepted analysis owner.
            // Any other owner or Stop before terminal publication drops the resource receipt,
            // without discarding the independent system-window/retained-event summaries.
            if (_brainObservation?.PressureCapture?.AttemptConsumed == true &&
                (stopped || !ReferenceEquals(main.Services.WorkloadResourceObservation, workload) ||
                    (acceptedAnalysis is null ? !ReferenceEquals(main.Session, originalSession) : !ReferenceEquals(main.Session, _planSession))))
            {
                _brainObservation = _brainObservation.DiscardPressureCapture();
                _lastBrainReport = _lastBrainReport?.DiscardPressureResources();
            }

            var brainPrior = _brainObservation?.PriorWindows ?? [];
            var prior = _priorWindows.Concat(brainPrior).OrderBy(w => w.EndedUtc).TakeLast(3).ToArray();
            _lastDecision = PrepareDecision(result, reliability, _planSession, acceptedAnalysis, stopped, prior, reviewRun);
            if (!stopped && TryCreateWorkloadRequest(workload, result, acceptedAnalysis, cts) is { } request)
            {
                bool ownerAccepted = await ReadWorkloadFollowupAsync(request, cts);
                if (_shutdown || !ReferenceEquals(_active, cts)) return;
                stopped = cts.IsCancellationRequested;
                if (!ownerAccepted || stopped)
                {
                    acceptedAnalysis = null;
                    _lastBrowserMemory = null;
                    _lastFindings = null;
                    ClearReviewReceipt();
                    _lastDecision = PrepareDecision(result, reliability, null, null, stopped: true, prior, reviewRun);
                }
            }
            if (!stopped && TryCreateGpuRequest(gpu, result, acceptedAnalysis, cts) is { } gpuRequest)
            {
                var (ownerAccepted, receipt) = await ReadGpuFollowupAsync(gpuRequest, cts);
                if (_shutdown || !ReferenceEquals(_active, cts)) return;
                stopped = cts.IsCancellationRequested;
                if (!ownerAccepted || stopped)
                {
                    if (_brainObservation?.PressureCapture?.AttemptConsumed == true)
                    {
                        _brainObservation = _brainObservation.DiscardPressureCapture();
                        _lastBrainReport = _lastBrainReport?.DiscardPressureResources();
                    }
                    acceptedAnalysis = null;
                    _lastBrowserMemory = null;
                    _lastFindings = null;
                    ClearReviewReceipt();
                    _lastDecision = PrepareDecision(result, reliability, null, null, stopped: true, prior, reviewRun);
                }
                else if (receipt is not null && _lastBrainReport is { } acceptedReport)
                    _lastBrainReport = acceptedReport.WithGpuResources(receipt);
            }
            // A separately timed held-process follow-up only for a recent accepted idle-pressure window;
            // not a re-attribution of the earlier system polls or a process intervention.
            var finalIdle = IdleHardwareTrendEvidence.Assess(result, main.Services.MonitoringClock.GetUtcNow());
            if (_brainMode && !stopped && !_lastDecision.StabilityStop && acceptedAnalysis?.Profile.Os is { Build: >0 and <=100000, Ubr: >=0 and <=1000000 } os &&
                ReferenceEquals(main.Session, _planSession) && _planSession is not null && ReferenceEquals(main.Services.SystemMonitoring, service) &&
                _lastBrainReport is { Quality: BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds } acceptedIdleReport &&
                consentIdle is { } idleSource && ReferenceEquals(main.Services.IdleProcessObservation, idleSource) && OwnProcessScopeCurrent() &&
                ReferenceEquals(_planSession.Profile, acceptedAnalysis.Profile) &&
                (finalIdle.HasSustainedIdleHighCpu || finalIdle.HasSustainedIdleDiskPressure || finalIdle.HasSustainedIdleCommitPressure) &&
                BrainIdleProcessResolution.NeedsFollowup(result,reliability,main.Services.MonitoringClock.GetUtcNow()))
            {
                var idleOwner = _planSession;
                StatusText = "Измеряю ресурсы фоновых процессов…";
                var receipt = await ReadIdleProcessesAsync(idleSource, result, reliability, os.Build, os.Ubr, cts.Token);
                if (_shutdown || !ReferenceEquals(_active, cts)) return;
                stopped = cts.IsCancellationRequested;
                if (!stopped && OwnProcessScopeCurrent() && ReferenceEquals(main.Session, idleOwner) && ReferenceEquals(_planSession, idleOwner) &&
                    ReferenceEquals(idleOwner.Profile, acceptedAnalysis.Profile) &&
                    ReferenceEquals(main.Services.SystemMonitoring, service) && ReferenceEquals(main.Services.IdleProcessObservation, idleSource) &&
                    ReferenceEquals(_lastBrainReport, acceptedIdleReport) && receipt is { } read)
                {
                    _lastBrainReport = acceptedIdleReport.WithIdleProcesses(read);
                    if (_lastBrainReport.IdleProcesses is not null) acceptedIdleProcessSource = idleSource;
                }
            }
            // Keep a partial receipt after ordinary Stop when this is still the exact owner.
            // A stale task/provider/session cannot contribute its own-process figures to the accepted report.
            if (!OwnProcessScopeCurrent() ||
                !ReferenceEquals(main.Session, acceptedAnalysis is null ? originalSession : _planSession))
            {
                _brainObservation = _brainObservation?.DiscardOwnProcessOverhead().DiscardGameEligibility();
                _lastBrainReport = _lastBrainReport?.DiscardOwnProcessOverhead().DiscardGameEligibility();
            }
            // The one existing Brain hardware card owns the power next-check when present. Earlier
            // stability/clue or cooling review supersedes incidental advice in the final window.
            bool allowPowerAdvice = !_brainMode || (_brainOverallReliability?.HasEarlierStabilityCue != true &&
                _brainOverallReliability?.Coverage != BrainReliabilityCoverage.Invalid &&
                _brainHardwareReview?.NextStep is not (BrainHardwareNextStep.CompareWithKnownPowerSource or
                    BrainHardwareNextStep.ReviewAcPowerConfiguration or BrainHardwareNextStep.ReviewStability or
                    BrainHardwareNextStep.ReviewCooling or BrainHardwareNextStep.CompleteRetainedStabilitySources));
            bool followupOwnerCurrent = acceptedAnalysis is not null && _planSession is not null
                ? ReferenceEquals(main.Session, _planSession) : ReferenceEquals(main.Session, originalSession);
            bool followupCurrent = !stopped && !cts.IsCancellationRequested && followupOwnerCurrent && OwnProcessScopeCurrent() && ReferenceEquals(main.Services.SystemMonitoring, service);
            if (!followupCurrent || !ReviewRunCurrent(reviewRun)) _lastBrainReport = _lastBrainReport?.DiscardPersistentPressure();
            if (acceptedSecuritySource is not null && (!followupCurrent || !ReferenceEquals(main.Services.SecurityEvidence, acceptedSecuritySource)))
                _lastBrainReport = _lastBrainReport?.DiscardSecurityEvidence();
            if (acceptedHardwareSource is not null && (!followupCurrent || !ReferenceEquals(main.Services.HardwareBehaviorSnapshot, acceptedHardwareSource)))
                _lastBrainReport = _lastBrainReport?.DiscardHardwareBehavior();
            if (acceptedIdleProcessSource is not null && (!followupCurrent || !ReferenceEquals(main.Services.IdleProcessObservation, acceptedIdleProcessSource)))
                _lastBrainReport = _lastBrainReport?.DiscardIdleProcesses();
            var (summary, details) = MonitoringPresentation.Build(result, reliability, _lastDecision,
                main.Services.MonitoringClock.GetUtcNow(), allowPowerAdvice);
            DetailText = details;
            if (_brainMode)
            {
                DetailText += "\n\n" + string.Join("\n", BrainDetails());
                if (_brainObservation is { } brainOutcome) summary = brainOutcome.Summary + "\n" + summary;
                if (_brainOverallReliability?.HasEarlierStabilityCue == true)
                    summary = "До начала последнего окна есть записи об оборудовании или накопителе. Сначала проверьте стабильность.\n" + summary;
                NotifyBrainOutcome();
            }
            if (acceptedAnalysis is not null)
            {
                var processDetails = _lastDecision.NextSteps.SelectMany(s => s.Evidence).Any(e => e.Strength == DiagnosticEvidenceStrength.ObservedStaticSnapshot)
                    ? Opti.Analysis.Detectors.ProcessMemoryEvidence.Describe(_lastBrowserMemory).ToArray() : [];
                if (processDetails.Length > 0) DetailText += "\n\n" + string.Join("\n", processDetails);
                if (processDetails.Length > 0 && Opti.Analysis.Detectors.ProcessMemoryEvidence.HasMeasuredChrome(_lastBrowserMemory))
                    DetailText += "\n" + Opti.Analysis.Detectors.ProcessMemoryEvidence.ChromeReviewHint;
                var analysis = main.Analysis;
                _lastFindings = new(analysis.AdviceCount, analysis.ImportantCount, analysis.CriticalCount, _lastDecision.ReviewCandidates.Count);
            }
            // Recent local summaries only; duplicates/overlap and incomplete windows are rejected by DEC.
            if (!stopped && !result.Cancelled && result.Metrics is { Count: <= 18 })
            {
                foreach (var candidate in brainPrior.Append(result))
                    if (candidate.Metrics is { Count: <= 18 } && !_priorWindows.Any(w => w.StartedUtc == candidate.StartedUtc && w.EndedUtc == candidate.EndedUtc))
                        _priorWindows.Add(candidate with { Metrics = Array.AsReadOnly(candidate.Metrics.ToArray()) });
                while (_priorWindows.Count > 3) _priorWindows.RemoveAt(0);
            }
            // Freeze the exact original/accepted-plan owner before publishing a UI
            // result; property notifications cannot substitute a later session token.
            CaptureAcceptedClosedLoopTrialObservation(_brainMode && !stopped && brainAllowsReview && MonitoringPlanAllowed && OwnProcessScopeCurrent(),
                acceptedAnalysis is null ? originalSession : _planSession);
            AcceptPassportResult(result, acceptedAnalysis, stopped || cts.IsCancellationRequested);
            _lastObservationOnly = reviewRun.ObservationOnly && acceptedAnalysis is null;
            ResultText = summary;
            bool hasReadings = DiagnosticDecisionEngine.ValidatedDetails(result, reliability, main.Services.MonitoringClock.GetUtcNow()).Metrics.Any(m => m.ValidSamples > 0);
            StatusText = _brainObservation is { } completedBrain && !cts.IsCancellationRequested ? completedBrain.Summary
                : stopped ? result.Cancelled ? "Проверка остановлена." : "Системный опрос завершён; проверка остановлена."
                : hasReadings ? "Проверка завершена. Посмотрите результат." : "Не удалось получить показания системы.";
            if (!stopped) ProgressPercent = 100;
#if DEV
            if (result.AttemptedSamples > 0 || acceptedAnalysis is not null) DevCompletion.Monitoring(main.Services, result, reliability, acceptedAnalysis, _lastBrainReport);
#endif
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            progress.Dispose();
            samplingComplete = true;
            if (!_shutdown) StatusText = "Проверка остановлена. Нет сохранённого результата.";
        }
        catch (Exception)
        {
            progress.Dispose();
            samplingComplete = true;
            if (!_shutdown)
            {
                StatusText = "Не удалось завершить проверку. Попробуйте ещё раз.";
                main.RecordUiIssue(DevUiIssueCode.ObservationFailed);
            }
        }
        finally
        {
            progress.Dispose();
            if (_shutdown || cts.IsCancellationRequested || !HasResult || !ReviewRunCurrent(reviewRun)) ClearReviewReceipt();
            // Result/property notifications can synchronously re-enter owner/source navigation.
            // Retire the new historical emphasis before releasing the sticky run binding.
            if (_brainMode && (_shutdown || cts.IsCancellationRequested || !HasResult || !ReviewRunCurrent(reviewRun) || !OwnProcessScopeCurrent()))
            {
                var discarded = _lastBrainReport?.DiscardPersistentPressure();
                if (!ReferenceEquals(discarded, _lastBrainReport))
                { _lastBrainReport = discarded; OnPropertyChanged(nameof(BrainResolutionCards)); }
            }
            if (ReferenceEquals(_reviewRun,reviewRun)) _reviewRun = null;
            EndPassportRun();
            _ownProcessOwner = null;
            _active = null;
            RemainingText = "";
            IsStopping = false;
            IsRunning = false;
            if (!_shutdown) { StartReviewExpiry(); StartBrainAdviceExpiry(); EnsureStartupObservation(); }
        }
    }

    private static string Remaining(MonitoringDuration duration, TimeSpan elapsed)
    {
        var seconds = (int)Math.Ceiling(Math.Clamp(((int)duration * 60) - elapsed.TotalSeconds, 0, (int)duration * 60));
        return $"Осталось ≈ {seconds / 60:00}:{seconds % 60:00}";
    }
}

/// <summary>Do not infer a frame-rate result, stutter cause or a fix from a passive counter average.</summary>
internal static class MonitoringPresentation
{
    public static (string Summary, string Details) Build(MonitoringResult result, ReliabilityResult? reliability,
        DiagnosticDecisionResult decision, DateTimeOffset now, bool allowPowerAdvice = true)
    {
        var validated = DiagnosticDecisionEngine.ValidatedDetails(result, reliability, now);
        var evidence = decision.NextSteps.SelectMany(s => s.Evidence).ToArray();
        var summary = new List<string>();
        // DEC alone drives the shortlist; never turn a malformed, stale, interrupted or sparse
        // raw aggregate into a second competing diagnosis.
        if (decision.StabilityStop)
            summary.Add("Во время наблюдения есть записи об оборудовании или накопителе. Сначала проверьте стабильность.");
        foreach (var e in evidence.Where(e => e.Reason is DiagnosticDecisionReason.HighMeanCpu or
            DiagnosticDecisionReason.HighMeanMemoryUsed or DiagnosticDecisionReason.NearCommitLimit)
            .GroupBy(e => e.Reason).Select(g => g.First()).Take(2))
        {
            var text = e.Reason switch
            {
                DiagnosticDecisionReason.HighMeanCpu => $"Высокая средняя загрузка процессора ({e.WindowAverage:0}%).",
                DiagnosticDecisionReason.HighMeanMemoryUsed => $"Большая часть оперативной памяти занята ({e.WindowAverage:0}% в среднем).",
                _ => $"Использование лимита выделенной памяти высокое ({e.WindowAverage:0}% в среднем).",
            };
            summary.Add(text);
        }
        if (summary.Count == 0)
            summary.Add(validated.Metrics.Any(m => m.ValidSamples > 0) ? "По системным показателям причина рывков не подтверждена."
                : "Показаний нет. Повторите проверку во время проблемы.");
        if (evidence.Any(e => e.Strength == DiagnosticEvidenceStrength.TemporalEventClue &&
            e.FromUtc == result.StartedUtc && e.ToUtc == result.EndedUtc))
            summary.Add("Windows записала события во время наблюдения. Это совпадение по времени, не доказанная причина.");
        if (decision.NextSteps.FirstOrDefault() is { } firstStep)
            summary.Add("Следующий шаг: " + firstStep.Title + ". " + firstStep.Instruction);
        summary.Add("Встроенная подтверждённая запись кадров недоступна; время кадров игры не записано. FPS и причина фризов не измерены.");

        var all = new List<string> { "Приоритеты диагностики (не план автоматических действий):" };
        foreach (var next in decision.NextSteps)
        {
            all.Add(next.Title + ". " + next.Instruction);
            foreach (var e in next.Evidence)
                all.Add("  " + EvidenceText(e));
        }
        all.Add("");
        all.Add(validated.LedgerValid
            ? $"Запись: {result.Elapsed.TotalMinutes:0.0} мин из {(int)result.Duration}; опросов {result.AttemptedSamples} из {result.ExpectedSamples}."
            : "Длительность, план опросов или их счётчики не подтверждены.");
        if (!validated.ClockAligned) all.Add("Согласование времени окна не подтверждено.");
        all.Add(result.Cancelled ? "Остановлено пользователем; данные неполные." : "Пропущенные опросы не считаются нулями.");
        foreach (var metric in Enum.GetValues<MonitoringMetric>())
        {
            var label = Label(metric);
            var row = validated.Metrics.FirstOrDefault(r => r.Metric == metric);
            if (row is null)
            {
                all.Add($"{label}: нет корректной строки сводки.");
                continue;
            }
            if (row.ValidSamples == 0)
            {
                var state = row.Availability switch
                {
                    MonitoringAvailability.Unavailable => "недоступно",
                    MonitoringAvailability.Failed => "ошибка чтения",
                    _ => "нет пригодных данных",
                };
                all.Add($"{label}: {state}.");
                continue;
            }
            all.Add($"{label}: среднее {Value(metric, row.Average!.Value)}, максимум {Value(metric, row.Maximum!.Value)}; данные {row.ValidSamples} из {result.ExpectedSamples} опросов ({row.CoveragePercent:0}% окна).");
        }
        all.Add("");
        all.Add("Источник питания в принятых опросах:");
        all.AddRange(PowerSourceEvidence.DetailLines(PowerSourceEvidence.Assess(result, now),
            allowPowerAdvice && !decision.StabilityStop && !decision.NextSteps.Any(s => s.Priority == DiagnosticStepPriority.StabilityFirst)));
        all.Add("");
        all.Add("Совместные опросы памяти и чтения диска:");
        all.AddRange(MemoryReadEvidence.DetailLines(MemoryReadEvidence.Assess(result, now)));
        all.Add("");
        all.Add("Тенденция нагрузки по минутам:");
        all.AddRange(CongestionRadar.DetailLines(CongestionRadar.Evaluate(result, now)));
        all.Add("");
        all.Add("Журналы Windows (только системные коды; записи за 7 дней, 24 часа и время опроса). Записи могут быть связаны между собой. Сохранность всего периода неизвестна.");
        foreach (var source in Enum.GetValues<ReliabilitySource>())
        {
            var row = validated.Sources.FirstOrDefault(r => r.Source == source);
            var label = EventLabel(source);
            if (row is null) { all.Add($"{label}: нет подтверждённых данных."); continue; }
            var state = SourceState(row.State);
            if (row.Events.Count == 0) all.Add($"{label}: {state}; подходящих записей нет в полученных данных.");
            else
            {
                all.Add($"{label}: {state}.");
                foreach (var e in row.Events)
                    all.Add($"  Код {e.EventId}: 7 дн. — {e.Count7d}; 24 ч — {e.Count24h}; во время опроса — {e.CountDuring}.");
            }
        }
        return (string.Join("\n", summary), string.Join("\n", all));
    }

    private static string SourceState(ReliabilityQueryState state) => state switch
    {
        ReliabilityQueryState.CompleteRetained => "доступные записи прочитаны",
        ReliabilityQueryState.PartialLimit => "прочитана часть",
        ReliabilityQueryState.AccessDenied => "доступ запрещён",
        ReliabilityQueryState.Cancelled => "опрос остановлен",
        ReliabilityQueryState.BudgetExceeded => "достигнут лимит времени",
        ReliabilityQueryState.Unavailable => "недоступно",
        _ => "ошибка чтения",
    };

    private static string EvidenceText(DiagnosticDecisionEvidence e)
    {
        string source = e.Source switch
        {
            DiagnosticEvidenceSource.PassiveMonitoring => "системные счётчики",
            DiagnosticEvidenceSource.RetainedWindowsEvents => "доступные события Windows",
            DiagnosticEvidenceSource.StaticProcessMemory => "отдельный снимок памяти процессов",
            DiagnosticEvidenceSource.ImportedClassifier => "классификация стороннего отчёта",
            DiagnosticEvidenceSource.CurrentConfiguration => "текущие параметры Windows",
            DiagnosticEvidenceSource.JointPollingReceipt => "совместные опросы памяти и чтения",
            _ => "границы диагностики",
        };
        string strength = e.Strength switch
        {
            DiagnosticEvidenceStrength.ObservedCoveredWindow => "наблюдение по доступным опросам",
            DiagnosticEvidenceStrength.RepeatedIndependentWindows => "наблюдалось в отдельных непересекающихся окнах",
            DiagnosticEvidenceStrength.TemporalEventClue => "совпадение по времени, не причина",
            DiagnosticEvidenceStrength.ReportedOnly => "сообщённая классификация, не диагноз",
            DiagnosticEvidenceStrength.ConfirmedSettingMismatch => "подтверждено отличие настройки, не эффект",
            DiagnosticEvidenceStrength.ObservedStaticSnapshot => "отдельное измерение, не временной ряд",
            DiagnosticEvidenceStrength.CoObservedWithinPolls => "показания в одних опросах, не точное совпадение операций",
            _ => "недостаточно данных",
        };
        var parts = new List<string> { source, strength };
        if (e.FromUtc is { } from && e.ToUtc is { } through)
            parts.Add($"{from.UtcDateTime:dd.MM HH:mm:ss}—{through.UtcDateTime:dd.MM HH:mm:ss} UTC");
        if (e.Metric is { } metric && e.WindowAverage is double mean)
            parts.Add($"{Label(metric)}: среднее {Value(metric, mean)}");
        if (e.CoverageKind != DiagnosticCoverageKind.None && e.Expected is int total)
        {
            string unit = e.CoverageKind switch { DiagnosticCoverageKind.MonitoringSlots => "опросов",
                DiagnosticCoverageKind.EnumeratedProcesses => "процессов из обнаруженных", _ => "источников" };
            parts.Add(e.Covered is int covered ? $"{covered} из {total} {unit}" : $"покрытие не подтверждено, план {total} {unit}");
        }
        if (e.JointMemoryPattern is { } pattern && e.PatternSlots is int patternSlots)
            parts.Add(MemoryReadEvidence.PatternLabel(pattern) +
                (e.Reason is DiagnosticDecisionReason.ElevatedReadWithPressureAndPageReads or
                    DiagnosticDecisionReason.ElevatedReadWithoutPressureOrPageReads or DiagnosticDecisionReason.ElevatedReadWithOtherMemorySignals
                    ? " и измеренная задержка активного чтения не ниже критерия проверки" : "") +
                $": {patternSlots} опросов");
        else if (e.JointCoverageState is { } jointState)
            parts.Add(MemoryReadEvidence.CoverageLabel(jointState));
        if (e.EventSource is { } eventSource && e.EventId is int eventId && e.RetainedRecordCount is int count)
            parts.Add($"{EventLabel(eventSource)}, код {eventId}, записей {count}" +
                (e.EventSourceCoverage is { } state ? $" ({SourceState(state)})" : ""));
        if (e.Browser is { } browser && BrowserMemoryLabels.ImageName(browser) is { } image && e.ProcessMetric is { } processMetric)
            parts.Add($"{image} (группа по имени), " + (processMetric switch
            {
                DiagnosticProcessMetric.PrivateResident => "частная ОЗУ",
                DiagnosticProcessMetric.PrivateCommit => "private commit, не резидентная RAM",
                _ => "сумма рабочих наборов с общими страницами, не уникальная RAM",
            }) + (e.ProcessBytes is long bytes ? $": {bytes / 1073741824d:0.00} ГиБ" : ": нет данных"));
        if (e.Reason == DiagnosticDecisionReason.SingleGameGpuPreferenceNotSet)
            parts.Add("не подтверждён явный выбор GPU для одного обнаруженного файла игры; это не доказательство сбоя");
        if (e.Reason is DiagnosticDecisionReason.ExplicitDisplayRefreshMismatch or DiagnosticDecisionReason.ExplicitGameModeMismatch or DiagnosticDecisionReason.ExplicitWindowedSettingMismatch)
            parts.Add(e.Reason switch
            {
                DiagnosticDecisionReason.ExplicitDisplayRefreshMismatch => "доступна более высокая частота при текущем разрешении",
                DiagnosticDecisionReason.ExplicitGameModeMismatch => "игровой режим подтверждённо выключен",
                _ => "подтверждены значения оптимизации оконных игр и VRR",
            });
        return "• " + string.Join("; ", parts) + ".";
    }

    private static string EventLabel(ReliabilitySource source) => source switch
    {
        ReliabilitySource.Hardware => "аппаратные ошибки WHEA",
        ReliabilitySource.Disk => "дисковые ошибки",
        ReliabilitySource.StorageController => "тайм-ауты контроллера диска",
        ReliabilitySource.FileSystem => "ошибки файловой системы",
        ReliabilitySource.Display => "восстановление видеодрайвера",
        ReliabilitySource.KernelPower => "нештатный перезапуск",
        ReliabilitySource.UnexpectedShutdown => "нештатное выключение",
        ReliabilitySource.AppCrash => "ошибки приложений",
        ReliabilitySource.AppHang => "зависания приложений",
        ReliabilitySource.WindowsErrorReporting => "отчёты об ошибках приложений",
        ReliabilitySource.ResourceExhaustion => "исчерпание памяти",
        ReliabilitySource.DnsClient => "DNS Client (код 1014)",
        _ => "события Windows",
    };

    private static string Label(MonitoringMetric metric) => metric switch
    {
        MonitoringMetric.CpuPercent => "Процессор",
        MonitoringMetric.DpcPercent => "Время ЦП на DPC (не задержка)",
        MonitoringMetric.InterruptPercent => "Время ЦП на прерывания (не задержка)",
        MonitoringMetric.MemoryUsedPercent => "Занято RAM",
        MonitoringMetric.MemoryAvailableMiB => "Доступно RAM",
        MonitoringMetric.CommitUsedPercent => "Выделенная память",
        MonitoringMetric.DiskReadBytesPerSecond => "Чтение с дисков",
        MonitoringMetric.DiskWriteBytesPerSecond => "Запись на диски",
        MonitoringMetric.DiskQueueLength => "Очередь дисков",
        MonitoringMetric.NetworkReceivedBytesPerSecond => "Получено по сети",
        MonitoringMetric.NetworkSentBytesPerSecond => "Отправлено по сети",
        MonitoringMetric.GpuUtilizationPercent => "Графический процессор",
        MonitoringMetric.MemoryPagesInputPerSecond => "Страницы памяти, прочитанные с диска (для hard faults)",
        MonitoringMetric.DiskReadOperationsPerSecond => "Операции чтения с дисков",
        MonitoringMetric.DiskWriteOperationsPerSecond => "Операции записи на диски",
        MonitoringMetric.DiskAverageReadLatencyMilliseconds => "Средняя задержка операций чтения дисков",
        MonitoringMetric.DiskAverageWriteLatencyMilliseconds => "Средняя задержка операций записи дисков",
        MonitoringMetric.CpuUtilityPercentOfNominalCapacity => "Работа ЦП относительно номинальной мощности",
        _ => "Показатель системы",
    };
    private static string Value(MonitoringMetric metric, double number) => metric switch
    {
        MonitoringMetric.MemoryAvailableMiB => $"{number / 1024:0.0} ГиБ",
        MonitoringMetric.DiskReadBytesPerSecond or MonitoringMetric.DiskWriteBytesPerSecond or
        MonitoringMetric.NetworkReceivedBytesPerSecond or MonitoringMetric.NetworkSentBytesPerSecond => $"{number / 1048576:0.0} МиБ/с",
        MonitoringMetric.DiskQueueLength => $"{number:0.0}",
        MonitoringMetric.MemoryPagesInputPerSecond => $"{number:0.0} стр./с",
        MonitoringMetric.DiskReadOperationsPerSecond or MonitoringMetric.DiskWriteOperationsPerSecond => $"{number:0.0} оп./с",
        MonitoringMetric.DiskAverageReadLatencyMilliseconds or MonitoringMetric.DiskAverageWriteLatencyMilliseconds => $"{number:0.0} мс",
        _ => $"{number:0.0}%",
    };
}
