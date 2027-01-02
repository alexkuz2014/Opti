using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.Workflow;
using Opti.Workflow.Reports;
using Opti.Workflow.Dev;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

/// <summary>History-only facts. No raw target, value, custom ID or current-state claim.</summary>
public sealed record HistoryActionFact(string Title, int JournalRows, int RetiredRows,
    int VerifiedAtOriginalWriteRows, bool SavedAppliedClaim)
{
    public string Summary => Title + (JournalRows==0 ? " — отмечено в сессии; записей журнала нет."
        : $" — записей: {JournalRows}, снято: {RetiredRows}; отметок чтения при применении: {VerifiedAtOriginalWriteRows}."
            + (SavedAppliedClaim ? " Применение отмечено в сессии." : ""));
}

public sealed class SessionItem
{
    private static readonly IReadOnlyDictionary<string,string> KnownTitles = FixCatalog.All()
        .ToDictionary(f=>f.Id,f=>f.Title,StringComparer.Ordinal);
    private static bool KnownTitleId(string? id) => id is not null && KnownTitles.ContainsKey(id);
    public required TuneSession Session { get; init; }
    public string Title => $"{Session.CreatedAt.LocalDateTime:dd.MM.yyyy HH:mm:ss} · {Session.Goal.Ru()}";
    public string PhaseText => Session.Stage switch
    {
        SessionStage.Analyzed => "Анализ завершён",
        SessionStage.MeasuredBefore => "Замер «до» готов",
        SessionStage.Applied => "Применение завершено",
        SessionStage.AwaitingReboot => "Нужна перезагрузка",
        SessionStage.VerifiedAfterReboot => "Проверка после перезагрузки завершена",
        SessionStage.MeasuredAfter => "Замер «после» готов",
        SessionStage.Compared => "Сравнение готово",
        SessionStage.Closed => "Сессия закрыта",
        _ => "Этап неизвестен",
    };
    public required string OutcomeText { get; init; }
    public required string Color { get; init; }
    public required int PendingCount { get; init; }
    public required int RemovedCount { get; init; }
    public bool IsUnresolved { get; init; }
    public bool CanRollback => PendingCount > 0 && !IsUnresolved;
    public string? RecoveryHint => IsUnresolved
        ? "Показана последняя сохранённая версия. Пока запись не завершена, отчёт и откат этой сессии недоступны." : null;
    public string? RollbackNote { get; init; }
    public string Details => (PendingCount + RemovedCount == 0 ? "Изменений в журнале нет"
        : $"Записи журнала: не отменено {PendingCount}, отменено {RemovedCount}") +
        (Session.AbTests.Count == 0 ? "" : $" · A/B: завершено {Session.AbTests.Count(a => a.Phase == AbPhase.Decided)} из {Session.AbTests.Count}");
    public string ReportLabel => $"Отчёт за {Title}";
    public string RollbackLabel => $"Откатить изменения за {Title}";

    public IReadOnlyList<HistoryActionFact> HistoricalActions { get; init; } = [];
    public int HistoricalVerifiedAtOriginalWriteRows { get; init; }
    public int HistoricalUnlabelledRows { get; init; }
    public int HistoricalUnlabelledClaims { get; init; }
    public string? HistoricalActionsText
    {
        get
        {
            if (IsUnresolved) return null;
            var lines = HistoricalActions.Take(3).Select(a=>a.Summary).ToList();
            if (HistoricalActions.Count>3) lines.Add($"Ещё известных действий: {HistoricalActions.Count-3}.");
            if (HistoricalUnlabelledRows>0 || HistoricalUnlabelledClaims>0)
                lines.Add($"Без распознанных названий: записей {HistoricalUnlabelledRows}, отметок в сессии {HistoricalUnlabelledClaims}.");
            return lines.Count==0 ? null : string.Join(Environment.NewLine,lines);
        }
    }
    public string? HistoricalReadbackText
    {
        get
        {
            if (IsUnresolved) return null;
            int total = PendingCount+RemovedCount;
            if (total==0) return HistoricalActions.Count>0 || HistoricalUnlabelledClaims>0
                ? "Записей журнала нет; повторное чтение неизвестно. Текущее состояние и эффект не проверены." : null;
            return $"Отметки чтения при применении: {HistoricalVerifiedAtOriginalWriteRows} из {total}; без отметки (неизвестно): {total-HistoricalVerifiedAtOriginalWriteRows}. Текущее состояние и эффект не проверены.";
        }
    }

    // В старых заметках могут встречаться локальные пути и сообщения Windows.
    // Показываем только числовой итог; исходная запись остаётся в полном локальном отчёте.
    private static string? RollbackSummary(string? note, int records)
    {
        if (note is null) return null;
        const string marker = "пропущено: ";
        int offset = note.LastIndexOf(marker, StringComparison.Ordinal);
        if (offset >= 0)
        {
            var tail = note.AsSpan(offset + marker.Length);
            int end = tail.IndexOf('.');
            if (end > 0 && int.TryParse(tail[..end], out var count) && count > 0 && count <= records)
                return $"При предыдущем откате пропущено: {count}. Подробности в локальном отчёте.";
        }
        return "Сведения о предыдущем откате есть в локальном отчёте.";
    }

    public static SessionItem From(TuneSession s, IReadOnlyList<ChangeRecord> journal, bool unresolved = false) =>
        FromHistoricalSnapshot(s,journal.Select(r=>new HistoricalJournalRow(r,HistoricalReadbackMark.Unknown)).ToArray(),unresolved);

    internal static SessionItem FromHistoricalSnapshot(TuneSession s, IReadOnlyList<HistoricalJournalRow> journal, bool unresolved = false)
    {
        var rows = journal.Where(r => TuneWorkflow.OwnsChange(s,r.Record)).ToArray();
        var records = rows.Select(r=>r.Record).ToList();
        int pending = records.Count(r => !r.RolledBack);
        // A saved AppliedFixIds claim is not the missing ApplyReport. Recognize
        // only fixed catalog labels and separately count exactly paired journal rows.
        var claims = new HashSet<string>(s.AppliedFixIds ?? [],StringComparer.Ordinal);
        var groups = rows.Where(r=>KnownTitleId(r.Record.FixId))
            .GroupBy(r=>r.Record.FixId,StringComparer.Ordinal).ToDictionary(g=>g.Key,g=>g.ToArray(),StringComparer.Ordinal);
        var known = groups.Keys.Concat(claims.Where(KnownTitleId)).Distinct(StringComparer.Ordinal);
        HistoryActionFact[] facts = unresolved ? [] : known.Select(id=>
        {
            var matching = groups.GetValueOrDefault(id) ?? [];
            // Restored Brain history has no live approval; use the neutral GPU label.
            var title = QuickMonitorViewModel.ReceiptFixTitle(id,KnownTitles[id],s.BrainReviewOnly,exactSingleGame:false);
            return new HistoryActionFact(title,matching.Length,matching.Count(r=>r.Record.RolledBack),
                matching.Count(r=>r.Readback==HistoricalReadbackMark.VerifiedAtOriginalWrite),claims.Contains(id));
        }).OrderByDescending(a=>a.JournalRows>0).ThenBy(a=>a.Title,StringComparer.Ordinal).ToArray();
        var rollbackNote = s.Notes.LastOrDefault(n => n.StartsWith("Откат ", StringComparison.Ordinal));
        // Старые версии помечали все сессии как отменённые даже при конфликтах и пустом журнале.
        var (text, color) = s.Outcome switch
        {
            _ when unresolved => ("сохранение не подтверждено", Palette.Warn),
            SessionOutcome.RolledBack when pending > 0 => ("откат не завершён", Palette.Warn),
            // Выборочный откат не меняет старый вердикт замера. За снятой записью может
            // остаться более поздняя настройка: сообщаем только о состоянии журнала.
            _ when records.Count > 0 && pending == 0 => ("записи сняты с учёта", Palette.Neutral),
            SessionOutcome.RolledBack => ("откат не подтверждён", Palette.Warn),
            SessionOutcome.Unknown when pending > 0 && rollbackNote is not null => ("отменено не всё", Palette.Warn),
            SessionOutcome.Improved => ("стало лучше", Palette.Good),
            SessionOutcome.Worse => ("стало хуже", Palette.Bad),
            SessionOutcome.NoEffect => ("без эффекта", Palette.Neutral),
            _ when s.Stage == SessionStage.Compared => ("нет надёжного результата", Palette.Neutral),
            _ => ("без сравнения", Palette.Neutral),
        };
        return new SessionItem
        {
            Session = s, OutcomeText = text, Color = color,
            PendingCount = pending, RemovedCount = records.Count - pending, IsUnresolved = unresolved,
            RollbackNote = unresolved ? null : RollbackSummary(rollbackNote, records.Count),
            HistoricalActions = facts,
            HistoricalVerifiedAtOriginalWriteRows = unresolved ? 0 : rows.Count(r=>r.Readback==HistoricalReadbackMark.VerifiedAtOriginalWrite),
            HistoricalUnlabelledRows = unresolved ? 0 : rows.Count(r=>!KnownTitleId(r.Record.FixId)),
            HistoricalUnlabelledClaims = unresolved ? 0 : claims.Count(id=>!KnownTitleId(id)),
        };
    }
}

public sealed partial class HistoryViewModel : PageViewModel
{
    public HistoryViewModel(MainViewModel main) : base(main)
    {
        // Presentation owns full deserialized history (including raw frame arrays).
        // Never keep that graph alive in the singleton while the user is elsewhere.
        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.CurrentPage) && !ReferenceEquals(main.CurrentPage, this))
                ReleaseCards();
        };
    }
    public override string Title => "История";
    private IReadOnlyList<SessionItem>? _all;
    public ObservableCollection<SessionItem> Sessions { get; } = new();
    [ObservableProperty] private string? _search;
    [ObservableProperty] private bool _onlyWithChanges;
    [ObservableProperty] private string? _summary;
    [ObservableProperty] private string? _emptyText;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RollbackAllCommand))] private string? _recoveryNotice;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RollbackAllCommand))] private int _pendingCount;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand), nameof(OpenReportCommand), nameof(RollbackSessionCommand), nameof(RollbackAllCommand))]
    private bool _isBusy;
    public bool IsIdle => !IsBusy;

    partial void OnSearchChanged(string? value) => ApplyFilter();
    partial void OnOnlyWithChangesChanged(bool value) => ApplyFilter();
    public override void OnShown() => Refresh();

    // Все сообщения этого типа формируются локально и не содержат имён файлов и текста исключений.
    private sealed class HistoryConflict(string message) : InvalidOperationException(message) { }

    private sealed record HistorySnapshot(List<TuneSession> Sessions, HashSet<string> Unfinished, int Skipped)
    {
        public bool Complete => Skipped == 0 && Unfinished.Count == 0;
        public string? Notice => Complete ? null :
            "История неполная." +
            (Unfinished.Count > 0 ? $" Незавершённых сохранений: {Unfinished.Count}." : "") +
            (Skipped > 0 ? $" Пропущено файлов: {Skipped}." : "") +
            " Откат всего журнала недоступен. Проверьте доступные сессии по отдельности или нажмите «Обновить».";
    }

    private static bool Usable(TuneSession s) =>
        s.Notes is not null && s.Notes.All(n => n is not null)
        && s.AbTests is not null && s.AbTests.All(a => a is not null && !string.IsNullOrWhiteSpace(a.FixId)
            && Enum.IsDefined(a.Phase));

    private static HistorySnapshot Inspect(SessionStore store)
    {
        // All() пропускает повреждённые файлы. Сверяем только имена в каталоге сессий:
        // незавершённый файл не открываем, не подменяем им историю и не удаляем.
        var sessions = store.All().Where(Usable).ToList();
        var directory = Path.GetDirectoryName(Path.GetFullPath(store.PathOf("history")))!;
        var files = new HashSet<string>(StringComparer.Ordinal);
        var unfinished = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const string suffix = ".json.tmp";
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.json*"))
            {
                var name = Path.GetFileName(path);
                if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) unfinished.Add(name[..^suffix.Length]);
                else if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) files.Add(Path.GetFileNameWithoutExtension(name));
            }
        }
        catch (DirectoryNotFoundException) when (!File.Exists(directory)) { /* история ещё не создана */ }
        var stable = sessions.Where(s => files.Contains(s.Id)).ToList();
        files.SymmetricExceptWith(sessions.Select(s => s.Id));  // также учитываем исчезнувшие во время чтения файлы
        return new(stable, unfinished, files.Count);
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    public void Refresh()
    {
        if (IsBusy) return;
        try
        {
            var journal = ReadHistoricalSnapshot();
            var history = Inspect(Main.Services.Workflow.Store);
            RecoveryNotice = history.Notice;
            // В журнал попадают в том числе ручные твики без сессии оптимизации.
            PendingCount = journal.Count(r => !r.Record.RolledBack);
            if (!ReferenceEquals(Main.CurrentPage, this))
            {
                // Home's explicit recovery check needs the completion/notice, not cards.
                ReleaseCards();
                Summary = $"Проверено сессий: {history.Sessions.Count} · Не отменено записей: {PendingCount}";
                return;
            }
            _all = history.Sessions.Select(s => SessionItem.FromHistoricalSnapshot(s, journal, history.Unfinished.Contains(s.Id))).ToList();
            ApplyFilter();
            NotifyCardCommands();
        }
        catch
        {
            ReleaseCards();
            RecoveryNotice = null;
            PendingCount = 0;
            Summary = null;
            EmptyText = "Не удалось загрузить историю. Попробуйте обновить список.";
            Main.ShowMessage(EmptyText, error: true);
        }
    }

    // SQLite carries the original readback marker on the same saved row;
    // all other journal implementations honestly supply unknown evidence.
    private IReadOnlyList<HistoricalJournalRow> ReadHistoricalSnapshot() =>
        Main.Services.Journal is SqliteChangeJournal sqlite ? sqlite.GetAllWithHistoricalReadback()
            : Main.Services.Journal.GetAll().Select(r=>new HistoricalJournalRow(r,HistoricalReadbackMark.Unknown)).ToArray();

    // Remove only reconstructible presentation references, never the persisted
    // session, live Main.Session or a rollback's local captured approval scope.
    // Keep scalar recovery/summary facts for Home's existing recovery gate.
    private void ReleaseCards()
    {
        if (_all is null && Sessions.Count == 0) return;
        _all = null;
        if (Sessions.Count != 0) Sessions.Clear();
        NotifyCardCommands();
    }

    private void NotifyCardCommands()
    {
        OpenReportCommand.NotifyCanExecuteChanged();
        RollbackSessionCommand.NotifyCanExecuteChanged();
        RollbackAllCommand.NotifyCanExecuteChanged();
    }

    private void ApplyFilter()
    {
        if (_all is null) return;
        var query = Search?.Trim();
        Sessions.Clear();
        foreach (var item in _all)
        {
            if (OnlyWithChanges && item.PendingCount == 0) continue;
            if (!string.IsNullOrEmpty(query) && !$"{item.Title} {item.PhaseText} {item.OutcomeText} {item.Session.Id}"
                    .Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            Sessions.Add(item);
        }
        Summary = $"Показано сессий: {Sessions.Count} из {_all.Count} · Не отменено записей: {PendingCount}";
        EmptyText = _all.Count == 0 && RecoveryNotice is not null ? "Нет доступных для просмотра сессий."
            : _all.Count == 0 ? "Сохранённых сессий пока нет."
            : Sessions.Count == 0 ? "Нет подходящих сессий. Измените запрос или снимите фильтр." : null;
    }

    private static bool SameOwner(TuneSession expected, TuneSession current) =>
        expected.Id == current.Id && expected.CreatedAt == current.CreatedAt &&
        expected.Stage == current.Stage && expected.AutoMode == current.AutoMode;

    private TuneSession Current(SessionItem item)
    {
        var current = Main.Services.Workflow.Store.Load(item.Session.Id);
        if (current is null || !Usable(current) || !SameOwner(item.Session, current))
            throw new HistoryConflict("Состояние сессии изменилось. Проверьте обновлённый список.");
        return current;
    }

    private bool CanOpenReport(SessionItem? item) => ReferenceEquals(Main.CurrentPage, this) && IsIdle &&
        item is { IsUnresolved: false } && _all?.Contains(item) == true;

    [RelayCommand(CanExecute = nameof(CanOpenReport))]
    private void OpenReport(SessionItem item)
    {
        if (!CanOpenReport(item)) return;
        try
        {
            var s = Current(item);
            IReadOnlyList<ChangeRecord> changes;
            HistoricalActionReport? historical = null;
            if (s.BrainReviewOnly)
            {
                // Fresh selected-owner snapshot, not the previously displayed card.
                // The raw count list and optional safe named facts share these exact rows.
                var owned = ReadHistoricalSnapshot().Where(r=>TuneWorkflow.OwnsChange(s,r.Record)).ToArray();
                changes = Array.AsReadOnly(owned.Select(r=>r.Record).ToArray());
                // No persisted marker authority from a non-SQLite/unsupported journal.
                // Its existing redacted aggregate counts remain available.
                if (Main.Services.Journal is SqliteChangeJournal)
                {
                    try
                    {
                        // Existing saved-byte/no unfinished-publication check is read-only.
                        // It confirms the loaded history owner, not authority to write a setting.
                        var owners = Main.Services.Workflow.Store.ReadCompleteHistoricalOwners(s);
                        historical = HistoricalActionReport.Capture(s,owned,changes,owners);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
                        InvalidDataException or ArgumentException or System.Text.Json.JsonException or NotSupportedException or System.Security.SecurityException)
                    { /* optional historical facts cannot be qualified; retain existing redacted report */ }
                }
            }
            else changes = Main.Services.Journal.GetAll().Where(r => TuneWorkflow.OwnsChange(s,r)).ToList();
            var html = HtmlReport.Build(new ReportData
            {
                Session = s,
                Comparison = s.Before.Count > 0 && s.After.Count > 0 ? TuneWorkflow.CompareMeasurements(s) : null,
                Changes = changes,
                HistoricalActions = historical,
                Catalog = Main.Services.Workflow.Catalog,
                AppVersion = Main.Services.AppVersion,
                // Brain's default historical HTML must not expose the exact game
                // preference target or private collector/journal details.
                RedactPersonalData = s.BrainReviewOnly,
            });
            var path = FullHtmlReportFile.Save(Main.Services.ReportsDir, FullHtmlReportKind.Comparison, s.Id, html);
            LocalReportOpenResult opened;
            try { opened = Main.Services.RequestOpenFullReport(path, FullHtmlReportKind.Comparison, s.Id); }
            catch (Exception) { opened = LocalReportOpenResult.Failed; }
            if (opened != LocalReportOpenResult.Requested)
                Main.ShowMessage("HTML сохранён, но открыть отчёт не удалось. Файл остаётся в локальной папке отчётов.", error: true, issue: DevUiIssueCode.HtmlOpenFailed);
            else Main.ShowMessage("HTML сохранён. Запрос открытия передан браузеру.");
        }
        catch
        {
            Refresh();
            Main.ShowMessage("Не удалось открыть отчёт. Проверьте состояние сессии и доступ к папке отчётов.", error: true, issue: DevUiIssueCode.HtmlSaveFailed);
        }
    }

    private bool CanRollbackSession(SessionItem? item) => CanOpenReport(item) && item is { CanRollback: true };
    private bool CanRollbackAll() => ReferenceEquals(Main.CurrentPage, this) && IsIdle && _all is not null &&
        PendingCount > 0 && RecoveryNotice is null;

    [RelayCommand(CanExecute = nameof(CanRollbackSession))]
    private Task RollbackSessionAsync(SessionItem item) =>
        CanRollbackSession(item) ? RollbackAsync(item) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanRollbackAll))]
    private Task RollbackAllAsync() => CanRollbackAll() ? RollbackAsync(null) : Task.CompletedTask;

    private async Task RollbackAsync(SessionItem? item)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var wf = Main.Services.Workflow;
            var session = item is null ? null : Current(item);
            // A stale History card must not downgrade a reviewed session to the
            // legacy rollback route, even when its ID and stage still match.
            if (item is not null && session is not null &&
                (item.Session.MonitoringReviewOnly != session.MonitoringReviewOnly ||
                 item.Session.BrainReviewOnly != session.BrainReviewOnly))
                throw new HistoryConflict("Происхождение сессии изменилось. Проверьте обновлённый список.");
            bool exactReview = session is { MonitoringReviewOnly: true } or { BrainReviewOnly: true };
            var selected = Main.Services.Journal.GetAll()
                .Where(r => !r.RolledBack && (session is null || TuneWorkflow.OwnsChange(session, r))).ToList();
            if (selected.Count == 0) { Main.ShowMessage("Нет записей для отката."); return; }

            var approved = selected.Select(r => r.Id).ToHashSet();
            // Учитываем и скрытые фильтром сессии, и открытый объект, даже если история устарела.
            var known = (_all ?? []).Select(i => i.Session);
            if (Main.Session is { } open) known = known.Append(open);
            var affected = known.Where(s => selected.Any(r => TuneWorkflow.OwnsChange(s, r))).ToList();

            string scope = item is null
                ? "Откатить весь журнал, включая скрытые фильтром сессии и отдельные твики?"
                : $"Откатить изменения сессии {item.Title}?";
            if (affected.Any(s => s.AutoMode))
                scope += "\nЗапланированный автозамер затронутых сессий остановится даже при неполном откате.";
            string Prompt(int count) => $"{scope}\nЗаписей Opti для проверки: {count}. Откат пытается вернуть прежние значения из журнала, а не стандартные настройки Windows. Если текущее значение отличается от записанного Opti, программа его пропустит.";
            if (!exactReview)
            {
                if (!await Main.Services.ConfirmAsync(item is null ? "Откат всего журнала" : "Откат сессии",
                        Prompt(selected.Count))) return;

                // Не останавливаем автоцикл из-за уже снятых записей и не расширяем подтверждённый набор.
                if (item is not null)
                {
                    session = Current(item);
                    if (session.MonitoringReviewOnly != item.Session.MonitoringReviewOnly ||
                        session.BrainReviewOnly != item.Session.BrainReviewOnly)
                        throw new HistoryConflict("Происхождение сессии изменилось. Проверьте обновлённый список.");
                }
                selected = Main.Services.Journal.GetAll().Where(r => !r.RolledBack &&
                    (session is null ? approved.Contains(r.Id) : TuneWorkflow.OwnsChange(session, r))).ToList();
                if (!approved.SetEquals(selected.Select(r => r.Id)))
                    throw new HistoryConflict("Состав записей изменился. Проверьте журнал перед повторной попыткой.");
            }

            RollbackReport report;
            bool incomplete;
            bool sync = !exactReview;
            try
            {
                if (exactReview)
                {
                    // The existing compare rollback service captures immutable complete
                    // record tuples BEFORE confirmation and checks the exact owner and
                    // selection again. Do not reselect by ID or call the broad session
                    // rollback after confirmation for a monitoring/Brain owner.
                    var reviewed = await ReviewHistoryRollbackAsync(item!, session!, selected.Count, Prompt);
                    sync = reviewed.Status != CompareRollbackStatus.Cancelled;
                    if (reviewed.Status == CompareRollbackStatus.Cancelled) return;
                    if (reviewed.Status == CompareRollbackStatus.NoActiveRows)
                    {
                        Main.ShowMessage("Нет активных записей для отката. Восстановление Opti не подтверждено.");
                        return;
                    }
                    if (reviewed.Status != CompareRollbackStatus.Completed || reviewed.Report is not { } exactReceipt)
                    {
                        Main.ShowMessage(reviewed.Status == CompareRollbackStatus.PausedScopeChanged
                            ? "Откат не начат. Автоматическое продолжение уже остановлено; проверьте журнал в «Истории»."
                            : "Откат не начат: не удалось подтвердить прежний состав записей или сессию. Проверьте «Историю».", error: true);
                        return;
                    }
                    report = exactReceipt;
                }
                else
                    report = await Task.Run(() => session is null ? RollbackAll(selected, affected) : wf.RollbackSession(session));
#if DEV
                DevCompletion.Rollback(Main.Services, report);
#endif
                // A concurrently added, unapproved row must remain untouched. Do
                // not close the reviewed session or imply a complete recovery.
                bool remaining = exactReview && Main.Services.Journal.GetAll().Any(r => !r.RolledBack && TuneWorkflow.OwnsChange(session!, r));
                incomplete = report.RequiresReview || remaining;
                if (remaining && !report.RequiresReview && session is { Outcome: SessionOutcome.RolledBack })
                {
                    // Save only metadata for the exact owner using the existing
                    // session-store custody check. Never repeat a backend operation.
                    session.Outcome = SessionOutcome.Unknown;
                    session.Notes.Add("Откат: подтверждены выбранные записи; остались другие активные записи.");
                    wf.Store.Save(session);
                }
                if (session is not null && !incomplete && report.Restored.Count + report.SkippedSupersededBy.Count > 0)
                    wf.Close(session);
                if (exactReview && !incomplete && report.Restored.Count + report.SkippedSupersededBy.Count == 0)
                {
                    Main.ShowMessage("Нет подтверждённых восстановлений. Сверьте записи в «Истории».");
                    return;
                }
            }
            finally
            {
                // Автоцикл мог уже остановиться, даже если откат или сохранение следующей сессии не удалось.
                // History may roll back several owners or reload a different object. Do not retain a stale comparison.
                bool Affected(TuneSession owner) => exactReview
                    ? session is not null && owner.Id == session.Id && owner.CreatedAt.EqualsExact(session.CreatedAt)
                    : selected.Any(r => TuneWorkflow.OwnsChange(owner, r));
                if (sync && Main.Session is { } reviewed && Affected(reviewed))
                    Main.QuickMonitor.InvalidateReviewedReceipts(reviewed);
                if (sync && Main.Session is { } current && Affected(current)
                    && wf.Store.Load(current.Id) is { } saved && saved.CreatedAt == current.CreatedAt && Usable(saved) &&
                    (!exactReview || saved.CreatedAt.EqualsExact(current.CreatedAt) &&
                        saved.MonitoringReviewOnly == current.MonitoringReviewOnly && saved.BrainReviewOnly == current.BrainReviewOnly))
                {
                    // На странице сравнения остаётся ссылка на этот же объект.
                    current.AutoMode = saved.AutoMode;
                    current.Stage = saved.Stage;
                    current.Outcome = saved.Outcome;
                    current.Notes = saved.Notes;
                    Main.Home.Refresh();
                }
            }
            Main.ShowMessage((incomplete ? "Откат не завершён. " : "") +
                $"Восстановлено настроек: {report.Restored.Count}." +
                (report.SkippedSupersededBy.Count > 0 ? $" Сохранены более поздние изменения. Снято старых записей: {report.SkippedSupersededBy.Count}." : "") +
                (report.SkippedChangedExternally.Count > 0 ? $" Значение отличается, пропущено записей: {report.SkippedChangedExternally.Count}." : "") +
                (report.Errors.Count > 0 ? $" Ошибок: {report.Errors.Count}. Сверьте оставшиеся записи в истории." : "") +
                (exactReview && incomplete && report.Errors.Count == 0 && report.SkippedChangedExternally.Count == 0 ? " Проверьте оставшиеся записи в «Истории»." : "") +
                (report.Restored.Count > 0 ? " Часть настроек может потребовать перезагрузки." : ""), error: incomplete);
        }
        catch (HistoryConflict ex) { Main.ShowMessage(ex.Message, error: true); }
        catch { Main.ShowMessage("Не удалось подтвердить откат. Проверьте состояние сессии и оставшиеся записи.", error: true); }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }

    private async Task<CompareRollbackResult> ReviewHistoryRollbackAsync(SessionItem item, TuneSession session,
        int expectedCount, Func<int, string> prompt)
    {
        var owner = Main.Session;
        int departed = 0;
        IDisposable? executionHold = null;
        void ObserveContext(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName is nameof(MainViewModel.CurrentPage) or nameof(MainViewModel.Session))
                Interlocked.Exchange(ref departed, 1);
        }
        bool IsCurrent() => Volatile.Read(ref departed) == 0 && ReferenceEquals(Main.CurrentPage, this) &&
            ReferenceEquals(Main.Session, owner) && _all?.Contains(item) == true && IsBusy;

        Main.PropertyChanged += ObserveContext;
        try
        {
            bool scopeChanged = false;
            var result = await Main.Services.Workflow.ReviewCompareRollbackAsync(session, null, async selection =>
            {
                if (!IsCurrent()) return false;
                if (selection.Count != expectedCount) { scopeChanged = true; return false; }
                if (!await Main.Services.ConfirmAsync("Откат сессии", prompt(selection.Count)) || !IsCurrent()) return false;
                executionHold = Main.HoldForApply();
                return true;
            }, IsCurrent);
            return scopeChanged ? new(CompareRollbackStatus.ScopeChanged) : result;
        }
        finally
        {
            Main.PropertyChanged -= ObserveContext;
            executionHold?.Dispose();
        }
    }

    private RollbackReport RollbackAll(IReadOnlyList<ChangeRecord> selected, IReadOnlyList<TuneSession> known)
    {
        var wf = Main.Services.Workflow;
        var journal = Main.Services.Journal;
        var history = Inspect(wf.Store);
        if (!history.Complete)
            throw new HistoryConflict("Откат не начат: история неполная. Проверьте сессии по отдельности.");
        var owners = history.Sessions
            .Select(s => (Session: s, Records: selected.Where(r => TuneWorkflow.OwnsChange(s, r)).ToList()))
            .Where(owner => owner.Records.Count > 0).ToList();
        // Запись не становится отдельным твиком только потому, что её сессия исчезла после подтверждения.
        if (known.Any(k => !owners.Any(o => SameOwner(k, o.Session)))
            || owners.Any(o => !known.Any(k => SameOwner(k, o.Session))))
            throw new HistoryConflict("Откат не начат: изменился список затронутых сессий или состояние автозамера.");

        // Сначала сохраняем остановку всех затронутых автоциклов. Только затем меняем настройки.
        foreach (var (s, _) in owners)
        {
            try { wf.PauseForRollback(s); }
            catch
            {
                throw new HistoryConflict("Откат не начат: не удалось сохранить остановку автоцикла. После перезагрузки возможен автозамер.");
            }
        }

        var report = new RollbackService(wf.BackendsForRollback, journal).RollbackRecords(selected);
        var after = journal.GetAll();
        var removed = after.Where(r => r.RolledBack).Select(r => r.Id).ToHashSet();
        foreach (var (s, targeted) in owners)
        {
            // Одна запись в Restored может снять сразу несколько слоёв из разных сессий.
            int done = targeted.Count(r => removed.Contains(r.Id));
            int conflicts = report.SkippedChangedExternally.Count(r => TuneWorkflow.OwnsChange(s, r));
            int remaining = after.Count(r => !r.RolledBack && TuneWorkflow.OwnsChange(s, r));
            bool complete = done == targeted.Count && remaining == 0;
            s.Outcome = complete ? SessionOutcome.RolledBack : SessionOutcome.Unknown;
            if (complete) s.Stage = SessionStage.Closed;
            s.Notes.Add($"Откат всего журнала {DateTimeOffset.Now:yyyy-MM-dd HH:mm}: отменено записей {done} из {targeted.Count}." +
                (conflicts > 0 ? $" Текущее значение отличается, пропущено: {conflicts}." : "") +
                (complete ? "" : $" Откат не завершён. Осталось записей: {remaining}."));
            try { wf.Store.Save(s); }
            catch { report.Errors.Add("Не удалось обновить историю сессии."); }
        }
        return report;
    }
}
