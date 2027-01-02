namespace Opti.Core.Fixes;

/// <summary>
/// Унифицированный доступ к одному виду настроек. Read должен вернуть точное
/// текущее состояние, Write(Missing) — удалить значение.
/// </summary>
public interface IStateBackend
{
    ChangeType Type { get; }
    StateValue Read(string target);
    void Write(string target, StateValue value);
    /// <summary>У файла снимок и записанное значение могут быть представлены по-разному.</summary>
    bool SameValue(StateValue snapshot, StateValue value) => snapshot == value;
    /// <summary>Проверка без создания лишней резервной копии. Ошибку чтения не считаем совпадением.</summary>
    bool IsCurrent(string target, StateValue value) => SameValue(Read(target), value);
}

/// <summary>Local observation scope for a new display correction. The path identity is
/// an in-process opaque token, not a persisted journal target.</summary>
public sealed record DisplayRefreshScope(string Target, int Width, int Height, int BitsPerPixel,
    int BeforeHz, int ProposedHz, string? ActivePathToken);

/// <summary>Bind the same reviewed mode through the immediate write and readback. A backend
/// without this capability must not perform a newly reviewed display correction.</summary>
public interface IScopedDisplayRefreshBackend
{
    IStateBackend BindDisplayRefresh(DisplayRefreshScope scope);
}

public interface IBackendRegistry
{
    IStateBackend Get(ChangeType type);
}

public sealed class BackendRegistry : IBackendRegistry
{
    private readonly Dictionary<ChangeType, IStateBackend> _map;
    public BackendRegistry(IEnumerable<IStateBackend> backends) => _map = backends.ToDictionary(b => b.Type);
    public IStateBackend Get(ChangeType type) =>
        _map.TryGetValue(type, out var b) ? b : throw new NotSupportedException($"Нет бэкенда для {type}");
}

/// <summary>Журнал изменений (SQLite в продукте, память в тестах).</summary>
public interface IChangeJournal
{
    /// <summary>Самое раннее исходное значение для активной (не откаченной) цепочки изменений этой настройки.</summary>
    StateValue? GetActiveOriginal(ChangeType type, string target);
    /// <summary>Верхний действующий слой. По нему отличаем продолжение цепочки от новой ручной настройки.</summary>
    ChangeRecord? GetActiveLatest(ChangeType type, string target) =>
        GetAll().Where(r => !r.RolledBack && r.Type == type && r.Target.Equals(target, StringComparison.OrdinalIgnoreCase))
            .MaxBy(r => r.Id);
    /// <summary>Записывает изменение. Вызывается ДО фактического изменения настройки.</summary>
    long Append(ChangeRecord record);
    void Remove(long recordId);
    void MarkRolledBack(long recordId, DateTimeOffset at);
    /// <summary>Все снятые слои одной настройки отмечаются вместе.</summary>
    void MarkRolledBack(IEnumerable<long> recordIds, DateTimeOffset at)
    {
        foreach (var id in recordIds) MarkRolledBack(id, at);
    }
    IReadOnlyList<ChangeRecord> GetAll();
    /// <summary>Для показа твиков: все активные слои реестра в порядке GetAll, включая другие исправления.</summary>
    IReadOnlyList<ChangeRecord> GetActiveRegistryLayers() =>
        GetAll().Where(r => !r.RolledBack && r.Type == ChangeType.Registry).ToArray();
    void SaveSession(SessionInfo session);
    IReadOnlyList<SessionInfo> GetSessions();
}

public sealed class SessionInfo
{
    public required string SessionId { get; init; }
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.Now;
    public string? Goal { get; set; }
    public string? RestorePoint { get; set; }
    public string? Notes { get; set; }
}

public interface IRestorePointService
{
    /// <summary>Создаёт точку восстановления. Возвращает описание или null, если защита системы выключена.</summary>
    string? TryCreate(string description, out string? error);
}
