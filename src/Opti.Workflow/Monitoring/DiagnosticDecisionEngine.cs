using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;
using Opti.Workflow.Stutter;
using Opti.Workflow.Adaptive;

namespace Opti.Workflow.Monitoring;

/// <summary>Scope is an explicit current workflow choice, not a process identity or frame-capture receipt.</summary>
public enum DiagnosticDecisionScope
{
    Unknown, SystemMonitorAll, ImportedReport, SelectedTargetWithoutNativeEvidence, CurrentLocalConfigurationReview,
}
public enum DiagnosticDecisionStep
{
    ReviewStabilityFirst, ReviewRetainedReliability, RepeatProblemScene, CaptureSelectedTargetFrames,
    CheckMemoryAndCommit, CompareBrowserMemory, CheckCpuAndBackground, MeasureInterruptDurations,
    CheckActiveStorageIo, ReviewDisplayReset, ReviewApplicationStability, ReviewUnexpectedShutdown,
    MeasureNetworkLatencySeparately, ReviewVerifiedConfiguration, ReviewDnsClientEvents,
}
public enum DiagnosticStepPriority { StabilityFirst, CoverageFirst, NextMeasurement, Context, ConfigurationReview }
public enum DiagnosticEvidenceSource { WorkflowScope, PassiveMonitoring, RetainedWindowsEvents, StaticProcessMemory, ImportedClassifier, CurrentConfiguration, JointPollingReceipt }
public enum DiagnosticEvidenceStrength { Missing, ObservedCoveredWindow, RepeatedIndependentWindows, TemporalEventClue, ReportedOnly, ConfirmedSettingMismatch, ObservedStaticSnapshot, CoObservedWithinPolls }
public enum DiagnosticCoverageKind { None, MonitoringSlots, EnumeratedProcesses, RetainedSources }
public enum DiagnosticProcessMetric { PrivateResident, PrivateCommit, SharedInclusiveWorkingSet }
public enum DiagnosticDecisionReason
{
    MonitoringMissing, InvalidMonitoringLedger, ClockAlignmentUnverified, StaleMonitoring, CancelledOrIncomplete,
    InsufficientCounterCoverage, LowCpuMeanNotTargetActivity, NoNativeTargetFrames,
    ImportedReportOnly, ImportedGraphicsHypothesis, ImportedMemoryHypothesis, ImportedInterruptHypothesis, ImportedStorageHypothesis,
    HighMeanCpu, HighMeanMemoryUsed, NearCommitLimit, RecordedPagesInput, HighMeanInterruptCpuShare,
    ActiveDiskQueue, ActiveDiskLatency, DiskIdleOrUnverified, PassiveNetworkNotLatency,
    RetainedReliabilityMissingOrPartial, ContemporaneousStabilityEvent, RecentStabilityEvent, HistoricalReliabilityEvent,
    DisplayResetClue, ResourceExhaustionClue, ApplicationClue, ShutdownClue,
    CurrentBrowserMemorySubset, BrowserPrivateResidentUnavailable, StaleOrUnavailableProcessMemory,
    ExplicitDisplayRefreshMismatch, ExplicitGameModeMismatch, ExplicitWindowedSettingMismatch,
    MemoryReadJointCoverageMissing, MemoryReadContextInsufficient,
    PressurePageReadsTogether, PressureWithoutPageReads, PageReadsWithoutHighPressure,
    ElevatedReadWithPressureAndPageReads, ElevatedReadWithoutPressureOrPageReads, ElevatedReadWithOtherMemorySignals,
    SingleGameGpuPreferenceNotSet,
    RepeatedElevatedInterruptCpuShare, DnsClientEventClue, RepeatedElevatedCpuReadGroups,
    InterruptHighWithHighCpuPolls, InterruptHighWithLowCpuPolls,
}
public enum DiagnosticReviewFix { DisplayMaxHz, GameModeOn, WindowedOptimizations, SingleGameGpuPreference }

/// <summary>Only fixed labels and bounded source observations. Counts/coverage are not probabilities, causal scores or FPS.</summary>
public sealed record DiagnosticDecisionEvidence(DiagnosticDecisionReason Reason, DiagnosticEvidenceSource Source,
    DiagnosticEvidenceStrength Strength, DateTimeOffset? FromUtc = null, DateTimeOffset? ToUtc = null,
    DiagnosticCoverageKind CoverageKind = DiagnosticCoverageKind.None, int? Covered = null, int? Expected = null,
    MonitoringMetric? Metric = null, double? WindowAverage = null, double? WindowMaximum = null,
    ReliabilitySource? EventSource = null, int? EventId = null, int? RetainedRecordCount = null, ReliabilityQueryState? EventSourceCoverage = null,
    BrowserMemoryKind? Browser = null, DiagnosticProcessMetric? ProcessMetric = null, long? ProcessBytes = null,
    StuttometerReportedCategory? ImportedCategory = null, long? ImportedReportedCount = null,
    MemoryReadCoverageState? JointCoverageState = null, MemoryPagePattern? JointMemoryPattern = null, int? PatternSlots = null);

public sealed record DiagnosticRecommendation(DiagnosticDecisionStep Step, DiagnosticStepPriority Priority,
    IReadOnlyList<DiagnosticDecisionEvidence> Evidence)
{
    public string Title => Step == DiagnosticDecisionStep.ReviewVerifiedConfiguration &&
        Evidence.Any(e => e.Reason == DiagnosticDecisionReason.SingleGameGpuPreferenceNotSet)
        ? "Просмотрите доступные настройки" : DiagnosticRecommendationText.For(Step).Title;
    public string Instruction => DiagnosticRecommendationText.InstructionFor(Step, Evidence);
}

/// <summary>Fixed, actionable measurement instructions; no input text or claim that an unavailable recorder can run.</summary>
public static class DiagnosticRecommendationText
{
    public static string InstructionFor(DiagnosticDecisionStep step, IReadOnlyList<DiagnosticDecisionEvidence> evidence)
    {
        bool Has(DiagnosticDecisionReason reason) => evidence.Any(e => e.Reason == reason);
        if (step == DiagnosticDecisionStep.ReviewVerifiedConfiguration && Has(DiagnosticDecisionReason.SingleGameGpuPreferenceNotSet))
            return "Для одного обнаруженного файла игры можно отдельно проверить предпочтение GPU. Отсутствие явной настройки ещё нужно подтвердить чтением; это не диагноз и не измеренный эффект. Только выбранные вами настройки, проверка записи и доступный откат.";
        if (step == DiagnosticDecisionStep.MeasureInterruptDurations)
        {
            bool high = Has(DiagnosticDecisionReason.InterruptHighWithHighCpuPolls), low = Has(DiagnosticDecisionReason.InterruptHighWithLowCpuPolls);
            if (high && low) return "Повышенная доля DPC/ISR отмечена в совместных опросах как при высоком, так и при более низком CPU. Сначала сверяйте момент сбоя звука, ввода или сети с официальными сведениями о соответствующем драйвере, а нагрузку приложений проверяйте отдельно. Эти опросы не измеряют длительность прерывания или причину фриза. Не отключайте рабочие устройства.";
            if (high) return "Высокий CPU и повышенная доля DPC/ISR отмечены в одних опросах. Сначала проверьте время сбоя звука или ввода и официальный драйвер соответствующего устройства; затем проверьте нагрузку приложений отдельно. Нельзя считать прерывания доказанной причиной высокой загрузки или фриза. Не отключайте рабочие устройства.";
            if (low) return "Повышенная доля DPC/ISR отмечена и в опросах с CPU ниже порога высокой нагрузки. Сверьте время сбоя звука или ввода с официальными сведениями о соответствующем драйвере отдельно от проверки CPU. Не отключайте звук, сеть и рабочие устройства; виновный драйвер не установлен.";
        }
        if (step == DiagnosticDecisionStep.CheckCpuAndBackground && Has(DiagnosticDecisionReason.RepeatedElevatedCpuReadGroups))
            return "Высокие общесистемные показания CPU повторились, хотя среднее за окно ниже порога. В той же сцене с нужными приложениями проверьте CPU в диспетчере задач; если используете OBS, сверяйте пропуски кодирования отдельно от рендера. Только при подтверждённом программном кодировании сравните поддерживаемый аппаратный кодек в отдельной пробной записи, сохранив текущую. Эти опросы не устанавливают длительность нагрузки или виновника рывка.";
        if (step == DiagnosticDecisionStep.CheckMemoryAndCommit)
        {
            if (Has(DiagnosticDecisionReason.ElevatedReadWithPressureAndPageReads))
                return "В нескольких совместных опросах отмечены высокая занятость RAM/commit, чтение страниц и повышенная по критерию проверки задержка активного чтения. Повторите тот же проблемный участок: сверяйте «Доступно», «Выделено», страницы ввода и активное чтение. Эти счётчики не доказывают подкачку конкретного приложения или причину фриза.";
            if (Has(DiagnosticDecisionReason.PressurePageReadsTogether))
                return "Высокая занятость RAM/commit и чтение страниц отмечены в одних опросах. В той же сцене проверьте «Доступно» и «Выделено» и расходы памяти процессов. Чтение страниц может включать обычное чтение файлов; точная причина не установлена.";
            if (Has(DiagnosticDecisionReason.PressureWithoutPageReads))
                return "В части совместных опросов RAM/commit были выше порогов проверки, а чтение страниц не зарегистрировано. Проверьте запас памяти и обязательства процессов, не называя это доказанной подкачкой. Повторите сцену в тех же условиях.";
            if (Has(DiagnosticDecisionReason.PageReadsWithoutHighPressure))
                return "Чтение страниц отмечено и при RAM/commit ниже порогов проверки. В той же сцене сравните доступную память, commit и ввод страниц; это может быть чтение файловых страниц, а не исчерпание памяти.";
        }
        if (step == DiagnosticDecisionStep.CheckActiveStorageIo)
        {
            bool coupled = Has(DiagnosticDecisionReason.ElevatedReadWithPressureAndPageReads);
            bool separate = Has(DiagnosticDecisionReason.ElevatedReadWithoutPressureOrPageReads);
            if (coupled && separate)
                return "Задержка активного чтения отмечалась как вместе с высоким RAM/commit и вводом страниц, так и при значениях ниже порогов без ввода страниц. Повторите проблемный участок, проверьте активные операции и память отдельно. Ни одна связь не доказывает неисправность или виновный процесс.";
            if (separate)
                return "В нескольких опросах задержка активного чтения была повышена по критерию проверки при RAM/commit ниже порогов и без зарегистрированного ввода страниц. Проверяйте активный ввод-вывод отдельно от предположения о памяти; это не подтверждает неисправность диска и не исключает другие причины.";
            if (coupled)
                return "Задержка активного чтения отмечена в опросах с высокой занятостью RAM/commit и вводом страниц. Сверьте IOPS и измеренную задержку при повторении той же сцены; общесистемные счётчики не определяют конкретный диск, страницу или виновника.";
            if (Has(DiagnosticDecisionReason.ElevatedReadWithOtherMemorySignals))
                return "Задержка активного чтения отмечена в совместных опросах с разными признаками памяти. Сравните активные операции и память при повторении той же сцены, не считая эти признаки причиной рывка.";
        }
        if (step == DiagnosticDecisionStep.RepeatProblemScene &&
            (Has(DiagnosticDecisionReason.MemoryReadJointCoverageMissing) || Has(DiagnosticDecisionReason.MemoryReadContextInsufficient)))
            return "Повторите тот же проблемный участок и длительность без изменения настроек. Отдельные средние RAM/commit и I/O не показывают, совпадали ли показания; нужны совместные опросы. Сопоставимость нагрузки и эффект изменений пока не подтверждены.";
        return For(step).Instruction;
    }

    public static (string Title, string Instruction) For(DiagnosticDecisionStep step) => step switch
    {
        DiagnosticDecisionStep.ReviewStabilityFirst => ("Сначала проверьте стабильность",
            "Во время окна есть записи Windows об оборудовании или накопителе. Сохраните работу, проверьте состояние оборудования и резервные копии штатными средствами. Отложите настройки скорости до проверки. Совпадение по времени не устанавливает причину."),
        DiagnosticDecisionStep.ReviewRetainedReliability => ("Сверьте события Windows",
            "Проверьте доступные записи и время проблемы. Неполный журнал не подтверждает отсутствие сбоев; более ранние записи не доказывают причину текущего рывка."),
        DiagnosticDecisionStep.RepeatProblemScene => ("Повторите наблюдение в проблемной сцене",
            "Выберите тот же сценарий, фоновые программы и длительность; дождитесь полного наблюдения. Средние значения по системе не доказывают активность выбранной игры."),
        DiagnosticDecisionStep.CaptureSelectedTargetFrames => ("Нужна запись кадров выбранной цели",
            "Выберите именно игру или приложение и повторите проблемную сцену. Подтверждённый захват кадров выбранной цели пока недоступен: FPS и время кадра не измерены. Используйте этот шаг только после проверки источника."),
        DiagnosticDecisionStep.CheckMemoryAndCommit => ("Проверьте запас памяти",
            "В той же сцене сравните «Доступно» и «Выделено» в Диспетчере задач, а также страницы ввода в память. Это разные счётчики; они не устанавливают причину подкачки или рывков."),
        DiagnosticDecisionStep.CompareBrowserMemory => ("Сравните память браузера",
            "Повторите одинаковые вкладки, время и фон. Для Chrome откройте Shift+Esc и отсортируйте по памяти; экономию памяти проверяйте вручную. Сравните частную ОЗУ, private commit и системный запас отдельно, не сумму общих рабочих наборов."),
        DiagnosticDecisionStep.CheckCpuAndBackground => ("Проверьте нагрузку процессора",
            "Во время той же сцены посмотрите загрузку нужного приложения и фона. Сравните тот же участок с рабочими приложениями; по своему выбору проверьте штатную паузу необязательной работы, если она доступна. Средняя загрузка не доказывает узкое место игры."),
        DiagnosticDecisionStep.MeasureInterruptDurations => ("Уточните DPC/ISR",
            "Нужны подтверждённые длительности прерываний и источник в том же временном окне. Процент CPU, занятый прерываниями, не является задержкой и не называет виновный драйвер."),
        DiagnosticDecisionStep.CheckActiveStorageIo => ("Проверьте активный ввод-вывод",
            "Повторите проблемный участок при реальных операциях чтения/записи; сравните IOPS, очередь и задержку операций. Нулевой ввод-вывод не означает нулевую задержку или исправность диска."),
        DiagnosticDecisionStep.ReviewDisplayReset => ("Проверьте графический сбой",
            "Сверьте время сброса дисплея с проблемой; проверьте официальные сведения о драйвере и повторите сцену с подтверждённой записью цели. Запись Windows сама не определяет виновника."),
        DiagnosticDecisionStep.ReviewApplicationStability => ("Уточните сбой приложения",
            "Сверьте время зависания, завершения и воспроизведения проблемы. Отчёт Windows не устанавливает причину; не применяйте настройки по названиям событий."),
        DiagnosticDecisionStep.ReviewUnexpectedShutdown => ("Разберите неожиданное завершение",
            "Сверьте обстоятельства выключения или перезапуска, питание и доступные журналы. Не считайте запись Kernel-Power доказательством конкретной неисправности."),
        DiagnosticDecisionStep.MeasureNetworkLatencySeparately => ("Если проблема с сетью — измерьте задержку отдельно",
            "Пассивная скорость передачи не равна пингу. Только по явному выбору тестовой цели проверьте задержку и потери; не подставляйте внешнюю цель автоматически."),
        DiagnosticDecisionStep.ReviewDnsClientEvents => ("Проверьте события DNS клиента",
            "Сверьте время повторных записей DNS Client 1014 с проблемой подключения. Проверьте текущий адаптер и согласованные настройки DNS; событие не измеряет пинг игры. Не меняйте DNS, VPN или прокси ради исчезновения записи."),
        DiagnosticDecisionStep.ReviewVerifiedConfiguration => ("Просмотрите подтверждённое отличие настроек",
            "Это кандидаты для просмотра текущих значений, не разрешение на изменение. Нужны отдельно выбранные действия, исходный сопоставимый замер, актуальная проверка значения, подтверждение и проверяемый откат."),
        _ => ("Повторите диагностику", "Нет подтверждённого следующего действия."),
    };
}
public sealed record DiagnosticReviewCandidate(DiagnosticReviewFix Fix, DiagnosticDecisionEvidence Evidence)
{
    public string FixId => Fix switch
    {
        DiagnosticReviewFix.DisplayMaxHz => FixIds.DisplayMaxHz,
        DiagnosticReviewFix.GameModeOn => FixIds.GameModeOn,
        DiagnosticReviewFix.WindowedOptimizations => FixIds.WindowedOptimizations,
        DiagnosticReviewFix.SingleGameGpuPreference => FixIds.GpuPrefDgpu,
        _ => "",
    };
}

/// <summary>Existing local analysis and plan are both rechecked against the same current profile, not an imported finding.</summary>
public sealed record DiagnosticConfigurationReview(AnalysisResult ActualAnalysis, StrategyPlan ExistingPlan, DateTimeOffset ReviewedAtUtc,
    bool BrainReviewOnly = false);

public sealed record DiagnosticDecisionInput(MonitoringResult? Observation, ReliabilityResult? Reliability,
    SystemProfile? CurrentProfile, DateTimeOffset EvaluatedAtUtc, DiagnosticDecisionScope Scope = DiagnosticDecisionScope.Unknown,
    DiagnosticConfigurationReview? Configuration = null, IReadOnlyList<MonitoringResult>? IndependentPriorWindows = null,
    StuttometerImportSummary? ImportedSummary = null);

/// <summary>This engine ranks read-only next steps. ReviewCandidates are NOT permission or an executable change plan.</summary>
public sealed record DiagnosticDecisionResult(bool StabilityStop, IReadOnlyList<DiagnosticRecommendation> NextSteps,
    IReadOnlyList<DiagnosticReviewCandidate> ReviewCandidates)
{
    // This producer has system-wide summaries, no independently verified native frame stream.
    public bool HasNativeFrameEvidence => false;
    public bool CanApplyAutomatically => false;
}

/// <summary>Conservative, pure triage from supplied evidence only. Never collects, calls an action, or assigns a cause.</summary>
public static class DiagnosticDecisionEngine
{
    // Explicit triage/coverage policy; not universal hardware limits, calibrated confidence or performance estimates.
    private const int MinimumValidSlots = 12;
    private const double MinimumCoveragePercent = 80;
    private const int MaximumPriorWindows = 3;
    private const double MaxObservedNumber = 1e15;
    private static readonly TimeSpan CurrentWindowAge = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CurrentProfileAge = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(5);
    private static readonly ReliabilitySource[] StabilitySources =
        [ReliabilitySource.Hardware, ReliabilitySource.Disk, ReliabilitySource.StorageController, ReliabilitySource.FileSystem];

    private sealed record Window(MonitoringResult Result, bool Ledger, bool Clock, bool Complete, bool Fresh,
        bool AllRowsValid, IReadOnlyDictionary<MonitoringMetric, MonitoringMetricSummary> Rows)
    {
        internal bool CanObserve => Ledger && Clock && Complete && Fresh;
        internal MonitoringMetricSummary? CoveredMetric(MonitoringMetric metric) =>
            CanObserve && Rows.TryGetValue(metric, out var row) && row.ValidSamples >= MinimumValidSlots &&
            row.CoveragePercent >= MinimumCoveragePercent ? row : null;
    }

    private sealed record ReliabilityView(bool Aligned, IReadOnlyDictionary<ReliabilitySource, ReliabilitySourceSummary> Sources)
    {
        internal bool StabilitySourcesComplete => Aligned && StabilitySources.All(s =>
            Sources.TryGetValue(s, out var row) && row.State == ReliabilityQueryState.CompleteRetained);
        internal bool AllSourcesComplete => Aligned && Enum.GetValues<ReliabilitySource>().All(s =>
            Sources.TryGetValue(s, out var row) && row.State == ReliabilityQueryState.CompleteRetained);
    }

    /// <summary>Validated individual counter and retained-event rows for the local details view.
    /// A valid row is not a continuous window or a causal diagnosis.</summary>
    public static (bool LedgerValid, bool ClockAligned, IReadOnlyList<MonitoringMetricSummary> Metrics,
        IReadOnlyList<ReliabilitySourceSummary> Sources) ValidatedDetails(MonitoringResult observation,
        ReliabilityResult? reliability, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(observation);
        var window = ValidateWindow(observation, now, prior: false)!;
        var events = ValidateReliability(reliability, window, now);
        return (window.Ledger, window.Clock && observation.EndedUtc <= now,
            Array.AsReadOnly(window.Rows.Values.OrderBy(r => r.Metric).ToArray()),
            Array.AsReadOnly(events.Sources.Values.OrderBy(r => r.Source).ToArray()));
    }

    public static DiagnosticDecisionResult Evaluate(DiagnosticDecisionInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return Evaluate(input, input.Observation);
    }

    // The local report supplies its exact original result when evaluating a bounded copy.
    // No original source is recovered from a clone or imported report.
    internal static DiagnosticDecisionResult Evaluate(DiagnosticDecisionInput input, MonitoringResult? exactInterruptSource)
    {
        ArgumentNullException.ThrowIfNull(input);
        var steps = new List<DiagnosticRecommendation>();
        void Add(DiagnosticDecisionStep step, DiagnosticStepPriority priority, params DiagnosticDecisionEvidence[] evidence)
        {
            if (evidence.Length == 0) return;
            int at = steps.FindIndex(s => s.Step == step);
            if (at < 0) steps.Add(new(step, priority, Array.AsReadOnly(evidence)));
            else
            {
                var old = steps[at];
                // Bounded fixed inputs, immutable projections; never attach a raw input object.
                steps[at] = new(step, (DiagnosticStepPriority)Math.Min((int)priority, (int)old.Priority),
                    Array.AsReadOnly(old.Evidence.Concat(evidence).Distinct().ToArray()));
            }
        }

        DateTimeOffset now = input.EvaluatedAtUtc.ToUniversalTime();
        var window = ValidateWindow(input.Observation, now, prior: false);
        var reliability = ValidateReliability(input.Reliability, window, now);
        bool stableStop = false, recentStability = false;

        // A positive retained record may be useful even if that source read only a portion of the log.
        // Zero counts and missing rows never clear stability, and periods are not added.
        if (reliability.Aligned && input.Reliability is { } reportedReliability)
        {
            foreach (var row in reliability.Sources.Values.OrderBy(r => r.Source))
            foreach (var e in row.Events.OrderBy(e => e.EventId))
            {
                // DNS metadata is not an application crash or stability fault. Two or more
                // retained records in the exact current window justify only a contextual clue.
                // A failed/expired read, a single or earlier record remains in the details only.
                if (row.Source == ReliabilitySource.DnsClient)
                {
                    if (window is { CanObserve: true } && e.EventId == 1014 && e.CountDuring >= 2 &&
                        row.State is ReliabilityQueryState.CompleteRetained or ReliabilityQueryState.PartialLimit)
                        Add(DiagnosticDecisionStep.ReviewDnsClientEvents, DiagnosticStepPriority.Context,
                            Event(DiagnosticDecisionReason.DnsClientEventClue, row, e, reportedReliability, during: true));
                    continue;
                }
                if (e.CountDuring > 0)
                {
                    bool critical = StabilitySources.Contains(row.Source);
                    if (critical)
                    {
                        stableStop = true;
                        Add(DiagnosticDecisionStep.ReviewStabilityFirst, DiagnosticStepPriority.StabilityFirst,
                            Event(DiagnosticDecisionReason.ContemporaneousStabilityEvent, row, e, reportedReliability, during: true));
                    }
                    else
                    {
                        var (step, reason) = row.Source switch
                        {
                            ReliabilitySource.Display => (DiagnosticDecisionStep.ReviewDisplayReset, DiagnosticDecisionReason.DisplayResetClue),
                            ReliabilitySource.ResourceExhaustion => (DiagnosticDecisionStep.CheckMemoryAndCommit, DiagnosticDecisionReason.ResourceExhaustionClue),
                            ReliabilitySource.KernelPower or ReliabilitySource.UnexpectedShutdown =>
                                (DiagnosticDecisionStep.ReviewUnexpectedShutdown, DiagnosticDecisionReason.ShutdownClue),
                            _ => (DiagnosticDecisionStep.ReviewApplicationStability, DiagnosticDecisionReason.ApplicationClue),
                        };
                        Add(step, DiagnosticStepPriority.NextMeasurement, Event(reason, row, e, reportedReliability, during: true));
                    }
                }
                else if (e.Count24h > 0 && StabilitySources.Contains(row.Source))
                {
                    recentStability = true;
                    Add(DiagnosticDecisionStep.ReviewRetainedReliability, DiagnosticStepPriority.StabilityFirst,
                        Event(DiagnosticDecisionReason.RecentStabilityEvent, row, e, reportedReliability, during: false));
                }
                else if (e.Count7d > 0)
                    Add(DiagnosticDecisionStep.ReviewRetainedReliability, DiagnosticStepPriority.Context,
                        Event(DiagnosticDecisionReason.HistoricalReliabilityEvent, row, e, reportedReliability, during: false));
            }
        }
        if (!reliability.AllSourcesComplete)
            Add(DiagnosticDecisionStep.ReviewRetainedReliability, reliability.StabilitySourcesComplete ? DiagnosticStepPriority.Context : DiagnosticStepPriority.CoverageFirst,
                new DiagnosticDecisionEvidence(DiagnosticDecisionReason.RetainedReliabilityMissingOrPartial, DiagnosticEvidenceSource.RetainedWindowsEvents,
                    DiagnosticEvidenceStrength.Missing, window?.Clock == true ? window.Result.StartedUtc : null,
                    window?.Clock == true ? window.Result.EndedUtc : null, DiagnosticCoverageKind.RetainedSources, reliability.Sources.Values.Count(r => r.State == ReliabilityQueryState.CompleteRetained),
                    Enum.GetValues<ReliabilitySource>().Length));

        Add(DiagnosticDecisionStep.CaptureSelectedTargetFrames,
            input.Scope is DiagnosticDecisionScope.ImportedReport or DiagnosticDecisionScope.SelectedTargetWithoutNativeEvidence
                ? DiagnosticStepPriority.CoverageFirst : DiagnosticStepPriority.Context,
            new DiagnosticDecisionEvidence(DiagnosticDecisionReason.NoNativeTargetFrames, DiagnosticEvidenceSource.WorkflowScope, DiagnosticEvidenceStrength.Missing));

        if (window is null)
            Add(DiagnosticDecisionStep.RepeatProblemScene, DiagnosticStepPriority.CoverageFirst, Missing(DiagnosticDecisionReason.MonitoringMissing));
        else if (!window.Ledger)
            Add(DiagnosticDecisionStep.RepeatProblemScene, DiagnosticStepPriority.CoverageFirst, Missing(DiagnosticDecisionReason.InvalidMonitoringLedger));
        else if (!window.Clock)
            Add(DiagnosticDecisionStep.RepeatProblemScene, DiagnosticStepPriority.CoverageFirst, Missing(DiagnosticDecisionReason.ClockAlignmentUnverified));
        else if (!window.Fresh)
            Add(DiagnosticDecisionStep.RepeatProblemScene, DiagnosticStepPriority.CoverageFirst, Missing(DiagnosticDecisionReason.StaleMonitoring));
        else if (!window.Complete)
            Add(DiagnosticDecisionStep.RepeatProblemScene, DiagnosticStepPriority.CoverageFirst,
                Missing(DiagnosticDecisionReason.CancelledOrIncomplete, window));
        else
        {
            var prior = PriorWindows(input.IndependentPriorWindows, window, now);
            void Observe(MonitoringMetric metric, DiagnosticDecisionReason reason, DiagnosticDecisionStep step,
                Func<MonitoringMetricSummary, bool> condition, Func<Window, bool>? guard = null)
            {
                if (window.CoveredMetric(metric) is not { } current || !condition(current) || guard is not null && !guard(window)) return;
                var earlier = prior.FirstOrDefault(p => p.CoveredMetric(metric) is { } row && condition(row) && (guard is null || guard(p)));
                var strength = earlier is null ? DiagnosticEvidenceStrength.ObservedCoveredWindow : DiagnosticEvidenceStrength.RepeatedIndependentWindows;
                var evidence = new List<DiagnosticDecisionEvidence> { MetricEvidence(reason, window, current, strength) };
                if (earlier is not null) evidence.Add(MetricEvidence(reason, earlier, earlier.CoveredMetric(metric)!, strength));
                Add(step, DiagnosticStepPriority.NextMeasurement, evidence.ToArray());
            }
            Observe(MonitoringMetric.CpuPercent, DiagnosticDecisionReason.HighMeanCpu, DiagnosticDecisionStep.CheckCpuAndBackground, m => m.Average >= 85);
            Observe(MonitoringMetric.MemoryUsedPercent, DiagnosticDecisionReason.HighMeanMemoryUsed, DiagnosticDecisionStep.CheckMemoryAndCommit, m => m.Average >= MemoryReadEvidence.PhysicalUsedReviewPercent);
            Observe(MonitoringMetric.CommitUsedPercent, DiagnosticDecisionReason.NearCommitLimit, DiagnosticDecisionStep.CheckMemoryAndCommit, m => m.Average >= MemoryReadEvidence.CommitUsedReviewPercent);
            bool Pressure(Window w) => w.CoveredMetric(MonitoringMetric.MemoryUsedPercent)?.Average >= MemoryReadEvidence.PhysicalUsedReviewPercent ||
                w.CoveredMetric(MonitoringMetric.CommitUsedPercent)?.Average >= MemoryReadEvidence.CommitUsedReviewPercent;
            Observe(MonitoringMetric.MemoryPagesInputPerSecond, DiagnosticDecisionReason.RecordedPagesInput, DiagnosticDecisionStep.CheckMemoryAndCommit,
                m => m.Average > 0, Pressure);
            // These counters report CPU share, not latency or per-driver ISR/DPC duration.
            Observe(MonitoringMetric.DpcPercent, DiagnosticDecisionReason.HighMeanInterruptCpuShare, DiagnosticDecisionStep.MeasureInterruptDurations, m => m.Average >= 10);
            Observe(MonitoringMetric.InterruptPercent, DiagnosticDecisionReason.HighMeanInterruptCpuShare, DiagnosticDecisionStep.MeasureInterruptDurations, m => m.Average >= 10);
            // Repeated elevated accepted reads can be obscured by the window mean.
            // Reuse the exact local sidecar; CPU, DPC and ISR counters are never summed.
            if (exactInterruptSource is { } source && InterruptTimeEvidence.SameWindow(source, window.Result) &&
                input.Scope != DiagnosticDecisionScope.ImportedReport && input.ImportedSummary is null)
                foreach (var signal in InterruptTimeEvidence.AssessDecisionSignals(source, now))
                {
                    bool cpu = signal.Metric == MonitoringMetric.CpuPercent;
                    if (window.CoveredMetric(signal.Metric) is { } covered &&
                        InterruptTimeEvidence.MatchesBoundedMetric(source, covered) && covered.Average <
                        (cpu ? InterruptTimeEvidence.CpuReviewPercent : InterruptTimeEvidence.ReviewPercent))
                        Add(cpu ? DiagnosticDecisionStep.CheckCpuAndBackground : DiagnosticDecisionStep.MeasureInterruptDurations,
                            DiagnosticStepPriority.NextMeasurement,
                            new DiagnosticDecisionEvidence(cpu ? DiagnosticDecisionReason.RepeatedElevatedCpuReadGroups : DiagnosticDecisionReason.RepeatedElevatedInterruptCpuShare,
                                DiagnosticEvidenceSource.PassiveMonitoring, DiagnosticEvidenceStrength.ObservedCoveredWindow,
                                window.Result.StartedUtc, window.Result.EndedUtc, DiagnosticCoverageKind.MonitoringSlots,
                                signal.CoveredSamples, signal.PlannedSamples, signal.Metric,
                                WindowMaximum: signal.MaximumPercent, PatternSlots: signal.ElevatedSamples));
                }

            // Both independent existing decisions must already qualify this exact window.
            // Joint poll evidence refines the order of checks, never creates CPU or interrupt
            // pressure from unqualified means, and never suppresses a valid CPU review.
            if (exactInterruptSource is { } jointSource && InterruptTimeEvidence.SameWindow(jointSource, window.Result) &&
                input.Scope != DiagnosticDecisionScope.ImportedReport && input.ImportedSummary is null &&
                steps.Any(s => s.Step == DiagnosticDecisionStep.CheckCpuAndBackground) &&
                steps.FirstOrDefault(s => s.Step == DiagnosticDecisionStep.MeasureInterruptDurations) is { } irqStep &&
                window.CoveredMetric(MonitoringMetric.CpuPercent) is { } cpuCovered &&
                InterruptTimeEvidence.MatchesBoundedMetric(jointSource, cpuCovered))
            {
                foreach (var metric in new[] { MonitoringMetric.DpcPercent, MonitoringMetric.InterruptPercent })
                {
                    if (!irqStep.Evidence.Any(e => e.Metric == metric &&
                        e.FromUtc == window.Result.StartedUtc && e.ToUtc == window.Result.EndedUtc &&
                        e.Reason is DiagnosticDecisionReason.HighMeanInterruptCpuShare or DiagnosticDecisionReason.RepeatedElevatedInterruptCpuShare) ||
                        window.CoveredMetric(metric) is not { } covered || !InterruptTimeEvidence.MatchesBoundedMetric(jointSource, covered) ||
                        InterruptTimeEvidence.AssessJoint(jointSource, metric, now) is not { } jointPolls) continue;
                    void AddJoint(DiagnosticDecisionReason reason, int count, double maximum)
                    {
                        if (count < 3) return;
                        Add(DiagnosticDecisionStep.MeasureInterruptDurations, DiagnosticStepPriority.NextMeasurement,
                            new DiagnosticDecisionEvidence(reason, DiagnosticEvidenceSource.JointPollingReceipt,
                                DiagnosticEvidenceStrength.CoObservedWithinPolls, window.Result.StartedUtc, window.Result.EndedUtc,
                                DiagnosticCoverageKind.MonitoringSlots, jointPolls.CoveredSamples, jointPolls.PlannedSamples, metric,
                                WindowMaximum: maximum, PatternSlots: count));
                    }
                    AddJoint(DiagnosticDecisionReason.InterruptHighWithHighCpuPolls, jointPolls.HighCpuSamples, jointPolls.HighCpuInterruptMaximum);
                    AddJoint(DiagnosticDecisionReason.InterruptHighWithLowCpuPolls, jointPolls.LowCpuSamples, jointPolls.LowCpuInterruptMaximum);
                }
            }

            bool ActiveRead(Window w) => w.CoveredMetric(MonitoringMetric.DiskReadOperationsPerSecond)?.Average > 0;
            bool ActiveWrite(Window w) => w.CoveredMetric(MonitoringMetric.DiskWriteOperationsPerSecond)?.Average > 0;
            Observe(MonitoringMetric.DiskQueueLength, DiagnosticDecisionReason.ActiveDiskQueue, DiagnosticDecisionStep.CheckActiveStorageIo,
                m => m.Average >= 3, w => ActiveRead(w) || ActiveWrite(w));
            // 20 ms is a provisional review threshold for a measured active I/O window, not a failing-disk threshold.
            Observe(MonitoringMetric.DiskAverageReadLatencyMilliseconds, DiagnosticDecisionReason.ActiveDiskLatency, DiagnosticDecisionStep.CheckActiveStorageIo,
                m => m.Average >= MemoryReadEvidence.ReadLatencyReviewMilliseconds, ActiveRead);
            Observe(MonitoringMetric.DiskAverageWriteLatencyMilliseconds, DiagnosticDecisionReason.ActiveDiskLatency, DiagnosticDecisionStep.CheckActiveStorageIo,
                m => m.Average >= MemoryReadEvidence.ReadLatencyReviewMilliseconds, ActiveWrite);
            if (!ActiveRead(window) && !ActiveWrite(window))
                Add(DiagnosticDecisionStep.RepeatProblemScene, DiagnosticStepPriority.Context, Missing(DiagnosticDecisionReason.DiskIdleOrUnverified, window));

            // Unlike independent mean values, these source receipts were accumulated only
            // from accepted polls with the exact required counters present in that poll.
            var joint = MemoryReadEvidence.Assess(window.Result, now);
            var priorJoint = prior.Select(p => (Window: p, Assessment: MemoryReadEvidence.Assess(p.Result, now))).ToArray();
            void Joint(DiagnosticDecisionReason reason, DiagnosticDecisionStep step, bool requiresRead,
                MemoryPagePattern pattern, Func<MemoryReadSlotRow, int> count)
            {
                bool Qualified(MemoryReadAssessment a) => requiresRead ? a.HasReadCoverage : a.HasMemoryCoverage;
                int Count(MemoryReadAssessment a) => a.Rows?.FirstOrDefault(r => r.Pattern == pattern) is { } row ? count(row) : 0;
                if (!Qualified(joint) || Count(joint) < MemoryReadEvidence.MinimumPatternSlots) return;
                var earlier = priorJoint.FirstOrDefault(p => Qualified(p.Assessment) && Count(p.Assessment) >= MemoryReadEvidence.MinimumPatternSlots);
                var strength = earlier.Assessment is null ? DiagnosticEvidenceStrength.CoObservedWithinPolls : DiagnosticEvidenceStrength.RepeatedIndependentWindows;
                DiagnosticDecisionEvidence Evidence(Window w, MemoryReadAssessment a) =>
                    new(reason, DiagnosticEvidenceSource.JointPollingReceipt, strength, w.Result.StartedUtc, w.Result.EndedUtc,
                        DiagnosticCoverageKind.MonitoringSlots, requiresRead ? a.ReadContextCoveredSlots : a.MemoryPageCoveredSlots,
                        a.PlannedSlots, JointCoverageState: a.State, JointMemoryPattern: pattern, PatternSlots: Count(a));
                var current = Evidence(window, joint);
                if (earlier.Assessment is { } previous)
                    Add(step, DiagnosticStepPriority.NextMeasurement, current, Evidence(earlier.Window, previous));
                else Add(step, DiagnosticStepPriority.NextMeasurement, current);
            }
            Joint(DiagnosticDecisionReason.PressurePageReadsTogether, DiagnosticDecisionStep.CheckMemoryAndCommit,
                false, MemoryPagePattern.PressureAndInput, r => r.Slots);
            Joint(DiagnosticDecisionReason.PressureWithoutPageReads, DiagnosticDecisionStep.CheckMemoryAndCommit,
                false, MemoryPagePattern.PressureWithoutInput, r => r.Slots);
            Joint(DiagnosticDecisionReason.PageReadsWithoutHighPressure, DiagnosticDecisionStep.CheckMemoryAndCommit,
                false, MemoryPagePattern.InputWithoutPressure, r => r.Slots);
            Joint(DiagnosticDecisionReason.ElevatedReadWithPressureAndPageReads, DiagnosticDecisionStep.CheckMemoryAndCommit,
                true, MemoryPagePattern.PressureAndInput, r => r.ActiveReadElevatedSlots);
            Joint(DiagnosticDecisionReason.ElevatedReadWithPressureAndPageReads, DiagnosticDecisionStep.CheckActiveStorageIo,
                true, MemoryPagePattern.PressureAndInput, r => r.ActiveReadElevatedSlots);
            Joint(DiagnosticDecisionReason.ElevatedReadWithoutPressureOrPageReads, DiagnosticDecisionStep.CheckActiveStorageIo,
                true, MemoryPagePattern.NeitherAboveReviewThreshold, r => r.ActiveReadElevatedSlots);
            Joint(DiagnosticDecisionReason.ElevatedReadWithOtherMemorySignals, DiagnosticDecisionStep.CheckActiveStorageIo,
                true, MemoryPagePattern.PressureWithoutInput, r => r.ActiveReadElevatedSlots);
            Joint(DiagnosticDecisionReason.ElevatedReadWithOtherMemorySignals, DiagnosticDecisionStep.CheckActiveStorageIo,
                true, MemoryPagePattern.InputWithoutPressure, r => r.ActiveReadElevatedSlots);
            bool memoryOrReadClue = Pressure(window) || window.CoveredMetric(MonitoringMetric.MemoryPagesInputPerSecond)?.Average > 0 ||
                window.CoveredMetric(MonitoringMetric.DiskAverageReadLatencyMilliseconds)?.Average >= MemoryReadEvidence.ReadLatencyReviewMilliseconds ||
                joint.Rows?.Any(r => r.Pattern != MemoryPagePattern.NeitherAboveReviewThreshold && r.Slots > 0 || r.ActiveReadElevatedSlots > 0) == true;
            if (memoryOrReadClue && !joint.HasMemoryCoverage)
                Add(DiagnosticDecisionStep.RepeatProblemScene, DiagnosticStepPriority.Context,
                    new DiagnosticDecisionEvidence(DiagnosticDecisionReason.MemoryReadJointCoverageMissing, DiagnosticEvidenceSource.JointPollingReceipt,
                        DiagnosticEvidenceStrength.Missing, window.Result.StartedUtc, window.Result.EndedUtc, DiagnosticCoverageKind.MonitoringSlots,
                        joint.MemoryPageCoveredSlots, window.Result.ExpectedSamples, JointCoverageState: joint.State));
            else if (memoryOrReadClue && !joint.HasReadCoverage)
                Add(DiagnosticDecisionStep.RepeatProblemScene, DiagnosticStepPriority.Context,
                    new DiagnosticDecisionEvidence(DiagnosticDecisionReason.MemoryReadContextInsufficient, DiagnosticEvidenceSource.JointPollingReceipt,
                        DiagnosticEvidenceStrength.Missing, window.Result.StartedUtc, window.Result.EndedUtc, DiagnosticCoverageKind.MonitoringSlots,
                        joint.ReadContextCoveredSlots, window.Result.ExpectedSamples, JointCoverageState: joint.State));


            foreach (var metric in new[] { MonitoringMetric.NetworkReceivedBytesPerSecond, MonitoringMetric.NetworkSentBytesPerSecond })
                if (window.CoveredMetric(metric) is { Average: > 0 } activity)
                    Add(DiagnosticDecisionStep.MeasureNetworkLatencySeparately, DiagnosticStepPriority.Context,
                        MetricEvidence(DiagnosticDecisionReason.PassiveNetworkNotLatency, window, activity, DiagnosticEvidenceStrength.ObservedCoveredWindow));

            if (!window.AllRowsValid || new[] { MonitoringMetric.CpuPercent, MonitoringMetric.MemoryUsedPercent, MonitoringMetric.CommitUsedPercent }
                .Any(metric => window.CoveredMetric(metric) is null))
                Add(DiagnosticDecisionStep.RepeatProblemScene, DiagnosticStepPriority.CoverageFirst,
                    Missing(DiagnosticDecisionReason.InsufficientCounterCoverage, window));
            // Low system activity never establishes that the selected game was running or that the problem is absent.
            if (window.CoveredMetric(MonitoringMetric.CpuPercent) is { Average: < 20 } lowCpu && !Pressure(window))
                Add(DiagnosticDecisionStep.RepeatProblemScene, DiagnosticStepPriority.CoverageFirst,
                    MetricEvidence(DiagnosticDecisionReason.LowCpuMeanNotTargetActivity, window, lowCpu, DiagnosticEvidenceStrength.ObservedCoveredWindow));
        }

        if (input.Scope == DiagnosticDecisionScope.ImportedReport || input.ImportedSummary is not null)
        {
            Add(DiagnosticDecisionStep.CaptureSelectedTargetFrames, DiagnosticStepPriority.CoverageFirst,
                new DiagnosticDecisionEvidence(DiagnosticDecisionReason.ImportedReportOnly, DiagnosticEvidenceSource.ImportedClassifier, DiagnosticEvidenceStrength.ReportedOnly));
            // Retain only fixed producer category/count pairs. Reported classifications select measurements, never fixes.
            if (input.ImportedSummary is { DetailCount: >= 0 and <= StuttometerSessionImport.MaximumReports } imported &&
                imported.ReportedBenchmark?.Hypotheses is { Status: StuttometerReportedCountsStatus.Reported, Rows: { } rows, OmittedUnknownRows: int omitted } &&
                omitted >= 0 && rows.Count <= StuttometerSessionImport.MaximumClassificationRows &&
                omitted <= StuttometerSessionImport.MaximumClassificationRows - rows.Count &&
                rows.All(r => r is not null && Enum.IsDefined(r.Category) && r.Category <= StuttometerReportedCategory.OtherHypothesis &&
                    r.Count is >= 0 and <= StuttometerSessionImport.MaximumEvidenceCount) &&
                rows.Select(r => r.Category).Distinct().Count() == rows.Count &&
                (imported.SummaryCount is null || imported.SummaryCount is >= 0 and <= StuttometerSessionImport.MaximumEvidenceCount &&
                    rows.Sum(r => r.Count) <= imported.SummaryCount))
            {
                foreach (var row in rows.Where(r => r.Count > 0).OrderByDescending(r => r.Count).ThenBy(r => r.Category))
                {
                    var route = ImportRoute(row.Category);
                    if (route is { } selected)
                        Add(selected.Step, DiagnosticStepPriority.Context, new DiagnosticDecisionEvidence(selected.Reason,
                            DiagnosticEvidenceSource.ImportedClassifier, DiagnosticEvidenceStrength.ReportedOnly,
                            ImportedCategory: row.Category, ImportedReportedCount: row.Count));
                }
            }
        }

        // Process-memory evidence is a later static snapshot, not aligned with frame/monitoring slots or a browser cause.
        if (input.CurrentProfile?.Memory?.ProcessMemory is { } memory)
        {
            if (FreshMemory(memory, now, window))
            {
                bool coObservedPressure = steps.SelectMany(s => s.Evidence).Any(e =>
                    e.Source == DiagnosticEvidenceSource.JointPollingReceipt &&
                    e.Reason is DiagnosticDecisionReason.PressurePageReadsTogether or DiagnosticDecisionReason.PressureWithoutPageReads);
                foreach (var group in memory.Browsers.Where(g => g.StableProcesses > 0))
                {
                    var browserPriority = coObservedPressure && (group.PrivateResident.SumBytes > 0 || group.PrivateCommit.SumBytes > 0)
                        ? DiagnosticStepPriority.NextMeasurement : DiagnosticStepPriority.Context;
                    void BrowserMetric(ProcessMemoryMetric metric, DiagnosticProcessMetric kind, DiagnosticDecisionReason reason)
                    {
                        if (metric.SumBytes is null && kind != DiagnosticProcessMetric.PrivateResident) return;
                        Add(DiagnosticDecisionStep.CompareBrowserMemory, browserPriority, new DiagnosticDecisionEvidence(reason,
                            DiagnosticEvidenceSource.StaticProcessMemory, metric.SumBytes.HasValue ? DiagnosticEvidenceStrength.ObservedStaticSnapshot : DiagnosticEvidenceStrength.Missing,
                            memory.CapturedAt, memory.CapturedAt.AddMilliseconds(memory.ElapsedMilliseconds), DiagnosticCoverageKind.EnumeratedProcesses,
                            metric.CoveredProcesses, group.EnumeratedProcesses, Browser: group.Kind, ProcessMetric: kind, ProcessBytes: metric.SumBytes));
                    }
                    BrowserMetric(group.PrivateResident, DiagnosticProcessMetric.PrivateResident, group.PrivateResident.SumBytes.HasValue
                        ? DiagnosticDecisionReason.CurrentBrowserMemorySubset : DiagnosticDecisionReason.BrowserPrivateResidentUnavailable);
                    BrowserMetric(group.PrivateCommit, DiagnosticProcessMetric.PrivateCommit, DiagnosticDecisionReason.CurrentBrowserMemorySubset);
                    BrowserMetric(group.SharedInclusiveWorkingSet, DiagnosticProcessMetric.SharedInclusiveWorkingSet, DiagnosticDecisionReason.CurrentBrowserMemorySubset);
                }
            }
            else
                Add(DiagnosticDecisionStep.CompareBrowserMemory, DiagnosticStepPriority.Context,
                    new DiagnosticDecisionEvidence(DiagnosticDecisionReason.StaleOrUnavailableProcessMemory, DiagnosticEvidenceSource.StaticProcessMemory, DiagnosticEvidenceStrength.Missing));
        }

        var candidates = !stableStop && !recentStability && reliability.StabilitySourcesComplete
            ? ReviewCandidates(input, window, now) : [];
        if (candidates.Length > 0)
            Add(DiagnosticDecisionStep.ReviewVerifiedConfiguration, DiagnosticStepPriority.ConfigurationReview, candidates.Select(c => c.Evidence).ToArray());

        return new(stableStop, Array.AsReadOnly(steps.OrderBy(s => s.Priority)
            .ThenBy(s => s.Step == DiagnosticDecisionStep.MeasureInterruptDurations &&
                s.Evidence.Any(e => e.Reason == DiagnosticDecisionReason.InterruptHighWithHighCpuPolls)
                ? (int)DiagnosticDecisionStep.CheckCpuAndBackground * 2 - 1 : (int)s.Step * 2).ToArray()),
            Array.AsReadOnly(candidates));
    }

    private static DiagnosticDecisionEvidence Missing(DiagnosticDecisionReason reason, Window? window = null) =>
        new(reason, DiagnosticEvidenceSource.PassiveMonitoring, DiagnosticEvidenceStrength.Missing,
            window?.Clock == true ? window.Result.StartedUtc : null, window?.Clock == true ? window.Result.EndedUtc : null,
            window?.Ledger == true ? DiagnosticCoverageKind.MonitoringSlots : DiagnosticCoverageKind.None,
            null, window?.Ledger == true ? window.Result.ExpectedSamples : null);

    private static DiagnosticDecisionEvidence MetricEvidence(DiagnosticDecisionReason reason, Window window, MonitoringMetricSummary row,
        DiagnosticEvidenceStrength strength) => new(reason, DiagnosticEvidenceSource.PassiveMonitoring, strength,
            window.Result.StartedUtc, window.Result.EndedUtc, DiagnosticCoverageKind.MonitoringSlots, row.ValidSamples, window.Result.ExpectedSamples,
            row.Metric, row.Average, row.Maximum);

    private static DiagnosticDecisionEvidence Event(DiagnosticDecisionReason reason, ReliabilitySourceSummary row, ReliabilityEventCount count,
        ReliabilityResult result, bool during) => new(reason, DiagnosticEvidenceSource.RetainedWindowsEvents, DiagnosticEvidenceStrength.TemporalEventClue,
            during ? result.MonitoringStartedUtc : result.ReadThroughUtc.AddDays(reason == DiagnosticDecisionReason.RecentStabilityEvent ? -1 : -7),
            result.ReadThroughUtc, EventSource: row.Source, EventId: count.EventId,
            RetainedRecordCount: during ? count.CountDuring : reason == DiagnosticDecisionReason.RecentStabilityEvent ? count.Count24h : count.Count7d,
            EventSourceCoverage: row.State);

    private static bool SafeDate(DateTimeOffset value) => value != default && value.UtcDateTime.Year is >= 2000 and <= 2100;
    private static bool Fresh(DateTimeOffset captured, DateTimeOffset now, TimeSpan age) =>
        SafeDate(captured) && SafeDate(now) && captured <= now && now - captured <= age;

    private static Window? ValidateWindow(MonitoringResult? result, DateTimeOffset now, bool prior)
    {
        if (result is null) return null;
        int expected = result.Duration switch { MonitoringDuration.Minutes5 => 60, MonitoringDuration.Minutes20 => 240,
            MonitoringDuration.Minutes30 => 360, MonitoringDuration.Minutes60 => 720, _ => 0 };
        bool ledger = expected > 0 && result.SamplingInterval == TimeSpan.FromSeconds(5) && result.ExpectedSamples == expected &&
            result.AttemptedSamples >= 0 && result.SkippedSamples >= 0 &&
            (long)result.AttemptedSamples + result.SkippedSamples <= expected &&
            (result.Cancelled || (long)result.AttemptedSamples + result.SkippedSamples == expected) &&
            result.Elapsed >= TimeSpan.Zero && result.Elapsed <= TimeSpan.FromHours(2);
        bool clock = ledger && SafeDate(result.StartedUtc) && SafeDate(result.EndedUtc) && result.StartedUtc <= result.EndedUtc &&
            (result.EndedUtc - result.StartedUtc - result.Elapsed).Duration() <= ClockTolerance;
        bool complete = ledger && !result.Cancelled && result.Elapsed >= TimeSpan.FromMinutes((int)result.Duration) &&
            result.Elapsed <= TimeSpan.FromMinutes((int)result.Duration).Add(ClockTolerance);
        var rows = new Dictionary<MonitoringMetric, MonitoringMetricSummary>();
        var seen = new HashSet<MonitoringMetric>();
        int metricCount = Enum.GetValues<MonitoringMetric>().Length;
        if (ledger && result.Metrics is { Count: <= 18 } supplied)
            foreach (var row in supplied)
            {
                if (row is null || !Enum.IsDefined(row.Metric)) continue;
                if (!seen.Add(row.Metric)) { rows.Remove(row.Metric); continue; }
                if (ValidMetric(row, expected, result.AttemptedSamples)) rows.Add(row.Metric, row);
            }
        return new(result, ledger, clock, complete, Fresh(result.EndedUtc, now, prior ? TimeSpan.FromDays(7) : CurrentWindowAge),
            rows.Count == metricCount, rows);
    }

    private static bool ValidMetric(MonitoringMetricSummary row, int expected, int attempted)
    {
        if (row.ValidSamples < 0 || row.UnavailableSamples < 0 || row.UnknownSamples < 0 || row.FailedSamples < 0 ||
            (long)row.ValidSamples + row.UnavailableSamples + row.UnknownSamples + row.FailedSamples != attempted ||
            row.ValidSamples > expected || !double.IsFinite(row.CoveragePercent) ||
            Math.Abs(row.CoveragePercent - 100d * row.ValidSamples / expected) > 1e-8) return false;
        var availability = row.ValidSamples > 0 ? row.ValidSamples == expected ? MonitoringAvailability.Available : MonitoringAvailability.Partial
            : row.FailedSamples > 0 ? MonitoringAvailability.Failed : row.UnknownSamples > 0 || attempted == 0 ? MonitoringAvailability.Unknown : MonitoringAvailability.Unavailable;
        if (row.Availability != availability) return false;
        if (row.Metric == MonitoringMetric.GpuUtilizationPercent && (row.ValidSamples != 0 || row.UnavailableSamples != attempted)) return false;
        if (row.ValidSamples == 0) return row.Minimum is null && row.Average is null && row.Maximum is null;
        bool Valid(double n) => n <= MaxObservedNumber && MetricAccumulator.IsValidValue(row.Metric, n);
        return row.Minimum is double min && row.Average is double average && row.Maximum is double max &&
            Valid(min) && Valid(average) && Valid(max) && min <= average && average <= max &&
            (row.ValidSamples != 1 || min == average && average == max);
    }

    private static IReadOnlyList<Window> PriorWindows(IReadOnlyList<MonitoringResult>? source, Window current, DateTimeOffset now)
    {
        if (source is null || source.Count > MaximumPriorWindows) return [];
        var candidates = source.Select(s => ValidateWindow(s, now, prior: true)).OfType<Window>()
            .Where(w => w.CanObserve && w.Result.Duration == current.Result.Duration && w.Result.EndedUtc <= current.Result.StartedUtc)
            .OrderBy(w => w.Result.StartedUtc).ToArray();
        // Ambiguous or overlapping prior windows are not counted as independent evidence.
        if (candidates.Zip(candidates.Skip(1)).Any(pair => pair.First.Result.EndedUtc > pair.Second.Result.StartedUtc)) return [];
        return candidates.Reverse().ToArray();
    }

    private static ReliabilityView ValidateReliability(ReliabilityResult? result, Window? window, DateTimeOffset now) =>
        window is { Ledger: true, Clock: true }
            ? ValidateReliabilityScope(result, window.Result.StartedUtc, window.Result.EndedUtc, now)
            : new(false, new Dictionary<ReliabilitySource, ReliabilitySourceSummary>());

    // Shared exact-time metadata validation, also used by the separate whole Brain retained-event receipt.
    // The DEC monitoring window still has to pass its own ledger and clock checks above.
    internal static (bool Aligned, IReadOnlyDictionary<ReliabilitySource, ReliabilitySourceSummary> Sources) ValidatedReliabilityScope(
        ReliabilityResult? result, DateTimeOffset start, DateTimeOffset end, DateTimeOffset now)
    {
        var validated = ValidateReliabilityScope(result, start, end, now);
        return (validated.Aligned, validated.Sources);
    }

    private static ReliabilityView ValidateReliabilityScope(ReliabilityResult? result, DateTimeOffset start, DateTimeOffset end, DateTimeOffset now)
    {
        var rows = new Dictionary<ReliabilitySource, ReliabilitySourceSummary>();
        if (result is null || !SafeDate(start) || !SafeDate(end) || start > end ||
            !SafeDate(now) || !SafeDate(result.ReadThroughUtc) || result.ReadThroughUtc > now || result.ReadThroughUtc != result.MonitoringEndedUtc ||
            result.MonitoringStartedUtc != start || result.MonitoringEndedUtc != end ||
            result.Sources is null || result.Sources.Count > Enum.GetValues<ReliabilitySource>().Length) return new(false, rows);
        var seen = new HashSet<ReliabilitySource>();
        foreach (var row in result.Sources)
        {
            if (row is null || !Enum.IsDefined(row.Source)) continue;
            if (!seen.Add(row.Source)) { rows.Remove(row.Source); continue; }
            if (!Enum.IsDefined(row.State) || row.Events is null || row.Events.Count > 5) continue;
            var ids = new HashSet<int>();
            long exported = 0;
            bool valid = true;
            foreach (var e in row.Events)
            {
                if (e is null || !WindowsReliabilityEvidence.IsAllowed(row.Source, e.EventId) || !ids.Add(e.EventId) ||
                    e.Count7d is <= 0 or > 128 || e.Count24h < 0 || e.CountDuring < 0 || e.CountDuring > e.Count24h || e.Count24h > e.Count7d ||
                    e.LatestUtc is not DateTimeOffset latest || !SafeDate(latest) || latest < result.ReadThroughUtc.AddDays(-7) ||
                    latest > result.ReadThroughUtc || (e.Count24h > 0) != (latest >= result.ReadThroughUtc.AddDays(-1)) ||
                    (e.CountDuring > 0) != (latest >= result.MonitoringStartedUtc)) { valid = false; break; }
                exported += e.Count7d;
            }
            if (valid && exported <= WindowsReliabilityEvidence.MaximumRecordsPerSource &&
                (row.State is not (ReliabilityQueryState.Unavailable or ReliabilityQueryState.AccessDenied) || exported == 0))
                rows.Add(row.Source, row with { Events = Array.AsReadOnly(row.Events.ToArray()) });
        }
        return new(true, rows);
    }

    private static (DiagnosticDecisionStep Step, DiagnosticDecisionReason Reason)? ImportRoute(StuttometerReportedCategory category) => category switch
    {
        StuttometerReportedCategory.GpuPipelineStall or StuttometerReportedCategory.DwmCompositorStall or
        StuttometerReportedCategory.D3d12ShaderPsoCompilationStall or StuttometerReportedCategory.VramExhaustionPagingStall or
        StuttometerReportedCategory.FramePacingJudder => (DiagnosticDecisionStep.CaptureSelectedTargetFrames, DiagnosticDecisionReason.ImportedGraphicsHypothesis),
        StuttometerReportedCategory.PageFaultStall or StuttometerReportedCategory.VirtualMemoryAllocationStall or
        StuttometerReportedCategory.LowMemoryWorkingSetTrimStall or StuttometerReportedCategory.PhysicalMemoryAllocationLatency =>
            (DiagnosticDecisionStep.CheckMemoryAndCommit, DiagnosticDecisionReason.ImportedMemoryHypothesis),
        StuttometerReportedCategory.DpcIsrSpike => (DiagnosticDecisionStep.MeasureInterruptDurations, DiagnosticDecisionReason.ImportedInterruptHypothesis),
        StuttometerReportedCategory.DiskIoStall => (DiagnosticDecisionStep.CheckActiveStorageIo, DiagnosticDecisionReason.ImportedStorageHypothesis),
        _ => null,
    };

    private static bool FreshMemory(ProcessMemorySnapshot snapshot, DateTimeOffset now, Window? window) =>
        snapshot.IsValid && snapshot.EnumerationSucceeded && !snapshot.ClockUncertain &&
        Fresh(snapshot.CapturedAt, now, CurrentProfileAge) && snapshot.CapturedAt.AddMilliseconds(snapshot.ElapsedMilliseconds) <= now &&
        (window is null || window.Clock && snapshot.CapturedAt >= window.Result.EndedUtc);

    private static DiagnosticReviewCandidate[] ReviewCandidates(DiagnosticDecisionInput input, Window? window, DateTimeOffset now)
    {
        // A passive system monitor, selected target without capture, or imported classification cannot authorize even this review offer.
        if (input.Scope != DiagnosticDecisionScope.CurrentLocalConfigurationReview || input.ImportedSummary is not null ||
            window is not { CanObserve: true, AllRowsValid: true } ||
            window.Result.AttemptedSamples != window.Result.ExpectedSamples || window.Result.SkippedSamples != 0 ||
            new[] { MonitoringMetric.CpuPercent, MonitoringMetric.MemoryUsedPercent, MonitoringMetric.CommitUsedPercent }.Any(m =>
                window.CoveredMetric(m)?.ValidSamples != window.Result.ExpectedSamples) ||
            input.Configuration is not { ActualAnalysis: { } analysis, ExistingPlan: { } plan } review ||
            input.CurrentProfile is not { } profile || !ReferenceEquals(analysis.Profile, profile) ||
            !Fresh(profile.CollectedAt, now, CurrentProfileAge) || profile.CollectedAt < window.Result.EndedUtc ||
            !Fresh(review.ReviewedAtUtc, now, CurrentProfileAge) || review.ReviewedAtUtc < profile.CollectedAt ||
            profile.CollectorErrors is not { Count: 0 } || analysis.Timings is null || analysis.Timings.Count > 64 ||
            analysis.Findings is null || analysis.Findings.Count > 256 || plan.Fixes is null || plan.Fixes.Count > 128 ||
            plan.Excluded is not { Count: <= 128 } || !Enum.IsDefined(plan.Goal))
            return [];

        var candidates = new List<DiagnosticReviewCandidate>();
        bool CollectorOk(string name)
        {
            var matches = analysis.Timings.Where(t => t is not null && string.Equals(t.Name, name, StringComparison.Ordinal)).Take(2).ToArray();
            return matches is [var match] && match.Error is null && match.Elapsed >= TimeSpan.Zero && match.Elapsed <= CurrentProfileAge;
        }

        void Check(DiagnosticReviewFix choice, DiagnosticDecisionReason reason, string findingId, IFix canonical,
            string collector, bool mismatch, DiagnosticEvidenceStrength strength = DiagnosticEvidenceStrength.ConfirmedSettingMismatch)
        {
            if (!mismatch || !CollectorOk(collector)) return;
            // Do not call arbitrary IFix implementations supplied in a plan. Exact catalog classes only.
            var matches = plan.Fixes.Where(p => p is not null && p.Fix is not null && p.Fix.GetType() == canonical.GetType()).Take(2).ToArray();
            if (matches is not [var existing] || !AutoFixPolicy.IsUnattended(existing) ||
                existing.TriggeredBy is not { Count: 1 } || existing.TriggeredBy[0] != findingId) return;
            var findings = analysis.Findings.Where(f => f is not null && f.Id == findingId && f.FixIds is { Count: > 0 and <= 64 } &&
                f.FixIds.Contains(canonical.Id, StringComparer.Ordinal)).Take(2).ToArray();
            if (findings is not [var found] || plan.Excluded is null || plan.Excluded.Any(e => e is not null && e.FixId == canonical.Id)) return;
            // Rebuild this narrow canonical candidate against current evidence, not a stale plan object's claims.
            var freshPlan = new StrategyEngine([canonical]).Build(profile, [found], plan.Goal);
            if (freshPlan.Fixes is not [var checkedCandidate] || !AutoFixPolicy.IsUnattended(checkedCandidate) ||
                !canonical.IsApplicable(profile) || canonical.IsAlreadyApplied(profile)) return;
            candidates.Add(new(choice, new(reason, DiagnosticEvidenceSource.CurrentConfiguration,
                strength, profile.CollectedAt.ToUniversalTime(), review.ReviewedAtUtc.ToUniversalTime())));
        }

        try
        {
            if (plan.Device != DeviceClassification.From(profile)) return [];
            bool knownDisplay = profile.Displays is { Count: > 0 and <= 16 } && profile.Displays.All(d => d is not null &&
                d.HasLocalCompatibleRefreshObservation);
            Check(DiagnosticReviewFix.DisplayMaxHz, DiagnosticDecisionReason.ExplicitDisplayRefreshMismatch, "DISP_LOW_HZ",
                new DisplayMaxHzFix(), "Видеокарты и экраны",
                knownDisplay && profile.Displays.Count(d => d.MaxHzAtCurrentResolution - d.CurrentHz >= 2) == 1);
            Check(DiagnosticReviewFix.GameModeOn, DiagnosticDecisionReason.ExplicitGameModeMismatch, "GAME_MODE_OFF",
                new GameModeOnFix(), "Графические настройки Windows", profile.Graphics?.GameModeEnabled == false);
            // Absence of a parsed choice is not a defect or proof of the active GPU.
            // This optional review requires an exact live missing-value read before approval.
            Check(DiagnosticReviewFix.SingleGameGpuPreference, DiagnosticDecisionReason.SingleGameGpuPreferenceNotSet, "HYBRID_GAME_ON_IGPU",
                new GpuPreferenceDgpuFix(), "Игры", review.BrainReviewOnly && CollectorOk("Видеокарты и экраны") && CollectorOk("Windows") &&
                BrainGpuPreferenceTarget.ReviewPath(profile, plan.Goal) is not null, DiagnosticEvidenceStrength.ObservedStaticSnapshot);
            Check(DiagnosticReviewFix.WindowedOptimizations, DiagnosticDecisionReason.ExplicitWindowedSettingMismatch, "WINDOWED_OPT_OFF",
                new WindowedOptimizationsFix(), "Графические настройки Windows", CollectorOk("Windows") &&
                profile.Os?.IsWindows11 == true && profile.Graphics is { WindowedOptimizationsEnabled: bool windowed, VrrOptimizationsEnabled: bool vrr } &&
                (!windowed || !vrr));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NullReferenceException or OverflowException)
        { return []; }
        return candidates.ToArray();
    }
}
