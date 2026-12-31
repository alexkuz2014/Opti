using CommunityToolkit.Mvvm.Input;
using Opti.Workflow.Adaptive;
using Opti.Workflow.Dev;
using Opti.Core.Profile;
using Opti.Workflow.Sessions;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    private bool _brainConsentPending, _brainMode;
    private BrainObservationResult? _brainObservation;
    private BrainReliabilitySummary? _brainOverallReliability;
    private AdaptiveCandidateEvaluation? _brainEvaluation;
    private BrainHardwareReviewResult? _brainHardwareReview;
    private GameReserveReview? _brainReserveReview;
    private BrainAdviceReceipt? _brainAdviceReceipt;
    private IReliabilityEvidenceService? _pageFileReliabilityReadSource;
    private PageFileAdviceBinding? _pageFileAdviceBinding;
    private sealed record PageFileAdviceBinding(BrainAdviceReceipt Advice, PassportAcceptance Passport,
        BrainObservationResult Brain, BrainReliabilitySummary? Overall, ReliabilityResult Reliability, IReliabilityEvidenceService ReliabilitySource);
    private CancellationTokenSource? _brainAdviceExpiry;
    private bool _gameDvrConsentPending;
    private BrainAdviceReceipt? _gameDvrRequestedReceipt;
    private sealed record BrainAdviceReceipt(TuneSession Owner, SystemProfile Profile, TimeProvider Clock,
        DateTimeOffset AcceptedAtUtc, long Timestamp);


    /// <summary>Actual local bounded outcome; null before a Brain observation. No native frame or action claim.</summary>
    public BrainObservationResult? BrainObservation => _brainObservation;
    public string? BrainObservationText => _brainObservation?.Summary;
    public BrainReliabilitySummary? BrainOverallReliability => _brainOverallReliability;
    public DiagnosticDecisionResult? LastBrainDecision => _brainMode ? _lastDecision : null;
    // These are current bounded, actionable read-only choices, never an inferred process diagnosis or permission.
    public IReadOnlyList<PracticalResolutionCard> BrainResolutionCards
    {
        get
        {
            if (!_brainMode || _lastDecision is null || _lastMonitoring is not { } observation) return [];
            if (_brainOverallReliability?.HasEarlierStabilityCue == true)
                return [new("Сначала стабильность", "До начала последнего окна есть записи Windows об оборудовании или накопителе.",
                    "Сверьте время рывка с записью в журнале. Проверьте соответствующее оборудование и накопитель до смены настроек.",
                    "Повторите тот же участок после проверки. Это не доказанная причина рывка.", "Оптимизация не изменяла настройки и не ограничивала приложения.")
                    { CompactNextStep="Проверьте журнал и оборудование до изменения настроек." }];
            var workloadCard = WorkloadCard();
            var basic = PracticalMonitoringResolution.Project(observation, _lastReliability, includeGenericResourceChoices: workloadCard is null);
            if (_lastDecision.StabilityStop || _brainOverallReliability?.Coverage == BrainReliabilityCoverage.Invalid)
                return _lastBrainReport?.SecurityCard() is { } importantSecurity ? basic.Concat([importantSecurity]).Take(4).ToArray() : basic;
            // The late pagefile snapshot belongs only to the same current advice owner, profile,
            // clock and accepted window. Enrich at most one existing memory choice, never append a card.
            var pagefile = CurrentPageFilePressureAdvice();
            bool pagefileShown = false;
            PracticalResolutionCard MemoryCard(PracticalResolutionCard card)
            {
                if (pagefile is null || pagefileShown) return card;
                pagefileShown = true;
                return pagefile.Enrich(card);
            }
            var cards = new List<PracticalResolutionCard>(4);
            if (_lastBrainReport?.SecurityCard() is { } security) cards.Add(security);
            if (_lastBrainReport?.HardwareBehavior?.CompactCard() is { } hardwareFact && cards.Count < 4) cards.Add(hardwareFact);
            var hardware = _brainHardwareReview;
            var strongHardware = hardware is { AcceptedCurrentContext: true, NextStep: BrainHardwareNextStep.ReviewStability or
                BrainHardwareNextStep.ReviewCooling or BrainHardwareNextStep.CompleteRetainedStabilitySources or
                BrainHardwareNextStep.ReviewAcPowerConfiguration or BrainHardwareNextStep.CompareWithKnownPowerSource };
            if (strongHardware && cards.Count < 4) cards.Add(HardwareCard(hardware!));
            if (hardware?.NextStep is BrainHardwareNextStep.ReviewStability or BrainHardwareNextStep.ReviewCooling) return cards;
            var measuredProcesses = _lastBrainReport?.IdleProcesses?.CategorizedCards(includeLocalNames:true) ?? [];
            var shownProcessCategories = new HashSet<BrainIdleProcessResolution.PressureCategory>();
            if (_lastBrainReport?.IdleTrend is { } idle)
                foreach (var item in BrainIdleResolution.Project(idle))
                {
                    if (cards.Count >= 4) break;
                    var category = item.Title switch
                    {
                        "Давление памяти в простое" => BrainIdleProcessResolution.PressureCategory.Commit,
                        "Задержка накопителей в простое" => BrainIdleProcessResolution.PressureCategory.Transfer,
                        _ => BrainIdleProcessResolution.PressureCategory.Cpu,
                    };
                    var process = measuredProcesses.FirstOrDefault(c=>c.Category==category);
                    shownProcessCategories.Add(category);
                    if (process is null) cards.Add(category == BrainIdleProcessResolution.PressureCategory.Commit ? MemoryCard(item) : item);
                    else
                    {
                        var merged = item with { Observed=item.Observed+" "+process.Card.Observed, NextTest=process.Card.NextTest,
                            CheckResult=process.Card.CheckResult, Tradeoff=process.Card.Tradeoff, CompactNextStep=process.Card.CompactNextStep };
                        cards.Add(category == BrainIdleProcessResolution.PressureCategory.Commit ? MemoryCard(merged) : merged);
                    }
                }
            foreach(var process in measuredProcesses)
            {
                if(cards.Count>=4)break;
                if(shownProcessCategories.Add(process.Category)) cards.Add(process.Category == BrainIdleProcessResolution.PressureCategory.Commit
                    ? MemoryCard(process.Card) : process.Card);
            }
            if (hardware?.DriverSupport is { } driver && cards.Count < 4)
                cards.Add(new("Проверить графический драйвер", driver.Observation, driver.Instruction,
                    "После проверки повторите ту же сцену. Сравните записи Display отдельно от FPS.",
                    "Пакет не выбран и не устанавливается автоматически. Причина рывка ещё не установлена.")
                    { CompactNextStep="Сверьте время сбоя и откройте официальный источник поддержки драйвера." });
            if (workloadCard is not null && cards.Count < 4 && measuredProcesses.Count == 0) cards.Add(workloadCard);
            if (_lastBrainReport?.GpuResources is { } gpu && cards.Count < 4) cards.Add(gpu.CompactCard());
            // App-specific guidance is conditional on a recognized name *and* current covered system evidence,
            // never a claim that the observed app caused contention. Preserve any measured generic findings.
            if (workloadCard is null && measuredProcesses.Count == 0 && _brainReserveReview is { } reserve)
            {
                foreach (var advice in reserve.Advice.Where(a => a.BasedOnNameMatch && a.Kind != GameReserveAdviceKind.PreserveAudio))
                {
                    if (cards.Count >= 3) break;
                    var (title, compare) = advice.Kind switch
                    {
                        GameReserveAdviceKind.ChromeInactiveTabsOnly => ("Память при работающем Chrome", "Сравните частную резидентную память, commit и чтение страниц."),
                        GameReserveAdviceKind.ObsEncoderAndRenderHeadroom => ("Игра и запись OBS", "Сравните загрузку CPU и ошибки рендера и кодирования OBS отдельно от FPS."),
                        GameReserveAdviceKind.RustDeskInteractiveQuality => ("Удалённая работа RustDesk", "Сравните отзывчивость и качество соединения при той же игровой сцене."),
                        GameReserveAdviceKind.SteamDownloadControls => ("Загрузки Steam", "Сравните очередь и задержку диска при той же сцене и активной записи."),
                        _ => ("", ""),
                    };
                    if (title.Length == 0) continue;
                    var reserveCard = new PracticalResolutionCard(title, "В позднем снимке совпало известное имя процесса; есть относящиеся общесистемные показания. Нагрузка приложения не установлена.",
                        advice.Instruction, compare, "Параметры самого приложения меняются только по вашему выбору. Активная работа, звук и запись сохраняются.");
                    cards.Add(advice.Kind == GameReserveAdviceKind.ChromeInactiveTabsOnly ? MemoryCard(reserveCard) : reserveCard);
                    if (cards.Count >= 3) break;
                }
            }
            if (!strongHardware && cards.Count < 4 && hardware is { AcceptedCurrentContext: true, NextStep: BrainHardwareNextStep.InspectPerAppGraphicsPreference })
                cards.Add(HardwareCard(hardware));
            foreach (var card in basic)
            {
                if (cards.Count >= 4) break;
                if (cards.Any(c => c.Title == card.Title) || hardware?.DriverSupport is not null && card.Title == "Сбой отображения и запись" ||
                    card.Title == "Память при работающем браузере" && (shownProcessCategories.Contains(BrainIdleProcessResolution.PressureCategory.Commit) || shownProcessCategories.Contains(BrainIdleProcessResolution.PressureCategory.Resident)) ||
                    card.Title == "Игра и запись: нагрузка CPU" && shownProcessCategories.Contains(BrainIdleProcessResolution.PressureCategory.Cpu) ||
                    card.Title == "Активный ввод-вывод и запись" && shownProcessCategories.Contains(BrainIdleProcessResolution.PressureCategory.Transfer)) continue;
                cards.Add(card.Title == "Память при работающем браузере" ? MemoryCard(card) : card);
            }
            if (cards.Count == 0 && hardware is { AcceptedCurrentContext: true }) cards.Add(HardwareCard(hardware));
            return cards.AsReadOnly();
        }
    }

    private async Task<(SecurityEvidenceReceipt Receipt, DateTimeOffset AcceptedUtc)?> ReadSecurityForWindowAsync(ISecurityEvidenceService source,
        MonitoringResult result, CancellationToken token)
    {
        try
        {
            // Fixed bounded provider with cancellation; a result is never used for a later window.
            var clock = main.Services.MonitoringClock;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(6));
            var read = await source.ReadAsync(limit.Token).WaitAsync(limit.Token);
            var now = clock.GetUtcNow();
            return !limit.IsCancellationRequested && ReferenceEquals(clock, main.Services.MonitoringClock) && BrainSecurityResolution.MatchesWindow(read, result, now) ? (read, now) : null;
        }
        catch (Exception) { return null; }
    }

    private static PracticalResolutionCard HardwareCard(BrainHardwareReviewResult review) => new(review.Title,
        "Приняты свежие локальные сведения об оборудовании и текущем наблюдении; причина рывка не установлена.",
        review.Instruction, "Сравните ту же сцену, питание и рабочие приложения; время кадров игры пока недоступно.",
        "Opti не меняет параметры питания, графики или драйверов по этому совету.");

    private void BindBrainAdvice(DiagnosticDecisionInput input, DiagnosticDecisionResult decision, TuneSession owner,
        SystemProfile profile, TimeProvider clock, DateTimeOffset now)
    {
        ClearBrainAdvice();
        _brainReserveReview = GameReservePolicy.ReviewObservedContext(decision, profile, now);
        _brainHardwareReview = BrainHardwareReview.Evaluate(input, decision, _brainObservation, _brainOverallReliability);
        _brainAdviceReceipt = new(owner, profile, clock, now, clock.GetTimestamp());
        if (_brainHardwareReview.PageFilePressure is { } pressure && input.Observation is { } window && pressure.MatchesWindow(window) &&
            _brainObservation is { } brain && ReferenceEquals(brain.LastWindow, window) && input.Configuration?.ActualAnalysis is { } analysis && _pendingPassport is { } pending &&
            ReferenceEquals(pending.Analysis, analysis) && pending.Matches(window, owner, main.Services.SystemMonitoring) &&
            input.Reliability is { } reliability && ReferenceEquals(_lastReliability, reliability) &&
            _pageFileReliabilityReadSource is { } source && ReferenceEquals(main.Services.ReliabilityEvidence, source))
            _pageFileAdviceBinding = new(_brainAdviceReceipt, pending, brain, _brainOverallReliability, reliability, source);
    }

    private void ClearBrainAdvice()
    {
        CancelPendingWorkloadFollowup();
        CancelPendingGpuFollowup();
        _brainAdviceReceipt = null;
        _pageFileAdviceBinding = null;
        _gameDvrRequestedReceipt = null;
        _brainReserveReview = null;
        _brainHardwareReview = null;
        var timer = Interlocked.Exchange(ref _brainAdviceExpiry, null);
        try { timer?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private bool CanOpenBrainHardwareSettings() => BrainHardwareSettingsUri() is not null;
    public bool HasBrainHardwareSettings => CanOpenBrainHardwareSettings();

    private string? BrainHardwareSettingsUri()
    {
        var uri = CurrentBrainHardwareAdvice()?.SettingsUri;
        return uri is "ms-settings:display" or "ms-settings:powersleep" ? uri : null;
    }

    private BrainHardwareReviewResult? CurrentBrainHardwareAdvice()
    {
        if (!_brainMode || _shutdown || IsRunning || !HasResult || _brainAdviceReceipt is not { } r ||
            _brainHardwareReview is not { AcceptedCurrentContext: true } review ||
            !ReferenceEquals(main.Session, r.Owner) || !ReferenceEquals(_planSession, r.Owner) ||
            !ReferenceEquals(r.Owner.Profile, r.Profile) || r.Owner.Stage >= SessionStage.Applied ||
            r.Owner.Outcome == SessionOutcome.RolledBack) return null;
        try
        {
            var clock = main.Services.MonitoringClock;
            if (!ReferenceEquals(clock, r.Clock)) return null;
            var utcAge = clock.GetUtcNow() - r.AcceptedAtUtc;
            var monotonicAge = r.Clock.GetElapsedTime(r.Timestamp, r.Clock.GetTimestamp());
            if (utcAge < TimeSpan.Zero || utcAge > ReviewAge || monotonicAge < TimeSpan.Zero || monotonicAge > ReviewAge ||
                (utcAge - monotonicAge).Duration() > ClockTolerance) return null;
            return review;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OverflowException) { return null; }
    }

    private BrainPageFilePressureReview? CurrentPageFilePressureAdvice()
    {
        // During the run the passport is pending, not yet accepted. Never retire a valid
        // pending binding merely because an intermediate property getter executes.
        if (IsRunning || _pageFileAdviceBinding is not { } binding) return null;
        try
        {
            var review = CurrentBrainHardwareAdvice()?.PageFilePressure;
            if (review is not null && _lastMonitoring is { } window && review.MatchesWindow(window) &&
                ReferenceEquals(_brainAdviceReceipt, binding.Advice) && ReferenceEquals(_acceptedPassport, binding.Passport) &&
                ReferenceEquals(_brainObservation, binding.Brain) && ReferenceEquals(_brainOverallReliability, binding.Overall) &&
                _lastDecision?.StabilityStop == false && binding.Passport.Matches(window, main.Session, main.Services.SystemMonitoring) &&
                ReferenceEquals(_lastReliability, binding.Reliability) &&
                ReferenceEquals(main.Services.ReliabilityEvidence, binding.ReliabilitySource) &&
                ReferenceEquals(main.Services.MonitoringClock, binding.Advice.Clock) &&
                review.IsFreshAt(binding.Advice.Clock.GetUtcNow())) return review;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OverflowException) { }
        // Observed loss is sticky: a later return to the same references cannot resurrect
        // a pagefile detail once its accepted source, passport, owner or age has changed.
        _pageFileAdviceBinding = null;
        return null;
    }

    private bool CanOpenBrainDriverSupport() => CurrentBrainHardwareAdvice() is { DriverSupport: not null,
        NextStep: not (BrainHardwareNextStep.ReviewStability or BrainHardwareNextStep.ReviewCooling) } &&
        _lastDecision?.StabilityStop != true && _brainOverallReliability?.HasEarlierStabilityCue != true &&
        _brainOverallReliability?.Coverage != BrainReliabilityCoverage.Invalid;
    public bool HasBrainDriverSupport => CanOpenBrainDriverSupport();

    [RelayCommand(CanExecute = nameof(CanOpenBrainDriverSupport))]
    private void OpenBrainDriverSupport()
    {
        if (!CanOpenBrainDriverSupport() || CurrentBrainHardwareAdvice()?.DriverSupport is not { } driver)
        { NotifyBrainOutcome(); return; }
        try { main.Services.OpenPath(driver.OfficialUrl); }
        catch (Exception) { main.ShowMessage("Не удалось открыть официальный источник драйвера.", error: true, issue: DevUiIssueCode.ExternalNavigationFailed); }
    }

    [RelayCommand(CanExecute = nameof(CanOpenBrainHardwareSettings))]
    private void OpenBrainHardwareSettings()
    {
        // Never auto-open or accept input URI/command parameters; recheck current owner and freshness at the click.
        if (BrainHardwareSettingsUri() is not { } uri) { NotifyBrainOutcome(); return; }
        LocalReportOpenResult opened;
        try { opened = main.Services.RequestOpenBrainSettings(uri); }
        catch (Exception) { opened = LocalReportOpenResult.Failed; }
        if (opened != LocalReportOpenResult.Requested)
            main.ShowMessage("Не удалось открыть параметры Windows. Совет остаётся в подробностях проверки.", error: true, issue: DevUiIssueCode.ExternalNavigationFailed);
    }

    private BrainAdviceReceipt? CurrentGameDvrAdvice()
    {
        if (_brainAdviceReceipt is not { } receipt || ReferenceEquals(_gameDvrRequestedReceipt, receipt) ||
            CurrentBrainHardwareAdvice() is null || !receipt.Profile.Graphics.HasLocalGameDvrConfiguredHint ||
            !main.CanPrepareMonitoringPlan(receipt.Owner) || _lastDecision?.StabilityStop != false ||
            _brainOverallReliability?.HasEarlierStabilityCue == true ||
            _brainOverallReliability?.Coverage == BrainReliabilityCoverage.Invalid) return null;
        return receipt;
    }
    private bool CanOpenGameDvrSettings() => !_gameDvrConsentPending && CurrentGameDvrAdvice() is not null;
    public bool HasGameDvrSettings => CanOpenGameDvrSettings();

    [RelayCommand(CanExecute = nameof(CanOpenGameDvrSettings))]
    private async Task OpenGameDvrSettingsAsync()
    {
        if (!CanOpenGameDvrSettings() || CurrentGameDvrAdvice() is not { } receipt) { NotifyBrainOutcome(); return; }
        _gameDvrConsentPending = true;
        int contextChanged = 0;
        // A modal can allow a navigation/owner round trip before the reply. A
        // later matching page/session must not revive the command's consent.
        System.ComponentModel.PropertyChangedEventHandler observeContext = (_, change) =>
        {
            if (string.IsNullOrEmpty(change.PropertyName) || change.PropertyName is nameof(MainViewModel.CurrentPage) or nameof(MainViewModel.Session))
                Interlocked.Exchange(ref contextChanged, 1);
        };
        main.PropertyChanged += observeContext;
        try
        {
            NotifyBrainOutcome();
            if (Volatile.Read(ref contextChanged) != 0 || !ReferenceEquals(CurrentGameDvrAdvice(), receipt)) return;
            bool agreed = await main.Services.ConfirmAsync("Проверить фоновую запись Windows?",
                "Если вам нужны недавние игровые клипы, нажмите «Нет». Если запись последних моментов не нужна и текущая запись Windows завершена и сохранена, нажмите «Да». Несохранённый буфер может исчезнуть при ручном отключении. Opti только откроет параметры Windows; OBS и настройки записи не меняются автоматически.");
            if (!agreed || Volatile.Read(ref contextChanged) != 0 || !ReferenceEquals(CurrentGameDvrAdvice(), receipt)) return;
            // Single request for the current accepted receipt, including failure. No setter or apply receipt.
            _gameDvrRequestedReceipt = receipt;
            LocalReportOpenResult opened = main.Services.RequestOpenGameDvrSettings();
            if (opened != LocalReportOpenResult.Requested)
                main.ShowMessage("Не удалось открыть параметры записи Windows. Настройки не изменены.", error: true, issue: DevUiIssueCode.ExternalNavigationFailed);
        }
        catch (Exception)
        {
            if (!_shutdown) main.ShowMessage("Не удалось подтвердить или открыть параметры записи Windows. Настройки не изменены.", error: true, issue: DevUiIssueCode.ExternalNavigationFailed);
        }
        finally
        {
            main.PropertyChanged -= observeContext;
            _gameDvrConsentPending = false;
            NotifyBrainOutcome();
        }
    }

    private void RefreshBrainAdviceOwnership()
    {
        if (_brainAdviceReceipt is { } receipt && (_shutdown || !ReferenceEquals(main.Session, receipt.Owner) ||
            !ReferenceEquals(_planSession, receipt.Owner) || !ReferenceEquals(receipt.Owner.Profile, receipt.Profile))) ClearBrainAdvice();
        _ = CurrentPageFilePressureAdvice();
        NotifyBrainOutcome();
    }

    private void StartBrainAdviceExpiry()
    {
        if ((!HasBrainHardwareSettings && !HasBrainDriverSupport && !HasGameDvrSettings && CurrentPageFilePressureAdvice() is null) || _brainAdviceReceipt is not { } receipt || _brainAdviceExpiry is not null) return;
        var cts = new CancellationTokenSource();
        _brainAdviceExpiry = cts;
        _ = ExpireBrainAdviceAsync(receipt, cts);
    }

    private async Task ExpireBrainAdviceAsync(BrainAdviceReceipt receipt, CancellationTokenSource cts)
    {
        try
        {
            bool pageFileWasVisible = CurrentPageFilePressureAdvice() is not null;
            while (!_shutdown && ReferenceEquals(_brainAdviceExpiry, cts) && ReferenceEquals(_brainAdviceReceipt, receipt))
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cts.Token);
                if (_shutdown || !ReferenceEquals(_brainAdviceExpiry, cts)) return;
                bool pageFileVisible = CurrentPageFilePressureAdvice() is not null;
                bool anyLink = HasBrainHardwareSettings || HasBrainDriverSupport || HasGameDvrSettings || _gameDvrConsentPending;
                if (!pageFileVisible && !anyLink) { NotifyBrainOutcome(); return; }
                if (pageFileWasVisible && !pageFileVisible) NotifyBrainOutcome();
                pageFileWasVisible = pageFileVisible;
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_brainAdviceExpiry, cts)) _brainAdviceExpiry = null;
            cts.Dispose();
        }
    }

    private bool CanStartBrain() => CanStart && !_brainConsentPending;

    [RelayCommand(CanExecute = nameof(CanStartBrain))]
    private async Task StartBrainAsync()
    {
        if (!CanStartBrain()) return;
        if (!main.CanBeginMonitoring())
        {
            // Clicking an available entry during another operation must not look like a lost click.
            main.RecordUiIssue(DevUiIssueCode.ActionUnavailable);
            main.ShowMessage("Сначала завершите текущую операцию Opti. Умная проверка не началась.");
            return;
        }
        var owner = main.Session;
        var page = main.CurrentPage;
        var service = main.Services.SystemMonitoring;
        var workload = main.Services.WorkloadResourceObservation;
        var gpu = main.Services.GpuResourceObservation;
        var securitySource = main.Services.SecurityEvidence;
        var hardwareSource = main.Services.HardwareBehaviorSnapshot;
        var idleSource = main.Services.IdleProcessObservation;
        bool extension = service is IBrainMonitoringService;
        _brainConsentPending = true;
        NotifyBrainConsent();
        bool agreed;
        try
        {
            // Copy only: preserve the same provider-dependent disclosures and initial consent.
            var lines = new List<string>(6)
            {
                "• Начнём с пяти минут системного наблюдения. " +
                    (extension ? "Разрешите продлить при необходимости, максимум до 60 минут всего."
                        : "Источник не поддерживает продление.")
            };
            var resourceReads = new List<string>(2);
            if (workload is not null)
                resourceReads.Add(service is IBrainPressureMonitoringService
                    ? "Если высокие показатели повторяются, в ходе окна отдельно прочитаем счётчики известных групп процессов; если не измерили — при необходимости после окна. Одна попытка до девяти секунд."
                    : "При необходимости после окна отдельно прочитаем счётчики известных групп процессов, одна попытка до девяти секунд.");
            if (gpu is not null)
                resourceReads.Add("При необходимости прочитаем память видеоадаптеров, одна попытка до четырёх секунд (адаптер может проснуться).");
            if (resourceReads.Count > 0) lines.Add("• " + string.Join(" ", resourceReads));
            var localReads = new List<string>(4);
            if (service is IBrainForegroundEligibilityMonitoringService { CanObserveForegroundEligibility: true })
                localReads.Add("загрузка распознанной игры на переднем плане и допустимых фоновых Paint/Фотографий");
            if (securitySource is not null)
                localReads.Add("сводка защиты после окна (без сканирования)");
            if (hardwareSource is not null)
                localReads.Add("аппаратные датчики (до 15 секунд)");
            if (idleSource is not null)
                localReads.Add("ресурсы фоновых процессов при нагрузке в простое");
            if (localReads.Count > 0) lines.Add("• Также прочитаем, если доступны: " + string.Join("; ", localReads) + ".");
            lines.Add("• Можно работать, играть, свернуть окно или остановить проверку. Активные браузер, удалённое соединение, звук и запись не будут приостановлены.");
            lines.Add("• Без записи кадров игры и изменения процессов или настроек.");
            lines.Add("• Любое изменение настроек потребует отдельного подтверждения.");
            agreed = await main.Services.ConfirmAsync("Начать умную проверку Opti?", string.Join("\n", lines));
        }
        catch (Exception)
        {
            if (!_shutdown)
                main.ShowMessage("Не удалось открыть подтверждение. Проверьте окно Opti и повторите проверку. Настройки не изменены.", error: true, issue: DevUiIssueCode.ConfirmationDialogFailed);
            return;
        }
        finally
        {
            _brainConsentPending = false;
            NotifyBrainConsent();
        }
        if (!agreed || _shutdown) return;
        if (!ReferenceEquals(main.Session, owner) || !ReferenceEquals(main.CurrentPage, page) ||
            !ReferenceEquals(main.Services.SystemMonitoring, service))
        {
            main.RecordUiIssue(DevUiIssueCode.ContextChanged);
            main.ShowMessage("Условия проверки изменились. Вернитесь на главную и начните проверку заново. Ничего не запущено.");
            return;
        }
        if (!CanStart || !main.CanBeginMonitoring())
        {
            main.RecordUiIssue(DevUiIssueCode.ActionUnavailable);
            main.ShowMessage("Не удалось начать проверку: другая операция уже выполняется или источник недоступен. Повторите после её завершения.");
            return;
        }
        await RunAsync(MonitoringDuration.Minutes5, new BrainObservationBudget(extension),
            ReferenceEquals(main.Services.WorkloadResourceObservation, workload) ? workload : null,
            ReferenceEquals(main.Services.GpuResourceObservation, gpu) ? gpu : null,
            ReferenceEquals(main.Services.SecurityEvidence, securitySource) ? securitySource : null,
            ReferenceEquals(main.Services.HardwareBehaviorSnapshot, hardwareSource) ? hardwareSource : null,
            ReferenceEquals(main.Services.IdleProcessObservation, idleSource) ? idleSource : null);
    }

    private void NotifyBrainConsent()
    {
        OnPropertyChanged(nameof(CanStart));
        StartBrainCommand.NotifyCanExecuteChanged();
        StartQuickCommand.NotifyCanExecuteChanged();
        StartBackgroundCommand.NotifyCanExecuteChanged();
    }

    private void NotifyBrainOutcome()
    {
        OnPropertyChanged(nameof(BrainObservation));
        OnPropertyChanged(nameof(BrainObservationText));
        OnPropertyChanged(nameof(BrainOverallReliability));
        OnPropertyChanged(nameof(LastBrainDecision));
        OnPropertyChanged(nameof(BrainResolutionCards));
        OnPropertyChanged(nameof(HasBrainHardwareSettings));
        OpenBrainHardwareSettingsCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasBrainDriverSupport));
        OpenBrainDriverSupportCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasGameDvrSettings));
        OpenGameDvrSettingsCommand.NotifyCanExecuteChanged();
    }

    private DiagnosticDecisionResult BrainRestrictedDecision(AdaptiveCandidateEvaluation evaluation,
        IReadOnlyCollection<string>? batchIds = null)
    {
        var ids = (batchIds ?? Array.Empty<string>()).ToHashSet(StringComparer.Ordinal);
        var decision = evaluation.Decision;
        var candidates = decision.ReviewCandidates.Where(c => ids.Contains(c.FixId)).ToArray();
        // Keep ordinary diagnostic and manual advice, but never present an unqualified
        // ordinary DEC suggestion as an Adaptive-reviewed configuration correction.
        var steps = decision.NextSteps.Where(s => s.Step != DiagnosticDecisionStep.ReviewVerifiedConfiguration || candidates.Length != 0)
            .Select(s => s.Step == DiagnosticDecisionStep.ReviewVerifiedConfiguration
                ? s with { Evidence = Array.AsReadOnly(candidates.Select(c => c.Evidence).ToArray()) } : s).ToArray();
        return new(decision.StabilityStop, Array.AsReadOnly(steps), Array.AsReadOnly(candidates));
    }

    private IEnumerable<string> BrainDetails()
    {
        if (!_brainMode) yield break;
        if (_brainObservation is { } observation)
        {
            yield return observation.Summary;
            if (!observation.ExtensionApproved) yield return "Выполнено только одно разрешённое окно, без продления.";
            if (observation.CompletedWindows > 1)
            {
                var overall = _brainOverallReliability ?? BrainReliabilitySummary.Project(observation, null, main.Services.MonitoringClock.GetUtcNow());
                foreach (var line in overall.DetailLines()) yield return line;
            }
        }
        else yield return "Текущий источник не поддерживает продление наблюдения.";
        if (_lastBrainReport?.IdleTrend is { } idle) yield return BrainIdleResolution.CoverageText(idle);
        if (_lastBrainReport?.HardwareBehavior is { } hardwareSnapshot) foreach(var line in hardwareSnapshot.DetailLines()) yield return line;
        if (_lastBrainReport?.IdleProcesses is { } idleProcesses) foreach(var card in idleProcesses.Cards())
        { yield return card.Observed; yield return card.NextTest; }
        if (_lastBrainReport is { } securityReport) foreach (var line in securityReport.SecurityDetailLines()) yield return line;
        if (_lastBrainReport?.PowerComparison is { } powerComparison)
            yield return PowerSourceEvidence.ComparisonText(powerComparison);
        if (_lastBrainReport?.GameEligibility is { } eligibility)
            foreach (var line in BrainGameEligibilityEvidence.DetailLines(eligibility)) yield return line;
        var historicalChoice = _lastBrainReport?.WorkloadPracticalCard();
        if (_lastBrainReport is { WorkloadResources: not null } report)
            foreach (var line in report.WorkloadDetailLines()) yield return line;
        if (_lastBrainReport?.GpuResources is { } gpu)
            foreach (var line in gpu.DetailLines()) yield return line;
        if (_brainReserveReview is { } reserve)
        {
            yield return reserve.ObservedContextText;
            if (historicalChoice is null)
                foreach (var advice in reserve.Advice.Take(7)) yield return advice.Instruction;
        }
        if (_brainHardwareReview is { AcceptedCurrentContext: true } hardware &&
            (hardware.NextStep is not (BrainHardwareNextStep.CompareWithKnownPowerSource or BrainHardwareNextStep.ReviewAcPowerConfiguration) ||
             (_brainOverallReliability?.HasEarlierStabilityCue != true && _brainOverallReliability?.Coverage != BrainReliabilityCoverage.Invalid)))
            yield return hardware.Title + ". " + hardware.Instruction;
        if (_brainHardwareReview?.DriverSupport is { } driver)
        {
            yield return driver.Observation;
            yield return driver.Instruction;
        }
        if (_brainEvaluation is not { } review) yield break;
        yield return review.ConfigurationState switch
        {
            AdaptiveConfigurationState.QualifiedForReview => "Подтверждённые различия настроек можно лишь просмотреть и отдельно подтвердить.",
            AdaptiveConfigurationState.StabilityReviewRequired => "Сначала проверка стабильности; адаптивные исправления не предложены.",
            AdaptiveConfigurationState.RestartPending => "Ожидается перезагрузка; адаптивные исправления отложены.",
            AdaptiveConfigurationState.ThermalReviewRequired => "Нужна проверка температур и охлаждения; адаптивные исправления отложены.",
            _ => "Нет подтверждённых адаптивных настроек для просмотра; отдельный ручной анализ остаётся доступен.",
        };
        foreach (var candidate in review.ConfigurationCandidates)
            yield return candidate.Title + ". " + candidate.Explanation +
                (candidate.Mechanism == AdaptiveMechanism.DisplayRefresh
                    ? " Не входит в пакет Brain: перед изменением пока нельзя независимо перепроверить состав экранов, разрешение и глубину цвета. Доступен отдельный ручной анализ."
                    : "");
        foreach (var withheld in review.WithheldConfiguration) yield return "Не включено в адаптивный просмотр: " + withheld.Explanation;
        yield return review.TrialUnavailableText;
    }
}
