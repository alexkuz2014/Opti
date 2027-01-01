using Opti.Core.Profile;

namespace Opti.Core.Fixes;

/// <summary>
/// Единственный путь, через который исправления меняют систему.
/// Гарантии:
///  1) исходное значение читается и пишется в журнал ДО изменения;
///  2) если прочитать/записать исходное не удалось — изменение не выполняется;
///  3) храним и исходное значение цепочки, и фактическое состояние перед каждым изменением.
/// </summary>
public sealed class ChangeContext
{
    private readonly IBackendRegistry _backends;
    private readonly IChangeJournal _journal;
    private readonly List<ChangeRecord> _records = new();
    private List<VerifiedPostWriteReadback>? _verifiedReadbacks;

    public ChangeContext(IBackendRegistry backends, IChangeJournal journal, string sessionId, string fixId,
        SystemProfile profile, IReadOnlyDictionary<string, string>? options = null)
    {
        Profile = profile;
        _backends = backends;
        _journal = journal;
        SessionId = sessionId;
        FixId = fixId;
        Options = options ?? new Dictionary<string, string>();
    }

    public string SessionId { get; }
    /// <summary>Профиль, по которому строился план.</summary>
    public SystemProfile Profile { get; }
    public string FixId { get; }
    /// <summary>Параметры, выбранные пользователем (например, какие пункты автозагрузки отключить).</summary>
    public IReadOnlyDictionary<string, string> Options { get; }
    public IReadOnlyList<ChangeRecord> Records => _records;
    private readonly List<ChangeRecord> _unverified = new();
    /// <summary>Записи, после которых повторное чтение вернуло не то значение: Windows приняла вызов, но настройка не изменилась (или не читается).</summary>
    public IReadOnlyList<ChangeRecord> Unverified => _unverified;

    /// <summary>Включает сбор подтверждённых чтений для этого вызова Apply. Сам сбор не пишет в журнал.</summary>
    public IReadOnlyList<VerifiedPostWriteReadback> TrackVerifiedReadbacks() =>
        (_verifiedReadbacks ??= new()).AsReadOnly();

    // Keep the terminating BCD phase, or the first uncertain readback, without recording raw target/output.
    public BcdFailureEvidence? BcdFailure { get; private set; }

    public StateValue Read(ChangeType type, string target)
    {
        try { return _backends.Get(type).Read(target); }
        catch (Exception ex) when (type == ChangeType.Bcd)
        {
            BcdFailure = BcdFailureEvidence.From(BcdFailurePhase.InitialRead, ex);
            throw;
        }
    }

    /// <summary>Устанавливает значение с журналированием. Возвращает null, если значение уже такое.</summary>
    public ChangeRecord? Set(ChangeType type, string target, StateValue value, long? restoreDriftId = null) =>
        SetCore(type, target, value, restoreDriftId, expected: null);

    /// <summary>
    /// Требует отсутствия настройки при чтении исходного состояния для журнала.
    /// Это не атомарная операция: система может измениться между чтением и записью.
    /// </summary>
    public ChangeRecord? SetIfMissing(ChangeType type, string target, StateValue value) =>
        SetIfCurrent(type, target, StateValue.Missing, value);

    /// <summary>Точное совпадение типа и значения при чтении для журнала. Не атомарная операция.</summary>
    public ChangeRecord? SetIfCurrent(ChangeType type, string target, StateValue expected, StateValue value) =>
        SetCore(type, target, value, null, expected ?? throw new ArgumentNullException(nameof(expected)));

    /// <summary>New display corrections retain the existing journal address and Hz values.
    /// The bound backend must verify the live reviewed resolution/depth/path; legacy rollback
    /// records remain Hz-only and are not represented as possessing this scope.</summary>
    public ChangeRecord? SetScopedDisplayRefresh(DisplayRefreshScope scope)
    {
        if (_backends.Get(ChangeType.Display) is not IScopedDisplayRefreshBackend scoped)
            throw new ChangeAbortedException("Не удалось независимо проверить текущий режим экрана.");
        var backend = scoped.BindDisplayRefresh(scope);
        static StateValue Hz(int value) => StateValue.Str(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var current = backend.Read(scope.Target);
        if (current == Hz(scope.ProposedHz) || current == Hz(scope.ProposedHz - 1)) return null;
        if (current != Hz(scope.BeforeHz))
            throw new ChangeAbortedException("Частота экрана изменилась или недоступна. Повторите анализ перед изменением.");
        return SetCore(ChangeType.Display, scope.Target, Hz(scope.ProposedHz), null, current, backend);
    }

    private ChangeRecord? SetCore(ChangeType type, string target, StateValue value, long? restoreDriftId, StateValue? expected, IStateBackend? boundBackend = null)
    {
        var backend = boundBackend ?? _backends.Get(type);
        StateValue current;
        try { current = backend.Read(target); }
        catch (Exception ex)
        {
            if (type == ChangeType.Bcd) BcdFailure = BcdFailureEvidence.From(BcdFailurePhase.BeforeWrite, ex);
            throw new ChangeAbortedException($"Не удалось прочитать исходное значение {type} {target}: {ex.Message}", ex);
        }

        // Даже совпадающее новое значение мог выбрать пользователь. Не присваиваем его себе.
        // Два чтения файла создают разные пути копий: сверяем их байты, не декодированный текст.
        if (expected is not null && current != expected &&
            !(type == ChangeType.File && expected is { Exists: true, Kind: "BackupPath" } &&
              current is { Exists: true, Kind: "BackupPath" } && backend.SameValue(current, expected)))
            throw new ChangeAbortedException(expected == StateValue.Missing
                ? "После проверки появилась настройка. Повторите анализ перед изменением."
                : "Настройка изменилась после проверки. Повторите анализ перед изменением.");

        ChangeRecord record;
        try
        {
            if (backend.SameValue(current, value)) return null;
            var parent = _journal.GetActiveLatest(type, target);
            // Между применениями значение могли поменять вручную. Такая правка — новое основание,
            // а не часть старой цепочки. Исключение: явное восстановление того же исправления (DriftService).
            if (restoreDriftId is not null && (parent?.Id != restoreDriftId || parent.After != value))
                throw new InvalidOperationException("Список изменений устарел. Повторите проверку.");
            if (parent is not null && restoreDriftId is null && !backend.SameValue(current, parent.After))
                parent = null;
            record = new ChangeRecord
            {
                FixId = FixId, Type = type, Target = target, SessionId = SessionId,
                Before = parent?.Before ?? current, Previous = current, ParentId = parent?.Id, After = value,
            };
            record.Id = _journal.Append(record);
        }
        catch (Exception ex)
        {
            if (type == ChangeType.Bcd) BcdFailure = BcdFailureEvidence.From(BcdFailurePhase.JournalIntent, ex, BcdFailureReason.JournalIntentUnconfirmed);
            throw new ChangeAbortedException($"Не удалось сохранить исходное значение в журнал: {ex.Message}", ex);
        }

        try { backend.Write(target, value); }
        catch (Exception ex)
        {
            if (type == ChangeType.Bcd) BcdFailure = BcdFailureEvidence.From(BcdFailurePhase.Write, ex);
            // Сбой мог произойти и после изменения (например, на втором вызове powercfg).
            // Удалить запись можно, только если удалось подтвердить, что исходное состояние сохранено.
            var message = $"Не удалось изменить {type} {target}: {ex.Message}";
            var removed = false;
            try
            {
                if (backend.IsCurrent(target, current))
                {
                    _journal.Remove(record.Id);
                    removed = true;
                }
            }
            catch (Exception check)
            {
                message += $" | Не удалось проверить состояние или снять запись журнала: {check.Message}";
            }
            if (!removed)
            {
                _records.Add(record);
                _unverified.Add(record);
                // A failed scoped display write may have reached Windows before the loss of
                // mode/path custody. Never fall into automatic compensation through the old
                // unscoped Hz-only backend. Retain the uncertain journal intent for review.
                if (boundBackend is not null) return record;
            }
            throw new ChangeAbortedException(message, ex);
        }
        _records.Add(record);
        bool verified = false;
        try { verified = backend.IsCurrent(target, value); }
        catch (Exception ex)
        {
            // Ошибка чтения — не подтверждение.
            if (type == ChangeType.Bcd) BcdFailure ??= BcdFailureEvidence.From(BcdFailurePhase.Readback, ex);
        }
        if (!verified)
        {
            _unverified.Add(record);
            if (type == ChangeType.Bcd) BcdFailure ??= new(BcdFailurePhase.Readback, BcdFailureReason.StateMismatch);
        }
        else if (_verifiedReadbacks is not null) _verifiedReadbacks.Add(new VerifiedPostWriteReadback(record));
        return record;
    }

    public ChangeRecord? Delete(ChangeType type, string target) => Set(type, target, StateValue.Missing);
}

/// <summary>Свидетельство успешного сравнения с состоянием бэкенда после записи, не новое чтение.</summary>
public sealed class VerifiedPostWriteReadback
{
    private readonly ChangeRecord _intent;

    internal VerifiedPostWriteReadback(ChangeRecord record) => _intent = Copy(record);

    // Ни перечисление результатов, ни изменения Id/флага отката у исходного объекта не меняют свидетельство.
    public ChangeRecord CopyJournalIntent() => Copy(_intent);

    private static ChangeRecord Copy(ChangeRecord r) => new()
    {
        Id = r.Id, FixId = r.FixId, Type = r.Type, Target = r.Target, Before = r.Before,
        Previous = r.Previous, ParentId = r.ParentId, After = r.After, Timestamp = r.Timestamp,
        SessionId = r.SessionId, RolledBack = r.RolledBack, RolledBackAt = r.RolledBackAt,
    };
}

public sealed class ChangeAbortedException : Exception
{
    public BcdFailureEvidence? BcdFailure { get; }
    public ChangeAbortedException(string message, Exception? inner = null, BcdFailureEvidence? bcdFailure = null)
        : base(message, inner) => BcdFailure = bcdFailure;
}
