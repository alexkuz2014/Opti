using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.Fixes.Services;
using Opti.Workflow;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed class SessionItem
{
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

    public static SessionItem From(TuneSession s, IReadOnlyList<ChangeRecord> journal, bool unresolved = false)
    {
        var records = journal.Where(r => TuneWorkflow.OwnsChange(s, r)).ToList();
        int pending = records.Count(r => !r.RolledBack);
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
        };
    }
}

public sealed partial class HistoryViewModel : PageViewModel
{
    public HistoryViewModel(MainViewModel main) : base(main) { }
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
            var journal = Main.Services.Journal.GetAll();
            var history = Inspect(Main.Services.Workflow.Store);
            RecoveryNotice = history.Notice;
            _all = history.Sessions.Select(s => SessionItem.From(s, journal, history.Unfinished.Contains(s.Id))).ToList();
            // В журнал попадают в том числе ручные твики без сессии оптимизации.
            PendingCount = journal.Count(r => !r.RolledBack);
            ApplyFilter();
        }
        catch
        {
            _all = null;
            RecoveryNotice = null;
            Sessions.Clear();
            PendingCount = 0;
            Summary = null;
            EmptyText = "Не удалось загрузить историю. Попробуйте обновить список.";
            Main.ShowMessage(EmptyText, error: true);
        }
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

    private bool CanOpenReport(SessionItem? item) => IsIdle && item is { IsUnresolved: false } && _all?.Contains(item) == true;

    [RelayCommand(CanExecute = nameof(CanOpenReport))]
    private void OpenReport(SessionItem item)
    {
        if (!CanOpenReport(item)) return;
        try
        {
            var s = Current(item);
            var html = HtmlReport.Build(new ReportData
            {
                Session = s,
                Comparison = s.Before.Count > 0 && s.After.Count > 0 ? TuneWorkflow.CompareMeasurements(s) : null,
                Changes = Main.Services.Journal.GetAll().Where(r => TuneWorkflow.OwnsChange(s, r)).ToList(),
                Catalog = Main.Services.Workflow.Catalog,
                AppVersion = Main.Services.AppVersion,
            });
            var path = PublishReport(Main.Services.ReportsDir, s.Id, html);
            Main.Services.OpenPath(path);
        }
        catch
        {
            Refresh();
            Main.ShowMessage("Не удалось открыть отчёт. Проверьте состояние сессии и доступ к папке отчётов.", error: true);
        }
    }

    // Current загрузил сессию через SessionStore и проверил её ID как одно имя файла.
    private static string PublishReport(string reportsDir, string sessionId, string html)
    {
        static (FileAttributes Flags, long Bytes, DateTime Created, DateTime Written)? Snapshot(string path)
        {
            var file = new FileInfo(path);
            // Нельзя подтвердить наличие обычного файла — разрешена только публикация без замены.
            if (!file.Exists) return null;
            const FileAttributes ordinary = FileAttributes.Normal | FileAttributes.Archive | FileAttributes.NotContentIndexed;
            if ((file.Attributes & ~ordinary) != 0) throw new IOException();
            return (file.Attributes, file.Length, file.CreationTimeUtc, file.LastWriteTimeUtc);
        }

        var folder = Directory.CreateDirectory(reportsDir);
        if ((folder.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device | FileAttributes.ReadOnly)) != 0)
            throw new IOException();
        var path = Path.Combine(folder.FullName, $"report-{sessionId}.html");
        var previous = Snapshot(path);
        var temp = Path.Combine(folder.FullName, $".report-{Guid.NewGuid():N}.tmp");
        var stage = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stage)
            {
                using (var text = new StreamWriter(stage, leaveOpen: true)) text.Write(html);
                stage.Flush(flushToDisk: true);
            }

            if (previous is null) File.Move(temp, path);
            else
            {
                if (Snapshot(path) != previous) throw new IOException();
                // Разрешение заменять файлы в папке не означает права записывать в сам отчёт.
                using (File.Open(path, FileMode.Open, FileAccess.Write, FileShare.Read)) { }
                File.Replace(temp, path, null);
            }
            return path;
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private bool CanRollbackSession(SessionItem? item) => CanOpenReport(item) && item is { CanRollback: true };
    private bool CanRollbackAll() => IsIdle && PendingCount > 0 && RecoveryNotice is null;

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
            if (!await Main.Services.ConfirmAsync(item is null ? "Откат всего журнала" : "Откат сессии",
                    $"{scope}\nЗаписей для проверки: {selected.Count}. Если текущее значение отличается от записанного Opti, программа его пропустит.")) return;

            // Не останавливаем автоцикл из-за уже снятых записей и не расширяем подтверждённый набор.
            if (item is not null) session = Current(item);
            selected = Main.Services.Journal.GetAll().Where(r => !r.RolledBack &&
                (session is null ? approved.Contains(r.Id) : TuneWorkflow.OwnsChange(session, r))).ToList();
            if (!approved.SetEquals(selected.Select(r => r.Id)))
                throw new HistoryConflict("Состав записей изменился. Проверьте журнал перед повторной попыткой.");

            RollbackReport report;
            bool incomplete;
            try
            {
                report = await Task.Run(() => session is null ? RollbackAll(selected, affected) : wf.RollbackSession(session));
#if DEV
                DevCompletion.Rollback(Main.Services, report);
#endif
                incomplete = report.Errors.Count > 0 || report.SkippedChangedExternally.Count > 0;
                if (session is not null && !incomplete && report.Restored.Count + report.SkippedSupersededBy.Count > 0)
                    wf.Close(session);
            }
            finally
            {
                // Автоцикл мог уже остановиться, даже если откат или сохранение следующей сессии не удалось.
                // History may roll back several owners or reload a different object. Do not retain a stale comparison.
                if (Main.Session is { } reviewed && selected.Any(r => TuneWorkflow.OwnsChange(reviewed, r)))
                    Main.QuickMonitor.InvalidateReviewedReceipts(reviewed);
                if (Main.Session is { } current && selected.Any(r => TuneWorkflow.OwnsChange(current, r))
                    && wf.Store.Load(current.Id) is { } saved && saved.CreatedAt == current.CreatedAt && Usable(saved))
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
