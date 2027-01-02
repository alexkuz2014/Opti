using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Core.Strategy;
using Opti.Measure.Stats;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class HomeViewModel : PageViewModel
{
    private enum HomeAction { Analyze, Optimize, Maximum }
    private enum ResumeStep { None, Choose, Restart, RestartB, MeasureB, Review, History, Measure, Compare }

    private CancellationTokenSource? _cts;
    private UserGoal _defaultGoal;

    public HomeViewModel(MainViewModel main) : base(main)
    {
        _defaultGoal = main.Services.Settings.DefaultGoal;
        _selectedGoal = Goals.FirstOrDefault(g => g.Goal == _defaultGoal);
    }

    public override string Title => "Главная";
    public IReadOnlyList<GoalOption> Goals => GoalOption.Presets;

    // «Стрим» и «Тихо» есть только в настройках. Показываем действующую цель и без выбранной плитки.
    [ObservableProperty, NotifyPropertyChangedFor(nameof(GoalText))] private GoalOption? _selectedGoal;
    public string GoalText => SelectedGoal is { } goal ? $"Цель: {goal.Title}" : $"Цель из настроек: {Main.SelectedGoal.Ru()}";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(AnalyzeCommand), nameof(OptimizeCommand), nameof(MaximumCommand), nameof(RestoreDriftCommand))]
    private bool _isAnalyzing;
    [ObservableProperty] private bool _waitingForReboot;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(AnalyzeCommand), nameof(OptimizeCommand), nameof(MaximumCommand), nameof(RestoreDriftCommand))]
    private bool _canStartNewSession = true;
    public bool IsIdle => !IsAnalyzing && Main.QuickMonitor?.IsTrialActive != true;
    partial void OnCanStartNewSessionChanged(bool value)
    { Main.QuickMonitor?.RefreshClosedLoopTrialPresentation(); NotifyAttentionChanged(); RefreshPrimaryAction(); }
    partial void OnHistoryIssueChanged(string? value)
    { Main.QuickMonitor?.RefreshClosedLoopTrialPresentation(); NotifyAttentionChanged(); RefreshPrimaryAction(); }
    partial void OnIsAnalyzingChanged(bool value) => RefreshPrimaryAction();
    [ObservableProperty] private string? _progressText;
    /// <summary>Номер текущего шага анализа и их общее число; если число неизвестно — полоса «бегущая».</summary>
    [ObservableProperty] private double _progressValue;
    public double ProgressMax => Math.Max(1, Main.Services.AnalysisStepCount);
    public bool ProgressUnknown => Main.Services.AnalysisStepCount <= 0;
    /// <summary>Число разных исправлений с неснятыми записями в журнале, а не подтверждённых настроек.</summary>
    [ObservableProperty] private string? _activeChangesText;
    /// <summary>«2 из 8 настроек Opti изменились после применения» — или null.</summary>
    [ObservableProperty] private string? _driftText;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DriftIcon))] private string _driftTone = Palette.Warn;
    public string DriftIcon => DriftTone == Palette.Neutral ? "\uE946" : "\uE7BA";
    private IReadOnlyList<Opti.Fixes.Services.DriftItem> _drift = Array.Empty<Opti.Fixes.Services.DriftItem>();
    private bool _driftReviewIncomplete;
    public bool HasDriftChanges => _drift.Count != 0;
    internal bool HasUnresolvedDriftReview => HasDriftChanges || _driftReviewIncomplete;
    internal bool RequiresAttentionForNewPlan => HistoryIssue is not null || Main.Session is { AutomaticApplyPending: true } ||
        Main.History?.RecoveryNotice is not null || Main.QuickMonitor?.HasTrialRecoveryAttention == true ||
        HasUnresolvedDriftReview || BlocksNewSession(NextFor(Main.Session));

    private bool _notifyingAttention;
    private void NotifyAttentionChanged()
    {
        if (_notifyingAttention || Main.QuickMonitor is null) return;
        _notifyingAttention = true;
        try
        {
            Main.QuickMonitor.RetireAttentionReview();
            OnPropertyChanged(nameof(RequiresAttentionForNewPlan));
            OnPropertyChanged(nameof(ShowSecondaryAnalyze));
            AnalyzeCommand.NotifyCanExecuteChanged();
            OptimizeCommand.NotifyCanExecuteChanged();
            MaximumCommand.NotifyCanExecuteChanged();
        }
        finally { _notifyingAttention = false; }
    }
    /// <summary>«Анализ этой сессии: 1 критичная, 2 важные, 3 совета» — реальные находки вместо абстрактной оценки; null, если анализа ещё не было.</summary>
    [ObservableProperty] private string? _lastAnalysisText;
    [ObservableProperty] private string? _lastAnalysisHint;
    [RelayCommand]
    private void OpenLastReport()
    {
        if (Main.QuickMonitor.IsTrialActive || Main.Session is not { Profile: not null } s) return;
        Main.Analysis.Load(s, new());
        Main.Navigate(Main.Analysis);
    }
    [ObservableProperty] private string? _openSessionTitle;
    [ObservableProperty] private string? _openSessionText;
    [ObservableProperty] private string? _continueText;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowSession))] private bool _hasOpenSession;
    [ObservableProperty] private string _sessionTone = Palette.Accent;
    [ObservableProperty] private bool _offerHistory;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowSession))]
    [NotifyCanExecuteChangedFor(nameof(OptimizeCommand), nameof(MaximumCommand), nameof(RestoreDriftCommand))]
    private string? _historyIssue;
    public bool ShowSession => HasOpenSession && HistoryIssue is null;

    /// <summary>Не показываем путь или содержимое повреждённой записи даже после закрытия уведомления.</summary>
    public void ReportHistoryIssue() => HistoryIssue =
        "Не удалось проверить все сохранённые сессии. Проверьте, не открыта ли другая копия Opti. " +
        "Оптимизация приостановлена." + (CanStartNewSession ? " «Проверить настройки» покажет отчёт без сохранения." : "");

    internal void ReportAutomaticApplyPending() => HistoryIssue =
        "Предыдущее автоприменение не завершилось. Проверьте активные записи в «Истории» и при необходимости откатите их. " +
        "«Проверить снова» завершит прерванный план без оценки эффекта, только если активных записей этой сессии нет.";

    // Не открываем временные файлы и не перечитываем всю историю при каждом показе главной.
    private void CheckPendingHistory()
    {
        if (HistoryIssue is not null) return;
        if (Main.Session is { AutomaticApplyPending: true }) { ReportAutomaticApplyPending(); return; }
        if (Main.History.RecoveryNotice is not null) { ReportHistoryIssue(); return; }
        var directory = Path.GetDirectoryName(Main.Services.Workflow.Store.PathOf("home"))!;
        try
        {
            if (Directory.EnumerateFileSystemEntries(directory, "*.json.tmp").Any()) ReportHistoryIssue();
        }
        catch (DirectoryNotFoundException) when (!File.Exists(directory)) { /* первый запуск */ }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ReportHistoryIssue(); }
    }

    [RelayCommand]
    private void RecheckHistory()
    {
        if (!IsIdle || Main.History.IsBusy || Main.CurrentPage != this || HistoryIssue is null) return;
        try
        {
            var latest = Main.Services.Workflow.Store.LatestOpen();
            if (Main.History.RecoveryNotice is not null)
            {
                Main.History.Refresh();
                if (Main.History.RecoveryNotice is not null || Main.History.Summary is null)
                {
                    ReportHistoryIssue();
                    return;
                }
            }
            if (Main.Session is { AutomaticApplyPending: true } || latest is { AutomaticApplyPending: true })
            {
                // Recheck is the explicit request. Re-read only the known owner and
                // never resolve a different open session or infer success from a missing file.
                var visible = Main.Session;
                var owner = visible is { AutomaticApplyPending: true } && latest is null
                    ? Main.Services.Workflow.Store.Load(visible.Id) : latest;
                if (owner is not { AutomaticApplyPending: true } ||
                    visible is not null && (owner.Id != visible.Id || owner.CreatedAt != visible.CreatedAt) ||
                    Main.Services.Workflow.ResolveInterruptedAutomaticApply(owner) is not { } resolved)
                {
                    ReportAutomaticApplyPending();
                    Main.ShowMessage("Не удалось подтвердить завершение прерванного плана. Проверьте активные записи в «Истории».", error: true);
                    return;
                }
                HistoryIssue = null;
                Main.Session = resolved;
                Refresh();
                Main.ShowMessage("Прерванный автоплан закрыт. Итог неизвестен; активных записей этой сессии не обнаружено.");
                return;
            }
            if (BlocksNewSession(NextFor(latest)))
            {
                HistoryIssue = "Найдена незавершённая проверка. Откройте Opti заново, чтобы продолжить, или проверьте записи в «Истории».";
                return;
            }
            // Проверка списка сама по себе не возобновляет тест, не начинает откат и не меняет настройки.
            HistoryIssue = null;
            if (Main.Session is null) Main.Session = latest;
            Refresh();
            Main.ShowMessage("История доступна. Оптимизация не запускалась.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ReportHistoryIssue();
            Main.ShowMessage("История пока недоступна полностью. Проверьте сохранённые сессии.", error: true);
        }
    }

    /// <summary>Свободное место на системном диске — подсказка открыть «Очистку».</summary>
    public string? DiskText
    {
        get
        {
            try
            {
                var root = Path.GetPathRoot(Environment.SystemDirectory);
                if (string.IsNullOrEmpty(root)) return null;
                var d = new DriveInfo(root);
                if (!d.IsReady || d.TotalSize == 0) return null;
                double free = d.AvailableFreeSpace / 1e9, total = d.TotalSize / 1e9;
                return $"Диск {root.TrimEnd('\\', '/')} — свободно {free:0} ГБ из {total:0} ГБ";
            }
            catch { return null; }
        }
    }
    public bool DiskLow
    {
        get
        {
            try { var d = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!); return d.IsReady && d.AvailableFreeSpace < d.TotalSize * 0.15; }
            catch { return false; }
        }
    }

    // Сценарий на главной ведёт только в уже доступные разделы. Не обходим защиту бокового меню.
    [RelayCommand]
    private void OpenGameTool(PageViewModel? page)
    {
        if (!IsIdle || !CanStartNewSession || Main.CurrentPage != this ||
            (page != Main.Game && page != Main.Stutter)) return;
        var item = Main.Nav.FirstOrDefault(n => ReferenceEquals(n.Page(), page));
        if (item is not null) Main.NavigateToCommand.Execute(item);
    }

    [RelayCommand] private void OpenCleanup() { if (!Main.QuickMonitor.IsTrialActive) Main.Navigate(Main.Cleanup); }
    [RelayCommand] private void OpenSoftware() { if (!Main.QuickMonitor.IsTrialActive) Main.Navigate(Main.Software); }
    [RelayCommand] private void OpenTweaks() { if (!Main.QuickMonitor.IsTrialActive) Main.Navigate(Main.Tweaks); }
    [RelayCommand] private void OpenHistory()
    {
        if (IsIdle && !Main.History.IsBusy) Main.Navigate(Main.History);
    }
    public override void OnShown()
    {
        // Смена цели в настройках вступает в силу без перезапуска. В остальных случаях сохраняем выбор на главной.
        if (Main.Services.Settings.DefaultGoal != _defaultGoal)
        {
            _defaultGoal = Main.Services.Settings.DefaultGoal;
            SelectedGoal = Goals.FirstOrDefault(g => g.Goal == _defaultGoal);
            OnPropertyChanged(nameof(GoalText)); // обе цели могут быть вне трёх пресетов
        }
        CheckPendingHistory();
        Refresh();
    }

    /// <summary>Драйверы проверяются в составе анализа: если его ещё не было — запускаем.</summary>
    [RelayCommand]
    private async Task OpenDriversAsync()
    {
        if (Main.Session?.Profile is null)
        {
            await AnalyzeAsync();
            if (Main.Session?.Profile is null) return;
        }
        Main.Navigate(Main.Drivers);
    }

    // Текст и действие должны описывать один и тот же этап. A/B хранит фазу
    // отдельно: основная сессия может оставаться на этапе «Анализ».
    private static ResumeStep NextFor(TuneSession? s)
    {
        if (s is null or { Stage: SessionStage.Closed } or { Outcome: SessionOutcome.RolledBack }) return ResumeStep.None;
        if (s.AbTests.Any(a => a.Phase == AbPhase.AwaitRebootB)) return ResumeStep.RestartB;
        if (s.Stage == SessionStage.AwaitingReboot) return ResumeStep.Restart;
        if (s.AbTests.Any(a => a.Phase == AbPhase.MeasureB)) return ResumeStep.MeasureB;
        return s.Stage switch
        {
            SessionStage.MeasuredBefore => ResumeStep.Choose,
            SessionStage.Applied or SessionStage.VerifiedAfterReboot when
                s.FailedFixes.Count > 0 || s.PostReboot is { Healthy: false } => ResumeStep.Review,
            SessionStage.Applied or SessionStage.VerifiedAfterReboot when
                s.SkipMeasure || s.Before.Count == 0 || s.PostReboot is { Verified: 0 } => ResumeStep.History,
            SessionStage.Applied or SessionStage.VerifiedAfterReboot => ResumeStep.Measure,
            SessionStage.Compared or SessionStage.MeasuredAfter => ResumeStep.Compare,
            _ => ResumeStep.None,
        };
    }

    private static bool BlocksNewSession(ResumeStep step) =>
        step is ResumeStep.Restart or ResumeStep.RestartB or ResumeStep.MeasureB;

    // Сохранённый Outcome мог прийти из старой версии или неполной записи. Только страница
    // сравнения проверяет и статистику, и сопоставимость серий. Не запускаем её при загрузке окна:
    // для MeasuredAfter это могло бы записать решение без нажатия «Открыть сравнение».
    private (string Text, string Tone, bool History) ComparisonSummary(TuneSession s)
    {
        if (s.PostReboot is { SuggestRollback: true })
            return ("После изменений были сбои системы. Проверьте записи и возможность отката в «Истории».", Palette.Warn, true);
        if (s.FailedFixes.Count > 0 || s.PostReboot is { Healthy: false })
            return ("Подтверждены не все изменения. По этим замерам нельзя оценить эффект всего набора.", Palette.Warn, true);
        var comparison = Main.Compare is { IsAb: false } result ? result : null;
        if (s.Outcome == SessionOutcome.Unknown && (s.Notes.Any(n => n.StartsWith("Откат ", StringComparison.Ordinal))
            || s.Maximum && s.AutoMode && comparison?.Result.Overall == Verdict.Worse))
            return ("Полный откат не подтверждён. Проверьте оставшиеся записи в «Истории».", Palette.Warn, true);
        if (s.SkipMeasure || s.Before.Count < 2 || s.After.Count < 2)
            return ("Эффект не подтверждён. Нужны минимум два полных прогона и «до», и «после».", Palette.Neutral, false);
        if (comparison is null || s.Stage == SessionStage.MeasuredAfter)
            return ("Замеры сохранены. Откройте сравнение, чтобы проверить, можно ли судить об эффекте.", Palette.Neutral, false);
        if (!comparison.ShowVerdict)
            return ("Эффект не подтверждён. " + (comparison.NextStep ?? "Откройте сравнение и проверьте предупреждения."), Palette.Neutral, false);

        return (s.Outcome, comparison.Result.Overall) switch
        {
            (SessionOutcome.Improved, Verdict.Better) =>
                (s.Before[0].Source?.Trim().Equals("Opti.Bench", StringComparison.OrdinalIgnoreCase) == true
                    ? "Результат в 3D-тесте улучшился. Это не замер FPS в игре."
                    : "Результат улучшился в записанном игровом отрезке. Для сравнения нужна одна и та же сцена.", Palette.Good, false),
            (SessionOutcome.Worse, Verdict.Worse) =>
                ("В тесте стало хуже. Проверьте сравнение и возможность отката.", Palette.Warn, true),
            (SessionOutcome.NoEffect, Verdict.NoChange) =>
                ("Разница в пределах шума. Прирост скорости не подтверждён.", Palette.Neutral, false),
            _ => ("Сохранённая оценка не подтверждена. Проверьте данные в сравнении.", Palette.Neutral, false),
        };
    }

    private TuneSession? _checkedSession;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasUniversalSummary))]
    private string? _universalSummary;
    public bool HasUniversalSummary => UniversalSummary is not null;

    public void Refresh()
    {
        var s = Main.Session;
        if (!ReferenceEquals(s, _checkedSession)) _checkedSession = null;
        UniversalSummary = _checkedSession is not null || s?.Maximum == true
            ? UniversalOptimizationReview.From(s)?.Summary : null;
        var step = NextFor(s);
        WaitingForReboot = step is ResumeStep.Restart or ResumeStep.RestartB;
        CanStartNewSession = s is not { AutomaticApplyPending: true } && !BlocksNewSession(step);
        HasOpenSession = step != ResumeStep.None;
        SessionTone = step == ResumeStep.Review || WaitingForReboot ? Palette.Warn : Palette.Accent;
        OfferHistory = step is ResumeStep.Review or ResumeStep.MeasureB || WaitingForReboot;
        OpenSessionTitle = step switch
        {
            ResumeStep.RestartB => "A/B: нужна перезагрузка",
            ResumeStep.MeasureB => "A/B: нужен замер варианта B",
            ResumeStep.Restart => "Нужна перезагрузка",
            ResumeStep.Review => "Изменения требуют проверки",
            ResumeStep.History => "Сессия без сравнения",
            ResumeStep.Compare when s?.Stage == SessionStage.Compared => "Результат последнего теста",
            _ => "Незавершённая сессия",
        };
        ContinueText = step switch
        {
            ResumeStep.Compare => "Открыть сравнение",
            ResumeStep.Restart or ResumeStep.RestartB => "Как продолжить",
            ResumeStep.MeasureB => "К замеру B",
            ResumeStep.Review => "Посмотреть замечания",
            ResumeStep.History => "Открыть историю",
            _ => "Продолжить",
        };
        OpenSessionText = s is null ? null : step switch
        {
            ResumeStep.Choose => "Замер «до» готов. Теперь можно выбрать исправления.",
            ResumeStep.RestartB => "Для замера B перезагрузите ПК, когда будет удобно. Отменить изменения можно в «Истории».",
            ResumeStep.MeasureB => "Завершите проверку или откатите изменения в «Истории» перед новой оптимизацией.",
            ResumeStep.Restart when s.FailedFixes.Count > 0 => "Не все изменения подтверждены. Посмотрите замечания перед перезагрузкой.",
            ResumeStep.Restart => "Сохраните работу и перезагрузите ПК, когда будет удобно. До этого новую проверку запустить нельзя.",
            ResumeStep.Review when s.PostReboot is { SuggestRollback: true } => "После изменений были сбои системы. Проверьте отчёт и рассмотрите откат.",
            ResumeStep.Review when s.PostReboot is { Healthy: false } => "После перезагрузки не удалось подтвердить все изменения. Проверьте подробности.",
            ResumeStep.Review => "Не все исправления удалось применить и подтвердить. Проверьте подробности.",
            ResumeStep.History when s.SkipMeasure => "Замер пропущен. Эффект изменений не проверен. Отчёт доступен в «Истории».",
            ResumeStep.History when s.Before.Count == 0 => "Замера «до» не было. Эффект не проверен. Отчёт доступен в «Истории».",
            ResumeStep.History => "Нет записей для сравнения. Отчёт доступен в «Истории».",
            ResumeStep.Measure => "Можно выполнить замер «после» в тех же условиях, что и «до».",
            _ => null,
        };
        if (step == ResumeStep.Compare && s is not null) (OpenSessionText, SessionTone, OfferHistory) = ComparisonSummary(s);
        if (s is not null && step is ResumeStep.Measure or ResumeStep.MeasureB &&
            (s.MeasureMode is not (MeasureMode.Synthetic or MeasureMode.Game) || !Main.Services.IsModeAvailable(s.MeasureMode)))
        {
            OpenSessionText = "Исходный режим замера недоступен. Другой тест не подтвердит эффект. Проверьте записи в «Истории».";
            ContinueText = "Проверить режим";
            OfferHistory = true;
            SessionTone = Palette.Warn;
        }
        LastAnalysisText = null; LastAnalysisHint = null;
        if (s?.Profile is not null && s.Findings is { } fs)
        {
            int crit = fs.Count(f => f.Severity == Opti.Core.Findings.Severity.Critical);
            int imp = fs.Count(f => f.Severity == Opti.Core.Findings.Severity.Important);
            int adv = fs.Count(f => f.Severity == Opti.Core.Findings.Severity.Advice);
            var parts = new List<string>();
            if (crit > 0) parts.Add($"{crit} {AnalysisViewModel.Plural(crit, "критичная", "критичные", "критичных")}");
            if (imp > 0) parts.Add($"{imp} {AnalysisViewModel.Plural(imp, "важная", "важные", "важных")}");
            if (adv > 0) parts.Add($"{adv} {AnalysisViewModel.Plural(adv, "совет", "совета", "советов")}");
            bool incomplete = s.Profile.CollectorErrors.Count > 0;
            LastAnalysisText = "Анализ этой сессии: " + (incomplete ? "проверка неполная" : parts.Count == 0 ? "находок не записано" : string.Join(", ", parts));
            var top = fs.OrderByDescending(f => f.Severity).FirstOrDefault();
            LastAnalysisHint = incomplete
                ? (parts.Count == 0 ? "" : string.Join(", ", parts) + ". ") + "В отчёте указано, что проверить не удалось."
                : top is null ? null : "Главное: " + top.Title;
        }
        try
        {
            int active = Main.Services.Journal.GetAll().Where(r => !r.RolledBack).Select(r => r.FixId).Distinct().Count();
            ActiveChangesText = active == 0 ? null
                : $"В журнале Opti: {active} {AnalysisViewModel.Plural(active, "исправление", "исправления", "исправлений")}";
        }
        catch { ActiveChangesText = null; }
        CheckDrift();
        RefreshPrimaryAction();
    }

    /// <summary>Сверяет журнал с текущим состоянием. Не определяет, кто или что изменило настройку.</summary>
    public void CheckDrift()
    {
        try
        {
            var svc = new Opti.Fixes.Services.DriftService(Main.Services.Workflow.BackendsForRollback, Main.Services.Journal);
            _drift = svc.Check();
            _driftReviewIncomplete = svc.UnreadableCount > 0;
            var notes = new List<string>();
            if (_drift.Count > 0)
                notes.Add($"Подтверждённых отклонений: {_drift.Count}. {string.Join(", ", _drift.Select(d => Short(d.Record)).Distinct().Take(3))}.");
            if (svc.PowerPolicyReviewCount > 0)
                notes.Add($"Требуется ручная проверка политики питания: {svc.PowerPolicyReviewCount}. Общая команда её не восстановит.");
            if (svc.ObsCompatibilityReviewCount > 0)
                notes.Add($"Требуется ручная проверка совместимости OBS: {svc.ObsCompatibilityReviewCount}. Общая команда не переписывает флаги.");
            if (svc.BcdReviewCount > 0)
                notes.Add($"Требуется ручная проверка параметров загрузки (BCD): {svc.BcdReviewCount}. Общая команда их не меняет.");
            if (svc.MpoReviewCount > 0)
                notes.Add($"Требуется ручная проверка графического параметра MPO: {svc.MpoReviewCount}. Общая команда его не меняет.");
            if (svc.AppGpuReviewCount > 0)
                notes.Add($"Требуется ручная проверка выбора GPU для приложений: {svc.AppGpuReviewCount}. Общая команда не переписывает настройки приложений.");
            if (svc.MenuDelayReviewCount > 0)
                notes.Add($"Требуется ручная проверка задержки меню Windows: {svc.MenuDelayReviewCount}. Общая команда её не меняет.");
            if (svc.MinimizeReviewCount > 0)
                notes.Add($"Требуется ручная проверка анимации сворачивания: {svc.MinimizeReviewCount}. Общая команда её не меняет.");
            if (svc.TaskViewReviewCount > 0)
                notes.Add($"Требуется ручная проверка кнопки представления задач: {svc.TaskViewReviewCount}. Общая команда её настройку не меняет.");
            if (svc.QuickAccessReviewCount > 0)
                notes.Add($"Требуется ручная проверка настроек быстрого доступа Проводника: {svc.QuickAccessReviewCount}. Общая команда их не меняет.");
            if (svc.ExplorerFullPathReviewCount > 0)
                notes.Add($"Требуется ручная проверка показа полного пути Проводника: {svc.ExplorerFullPathReviewCount}. При демонстрации экрана имена папок могут быть видны. Общая команда не включает показ.");
            if (svc.AccessibilityHotkeysReviewCount > 0)
                notes.Add($"Требуется ручная проверка горячих клавиш специальных возможностей: {svc.AccessibilityHotkeysReviewCount}. Общая команда их не меняет.");
            if (svc.UnreadableCount > 0)
                notes.Add($"Не удалось проверить настроек: {svc.UnreadableCount}. Это не подтверждённые отклонения.");
            // Отличие от записи Opti не является приглашением вернуть стандартные значения.
            // При исключительно таком наблюдении показываем спокойную информационную карточку.
            DriftTone = notes.Count == 0 && svc.BaselineReviewCount > 0 ? Palette.Neutral : Palette.Warn;
            if (svc.BaselineReviewCount > 0)
                notes.Add($"Настройки реестра или файла подкачки отличаются от записанных Opti: {svc.BaselineReviewCount}. Текущие значения оставлены без изменений. Общая команда их не восстанавливает.");
            DriftText = notes.Count > 0 ? string.Join(" ", notes) : null;
        }
        catch
        {
            _drift = Array.Empty<Opti.Fixes.Services.DriftItem>();
            _driftReviewIncomplete = true;
            DriftTone = Palette.Warn;
            DriftText = "Не удалось прочитать журнал для проверки настроек.";
        }
        OnPropertyChanged(nameof(HasDriftChanges));
        NotifyAttentionChanged();
        RestoreDriftCommand.NotifyCanExecuteChanged();
        RefreshPrimaryAction();
    }

    private string Short(Opti.Core.Fixes.ChangeRecord r)
    {
        var t = Opti.Core.Fixes.FixIds.Title(r.FixId);
        return t != r.FixId ? t : Main.Services.Workflow.Catalog.FirstOrDefault(f => f.Id == r.FixId)?.Title ?? t;
    }

    private bool CanRestoreDrift() => CanAnalyzeCore() && !Main.QuickMonitor.IsRunning && HistoryIssue is null && HasDriftChanges;

    [RelayCommand(CanExecute = nameof(CanRestoreDrift))]
    private void RestoreDrift()
    {
        if (!CanRestoreDrift()) return;
        try
        {
            var svc = new Opti.Fixes.Services.DriftService(Main.Services.Workflow.BackendsForRollback, Main.Services.Journal);
            var result = svc.RestoreWithResult(_drift);
            var notes = new List<string>();
            if (result.Restored > 0) notes.Add($"Подтверждено восстановление настроек: {result.Restored}.");
            if (result.AlreadyMatched > 0) notes.Add($"При проверке совпало без записи: {result.AlreadyMatched}.");
            if (result.Unconfirmed > 0) notes.Add($"Не подтверждено: {result.Unconfirmed}.");
            Main.ShowMessage(string.Join(" ", notes), error: result.Unconfirmed > 0);
        }
        catch { Main.ShowMessage("Не удалось подтвердить восстановление настроек.", error: true); }
        CheckDrift();
    }

    // Новая сессия не должна подменять ту, которая продолжится после входа в Windows.
    private bool CanAnalyzeCore() => IsIdle && !Main.History.IsBusy && Main.Session is not { AutomaticApplyPending: true } &&
        !BlocksNewSession(NextFor(Main.Session));
    private bool CanAnalyze() => CanAnalyzeCore() && !Main.QuickMonitor.IsRunning && !HasUnresolvedDriftReview &&
        !Main.QuickMonitor.HasTrialRecoveryAttention;
    internal void OnMonitoringChanged()
    {
        OnPropertyChanged(nameof(IsIdle));
        AnalyzeCommand.NotifyCanExecuteChanged();
        OptimizeCommand.NotifyCanExecuteChanged();
        MaximumCommand.NotifyCanExecuteChanged();
        RestoreDriftCommand.NotifyCanExecuteChanged();
        RefreshPrimaryAction();
    }
    private bool CanOptimize() => CanAnalyze() && HistoryIssue is null;
    private bool CanOptimizeNewPlan() => CanOptimize() && !RequiresAttentionForNewPlan;

    [RelayCommand(CanExecute = nameof(CanAnalyze))]
    private Task AnalyzeAsync() => RunAsync(HomeAction.Analyze);

    /// <summary>Прежний короткий цикл без дополнительных настроек, оставлен для совместимости.</summary>
    [RelayCommand(CanExecute = nameof(CanOptimizeNewPlan))]
    private Task OptimizeAsync() => RunAsync(HomeAction.Optimize);

    /// <summary>«Оптимизировать ПК»: анализ, тест, рекомендованные исправления и обратимые настройки, повторный тест.</summary>
    [RelayCommand(CanExecute = nameof(CanOptimizeNewPlan))]
    private Task MaximumAsync() => RunAsync(HomeAction.Maximum);

    /// <summary>One read-only follow-up on the original Home context. No active probes, measures or changes.
    /// A navigation/session change or pending recovery makes it ineligible, leaving the independent observation intact.</summary>
    internal async Task<(TuneSession Session, Opti.Analysis.AnalysisResult Analysis)?> ReadMonitoringPlanAsync(TuneSession? expectedOwner, CancellationToken token, bool brainReviewOnly = false)
    {
        if (!Main.CanPrepareMonitoringPlan(expectedOwner) || !CanAnalyzeCore() || !Main.QuickMonitor.MonitoringPlanAllowed) return null;
        CheckPendingHistory();
        if (RequiresAttentionForNewPlan || !Main.QuickMonitor.MonitoringPlanAllowed || token.IsCancellationRequested || !RepeatPlanCustodyCurrent(expectedOwner)) return null;
        var goal = Main.SelectedGoal;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        _cts = cts;
        IsAnalyzing = true;
        try
        {
            var progress = new Progress<string>(_ => { }); // Status is owned by the shared monitor, not raw collector text.
            var result = await Main.Services.AnalyzeForMonitoringAsync(progress, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (result is null || Main.CurrentPage != this || !ReferenceEquals(Main.Session, expectedOwner) ||
                expectedOwner is { AutomaticApplyPending: true } ||
                BlocksNewSession(NextFor(expectedOwner)) || Main.History.IsBusy) return null;
            CheckPendingHistory();
            if (RequiresAttentionForNewPlan || !Main.QuickMonitor.MonitoringPlanAllowed || !RepeatPlanCustodyCurrent(expectedOwner)) return null;
            cts.Token.ThrowIfCancellationRequested();
            var session = Main.Services.Workflow.StartSession(result, goal, monitoringReviewOnly: true, brainReviewOnly: brainReviewOnly);
            Main.QuickMonitor.RegisterReviewOwner(session);
            _checkedSession = session;
            Main.Session = session;
            Main.Analysis.Load(session, result.Timings.Select(t => t.Error is null ? null : $"{t.Name}: {t.Error}").OfType<string>().ToList());
            // A compound monitor publishes exactly one terminal DEV snapshot with this accepted analysis.
            return (session, result);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { return null; }
        catch (Exception) { return null; } // the passive result remains usable, no raw error forwarded
        finally { _cts = null; IsAnalyzing = false; }
    }

    private async Task RunAsync(HomeAction action)
    {
        CheckPendingHistory();
        if (!CanAnalyze() || action != HomeAction.Analyze && !CanOptimizeNewPlan()) return;
        var owner = Main.Session;
        var goal = Main.SelectedGoal;
        bool maximum = action == HomeAction.Maximum;
        bool handedOff = false;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsAnalyzing = true;
        try
        {
            if (maximum) Main.Services.KeepAwake(true);
            int step = 0, total = Main.Services.AnalysisStepCount;
            ProgressValue = 0;
            ProgressText = action == HomeAction.Analyze ? "Проверяю ПК без изменений…" : "Проверяю ПК перед тестом…";
            var progress = new Progress<string>(name =>
            {
                if (_cts != cts || cts.IsCancellationRequested) return;
                step++;
                ProgressValue = Math.Min(step, Math.Max(1, total));
                ProgressText = total > 0 ? $"Шаг {Math.Min(step, total)} из {total}: {name}…" : $"Собираю данные: {name}…";
            });
            var result = await Main.Services.AnalyzeAsync(progress, cts.Token);
            // Уже запущенные сборщики Windows могут завершиться штатно даже после отмены.
            cts.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(Main.Session, owner) || owner is { AutomaticApplyPending: true } ||
                BlocksNewSession(NextFor(owner)) || Main.History.IsBusy) return;
            CheckPendingHistory();
            if (action != HomeAction.Analyze && RequiresAttentionForNewPlan) return;
            if (HasUnresolvedDriftReview || Main.QuickMonitor.HasTrialRecoveryAttention) return; // diagnostics use the independent monitoring route without replacing the prior owner
            // Нельзя затмить ожидающую восстановления сессию новым сохранением. Такой отчёт
            // доступен только для чтения и не может перейти к применению из раздела «Анализ».
            var session = HistoryIssue is null ? Main.Services.Workflow.StartSession(result, goal)
                : new TuneSession { Profile = result.Profile, Findings = result.Findings, Goal = goal, Stage = SessionStage.Closed };
            _checkedSession = session;
            Main.Session = session;
            Main.Analysis.Load(session, result.Timings.Select(t => t.Error is null ? null : $"{t.Name}: {t.Error}").OfType<string>().ToList());
#if DEV
            DevCompletion.Analysis(Main.Services, result);
#endif
            if (action == HomeAction.Analyze)
            {
                Main.Navigate(Main.Analysis);
                if (HistoryIssue is not null) Main.ShowMessage("Отчёт доступен только для просмотра и не сохранён. Проверьте историю на главной.");
                return;
            }

            if (UniversalOptimizationReview.From(session)?.PauseReason is { } reason)
            {
                Main.Navigate(Main.Analysis);
                Main.ShowMessage("Настройки не изменены. " + reason);
                return;
            }

            var fixes = Main.RecommendedFixes(session);
            if (!maximum && fixes.Count == 0)
            {
                Main.Navigate(Main.Analysis);
                Main.ShowMessage("Автоматически исправлять нечего. Советы доступны в отчёте.");
                return;
            }
            // Не подменяем автоматический тест записью кадров чужого процесса.
            if (!Main.Services.IsModeAvailable(MeasureMode.Synthetic))
            {
                Main.Navigate(Main.Analysis);
                Main.ShowMessage("Встроенный 3D-тест недоступен. Настройки не изменены.", error: true);
                return;
            }
            session.AutoFixIds = fixes.Select(f => f.Id).ToList();
            session.Maximum = maximum;
            session.SkipMeasure = false;
            session.MeasureRuns = 2;
            session.MeasureDurationSec = 20;
            await Main.RunAutoFlowAsync(session);
            handedOff = true;
        }
        catch (OperationCanceledException) { Main.ShowMessage("Проверка отменена. Настройки не изменены."); }
        catch (Exception ex)
        {
            Main.ShowMessage((action == HomeAction.Analyze ? "Проверка не удалась: " : "Не удалось запустить оптимизацию: ") + ex.Message, error: true);
        }
        finally
        {
            _cts = null;
            ProgressText = null;
            IsAnalyzing = false;
            if (maximum && !handedOff) Main.Services.KeepAwake(false);
        }
    }

    [RelayCommand]
    private void CancelAnalysis()
    {
        if (_cts is not { IsCancellationRequested: false } cts) return;
        cts.Cancel();
        ProgressText = "Останавливаю проверку. Настройки не изменятся.";
    }

    [RelayCommand]
    private void ContinueSession()
    {
        var s = Main.Session;
        if (s is null || !IsIdle || Main.History.IsBusy) return;
        CheckPendingHistory();
        if (HistoryIssue is not null) return;
        var step = NextFor(s);
        switch (step)
        {
            case ResumeStep.Choose:
                Main.Strategy.Load(s);
                Main.Navigate(Main.Strategy);
                break;
            case ResumeStep.Restart:
            case ResumeStep.RestartB:
                // Только показать варианты. Перезапуск — отдельное, явное действие пользователя.
                Main.Navigate(new ApplyViewModel(Main, report: null, abMode: step == ResumeStep.RestartB)
                {
                    Headline = "Нужна перезагрузка",
                    RebootRequired = true,
                    NextText = step == ResumeStep.RestartB
                        ? "Вариант B записан, но ещё не подтверждён. Сохраните работу и перезагрузите ПК для второго замера. Оценки эффекта пока нет. Для отмены откройте «Историю»; после входа при необходимости запустите Opti вручную."
                        : "Сохраните работу. Можно перезагрузить ПК сейчас или позже самостоятельно. Если после входа Opti не откроется, запустите его вручную.",
                });
                break;
            case ResumeStep.Review:
                var review = new ApplyViewModel(Main, report: null)
                {
                    Headline = "Не все изменения подтверждены.",
                    NextText = s.SkipMeasure || s.Before.Count == 0
                        ? "Сравнения не будет. Подробности доступны в «Истории»."
                        : "Проверьте замечания. Замер «после» будет только ориентировочным.",
                };
                if (s.PostReboot is { } check) review.FillPostReboot(check);
                Main.Navigate(review);
                break;
            case ResumeStep.History:
                OpenHistory();
                break;
            case ResumeStep.MeasureB:
            case ResumeStep.Measure:
                var after = step == ResumeStep.MeasureB ? MeasureViewModel.ForAbB(Main) : MeasureViewModel.ForAfter(Main);
                if (!after.SelectedMode.Available || after.SelectedMode.Mode != s.MeasureMode)
                    Main.ShowMessage("Исходный режим замера недоступен. Для сравнения нужен тот же тест, что и до изменений.", error: true);
                else Main.Navigate(after);
                break;
            case ResumeStep.Compare:
                Main.ShowCompare(CompareViewModel.ForSession(Main, s));
                break;
        }
    }
}
