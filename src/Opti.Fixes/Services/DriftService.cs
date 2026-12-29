using System.Globalization;
using Opti.Core.Fixes;
using Opti.Core.Registry;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;

namespace Opti.Fixes.Services;

/// <summary>Изменённая Opti настройка, значение которой потом поменялось (обновление Windows, установка драйвера, ручная правка).</summary>
public sealed record DriftItem(ChangeRecord Record, StateValue Current);

/// <summary>Итог по уникальным выбранным записям. Совпадение при чтении не означает восстановление.</summary>
public sealed record DriftRestoreResult(int Restored, int AlreadyMatched, int Unconfirmed);

/// <summary>
/// Сверяет журнал с системой: Windows и установщики драйверов иногда молча сбрасывают частоту экрана, схему питания и другие настройки.
/// Проверка только читает. Восстановление идёт тем же путём, что и применение: через <see cref="ChangeContext"/>, с записью в журнал.
/// </summary>
public sealed class DriftService
{
    private readonly IBackendRegistry _backends;
    private readonly IChangeJournal _journal;

    public DriftService(IBackendRegistry backends, IChangeJournal journal)
    {
        _backends = backends;
        _journal = journal;
    }

    /// <summary>Настройки без достоверного сравнения при последнем Check(). Сбой чтения всего журнала не скрываем.</summary>
    public int UnreadableCount { get; private set; }
    /// <summary>Подтверждённые изменения глобальной политики питания. Не входят в список для Restore.</summary>
    public int PowerPolicyReviewCount { get; private set; }
    /// <summary>Вернулся флаг RUNASADMIN в настройках совместимости OBS. Права запущенной программы не проверяются.</summary>
    public int ObsCompatibilityReviewCount { get; private set; }
    /// <summary>Параметры загрузки: журнал ожидает отсутствие, но чтение показывает явное значение. Только для ручной проверки.</summary>
    public int BcdReviewCount { get; private set; }
    /// <summary>Явные значения MPO там, где журнал ожидает отсутствие настройки. Только для ручной проверки.</summary>
    public int MpoReviewCount { get; private set; }
    /// <summary>Подтверждённое отличие настроек реестра или файла подкачки. Только ручная проверка.</summary>
    public int BaselineReviewCount { get; private set; }
    /// <summary>Выбор GPU для приложения отличается от записанного. Не доказывает, на какой карте работает приложение.</summary>
    public int AppGpuReviewCount { get; private set; }
    /// <summary>Задержка подменю больше 100 мс или значение удалено. Только для ручной проверки.</summary>
    public int MenuDelayReviewCount { get; private set; }
    /// <summary>Настройка анимации сворачивания отличается от записанного значения. Только для ручной проверки.</summary>
    public int MinimizeReviewCount { get; private set; }
    /// <summary>Настройка кнопки «Представление задач» отличается от записанной. Только для ручной проверки.</summary>
    public int TaskViewReviewCount { get; private set; }
    /// <summary>Отличия в настройках показа недавних файлов и частых папок. Считаем настройки, не содержимое.</summary>
    public int QuickAccessReviewCount { get; private set; }
    /// <summary>Изменился флаг показа полного пути в заголовке Проводника. Только для ручной проверки.</summary>
    public int ExplorerFullPathReviewCount { get; private set; }
    /// <summary>Вновь установлен флаг сочетания клавиш. Не определяем состояние самой функции.</summary>
    public int AccessibilityHotkeysReviewCount { get; private set; }

    // Общая команда восстановления не выполняет проверки, необходимые для изменения конфигурации загрузки.
    // Сверяем только известные адреса и операции каталога. Незнакомые записи не опрашиваем.
    private static readonly Dictionary<string, (string Fix, bool Flag)> BcdTargets = new(StringComparer.OrdinalIgnoreCase)
    {
        [Targets.Bcd("useplatformclock")] = (FixIds.BcdTimersReset, true),
        [Targets.Bcd("useplatformtick")] = (FixIds.BcdTimersReset, true),
        [Targets.Bcd("onecpu")] = (FixIds.BcdBootLimitsReset, true),
        [Targets.Bcd("numproc")] = (FixIds.BcdBootLimitsReset, false),
        [Targets.Bcd("maxmem")] = (FixIds.BcdBootLimitsReset, false),
        [Targets.Bcd("truncatememory")] = (FixIds.BcdBootLimitsReset, false),
    };

    private static bool ExplicitBcdValue(StateValue? value, bool flag)
    {
        if (value is not { Exists: true, Kind: "String", Value: { Length: > 0 } text }) return false;
        if (flag) return text is "Yes" or "No";
        return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? ulong.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _)
            : ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    private void CheckBcd(ChangeRecord r)
    {
        var prior = r.Previous ?? (r.ParentId is null ? r.Before : null);
        if (string.IsNullOrWhiteSpace(r.Target) || !BcdTargets.TryGetValue(r.Target, out var setting)
            || !string.Equals(r.FixId, setting.Fix, StringComparison.OrdinalIgnoreCase)
            || r.After != StateValue.Missing || !ExplicitBcdValue(prior, setting.Flag))
        {
            UnreadableCount++;
            return;
        }

        var live = _backends.Get(ChangeType.Bcd).Read(r.Target);
        if (live == StateValue.Missing) return;
        if (ExplicitBcdValue(live, setting.Flag)) BcdReviewCount++;
        else UnreadableCount++;
    }

    // Оба обозначения HKLM поддерживает бэкенд реестра. Сверяем адрес, а не название исправления:
    // общий путь восстановления не проверяет питание от сети и не запрашивает новый выбор пользователя.
    private static readonly string FullPowerTarget = PowerThrottlingOffFix.PolicyTarget
        .Replace(@"HKLM\", @"HKEY_LOCAL_MACHINE\", StringComparison.OrdinalIgnoreCase);

    private static bool IsPowerPolicy(ChangeRecord r) => r.Type == ChangeType.Registry &&
        (string.Equals(r.Target, PowerThrottlingOffFix.PolicyTarget, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(r.Target, FullPowerTarget, StringComparison.OrdinalIgnoreCase));

    // Новое значение могло понадобиться пользователю для устранения мерцания. Не удаляем его повторно.
    private static readonly string MpoOverride = Targets.Reg(MpoResetFix.Key, "OverlayTestMode");
    private static readonly string FullMpoOverride = MpoOverride
        .Replace(@"HKLM\", @"HKEY_LOCAL_MACHINE\", StringComparison.OrdinalIgnoreCase);

    private static string? MpoTarget(ChangeRecord r) => r.Type == ChangeType.Registry &&
        (string.Equals(r.Target, MpoOverride, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(r.Target, FullMpoOverride, StringComparison.OrdinalIgnoreCase)) ? MpoOverride : null;

    // A prior Opti record cannot authorize a fresh default normalization. Match both known
    // catalog owner IDs and exact backend-supported HKLM/HKCU aliases, even for an old journal.
    private static readonly string PagefileTarget = Targets.Reg(PageFileAutoFix.Key, "PagingFiles");
    private static readonly StateValue PagefileDisabled = new(true, "MultiString", "");
    private static readonly StateValue PagefileAutomatic = new(true, "MultiString", @"?:\pagefile.sys");
    private static readonly IReadOnlyDictionary<string, RegistryRule> BaselineRules = RegistryAuditCatalog.All
        .ToDictionary(r => Targets.Reg(r.Key, r.ValueName), StringComparer.OrdinalIgnoreCase);

    private static bool BaselineOwner(ChangeRecord r) =>
        string.Equals(r.FixId, FixIds.RegistryPerfDefaults, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(r.FixId, FixIds.RegistrySecurityDefaults, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(r.FixId, FixIds.PageFileAuto, StringComparison.OrdinalIgnoreCase);

    private static string? BaselineTarget(ChangeRecord r)
    {
        if (r.Type != ChangeType.Registry || string.IsNullOrEmpty(r.Target)) return null;
        var canonical = r.Target.StartsWith(@"HKEY_LOCAL_MACHINE\", StringComparison.OrdinalIgnoreCase)
            ? @"HKLM\" + r.Target[@"HKEY_LOCAL_MACHINE\".Length..]
            : r.Target.StartsWith(@"HKEY_CURRENT_USER\", StringComparison.OrdinalIgnoreCase)
                ? @"HKCU\" + r.Target[@"HKEY_CURRENT_USER\".Length..] : r.Target;
        return string.Equals(canonical, PagefileTarget, StringComparison.OrdinalIgnoreCase) ? PagefileTarget
            : BaselineRules.ContainsKey(canonical) ? canonical : null;
    }

    private static bool BaselineDword(StateValue? v) => v is { Exists: true, Kind: "DWord", Value: { } text } &&
        uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && v == StateValue.DWord(n);

    private void CheckBaseline(ChangeRecord r, string? target)
    {
        // Unknown/forged metadata is not authority even to classify the reading. No arbitrary target read.
        var prior = r.Previous ?? (r.ParentId is null ? r.Before : null);
        bool pagefile = string.Equals(target, PagefileTarget, StringComparison.OrdinalIgnoreCase);
        if (pagefile)
        {
            if (!string.Equals(r.FixId, FixIds.PageFileAuto, StringComparison.OrdinalIgnoreCase) ||
                prior != PagefileDisabled || r.After != PagefileAutomatic) { UnreadableCount++; return; }
        }
        else if (target is null || !BaselineRules.TryGetValue(target, out var rule) ||
                 !string.Equals(r.FixId, rule.Group == RegistryRuleGroup.Performance ? FixIds.RegistryPerfDefaults : FixIds.RegistrySecurityDefaults,
                     StringComparison.OrdinalIgnoreCase) || !BaselineDword(prior) || !rule.IsBad(prior!.Value) ||
                 r.After != (rule.DefaultDword is uint n ? StateValue.DWord(n) : StateValue.Missing))
        { UnreadableCount++; return; }
        var live = _backends.Get(ChangeType.Registry).Read(r.Target);
        if (live == r.After) return; // observation, not an Opti restoration receipt
        if (live == StateValue.Missing || (pagefile ? live is { Exists: true, Kind: "MultiString", Value: not null } : BaselineDword(live)))
            BaselineReviewCount++;
        else UnreadableCount++;
    }

    private void CheckMpo(ChangeRecord r)
    {
        var prior = r.Previous ?? (r.ParentId is null ? r.Before : null);
        if (!string.Equals(r.FixId, FixIds.MpoReset, StringComparison.OrdinalIgnoreCase)
            || prior != StateValue.DWord(5) || r.After != StateValue.Missing)
        {
            UnreadableCount++;
            return;
        }

        var live = _backends.Get(ChangeType.Registry).Read(r.Target);
        if (live == StateValue.Missing) return;
        if (live is { Exists: true, Kind: "DWord", Value: { } text }
            && uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            && live == StateValue.DWord(n)) MpoReviewCount++;
        else UnreadableCount++;
    }

    // Запись для приложения может содержать и другие параметры графики. Не восстанавливаем
    // всю строку даже при отсутствии значения: приложение и состав видеокарт могли измениться.
    private static readonly string GpuPrefix = Targets.Reg(GpuPreferenceDgpuFix.Key, "");
    private static readonly string FullGpuPrefix = GpuPrefix.Replace(@"HKCU\", @"HKEY_CURRENT_USER\");
    private static bool AppGpuFix(ChangeRecord r) => string.Equals(r.FixId, FixIds.GpuPrefDgpu, StringComparison.OrdinalIgnoreCase);

    private static string? AppGpuTarget(ChangeRecord r)
    {
        if (r.Type != ChangeType.Registry || r.Target is not { } target ||
            !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        if (target.StartsWith(GpuPrefix, StringComparison.OrdinalIgnoreCase)) return target;
        return target.StartsWith(FullGpuPrefix, StringComparison.OrdinalIgnoreCase)
            ? GpuPrefix + target[FullGpuPrefix.Length..] : null;
    }

    // Только форма имени в журнале: файл не открываем, наличие игры не предполагаем.
    private static bool AppExeName(string exe)
    {
        if (exe.Length < 4 || !char.IsAsciiLetter(exe[0]) || exe[1] != ':' || exe[2] != '\\') return false;
        var parts = exe[3..].Split('\\');
        return parts.Length > 1 && parts[^1].Length > 4 && parts.All(part => part.Length > 0
            && !part.EndsWith('.') && !part.EndsWith(' ')
            && !part.Any(c => char.IsControl(c) || c is Targets.Sep or '/' or ':' or '*' or '?' or '"' or '<' or '>'));
    }

    // null — формат не подтверждён. Не выбираем последнюю пару, если ключ дублируется.
    private static bool? AppPreferenceChanged(StateValue live)
    {
        if (live == StateValue.Missing) return true;
        if (live is not { Exists: true, Kind: "String", Value: { Length: > 0 } text }) return null;
        static bool Token(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? choice = null;
        if (text.EndsWith(';')) text = text[..^1];
        foreach (var pair in text.Split(';'))
        {
            int i = pair.IndexOf('=');
            if (i <= 0 || i == pair.Length - 1) return null;
            var key = pair[..i];
            var value = pair[(i + 1)..];
            if (!char.IsAsciiLetter(key[0]) || !key.All(Token) || !value.All(Token) || !seen.Add(key)) return null;
            if (key.Equals("GpuPreference", StringComparison.OrdinalIgnoreCase)) choice = value;
        }
        return choice switch { "2" => false, null or "0" or "1" => true, _ => null };
    }

    private void CheckAppGpu(ChangeRecord r, string? target)
    {
        var prior = r.Previous ?? (r.ParentId is null ? r.Before : null);
        if (target is null || !AppGpuFix(r) || !AppExeName(target[GpuPrefix.Length..]) ||
            prior != StateValue.Missing || r.After != StateValue.Str("GpuPreference=2;"))
        {
            UnreadableCount++;
            return;
        }

        var changed = AppPreferenceChanged(_backends.Get(ChangeType.Registry).Read(r.Target));
        if (changed == true) AppGpuReviewCount++;
        else if (changed is null) UnreadableCount++;
    }

    private static readonly string MenuDelay = Targets.Reg(@"HKCU\Control Panel\Desktop", "MenuShowDelay");
    private static readonly string FullMenuDelay = MenuDelay.Replace(@"HKCU\", @"HKEY_CURRENT_USER\");

    private static string? MenuTarget(ChangeRecord r) => r.Type == ChangeType.Registry &&
        (string.Equals(r.Target, MenuDelay, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(r.Target, FullMenuDelay, StringComparison.OrdinalIgnoreCase)) ? MenuDelay : null;

    private void CheckMenuDelay(ChangeRecord r)
    {
        var prior = r.Previous ?? (r.ParentId is null ? r.Before : null);
        if (!string.Equals(r.FixId, "TWEAK_FAST_MENUS", StringComparison.OrdinalIgnoreCase)
            || r.After != StateValue.Str("100") || (r.ParentId is null && prior != r.Before)
            || (prior != StateValue.Missing && TweakService.MenuMilliseconds(prior) is not > 100))
        {
            UnreadableCount++;
            return;
        }

        var live = _backends.Get(ChangeType.Registry).Read(r.Target);
        var delay = TweakService.MenuMilliseconds(live);
        // Задержка 0–100 мс уже удовлетворяет цели. Отсутствие не означает конкретное число.
        if (live == StateValue.Missing || delay is > 100) MenuDelayReviewCount++;
        else if (delay is null) UnreadableCount++;
    }

    private static readonly string MinAnimate = Targets.Reg(@"HKCU\Control Panel\Desktop\WindowMetrics", "MinAnimate");
    private static readonly string FullMinAnimate = MinAnimate.Replace(@"HKCU\", @"HKEY_CURRENT_USER\");

    private static string? MinimizeTarget(ChangeRecord r) => r.Type == ChangeType.Registry &&
        (string.Equals(r.Target, MinAnimate, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(r.Target, FullMinAnimate, StringComparison.OrdinalIgnoreCase)) ? MinAnimate : null;

    private static readonly string TaskViewButton = Targets.Reg(
        @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowTaskViewButton");
    private static readonly string FullTaskViewButton = TaskViewButton.Replace(@"HKCU\", @"HKEY_CURRENT_USER\");

    private static string? TaskViewTarget(ChangeRecord r) => r.Type == ChangeType.Registry &&
        (string.Equals(r.Target, TaskViewButton, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(r.Target, FullTaskViewButton, StringComparison.OrdinalIgnoreCase)) ? TaskViewButton : null;

    private const string Explorer = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer";
    private static readonly string ShowRecent = Targets.Reg(Explorer, "ShowRecent");
    private static readonly string ShowFrequent = Targets.Reg(Explorer, "ShowFrequent");
    private static readonly Dictionary<string, string> QuickAccessTargets = new(StringComparer.OrdinalIgnoreCase)
    {
        [ShowRecent] = ShowRecent,
        [ShowFrequent] = ShowFrequent,
        [ShowRecent.Replace(@"HKCU\", @"HKEY_CURRENT_USER\")] = ShowRecent,
        [ShowFrequent.Replace(@"HKCU\", @"HKEY_CURRENT_USER\")] = ShowFrequent,
    };

    private static string? QuickAccessTarget(ChangeRecord r) =>
        r.Type == ChangeType.Registry && r.Target is { } target ? QuickAccessTargets.GetValueOrDefault(target) : null;

    // Только переключатель видимости. Пути и заголовки окон не читаем.
    private static readonly string ExplorerTitle = Targets.Reg(Explorer + @"\CabinetState", "FullPath");
    private static readonly string FullExplorerTitle = ExplorerTitle.Replace(@"HKCU\", @"HKEY_CURRENT_USER\");

    private static string? ExplorerTitleTarget(ChangeRecord r) => r.Type == ChangeType.Registry &&
        (string.Equals(r.Target, ExplorerTitle, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(r.Target, FullExplorerTitle, StringComparison.OrdinalIgnoreCase)) ? ExplorerTitle : null;

    // Сравниваем тип и значение настройки, не фактическое поведение интерфейса.
    // null — нет достоверной пары «до/после» либо текущее значение не распознано.
    private bool? DesktopSwitchChanged(ChangeRecord r, string owner, StateValue alternative, StateValue applied)
    {
        var prior = r.Previous ?? (r.ParentId is null ? r.Before : null);
        if (!string.Equals(r.FixId, owner, StringComparison.OrdinalIgnoreCase)
            || r.After != applied || (r.ParentId is null && prior != r.Before)
            || (prior != StateValue.Missing && prior != alternative)) return null;

        var live = _backends.Get(ChangeType.Registry).Read(r.Target);
        if (live == StateValue.Missing || live == alternative) return true;
        return live == applied ? false : null;
    }

    // Flags объединяет разные параметры. Сверяем только сочетание, всю старую строку не возвращаем.
    private static readonly string StickyFlags = Targets.Reg(AccessibilityHotkeysOffFix.StickyKey, "Flags");
    private static readonly string FilterFlags = Targets.Reg(AccessibilityHotkeysOffFix.FilterKey, "Flags");
    private static readonly Dictionary<string, string> ShortcutTargets = new(StringComparer.OrdinalIgnoreCase)
    {
        [StickyFlags] = StickyFlags,
        [FilterFlags] = FilterFlags,
        [StickyFlags.Replace(@"HKCU\", @"HKEY_CURRENT_USER\")] = StickyFlags,
        [FilterFlags.Replace(@"HKCU\", @"HKEY_CURRENT_USER\")] = FilterFlags,
    };

    private static string? ShortcutTarget(ChangeRecord r) =>
        r.Type == ChangeType.Registry && r.Target is { } target ? ShortcutTargets.GetValueOrDefault(target) : null;

    private static bool ShortcutOwner(ChangeRecord r) =>
        string.Equals(r.FixId, FixIds.AccessibilityHotkeysOff, StringComparison.OrdinalIgnoreCase);

    private static int? ShortcutFlags(StateValue? value) =>
        value is { Exists: true, Kind: "String", Value: { } text } &&
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int flags) &&
        flags.ToString(CultureInfo.InvariantCulture) == text ? flags : null;

    private void CheckShortcuts(ChangeRecord r, string? target)
    {
        var prior = r.Previous ?? (r.ParentId is null ? r.Before : null);
        if (target is null || !ShortcutOwner(r) || (r.ParentId is null && prior != r.Before)
            || ShortcutFlags(prior) is not int flags || (flags & 4) == 0 || (flags & 1) != 0
            || r.After != StateValue.Str((flags & ~4).ToString(CultureInfo.InvariantCulture)))
        {
            UnreadableCount++;
            return;
        }

        var live = ShortcutFlags(_backends.Get(ChangeType.Registry).Read(r.Target));
        if (live is null) UnreadableCount++;
        else if ((live.Value & 4) != 0) AccessibilityHotkeysReviewCount++;
    }

    // В Layers хранится вся строка настроек совместимости. Старое значение нельзя повторно
    // записывать или удалять целиком: другие флаги с тех пор мог выбрать пользователь.
    private static readonly Dictionary<string, string> ObsKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        [ObsNoAdminFix.LayersKeyHkcu] = ObsNoAdminFix.LayersKeyHkcu,
        [ObsNoAdminFix.LayersKeyHklm] = ObsNoAdminFix.LayersKeyHklm,
        [ObsNoAdminFix.LayersKeyHkcu.Replace(@"HKCU\", @"HKEY_CURRENT_USER\")] = ObsNoAdminFix.LayersKeyHkcu,
        [ObsNoAdminFix.LayersKeyHklm.Replace(@"HKLM\", @"HKEY_LOCAL_MACHINE\")] = ObsNoAdminFix.LayersKeyHklm,
    };

    private static bool ObsFix(ChangeRecord r) => string.Equals(r.FixId, FixIds.ObsNoAdmin, StringComparison.OrdinalIgnoreCase);

    private static string? ObsTarget(ChangeRecord r)
    {
        if (r.Type != ChangeType.Registry || string.IsNullOrEmpty(r.Target) ||
            !r.Target.EndsWith("obs64.exe", StringComparison.OrdinalIgnoreCase)) return null;
        var sep = r.Target.LastIndexOf(Targets.Sep);
        if (sep <= 0 || !ObsKeys.TryGetValue(r.Target[..sep], out var key)) return null;
        var exe = r.Target[(sep + 1)..];
        return exe.EndsWith(@"\obs64.exe", StringComparison.OrdinalIgnoreCase) || exe.Equals("obs64.exe", StringComparison.OrdinalIgnoreCase)
            ? Targets.Reg(key, exe) : null;
    }

    private static bool RemovedObsFlag(ChangeRecord r)
    {
        var prior = r.Previous ?? (r.ParentId is null ? r.Before : null);
        if (prior is not { Exists: true, Kind: "String", Value: { } flags } || !ObsNoAdminFix.PlainLayer(flags)) return false;
        var cleaned = ObsNoAdminFix.RemoveRunAsAdmin(flags);
        if (cleaned == flags) return false;
        if (cleaned is null) return r.After == StateValue.Missing;
        // Старые версии могли нормализовать пробелы. Состав и порядок прочих флагов должны совпасть.
        return r.After is { Exists: true, Kind: "String", Value: { } saved } && ObsNoAdminFix.PlainLayer(saved) &&
            cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries).SequenceEqual(saved.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    // Сцены OBS и другие файлы программа-владелец переписывает сама. Не предлагаем их восстанавливать.
    private IEnumerable<ChangeRecord> Latest() => _journal.GetAll()
        .Where(r => !r.RolledBack && r.Type != ChangeType.File)
        .GroupBy(r => r.Type)
        .SelectMany(g => g.GroupBy(r => IsPowerPolicy(r) ? PowerThrottlingOffFix.PolicyTarget
            : MpoTarget(r) ?? BaselineTarget(r) ?? AppGpuTarget(r) ?? MenuTarget(r) ?? MinimizeTarget(r) ?? TaskViewTarget(r)
                ?? QuickAccessTarget(r) ?? ExplorerTitleTarget(r) ?? ShortcutTarget(r) ?? ObsTarget(r) ?? r.Target,
            StringComparer.OrdinalIgnoreCase))
        .Select(g => g.MaxBy(r => r.Id)!);

    // В отличие от значения реестра или параметра BCD, отсутствие показания питания или
    // адаптера может означать, что не удался запрос или устройство недоступно.
    private static bool Known(ChangeType type, StateValue? value) =>
        value is { Exists: true } || (value == StateValue.Missing && type is ChangeType.Registry or ChangeType.Bcd);

    /// <summary>Для каждой настройки берётся последнее действующее изменение: его «после» и должно быть в системе сейчас.</summary>
    public IReadOnlyList<DriftItem> Check()
    {
        UnreadableCount = 0;
        PowerPolicyReviewCount = 0;
        ObsCompatibilityReviewCount = 0;
        BcdReviewCount = 0;
        MpoReviewCount = 0;
        BaselineReviewCount = 0;
        AppGpuReviewCount = 0;
        MenuDelayReviewCount = 0;
        MinimizeReviewCount = 0;
        TaskViewReviewCount = 0;
        QuickAccessReviewCount = 0;
        ExplorerFullPathReviewCount = 0;
        AccessibilityHotkeysReviewCount = 0;
        var result = new List<DriftItem>();
        foreach (var r in Latest())
        {
            try
            {
                var shortcut = ShortcutTarget(r);
                if (shortcut is not null || ShortcutOwner(r))
                {
                    CheckShortcuts(r, shortcut);
                    continue;
                }
                if (r.Type == ChangeType.Bcd)
                {
                    CheckBcd(r);
                    continue;
                }
                if (MpoTarget(r) is not null)
                {
                    CheckMpo(r);
                    continue;
                }
                var baseline = BaselineTarget(r);
                if (baseline is not null || BaselineOwner(r))
                {
                    CheckBaseline(r, baseline);
                    continue;
                }
                var app = AppGpuTarget(r);
                if (app is not null || AppGpuFix(r))
                {
                    CheckAppGpu(r, app);
                    continue;
                }
                if (MenuTarget(r) is not null)
                {
                    CheckMenuDelay(r);
                    continue;
                }
                if (MinimizeTarget(r) is not null)
                {
                    var changed = DesktopSwitchChanged(r, "TWEAK_INSTANT_MINIMIZE", StateValue.Str("1"), StateValue.Str("0"));
                    if (changed == true) MinimizeReviewCount++;
                    else if (changed is null) UnreadableCount++;
                    continue;
                }
                if (TaskViewTarget(r) is not null)
                {
                    var changed = DesktopSwitchChanged(r, "TWEAK_NO_TASKVIEW_BUTTON", StateValue.DWord(1), StateValue.DWord(0));
                    if (changed == true) TaskViewReviewCount++;
                    else if (changed is null) UnreadableCount++;
                    continue;
                }
                if (QuickAccessTarget(r) is not null)
                {
                    // У второй настройки может не быть записи Opti: не запрашиваем её заодно.
                    var changed = DesktopSwitchChanged(r, "TWEAK_NO_RECENT_IN_QUICK_ACCESS", StateValue.DWord(1), StateValue.DWord(0));
                    if (changed == true) QuickAccessReviewCount++;
                    else if (changed is null) UnreadableCount++;
                    continue;
                }
                if (ExplorerTitleTarget(r) is not null)
                {
                    var changed = DesktopSwitchChanged(r, "TWEAK_EXPLORER_FULL_PATH", StateValue.DWord(0), StateValue.DWord(1));
                    if (changed == true) ExplorerFullPathReviewCount++;
                    else if (changed is null) UnreadableCount++;
                    continue;
                }
                var obs = ObsTarget(r);
                if (obs is not null || ObsFix(r))
                {
                    if (obs is null || !ObsFix(r) || !ObsNoAdminFix.KnownObsPath(Targets.Split2(obs).Right) || !RemovedObsFlag(r))
                    {
                        UnreadableCount++;
                        continue;
                    }
                    var live = _backends.Get(r.Type).Read(r.Target);
                    if (live == StateValue.Missing) continue;
                    if (live is not { Exists: true, Kind: "String", Value: { } flags } || !ObsNoAdminFix.PlainLayer(flags))
                        UnreadableCount++;
                    else if (ObsNoAdminFix.RemoveRunAsAdmin(flags) != flags) ObsCompatibilityReviewCount++;
                    continue;
                }
                var backend = _backends.Get(r.Type);
                var current = backend.Read(r.Target);
                if (!Known(r.Type, current) || !Known(r.Type, r.After)) UnreadableCount++;
                else if (IsPowerPolicy(r))
                {
                    if (r.After is not { Exists: true, Kind: "DWord", Value: "1" }) UnreadableCount++;
                    else if (current == StateValue.Missing || current == StateValue.DWord(0)) PowerPolicyReviewCount++;
                    else if (current != r.After) UnreadableCount++;
                }
                else if (!backend.SameValue(current, r.After))
                {
                    var permitted = TweakService.CanRestoreUpdateSharing(r, current);
                    if (permitted == true) result.Add(new DriftItem(r, current));
                    else if (permitted is null) UnreadableCount++;
                }
            }
            catch { UnreadableCount++; }
        }
        return result;
    }

    private static bool SameActive(ChangeRecord expected, ChangeRecord? saved) =>
        !expected.RolledBack && saved is { RolledBack: false } && expected.Id == saved.Id &&
        expected.Type == saved.Type && expected.Target == saved.Target && expected.Timestamp == saved.Timestamp &&
        expected.SessionId == saved.SessionId && expected.FixId == saved.FixId && expected.ParentId == saved.ParentId &&
        expected.Before == saved.Before && expected.Previous == saved.Previous && expected.After == saved.After;

    /// <summary>Только явное восстановление. Считаем лишь подтверждённые изменения, не попытки записи.</summary>
    public int Restore(IEnumerable<DriftItem> items) => RestoreCore(items)?.Restored ?? 0;

    /// <summary>Если журнал недоступен, ни один пункт готового списка не подтверждён.</summary>
    public DriftRestoreResult RestoreWithResult(IReadOnlyList<DriftItem> items) =>
        RestoreCore(items) ?? new(0, 0, items.DistinctBy(i => i.Record.Id).Count());

    private DriftRestoreResult? RestoreCore(IEnumerable<DriftItem> items)
    {
        Dictionary<long, ChangeRecord> active;
        try { active = Latest().ToDictionary(r => r.Id); }
        catch { return null; }

        int selected = 0, restored = 0, matched = 0;
        foreach (var item in items.DistinctBy(i => i.Record.Id))
        {
            selected++;
            var r = item.Record;
            if (r.Type == ChangeType.Bcd || IsPowerPolicy(r) || MpoTarget(r) is not null || BaselineOwner(r) || BaselineTarget(r) is not null || MenuTarget(r) is not null ||
                MinimizeTarget(r) is not null || TaskViewTarget(r) is not null || QuickAccessTarget(r) is not null ||
                ExplorerTitleTarget(r) is not null || AppGpuFix(r) || AppGpuTarget(r) is not null ||
                ShortcutOwner(r) || ShortcutTarget(r) is not null || ObsFix(r) || ObsTarget(r) is not null ||
                !active.TryGetValue(r.Id, out var owner) || !SameActive(r, owner) ||
                !Known(r.Type, item.Current) || !Known(r.Type, r.After) ||
                TweakService.CanRestoreUpdateSharing(r, item.Current) != true) continue;
            try
            {
                var backend = _backends.Get(r.Type);
                var journal = new RestoreJournal(_journal, backend, item);
                var ctx = new ChangeContext(new BackendRegistry([backend]), journal, r.SessionId, r.FixId, new Opti.Core.Profile.SystemProfile());
                var receipt = ctx.Set(r.Type, r.Target, r.After, restoreDriftId: r.Id);
                if (receipt is null)
                {
                    // Set уже прочитал совпадающее значение и ничего не записал. Не приписываем совпадение Opti.
                    if (item.Current != r.After && SameActive(r, owner)) matched++;
                }
                else if (ctx.Unverified.Count == 0 && journal.Confirmed(receipt)) restored++;
            }
            catch { /* Не выдаём сбой за успех и не повторяем запись. Независимые настройки можно проверить отдельно. */ }
        }
        return new(restored, matched, selected - restored - matched);
    }

    // Ограничиваем журнал одним выбранным слоем. ChangeContext по-прежнему единственный
    // исполнитель записи; ему недостаточно сверки только Id и After при замене журнала.
    private sealed class RestoreJournal(IChangeJournal inner, IStateBackend backend, DriftItem item) : IChangeJournal
    {
        private ChangeRecord? _added;

        public ChangeRecord? GetActiveLatest(ChangeType type, string target)
        {
            var owner = inner.GetActiveLatest(type, target);
            return SameActive(item.Record, owner) ? owner : throw Stale();
        }

        public long Append(ChangeRecord record)
        {
            if (record.Previous != item.Current || record.ParentId != item.Record.Id) throw Stale();
            record.Id = inner.Append(record);
            // Перед записью в Windows ещё раз сверяем цепочку и снимок. Атомарной замены в Windows нет.
            // При ошибке чтения оставляем свидетельство в журнале.
            if (!Confirmed(record)) throw Stale();
            _added = record;
            var now = backend.Read(record.Target);
            if (!Known(record.Type, now)) throw Stale();
            if (now != item.Current)
            {
                // Записи в Windows заведомо ещё не было. Снимаем лишь собственный проверенный черновик.
                Remove(record.Id);
                throw Stale();
            }
            return record.Id;
        }

        public bool Confirmed(ChangeRecord record)
        {
            if (record.Id <= item.Record.Id) return false;
            var rows = inner.GetAll();
            return SameActive(record, rows.SingleOrDefault(r => r.Id == record.Id)) &&
                SameActive(item.Record, rows.SingleOrDefault(r => r.Id == item.Record.Id)) &&
                // Другой активный слой не должен вклиниться между проверкой владельца и Append.
                !rows.Any(r => !r.RolledBack && r.Type == record.Type && r.Id > item.Record.Id &&
                    r.Id != record.Id && r.Target.Equals(record.Target, StringComparison.OrdinalIgnoreCase));
        }

        public void Remove(long id)
        {
            // При отказе до изменения нельзя снять чужую запись, даже если её номер совпадает.
            if (_added is null || _added.Id != id || !Confirmed(_added)) throw Stale();
            inner.Remove(id);
        }

        private static InvalidOperationException Stale() => new("Настройка или журнал изменились. Повторите проверку.");
        public StateValue? GetActiveOriginal(ChangeType type, string target) => throw new NotSupportedException();
        public IReadOnlyList<ChangeRecord> GetAll() => throw new NotSupportedException();
        public IReadOnlyList<SessionInfo> GetSessions() => throw new NotSupportedException();
        public void SaveSession(SessionInfo session) => throw new NotSupportedException();
        public void MarkRolledBack(long recordId, DateTimeOffset at) => throw new NotSupportedException();
    }
}
