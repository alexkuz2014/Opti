using Opti.Core.Fixes;
using Opti.Core.Profile;

namespace Opti.Fixes.Services;

/// <summary>
/// Явное переключение автозагрузки текущего пользователя. Меняем только флаг StartupApproved,
/// не саму команду или ярлык. Обратный переключатель снимает только верхний ручной слой.
/// </summary>
public sealed class StartupService
{
    public const string SessionId = "startup";
    private const string CurrentVersion = @"HKCU\Software\Microsoft\Windows\CurrentVersion\";
    private const string Approval = CurrentVersion + @"Explorer\StartupApproved\";
    private const StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;
    private readonly IBackendRegistry _backends;
    private readonly IChangeJournal _journal;

    public StartupService(IBackendRegistry backends, IChangeJournal journal)
    {
        _backends = backends;
        _journal = journal;
    }

    public void Disable(StartupItem item) => SetEnabled(item, false);
    public void Enable(StartupItem item) => SetEnabled(item, true);

    /// <summary>Не доверяем произвольному адресу из профиля. Имя ярлыка на экране не содержит расширения.</summary>
    public static bool IsUserEntry(StartupItem item)
    {
        if (item.ApprovedKey is not { } key || string.IsNullOrWhiteSpace(item.Name) || key.Any(char.IsControl))
            return false;
        int sep = key.IndexOf('|');
        if (sep < 0 || sep != key.LastIndexOf('|')) return false;
        string path = key[..sep], name = key[(sep + 1)..];
        if (path.Equals(Approval + "Run", IgnoreCase))
            return name.Equals(item.Name, IgnoreCase) &&
                (item.Location is null || item.Location.Equals(CurrentVersion + "Run", IgnoreCase));
        if (!path.Equals(Approval + "StartupFolder", IgnoreCase) || name.IndexOfAny(['\\', '/', ':']) >= 0 ||
            !Path.GetFileNameWithoutExtension(name).Equals(item.Name, IgnoreCase)) return false;
        if (item.Location is null && item.Command is null) return true;
        return !string.IsNullOrWhiteSpace(item.Location) &&
            string.Equals(item.Command?.Replace('/', '\\'), item.Location.Replace('/', '\\').TrimEnd('\\') + "\\" + name, IgnoreCase);
    }

    private void SetEnabled(StartupItem item, bool enabled)
    {
        if (!IsUserEntry(item)) throw new InvalidOperationException("Можно изменить только проверенный пункт автозагрузки текущего пользователя.");
        string target = item.ApprovedKey!;
        var backend = _backends.Get(ChangeType.Registry);
        var current = backend.Read(target);
        if (IsEnabled(current) == enabled) return;

        var top = _journal.GetActiveLatest(ChangeType.Registry, target);
        if (top is not null && (top.FixId != FixIds.StartupDisable || !backend.SameValue(current, top.After)))
            throw Changed();

        var guarded = new BackendRegistry([new ApprovalBackend(backend, target, current, enabled)]);
        if (top?.SessionId == SessionId && IsEnabled(top.Previous ?? top.Before) == enabled)
        {
            var report = new RollbackService(guarded, _journal).RollbackRecords([top]);
            if (report.Errors.Count > 0) throw new InvalidOperationException(string.Join("; ", report.Errors));
            if (!report.RestoredValues.TryGetValue(top.Id, out var restored) || IsEnabled(restored) != enabled)
                throw Changed();
            return;
        }

        // Если пункт изменён планом оптимизации, накладываем отдельную обратимую правку, не снимая план.
        if (!_journal.GetSessions().Any(s => s.SessionId == SessionId))
            _journal.SaveSession(new SessionInfo { SessionId = SessionId, Goal = "Автозагрузка", Notes = "Автозагрузка" });
        var ctx = new ChangeContext(guarded, _journal, SessionId, FixIds.StartupDisable, new SystemProfile());
        string flag = enabled ? "02" + new string('0', 22)
            : "03000000" + Convert.ToHexString(BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()));
        ctx.Set(ChangeType.Registry, target, new StateValue(true, "Binary", flag));
        if (ctx.Unverified.Count > 0)
            throw new InvalidOperationException("Не удалось подтвердить изменение автозагрузки. Обновите список и проверьте журнал.");
    }

    internal static bool IsEnabled(StateValue flag)
    {
        if (flag == StateValue.Missing) return true;
        if (flag is { Exists: true, Kind: "Binary", Value: { Length: 8 or 24 } hex } && hex.All(Uri.IsHexDigit))
        {
            if (hex[..8] is "02000000" or "06000000") return true;
            if (hex[..8] is "03000000" or "07000000") return false;
        }
        throw new InvalidOperationException("Неизвестный формат состояния автозагрузки. Изменение отменено.");
    }

    private static InvalidOperationException Changed() =>
        new("Состояние автозагрузки изменилось. Обновите список и проверьте журнал.");

    // Повторная сверка сразу перед записью, включая откат. Реестр не предоставляет атомарной замены по условию.
    private sealed class ApprovalBackend(IStateBackend backend, string target, StateValue expected, bool enabled) : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string key) => backend.Read(key);
        public bool IsCurrent(string key, StateValue value) => backend.IsCurrent(key, value);
        public bool SameValue(StateValue snapshot, StateValue value) => backend.SameValue(snapshot, value);

        public void Write(string key, StateValue value)
        {
            if (!target.Equals(key, IgnoreCase) || IsEnabled(value) != enabled || !backend.IsCurrent(target, expected))
                throw Changed();
            backend.Write(key, value);
        }
    }
}
