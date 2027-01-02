using Opti.Core.Fixes;

namespace Opti.Fixes.Services;

public sealed class RollbackReport
{
    public List<ChangeRecord> Restored { get; } = new();
    /// <summary>Фактическое назначение отката по Id верхнего слоя: не обязательно исходное значение всей цепочки.</summary>
    public Dictionary<long, StateValue> RestoredValues { get; } = new();
    /// <summary>Настройку позже изменило другое активное исправление — оставлена как есть.</summary>
    public List<ChangeRecord> SkippedSupersededBy { get; } = new();
    /// <summary>Пользователь (или Windows) сам поменял значение после Opti — откат его не затирает.</summary>
    public List<ChangeRecord> SkippedChangedExternally { get; } = new();
    public List<string> Errors { get; } = new();
    /// <summary>Отдельные значения оставлены без подтверждённого восстановления.</summary>
    public bool RequiresReview => Errors.Count != 0 || SkippedChangedExternally.Count != 0;
}

/// <summary>Откат по исправлению, по сессии или полный. Для каждой настройки меняем систему не более одного раза.</summary>
public sealed class RollbackService
{
    private readonly IBackendRegistry _backends;
    private readonly IChangeJournal _journal;

    public RollbackService(IBackendRegistry backends, IChangeJournal journal)
    {
        _backends = backends;
        _journal = journal;
    }

    public RollbackReport RollbackFix(string fixId, string? sessionId = null) =>
        Rollback(r => string.Equals(r.FixId, fixId, StringComparison.OrdinalIgnoreCase)
                      && (sessionId is null || r.SessionId == sessionId));

    public RollbackReport RollbackSession(string sessionId) => Rollback(r => r.SessionId == sessionId);

    public RollbackReport RollbackAll() => Rollback(_ => true);

    public RollbackReport RollbackRecords(IEnumerable<ChangeRecord> records)
    {
        // Id уникален лишь внутри одного журнала. После замены файла другой сеанс
        // может получить те же номера. Сверяем весь выбор до первой записи.
        var requested = records.Where(r => !r.RolledBack).Select(Freeze).ToArray();
        var ids = requested.Select(r => r.Id).ToHashSet();
        return Rollback(r => ids.Contains(r.Id), requested);
    }

    private static bool SameChange(ChangeRecord a, ChangeRecord b) =>
        a.Id == b.Id && a.SessionId == b.SessionId && a.FixId == b.FixId && a.Type == b.Type &&
        a.Target == b.Target && a.Timestamp == b.Timestamp && a.ParentId == b.ParentId &&
        a.Before == b.Before && a.Previous == b.Previous && a.After == b.After;

    // The exact reviewed route needs an independent snapshot: some journals return
    // mutable ChangeRecord objects. Retirement in that journal must not rewrite our
    // original expected state or silently transfer approval to a replacement row.
    private static ChangeRecord Freeze(ChangeRecord r) => new()
    {
        Id = r.Id, SessionId = r.SessionId, FixId = r.FixId, Type = r.Type,
        Target = r.Target, Timestamp = r.Timestamp, ParentId = r.ParentId,
        Before = r.Before, Previous = r.Previous, After = r.After,
        RolledBack = r.RolledBack, RolledBackAt = r.RolledBackAt,
    };

    // Value == null: снимаем нижние слои, не меняя более позднее действующее значение.
    private sealed record Pending(long[] Ids, DateTimeOffset At, StateValue? Value);

    private RollbackReport Rollback(Func<ChangeRecord, bool> selected, ChangeRecord[]? requested = null)
    {
        var report = new RollbackReport();
        Dictionary<long, ChangeRecord> journal;
        try { journal = _journal.GetAll().ToDictionary(r => r.Id, r => requested is null ? r : Freeze(r)); }
        catch (Exception ex)
        {
            report.Errors.Add($"Не удалось прочитать журнал до отката: {ex.Message}");
            return report;
        }
        if (requested is not null && requested.Any(r => !journal.TryGetValue(r.Id, out var saved) || !SameChange(r, saved)))
        {
            report.Errors.Add("Откат не начат: выбранные записи не совпадают с журналом. Обновите историю.");
            return report;
        }

        var pending = new List<Pending>();
        var targets = journal.Values.Where(r => !r.RolledBack)
            .GroupBy(r => r.Type)
            .SelectMany(g => g.GroupBy(r => r.Target, StringComparer.OrdinalIgnoreCase))
            .Select(g => (Active: g, Remove: g.Where(selected).OrderByDescending(r => r.Id).ToList()))
            .Where(s => s.Remove.Count != 0)
            .OrderByDescending(s => s.Remove[0].Id);

        bool firstTarget = true;
        foreach (var (active, remove) in targets)
        {
            // Exact approved records are a bounded user-reviewed sequence, not a
            // standing permission to restore later targets from a stale snapshot.
            // Re-read after the previous target (including journal retirement).
            // Ordinary broad rollback retains its existing read/write policy.
            if (requested is not null && !firstTarget && !StillOwnsReviewedSequence(journal, pending))
            {
                report.Errors.Add("Откат остановлен: журнал изменился или не подтвердил снятие предыдущих записей. Сверьте оставшиеся записи в истории.");
                break;
            }
            firstTarget = false;
            var top = active.MaxBy(r => r.Id)!;
            try
            {
                // Сверяемся только с верхним слоем. При конфликте/ошибке нельзя продолжить со старого
                // слоя: его After может случайно совпасть с новым выбором пользователя.
                var backend = _backends.Get(top.Type);
                if (!backend.IsCurrent(top.Target, top.After))
                {
                    report.SkippedChangedExternally.AddRange(remove);
                    continue;
                }
                var value = selected(top)
                    ? Destination(top, active, selected, journal) ?? throw new InvalidDataException("Неизвестно исходное значение.")
                    : null;
                if (value is not null && !backend.SameValue(top.After, value))
                {
                    backend.Write(top.Target, value);
                    if (!backend.IsCurrent(top.Target, value))
                        throw new IOException("Повторное чтение не подтвердило откат.");
                }

                var receipt = new Pending(remove.Select(r => r.Id).ToArray(), DateTimeOffset.Now, value);
                try { _journal.MarkRolledBack(receipt.Ids, receipt.At); }
                catch (Exception ex)
                {
                    // Не повторяем запись в Windows и не продолжаем менять другие настройки без журнала.
                    report.Errors.Add($"{top.FixId} {top.Type} {top.Target}: не удалось подтвердить запись отката в журнале: {ex.Message}");
                    break;
                }
                pending.Add(receipt);
            }
            catch (Exception ex)
            {
                report.Errors.Add($"{top.FixId} {top.Type} {top.Target}: {ex.Message}");
            }
        }
        if (pending.Count > 0) ConfirmRetirements(report, journal, pending);
        return report;
    }

    private bool StillOwnsReviewedSequence(IReadOnlyDictionary<long, ChangeRecord> original,
        IReadOnlyList<Pending> pending)
    {
        // Best-effort inter-target bracket, not an atomic compare-and-swap with
        // Windows or another writer. No new target receives authority from this
        // read; only the exact frozen sequence with our confirmed marks continues.
        try
        {
            var current = _journal.GetAll().ToDictionary(r => r.Id);
            if (current.Count != original.Count) return false;
            var retired = pending.SelectMany(p => p.Ids.Select(id => (id, p.At)))
                .ToDictionary(p => p.id, p => p.At);
            foreach (var (id, expected) in original)
            {
                if (!current.TryGetValue(id, out var saved) || !SameChange(expected, saved)) return false;
                if (retired.TryGetValue(id, out var at))
                {
                    if (!saved.RolledBack || saved.RolledBackAt != at) return false;
                }
                else if (saved.RolledBack != expected.RolledBack || saved.RolledBackAt != expected.RolledBackAt) return false;
            }
            return true;
        }
        catch { return false; } // no new write or retry on unavailable custody
    }

    private void ConfirmRetirements(RollbackReport report, IReadOnlyDictionary<long, ChangeRecord> original,
        IReadOnlyList<Pending> pending)
    {
        // Один снимок на весь откат, не запрос полного журнала на каждую настройку.
        // Успех требует и проверки значения, и подтверждения всех снятых слоёв этой настройки.
        Dictionary<long, ChangeRecord> current;
        try { current = _journal.GetAll().ToDictionary(r => r.Id); }
        catch (Exception ex)
        {
            report.Errors.Add($"Откат не подтверждён: не удалось повторно прочитать журнал. {ex.Message}");
            return;
        }

        foreach (var (ids, at, value) in pending)
        {
            if (ids.Any(id => !current.TryGetValue(id, out var saved) || !saved.RolledBack ||
                saved.RolledBackAt != at || !SameChange(original[id], saved)))
            {
                var record = original[ids[0]];
                report.Errors.Add($"{record.FixId} {record.Type} {record.Target}: журнал не подтвердил снятие всех выбранных записей.");
                continue;
            }
            if (value is null)
                report.SkippedSupersededBy.AddRange(ids.Select(id => current[id]));
            else
            {
                // Список упорядочен по убыванию Id. Записано значение только верхнего слоя.
                report.Restored.Add(current[ids[0]]);
                report.RestoredValues.Add(ids[0], value);
            }
        }
    }

    private static StateValue Destination(ChangeRecord layer, IEnumerable<ChangeRecord> active,
        Func<ChangeRecord, bool> selected, IReadOnlyDictionary<long, ChangeRecord> journal)
    {
        // Идём по исходным связям, в том числе через уже снятые слои. Иначе при откате A, затем B
        // последовательность 0 → 1 → 2 воскресила бы уже снятую настройку A.
        while (layer.ParentId is { } id)
        {
            if (id >= layer.Id || !journal.TryGetValue(id, out var parent) || parent.Type != layer.Type
                || !parent.Target.Equals(layer.Target, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Нарушена цепочка изменений в журнале.");
            if (!parent.RolledBack && !selected(parent)) return parent.After;
            layer = parent;
        }
        if (layer.Previous is not null) return layer.Previous;

        // В старом журнале есть только общий оригинал. Для выборочного отката нельзя доказать,
        // что между двумя старыми записями не было ручной правки.
        if (active.Any(r => r.Id < layer.Id && (!selected(r) || r.Before != layer.Before)))
            throw new InvalidDataException("Старый журнал не хранит промежуточное значение. Нужен откат всей цепочки этой настройки.");
        return layer.Before;
    }
}
