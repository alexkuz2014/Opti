using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Workflow.Monitoring;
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
    private MonitoringFindingsCounts? _lastFindings;
    private ProcessMemorySnapshot? _lastBrowserMemory;
    private TuneSession? _planSession;
    public IReadOnlyList<int> BackgroundMinutes { get; } = Array.AsReadOnly(new[] { 20, 30, 60 });
    public bool CanStart => !_shutdown && !IsRunning && main.Services.SystemMonitoring is not null;
    public bool HasResult => !string.IsNullOrEmpty(ResultText);
    public bool Available => main.Services.SystemMonitoring is not null;
    public bool HasReviewPlan => _planSession is { Profile: not null, Stage: < SessionStage.Applied,
        Outcome: not SessionOutcome.RolledBack } && ReferenceEquals(main.Session, _planSession);
    internal void RefreshPlanState()
    {
        OnPropertyChanged(nameof(HasReviewPlan));
        ReviewPlanCommand.NotifyCanExecuteChanged();
    }
    [ObservableProperty] private string? _planText;
    public event EventHandler? ResultRequested;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(StartBackgroundCommand))] private int? _selectedBackgroundMinutes;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanStart)),
        NotifyCanExecuteChangedFor(nameof(StartQuickCommand), nameof(StartBackgroundCommand), nameof(StopCommand))]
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
    private bool CanOpenHtml() => HasResult && _lastMonitoring is not null && !IsRunning;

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
        if (CanReviewPlan()) main.NavigateToCommand.Execute(main.Nav[2]);
    }

    [RelayCommand(CanExecute = nameof(CanOpenHtml))]
    private async Task OpenHtmlAsync()
    {
        if (!CanOpenHtml() || _lastMonitoring is not { } observation) return;
        var reliability = _lastReliability;
        var findings = _lastFindings;
        var browserMemory = _lastBrowserMemory;
        try
        {
            var path = await Task.Run(() => MonitoringHtmlFile.Save(main.Services.ReportsDir, observation, reliability, findings, browserMemory: browserMemory));
            if (!_shutdown) main.Services.OpenPath(path);
        }
        catch (Exception)
        {
            if (!_shutdown) main.ShowMessage("Не удалось сохранить подробный HTML в локальную папку отчётов. Сведения остаются в Opti.", error: true);
        }
    }

    /// <summary>Closing Opti stops the in-process observer. Never keep sampling or publish after shutdown.</summary>
    public void Shutdown()
    {
        _shutdown = true;
        _active?.Cancel();
        OnPropertyChanged(nameof(CanStart));
        StartQuickCommand.NotifyCanExecuteChanged();
        StartBackgroundCommand.NotifyCanExecuteChanged();
    }

    private async Task RunAsync(MonitoringDuration duration)
    {
        if (!CanStart || _active is not null || main.Services.SystemMonitoring is not { } service) return;
        if (!main.CanBeginMonitoring())
        {
            main.ShowMessage("Сначала завершите текущую операцию Opti.");
            return;
        }

        using var cts = new CancellationTokenSource();
        _active = cts;
        var originalSession = main.Session;
        IsRunning = true;
        IsStopping = false;
        ResultText = DetailText = PlanText = null;
        _lastMonitoring = null;
        _lastReliability = null;
        _lastFindings = null;
        _lastBrowserMemory = null;
        _planSession = null;
        RefreshPlanState();
        ProgressPercent = 0;
        RemainingText = Remaining(duration, TimeSpan.Zero);
        StatusText = "Проверяю ПК. Продолжайте пользоваться компьютером; окно можно свернуть.";
        // Progress is posted back to the UI context by Progress<T>. Late queued updates must
        // never revive a stopped/completed attempt (or overwrite a newer attempt's status).
        bool samplingComplete = false;
        var progress = new Progress<MonitoringProgress>(value =>
        {
            if (_shutdown || !ReferenceEquals(_active, cts) || IsStopping || samplingComplete || value.Duration != duration) return;
            var percent = Math.Clamp(value.Elapsed.TotalMinutes / (int)duration * 100, 0, 100);
            if (percent < ProgressPercent) return;
            ProgressPercent = percent;
            RemainingText = Remaining(duration, value.Elapsed);
        });
        try
        {
            // A provider can invoke native, blocking counter APIs before yielding. Keep them off the dispatcher.
            var result = await Task.Run(() => service.RunAsync(duration, progress, cts.Token));
            samplingComplete = true;
            if (_shutdown || !ReferenceEquals(_active, cts)) return;
            var stopped = result.Cancelled || cts.IsCancellationRequested;
            ReliabilityResult? reliability = null;
            if (!stopped && main.Services.ReliabilityEvidence is { } evidence)
            {
                ProgressPercent = 100;
                StatusText = "Наблюдение завершено. Проверяю журнал событий Windows…";
                RemainingText = "";
                // A fixed local metadata query after sampling avoids adding log enumeration to the measurement.
                try { reliability = await evidence.ReadAsync(result.StartedUtc, result.EndedUtc, cts.Token); }
                catch (Exception) { /* unavailable; monitoring still yields its independent result */ }
                if (_shutdown || !ReferenceEquals(_active, cts)) return;
                stopped = cts.IsCancellationRequested;
            }
            var (summary, details) = MonitoringPresentation.Build(result, reliability);
            _lastMonitoring = result;
            _lastReliability = reliability;
            DetailText = details;
            Opti.Analysis.AnalysisResult? acceptedAnalysis = null;
            if (!stopped && main.CanPrepareMonitoringPlan(originalSession))
            {
                StatusText = "Подбираю проверяемые рекомендации по настройкам ПК…";
                RemainingText = "";
                var prepared = await main.Home.ReadMonitoringPlanAsync(originalSession, cts.Token);
                if (_shutdown || !ReferenceEquals(_active, cts)) return;
                stopped = cts.IsCancellationRequested;
                if (prepared is { } plan && ReferenceEquals(main.Session, plan.Session))
                {
                    _planSession = plan.Session;
                    acceptedAnalysis = plan.Analysis;
                    // This is the fresh local configuration snapshot after the observation, not a time series.
                    _lastBrowserMemory = acceptedAnalysis.Profile.Memory.ProcessMemory;
                    var processDetails = Opti.Analysis.Detectors.ProcessMemoryEvidence.Describe(_lastBrowserMemory).ToArray();
                    if (processDetails.Length > 0) DetailText += "\n\n" + string.Join("\n", processDetails);
                    if (Opti.Analysis.Detectors.ProcessMemoryEvidence.HasMeasuredChrome(_lastBrowserMemory))
                    {
                        summary += "\nВ подробностях есть отдельный снимок памяти процессов Chrome; вкладки и расширения по нему не определяются.";
                        DetailText += "\n" + Opti.Analysis.Detectors.ProcessMemoryEvidence.ChromeReviewHint;
                    }
                    var analysis = main.Analysis;
                    _lastFindings = new(analysis.AdviceCount, analysis.ImportantCount, analysis.CriticalCount, analysis.RecommendedCount);
                    PlanText = $"Проверка настроек: важных замечаний {analysis.ImportantCount}, критичных {analysis.CriticalCount}, советов {analysis.AdviceCount}. " +
                        $"В плане по умолчанию {analysis.RecommendedCount} обратимых исправлений. Ничего не изменено; сначала посмотрите план. " +
                        "Расширенные проверки OBS, игровых папок и Wi-Fi доступны отдельно.";
                    RefreshPlanState();
                }
                else if (!stopped) PlanText = "Не удалось подготовить новый план. Показания мониторинга доступны; настройки не менялись.";
            }
            else if (!stopped) PlanText = "План настроек не подготовлен: контекст Opti изменился. Можно отдельно проверить настройки.";
            ResultText = summary;
            bool hasReadings = result.Metrics.Any(m => m.ValidSamples > 0);
            StatusText = stopped ? result.Cancelled ? "Проверка остановлена." : "Системный опрос завершён; проверка остановлена."
                : hasReadings ? "Проверка завершена. Посмотрите результат."
                : "Не удалось получить показания системы.";
            if (!stopped) ProgressPercent = 100;
#if DEV
            if (result.AttemptedSamples > 0 || acceptedAnalysis is not null) DevCompletion.Monitoring(main.Services, result, reliability, acceptedAnalysis);
#endif
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (!_shutdown) StatusText = "Проверка остановлена. Нет сохранённого результата.";
        }
        catch (Exception)
        {
            if (!_shutdown) StatusText = "Не удалось завершить проверку. Попробуйте ещё раз.";
        }
        finally
        {
            _active = null;
            RemainingText = "";
            IsStopping = false;
            IsRunning = false;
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
    public static (string Summary, string Details) Build(MonitoringResult result, ReliabilityResult? reliability = null)
    {
        bool IsUsable(MonitoringMetricSummary m) => m.ValidSamples > 0 && m.Average is double a && double.IsFinite(a) &&
            m.Maximum is double b && double.IsFinite(b);
        var usable = result.Metrics.Where(IsUsable).ToArray();
        var lines = new List<string>();
        // The entire planned window is the denominator; partial or sparse coverage is not a diagnosis.
        MonitoringMetricSummary? Reliable(MonitoringMetric metric) => usable.FirstOrDefault(m => m.Metric == metric &&
            m.ValidSamples >= 12 && m.CoveragePercent >= 80);
        var cpu = Reliable(MonitoringMetric.CpuPercent);
        var memory = Reliable(MonitoringMetric.MemoryUsedPercent);
        var commit = Reliable(MonitoringMetric.CommitUsedPercent);
        if (cpu is { Average: >= 85 })
            lines.Add($"Высокая средняя загрузка процессора ({cpu.Average:0}%). Стоит проверить фоновые программы и загрузку в игре.");
        if (memory is { Average: >= 85 })
            lines.Add($"Большая часть оперативной памяти занята ({memory.Average:0}% в среднем). Стоит проверить фоновые программы и память во время игры.");
        if (commit is { Average: >= 90 })
            lines.Add($"Лимит выделенной памяти почти исчерпан ({commit.Average:0}% в среднем). Это повод проверить расход памяти.");
        if (lines.Count == 0)
            lines.Add(usable.Length == 0 ? "Показаний нет. Повторите проверку во время проблемы."
                : "По доступным средним показателям нельзя уверенно определить причину рывков. Подробные показания ниже.");
        if (reliability is not null)
        {
            var during = reliability.Sources.Where(s => s.Events.Any(e => e.CountDuring > 0)).ToArray();
            var historical = reliability.Sources.Where(s => s.Events.Any(e => e.Count7d > 0)).ToArray();
            if (during.Length > 0)
            {
                lines.Add("Во время проверки Windows записала события: " + string.Join(", ", during.Select(s => EventLabel(s.Source))) + ". Это совпадение по времени, не доказанная причина.");
                // A hardware/storage stability concern takes precedence over any speed tweak.
                if (during.Any(s => s.Source is ReliabilitySource.Hardware or ReliabilitySource.Disk or ReliabilitySource.StorageController or ReliabilitySource.FileSystem))
                    lines.Add("Сначала проверьте стабильность оборудования или накопителя. Из этих событий нельзя выбрать безопасный твик.");
                else if (during.Any(s => s.Source == ReliabilitySource.Display))
                    lines.Add("Стоит проверить видеодрайвер и воспроизвести проблему с записью кадров; событие не определяет виновника.");
                else if (during.Any(s => s.Source == ReliabilitySource.ResourceExhaustion))
                    lines.Add("Проверьте расход памяти при повторении проблемы; Windows зарегистрировала исчерпание ресурсов.");
            }
            else if (historical.Length > 0)
                lines.Add("В доступных записях за 7 дней есть события Windows, относящиеся к более раннему времени. Проверьте подробности.");
            else if (reliability.Sources.All(s => s.State == ReliabilityQueryState.CompleteRetained))
                lines.Add("В доступных журналах Windows подходящих событий не найдено. Это не исключает скрытые сбои.");
            else lines.Add("Журналы Windows проверены не полностью.");
        }
        lines.Add("В этой версии встроенная запись кадров недоступна; время кадров игры не записано. FPS и причину фризов эти данные не определяют.");
        var all = new List<string>
        {
            $"Запись: {Math.Max(0, result.Elapsed.TotalMinutes):0.0} мин из {(int)result.Duration}; опросов {result.AttemptedSamples} из {result.ExpectedSamples}.",
            result.Cancelled ? "Остановлено пользователем; данные неполные." : "Пропущенные опросы не считаются нулями.",
        };
        foreach (var m in result.Metrics)
        {
            var label = Label(m.Metric);
            if (!IsUsable(m))
            {
                var unavailable = m.Availability switch
                {
                    MonitoringAvailability.Unavailable => "недоступно",
                    MonitoringAvailability.Failed => "ошибка чтения",
                    _ => "нет пригодных данных",
                };
                all.Add($"{label}: {unavailable}.");
                continue;
            }
            all.Add($"{label}: среднее {Value(m.Metric, m.Average!.Value)}, максимум {Value(m.Metric, m.Maximum!.Value)}; данные {m.CoveragePercent:0}% окна.");
        }
        if (reliability is not null)
        {
            all.Add("Журналы Windows (только системные коды; записи за 7 дней, 24 часа и время опроса). Записи могут быть связаны между собой. Сохранность всего периода неизвестна.");
            foreach (var source in reliability.Sources)
            {
                var label = EventLabel(source.Source);
                var state = source.State switch
                {
                    ReliabilityQueryState.CompleteRetained => "доступные записи прочитаны",
                    ReliabilityQueryState.PartialLimit => "прочитана часть",
                    ReliabilityQueryState.AccessDenied => "доступ запрещён",
                    ReliabilityQueryState.Cancelled => "опрос остановлен",
                    ReliabilityQueryState.BudgetExceeded => "достигнут лимит времени",
                    ReliabilityQueryState.Unavailable => "недоступно",
                    _ => "ошибка чтения",
                };
                if (source.Events.Count == 0) all.Add($"{label}: {state}; подходящих записей нет в полученных данных.");
                else
                {
                    all.Add($"{label}: {state}.");
                    foreach (var e in source.Events)
                        all.Add($"  Код {e.EventId}: 7 дн. — {e.Count7d}; 24 ч — {e.Count24h}; во время опроса — {e.CountDuring}.");
                }
            }
        }
        return (string.Join("\n", lines), string.Join("\n", all));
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
