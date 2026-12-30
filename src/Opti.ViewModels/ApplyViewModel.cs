using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Services;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed record ApplyOverviewItem(string Label, string Summary)
{
    public string? MoreNames { get; init; }
}

public sealed partial class ApplyViewModel : PageViewModel
{
    private readonly bool _abMode;
    private readonly TuneSession? _session;
    private readonly object? _reviewedApplyToken;
    private readonly bool _exactSingleGameGpuReceipt;
    private readonly bool _guidedContinueOffered;

    public ApplyViewModel(MainViewModel main, ApplyReport? report, bool abMode = false) : base(main)
    {
        _abMode = abMode;
        _session = abMode || report is null || report.SessionId == main.Session?.Id ? main.Session : null;
        _reviewedApplyToken = abMode ? null : main.QuickMonitor.ExactReviewedApplyToken(_session,report);
        _exactSingleGameGpuReceipt = main.QuickMonitor.IsExactBrainSingleGameReceipt(_session,_reviewedApplyToken);
        if (report is null)
        {
            // После «Позже» и перезапуска исходного ApplyReport уже нет. Проверка
            // записанных значений не охватывает исправления, которые не удалось записать.
            if (!abMode && _session is { FailedFixes.Count: > 0 })
                Log.Add(new LogItem { Title = "Замечания при применении", Status = "нужна проверка",
                    Color = Palette.Warn, Details = _session.FailedFixes.Distinct().ToList() });
            return;
        }
        RestorePoint = report.RestorePoint is not null ? $"Точка восстановления создана: {report.RestorePoint}" : report.RestorePointWarning;
        RebootRequired = report.RebootRequired;
        _guidedContinueOffered = !abMode && !RebootRequired && _session is { } owner && HistoryOnly &&
            main.QuickMonitor.CanContinueAfterConfirmedBrainApply(owner,_reviewedApplyToken);
        // An unavailable journal marker is separate from the observed setting and from rollback.
        ReadbackEvidenceNotice = !_abMode && _session is not null ? report.ReadbackEvidenceWarning : null;
        foreach (var r in report.Results)
        {
            var fix = Main.Services.Workflow.Catalog.FirstOrDefault(f => f.Id == r.FixId);
            var (status, color) = r.Outcome switch
            {
                FixOutcome.Failed when r.CompensationIncomplete => ("откат не завершён", Palette.Bad),
                FixOutcome.Failed => ("не применилось", Palette.Bad),
                FixOutcome.Unverified or FixOutcome.Applied when NeedsReview(r) => ("ожидает проверки", Palette.Warn),
                FixOutcome.Applied when fix?.RequiresReboot == true =>
                    ("записано, проверка после перезагрузки", Palette.Accent),
                FixOutcome.Applied => ("применено", Palette.Good),
                FixOutcome.NothingToChange => ("без записи новых значений", Palette.Neutral),
                _ => ("пропущено", Palette.Neutral),
            };
            Log.Add(new LogItem
            {
                Title = PresentedFixTitle(r.FixId,fix?.Title ?? r.FixId),
                Status = status,
                Color = color,
                Details = (r.Error is not null ? new[] { "Причина: " + r.Error } : Array.Empty<string>())
                    .Concat(r.Unverified.Select(c => $"Не удалось подтвердить повторным чтением: {c.Type} {c.Target}"))
                    .Concat(r.Changes.Select(c => $"{c.Type} {c.Target}: {c.Previous ?? c.Before} → {c.After}")).ToList(),
            });
        }
        if (!_abMode && _session?.MaxSteps is { } extra)
            foreach (var step in extra) Log.Add(MaxRunViewModel.ToItem(step));
        Headline = report.Results.Any(r => r.CompensationIncomplete) ? "Откат после ошибки не завершён. Проверьте записи в «Истории»."
            : Log.Any(item => item.Color is Palette.Bad or Palette.Warn)
            ? "Не все изменения подтверждены. Проверьте подробности ниже."
            : Log.Any(item => item.Color is Palette.Good or Palette.Accent) ? "Изменения записаны." : "На этом этапе Opti не менял настройки.";
        NextText = _session is null && Main.Session is not null
            ? "Этот отчёт относится к другой сессии. Найдите её в «Истории» перед продолжением или откатом."
            : RebootRequired && _abMode ? "Вариант B записан, но ещё не подтверждён. После перезагрузки повторите тот же тест. Оценки эффекта пока нет. Если не хотите продолжать, выберите «Позже» и проверьте откат в «Истории»."
            : RebootRequired ? "Для части изменений нужна перезагрузка. Сохраните работу. Перезагрузить компьютер можно сейчас или позже."
            : _guidedContinueOffered ? "Настройки подтверждены повторным чтением. Прирост FPS не измерен. Дальше — анализ только для чтения; история доступна отдельно."
            : HistoryOnly ? "Сравнения не будет. Эффект изменений не проверен. Отчёт доступен в «Истории»."
            : _abMode ? "Теперь замер варианта B в тех же условиях." : "Теперь замер «после» в тех же условиях.";
    }

    internal static bool NeedsReview(FixApplyResult result) =>
        result.Outcome == FixOutcome.Unverified || result.Unverified.Count > 0 || result.CompensationIncomplete;

    public override string Title => _abMode ? "A/B: вариант B" : "Применение";
    public string? ReadbackEvidenceNotice { get; }
    /// <summary>Scheduling is independent of writing/verification of the setting, and no future launch is guaranteed.</summary>
    public string? ResumeScheduleNotice
    {
        get
        {
            if (!RebootRequired || _session is not { } s || !ReferenceEquals(Main.Session,s) ||
                s.Stage != SessionStage.AwaitingReboot && !s.AbTests.Any(a => a.Phase == AbPhase.AwaitRebootB)) return null;
            const string manual = " После перезагрузки откройте Opti вручную, если окно не появилось. Не применяйте настройки повторно.";
            var r = s.ResumeTaskScheduleReceipt;
            return r is { Operation: ResumeTaskOperation.Schedule, Outcome: ResumeTaskOutcome.Scheduled, Phase: ResumeTaskPhase.Readback, NativeCode: null, Mismatch: ResumeTaskMismatch.None }
                ? "Запись продолжения подтверждена; это не гарантия будущего запуска." + manual
                : r is { Operation: ResumeTaskOperation.Schedule, Outcome: ResumeTaskOutcome.PendingStateMismatch }
                    ? "Сохранённая сессия изменилась. Сначала проверьте записи в «Истории». Не применяйте настройки повторно."
                    : r is { Operation: ResumeTaskOperation.Schedule, Outcome: ResumeTaskOutcome.RegistrationUnconfirmed,
                            Phase: ResumeTaskPhase.Input, NativeCode: null, Mismatch: ResumeTaskMismatch.None }
                        ? "Автоматическое создание задачи продолжения отключено в этой сборке. Существующая запись не проверялась." + manual
                        : r is { Operation: ResumeTaskOperation.Schedule, Outcome: ResumeTaskOutcome.AlreadyPresent or ResumeTaskOutcome.IdentityMismatch }
                            ? "Принадлежность существующей записи этому продолжению не подтверждена. Opti её не перезаписывал." + manual
                            : r is { Operation: ResumeTaskOperation.Schedule, Outcome: ResumeTaskOutcome.NotRequested }
                                ? "Автоматический запуск не запрошен." + manual
                                : r is { Operation: ResumeTaskOperation.Schedule, Outcome: ResumeTaskOutcome.PermissionDenied }
                                    ? "Автоматическое продолжение не подтверждено. Планировщик Windows отказал в доступе." + manual
                                    : "Автоматическое продолжение не подтверждено." + manual;
        }
    }
    public ObservableCollection<ApplyOverviewItem> Overview { get; } = new();
    public ObservableCollection<LogItem> Log { get; } = new();
    public ObservableCollection<LogItem> PostRebootItems { get; } = new();
    [ObservableProperty] private string? _headline;
    [ObservableProperty] private string? _restorePoint;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(RebootNowCommand))] [NotifyPropertyChangedFor(nameof(ResumeScheduleNotice))] private bool _rebootRequired;
    [ObservableProperty] private string? _nextText;
    [ObservableProperty] private bool _suggestRollback;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(RollbackCommand))] private int _pendingCount;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(RollbackCommand), nameof(RebootNowCommand))] private bool _isIdle = true;
    public PostRebootReport? PostReboot { get; set; }
    private bool IsCurrent => Main.CurrentPage == this && _session is not null && ReferenceEquals(Main.Session, _session);
    private bool HistoryOnly => !_abMode && (_session is { SkipMeasure: true } or { Before.Count: 0 }
        || PostReboot is { Healthy: true, Verified: 0 });
    internal bool GuidedContinueOffered => _guidedContinueOffered;
    public string ContinueText => _guidedContinueOffered && !RebootRequired ? "Продолжить оптимизацию" : HistoryOnly ? "Открыть историю" : "Продолжить";

    private string PresentedFixTitle(string id,string catalogTitle) => QuickMonitorViewModel.ReceiptFixTitle(id,catalogTitle,
        !_abMode && _session?.BrainReviewOnly==true,_exactSingleGameGpuReceipt);

    // Рекомендация откатить и возможность отката — разные вещи. Даже без замера
    // у сессии могут оставаться записи, в том числе после отложенной перезагрузки.
    private ChangeRecord[] PendingRecords()
    {
        var records = Main.Services.Journal.GetAll().Where(r => !r.RolledBack && TuneWorkflow.OwnsChange(_session!, r)).ToArray();
        PendingCount = records.Length;
        return records;
    }

    private long[] PendingIds() => PendingRecords().Select(r => r.Id).Order().ToArray();

    public override void OnShown()
    {
        OnPropertyChanged(nameof(ResumeScheduleNotice));
        PendingCount = 0;
        Overview.Clear();
        if (!IsCurrent || _abMode) return;
        ChangeRecord[] pending = [];
        try { pending = PendingRecords(); }
        catch (Exception ex) { Main.ShowMessage("Не удалось проверить журнал для отката: " + ex.Message, error: true); }
        if (_session is not { } s) return;
        // Не считаем запрос на применение, пустую операцию или запись A/B подтверждённым изменением.
        if (PostReboot is null && PendingCount > 0)
        {
            var ids = pending.Where(r => r.SessionId == s.Id).Select(r => r.FixId).ToHashSet();
            var recorded = Main.Services.Workflow.Catalog.Where(f => ids.Contains(f.Id)).ToList();
            var immediate = recorded.Where(f => !f.RequiresReboot && s.AppliedFixIds.Contains(f.Id)).Select(f => PresentedFixTitle(f.Id,f.Title));
            if (s is { Maximum: true, MaxSteps: [{ Tone: Palette.Good }] })
                immediate = immediate.Concat(TweakCatalog.All.Where(t => ids.Contains(t.FixId) &&
                    t.ApplyMode == TweakApplyMode.Immediate && t.Category == TweakCategory.Gaming).Select(t => t.Title));
            AddOverview("Без перезагрузки", immediate, catalogTitles: true);
            if (RebootRequired)
                AddOverview("Проверим после перезагрузки", recorded.Where(f => f.RequiresReboot).Select(f => PresentedFixTitle(f.Id,f.Title)), catalogTitles: true);
        }
        AddOverview("Только вручную", s.Findings.Where(f => f.FixIds.Count == 0 && f.ManualSteps.Count > 0)
            .OrderByDescending(f => f.Severity).Select(f => f.Title), " Шаги — в отчёте.");
    }

    private void AddOverview(string label, IEnumerable<string> items, string hint = "", bool catalogTitles = false)
    {
        var names = items.Distinct().ToArray();
        if (names.Length == 0) return;
        var summary = string.Join("; ", names.Take(2)) + (names.Length > 2 ? $"; ещё {names.Length - 2}" : "");
        Overview.Add(new ApplyOverviewItem(label, summary.TrimEnd('.') + "." + hint)
        {
            // После «Позже» исходного отчёта может не быть. Раскрываем только названия из каталогов,
            // не адреса и значения журнала, не свободный текст диагностических находок.
            MoreNames = catalogTitles && names.Length > 2
                ? string.Join(Environment.NewLine, names.Skip(2).Select(name => "• " + name)) : null,
        });
    }

    public void FillPostReboot(PostRebootReport check)
    {
        PostReboot = check;
        OnPropertyChanged(nameof(ContinueText));
        PostRebootItems.Clear();
        Headline = "Перезагрузка выполнена. Самопроверка:";
        RebootRequired = false;
        bool previousIssues = _session is { FailedFixes.Count: > 0 };
        bool hasIssues = !check.Healthy || previousIssues;
        PostRebootItems.Add(new LogItem
        {
            Title = $"Подтверждено изменений: {check.Verified}",
            Status = hasIssues ? "есть замечания" : check.Verified == 0 ? "нет активных записей" : "всё в порядке",
            Color = hasIssues ? Palette.Warn : check.Verified == 0 ? Palette.Neutral : Palette.Good,
        });
        foreach (var n in check.NotApplied) PostRebootItems.Add(new LogItem { Title = "Не применилось", Status = n, Color = Palette.Warn });
        foreach (var error in check.ReadErrors) PostRebootItems.Add(new LogItem { Title = "Проверка недоступна", Status = error, Color = Palette.Warn });
        foreach (var c in check.Crashes) PostRebootItems.Add(new LogItem { Title = $"Сбой системы {c.Time.LocalDateTime:dd.MM HH:mm}", Status = $"событие {c.EventId} ({c.Source})", Color = Palette.Bad });
        SuggestRollback = check.SuggestRollback;
        NextText = check.SuggestRollback ? "После изменений были сбои системы. Рекомендуется откатить."
            : !check.Healthy ? "Не все изменения удалось проверить. Автоматический замер приостановлен."
            : HistoryOnly
                ? "Замера «после» не будет. Отчёт доступен в «Истории»."
                : previousIssues ? "При применении были замечания. Замер «после» будет только ориентировочным."
                : "Теперь замер «после» в тех же условиях, что и «до».";
    }

    private bool CanReboot() => IsIdle && RebootRequired && IsCurrent;

    [RelayCommand(CanExecute = nameof(CanReboot))]
    private async Task RebootNowAsync()
    {
        if (!CanReboot()) return;
        IsIdle = false;
        try
        {
            if (!await Main.Services.ConfirmAsync("Перезагрузить компьютер сейчас?", "Открытые программы закроются. Убедитесь, что сохранили работу.")) return;
            if (RebootRequired && IsCurrent) Main.Services.RestartComputer();
        }
        finally { IsIdle = true; }
    }

    [RelayCommand] private void RebootLater()
    {
        if (CanReboot()) Main.Navigate(Main.Home);
    }

    [RelayCommand]
    private async Task ContinueAsync()
    {
        if (!IsCurrent || !IsIdle) return;
        var s = _session!;
        if (_abMode) { Main.Navigate(MeasureViewModel.ForAbB(Main)); return; }
        if (RebootRequired) return;
        if (_guidedContinueOffered)
        {
            // Preserve the intent of the displayed successful-receipt action. If
            // its context changed, do not close, reapply or start a stale scan.
            if (Main.History.IsBusy || !Main.CanBeginMonitoring() || Main.QuickMonitor.IsTrialActive)
            {
                Main.ShowMessage("Сначала завершите текущую операцию. Настройки не изменены.");
                return;
            }
            bool live = Main.QuickMonitor.CanContinueAfterConfirmedBrainApply(s,_reviewedApplyToken);
            Main.Navigate(Main.Home);
            if (live && ReferenceEquals(Main.Session,s) && Main.Home.PrimaryAction is
                { Kind:HomeViewModel.PrimaryKind.ContinueAnalyze, Owner:var owner, Receipt:var token } next &&
                ReferenceEquals(owner,s) && ReferenceEquals(token,_reviewedApplyToken) &&
                Main.QuickMonitor.CanContinueAfterConfirmedBrainApply(s,token) &&
                Main.Home.ExecutePrimaryCommand.CanExecute(next))
                await Main.Home.ExecutePrimaryCommand.ExecuteAsync(next);
            else Main.ShowMessage("Состояние результата изменилось. Посмотрите обновлённый следующий шаг; настройки не изменены.");
            return;
        }
        if (HistoryOnly)
        {
            // Close ставит Closed до сохранения. При конфликте не скрываем незавершённую проверку.
            var stage = s.Stage;
            try { Main.Services.Workflow.Close(s); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                or InvalidDataException or System.Text.Json.JsonException or ArgumentException or NotSupportedException
                or System.Security.SecurityException)
            {
                if (!IsCurrent) return;
                if (s.Stage == SessionStage.Closed) s.Stage = stage;
                Main.ShowMessage("Не удалось подтвердить завершение сессии. Проверьте записи в разделе «История».", error: true);
                return;
            }
            Main.ShowMessage("Сравнение не выполнялось. Отчёт можно открыть в «Истории».");
            Main.Navigate(Main.History);
            return;
        }
        Main.Navigate(MeasureViewModel.ForAfter(Main, auto: s.AutoMode && s.FailedFixes.Count == 0 && PostReboot is not { Healthy: false }));
    }

    private bool CanRollback() => IsIdle && IsCurrent && !_abMode && !Main.History.IsBusy && PendingCount > 0;

    [RelayCommand(CanExecute = nameof(CanRollback))]
    private async Task RollbackAsync()
    {
        if (!CanRollback()) return;
        IsIdle = false;
        try
        {
            var s = _session!;
            var selected = PendingIds();
            if (selected.Length == 0) { Main.ShowMessage("Нет записей для отката."); return; }
            var wf = Main.Services.Workflow;
            RollbackReport r;
            if (s.MonitoringReviewOnly)
            {
                // The new guided flow binds rollback to the exact immutable set reviewed by the user,
                // using the existing compare rollback custody check rather than reselecting at execution.
                IDisposable? hold = null;
                try
                {
                    var reviewed = await wf.ReviewCompareRollbackAsync(s, null, async selection =>
                    {
                        if (!IsCurrent || Main.History.IsBusy || !selected.SequenceEqual(PendingIds()) || selection.Count != selected.Length)
                            return false;
                        var agreed = await Main.Services.ConfirmAsync("Откат сессии",
                            $"Откатить изменения этой сессии? Записей для проверки: {selection.Count}. Если значение изменилось вне Opti, программа его пропустит.");
                        if (!agreed || !IsCurrent || Main.History.IsBusy) return false;
                        hold = Main.HoldForApply();
                        return true;
                    }, () => IsCurrent && !Main.History.IsBusy);
                    if (reviewed.Status == CompareRollbackStatus.Cancelled) return;
                    if (reviewed.Status != CompareRollbackStatus.Completed || reviewed.Report is not { } exactReceipt)
                    {
                        Main.ShowMessage("Откат не выполнен: не удалось подтвердить прежний состав записей. Проверьте «Историю».", error: true);
                        return;
                    }
                    r = exactReceipt;
                }
                finally { hold?.Dispose(); }
            }
            else
            {
                if (!await Main.Services.ConfirmAsync("Откат сессии",
                    $"Откатить изменения этой сессии? Записей для проверки: {selected.Length}. Если значение изменилось вне Opti, программа его пропустит.")) return;
                if (!IsCurrent || Main.History.IsBusy) return;
                if (!selected.SequenceEqual(PendingIds()))
                {
                    Main.ShowMessage("Состав записей изменился. Проверьте журнал перед повторной попыткой.", error: true);
                    return;
                }
                r = await Task.Run(() => wf.RollbackSession(s));
            }
#if DEV
            DevCompletion.Rollback(Main.Services, r);
#endif
            bool incomplete = PendingIds().Length > 0 || r.Errors.Count > 0 || r.SkippedChangedExternally.Count > 0;
            if (!incomplete && r.Restored.Count + r.SkippedSupersededBy.Count > 0) wf.Close(s);
            Main.QuickMonitor.CaptureReviewedRollback(s, r);
            Main.ShowMessage((incomplete ? $"Откат не завершён. Осталось записей: {PendingCount}. " : "") + $"Восстановлено настроек: {r.Restored.Count}."
                + (r.SkippedSupersededBy.Count > 0 ? $" Снято старых записей: {r.SkippedSupersededBy.Count}. Более поздние изменения сохранены." : "")
                + (r.SkippedChangedExternally.Count > 0 ? $" Значение отличается от записанного. Пропущено записей: {r.SkippedChangedExternally.Count}." : "")
                + (r.Errors.Count > 0 ? $" Ошибок: {r.Errors.Count}. Проверьте записи в «Истории»." : "")
                + (r.Restored.Count > 0 ? " Для части настроек может потребоваться перезагрузка." : ""), error: incomplete);
            if (IsCurrent) Main.Navigate(Main.History);
        }
        catch (Exception ex) { Main.ShowMessage("Не удалось подтвердить откат: " + ex.Message, error: true); }
        finally { IsIdle = true; }
    }
}
