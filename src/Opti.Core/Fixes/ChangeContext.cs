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

    public StateValue Read(ChangeType type, string target) => _backends.Get(type).Read(target);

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

    private ChangeRecord? SetCore(ChangeType type, string target, StateValue value, long? restoreDriftId, StateValue? expected)
    {
        var backend = _backends.Get(type);
        StateValue current;
        try { current = backend.Read(target); }
        catch (Exception ex) { throw new ChangeAbortedException($"Не удалось прочитать исходное значение {type} {target}: {ex.Message}", ex); }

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
        catch (Exception ex) { throw new ChangeAbortedException($"Не удалось сохранить исходное значение в журнал: {ex.Message}", ex); }

        try { backend.Write(target, value); }
        catch (Exception ex)
        {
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
            }
            throw new ChangeAbortedException(message, ex);
        }
        _records.Add(record);
        try { if (!backend.IsCurrent(target, value)) _unverified.Add(record); }
        catch { _unverified.Add(record); }
        return record;
    }

    public ChangeRecord? Delete(ChangeType type, string target) => Set(type, target, StateValue.Missing);
}

public sealed class ChangeAbortedException : Exception
{
    public ChangeAbortedException(string message, Exception? inner = null) : base(message, inner) { }
}
