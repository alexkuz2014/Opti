using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;

namespace Opti.Fixes.Services;

/// <summary>
/// Включение и выключение твиков удобства через общий журнал изменений.
/// Включение пишет исходные значения в журнал до изменения; выключение откатывает именно эти записи,
/// поэтому возвращается состояние, которое было до Opti (а не «какое-то стандартное»).
/// </summary>
public sealed class TweakService
{
    public const string SessionId = "tweaks";
    private readonly IBackendRegistry _backends;
    private readonly IChangeJournal _journal;

    public TweakService(IBackendRegistry backends, IChangeJournal journal)
    {
        _backends = backends;
        _journal = journal;
    }

    // Сборка 0 означает «неизвестно»: доступны только твики без минимального требования.
    public bool IsAvailable(Tweak t, int osBuild) => osBuild >= t.MinBuild &&
        (t.Id != TaskbarSearch.Id || KnownSearchBuild(osBuild));

    private static StateValue EnabledValue(TweakValue v) =>
        v.Kind == "DWord" ? StateValue.DWord(uint.Parse(v.On, System.Globalization.CultureInfo.InvariantCulture)) : StateValue.Str(v.On);

    // DODownloadMode: LAN (1) разрешает обмен между ПК. Допустимо только сужение Интернет (3) → LAN.
    private static readonly Tweak Sharing = TweakCatalog.Find("NO_UPDATE_SHARING")!;
    private static readonly TweakValue SharingMode = Sharing.Values.Single();
    private static readonly string SharingTarget = Targets.Reg(SharingMode.Key, SharingMode.Name);
    private static readonly StateValue Internet = StateValue.DWord(3), Lan = StateValue.DWord(1);

    private static bool PreserveMode(StateValue? mode) =>
        mode is { Exists: true, Kind: "DWord", Value: "0" or "2" or "99" or "100" };

    /// <summary>Причина не предлагать обмен по локальной сети. Не является ошибкой чтения остальных твиков.</summary>
    public static string? UpdateSharingRestriction(Tweak t, IReadOnlyList<StateValue> values)
    {
        if (t.Id != Sharing.Id) return null;
        var mode = values is [var value] ? value : null;
        if (mode == Internet || mode == Lan) return null;
        if (!PreserveMode(mode)) return "Режим «Интернет» не подтверждён. Opti не изменит политику обмена.";
        return mode!.Value == "2" ? "Задан обмен в группе. Opti сохранит этот режим."
            : "Обмен между компьютерами уже отключён. Opti не будет включать его в локальной сети.";
    }

    // false — сохраняем другой известный режим; null — нет подтверждения режима или исходной политики.
    internal static bool? CanRestoreUpdateSharing(ChangeRecord r, StateValue current)
    {
        if (r.Type != ChangeType.Registry || !string.Equals(r.Target, SharingTarget, StringComparison.OrdinalIgnoreCase))
            return true;
        if (current == Lan || PreserveMode(current)) return false;
        if (current != Internet || r.FixId != Sharing.FixId || r.After != Lan || r.Before != Internet ||
            (r.Previous is not null ? r.Previous != Internet : r.ParentId is not null)) return null;
        return true;
    }

    // Оформление приложений и Windows можно выбрать независимо. Согласие на одну
    // недостающую настройку не распространяется на вторую, если она позже изменилась.
    private static readonly Tweak Theme = TweakCatalog.Find("DARK_THEME")!;
    private static readonly TweakValue[] ThemeValues = Theme.Values.ToArray();
    private static readonly string[] ThemeTargets = ThemeValues.Select(v => Targets.Reg(v.Key, v.Name)).ToArray();
    private static readonly string FullThemeKey = ThemeValues[0].Key.Replace(@"HKCU\", @"HKEY_CURRENT_USER\");
    private static readonly StateValue Dark = StateValue.DWord(0);

    private static bool CheckThemeScope(Tweak t)
    {
        if (t.Id == Theme.Id && t.Values.SequenceEqual(ThemeValues)) return true;
        if (string.Equals(t.Id, Theme.Id, StringComparison.OrdinalIgnoreCase) || t.Values.Any(v =>
            (string.Equals(v.Key, ThemeValues[0].Key, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(v.Key, FullThemeKey, StringComparison.OrdinalIgnoreCase)) &&
             ThemeValues.Any(value => string.Equals(value.Name, v.Name, StringComparison.OrdinalIgnoreCase))))
            throw new ChangeAbortedException("Неизвестный набор настроек темы.");
        return false;
    }

    public static string? ThemeRestriction(Tweak t, IReadOnlyList<StateValue> values)
    {
        if (t.Id != Theme.Id) return null;
        return values.Count == 2 && values.All(v => v == StateValue.Missing ||
            v is { Exists: true, Kind: "DWord", Value: "0" or "1" })
            ? null : "Не удалось подтвердить настройки темы Windows и приложений. Opti их не заменит.";
    }

    // Если один ползунок уже выставлен, согласие относится только ко второму.
    private static readonly Tweak KeyRepeat = TweakCatalog.Find("FAST_KEY_REPEAT")!;
    private static readonly TweakValue[] RepeatValues = KeyRepeat.Values.ToArray();
    private static readonly string[] RepeatTargets = RepeatValues.Select(v => Targets.Reg(v.Key, v.Name)).ToArray();
    private static readonly StateValue[] FastRepeat = RepeatValues.Select(EnabledValue).ToArray();
    private static readonly string FullRepeatKey = RepeatValues[0].Key.Replace(@"HKCU\", @"HKEY_CURRENT_USER\");
    private const string UnknownRepeat = "Не удалось проверить задержку и скорость автоповтора клавиш. Opti их не заменит.";

    private static bool CheckKeyRepeatScope(Tweak t)
    {
        if (t.Id == KeyRepeat.Id && t.Values.SequenceEqual(RepeatValues)) return true;
        if (string.Equals(t.Id, KeyRepeat.Id, StringComparison.OrdinalIgnoreCase) || t.Values.Any(v =>
            (string.Equals(v.Key, RepeatValues[0].Key, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(v.Key, FullRepeatKey, StringComparison.OrdinalIgnoreCase)) &&
             RepeatValues.Any(value => string.Equals(value.Name, v.Name, StringComparison.OrdinalIgnoreCase))))
            throw new ChangeAbortedException("Неизвестный набор настроек автоповтора клавиш.");
        return false;
    }

    // Диапазоны SPI_SETKEYBOARDDELAY и SPI_SETKEYBOARDSPEED, но тип в реестре — строка.
    private static bool KnownSlider(StateValue? setting, int max) => setting == StateValue.Missing ||
        setting is { Exists: true, Kind: "String", Value: { } text } &&
        int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n) &&
        n >= 0 && n <= max && text == n.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static string? KeyRepeatRestriction(Tweak t, IReadOnlyList<StateValue> values)
    {
        if (t.Id != KeyRepeat.Id) return null;
        return values is [var delay, var speed] && KnownSlider(delay, 3) && KnownSlider(speed, 31) ? null : UnknownRepeat;
    }

    // В этом поле могут храниться другие сочетания индикаторов. Их не расшифровываем
    // и не заменяем целиком ради Num Lock. Это настройка профиля, а не состояние клавиши.
    private static readonly Tweak NumLock = TweakCatalog.Find("NUMLOCK_ON")!;
    private static readonly TweakValue NumLockEntry = NumLock.Values.Single();
    private static readonly string NumLockTarget = Targets.Reg(NumLockEntry.Key, NumLockEntry.Name);
    private static readonly string FullNumLockKey = NumLockEntry.Key.Replace(@"HKCU\", @"HKEY_CURRENT_USER\");
    private static readonly StateValue NumLockOn = StateValue.Str(NumLockEntry.On), NumLockOff = StateValue.Str("0");
    private const string UnknownNumLock = "Не удалось однозначно определить настройку Num Lock. Opti её не заменит.";

    private static bool CheckNumLockScope(Tweak t)
    {
        if (t.Id == NumLock.Id && t.Values is [var entry] && entry == NumLockEntry) return true;
        if (string.Equals(t.Id, NumLock.Id, StringComparison.OrdinalIgnoreCase) || t.Values.Any(v =>
            string.Equals(v.Name, NumLockEntry.Name, StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(v.Key, NumLockEntry.Key, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(v.Key, FullNumLockKey, StringComparison.OrdinalIgnoreCase))))
            throw new ChangeAbortedException("Неизвестный вариант настройки Num Lock.");
        return false;
    }

    public static string? NumLockRestriction(Tweak t, IReadOnlyList<StateValue> values)
    {
        if (t.Id != NumLock.Id) return null;
        return values is [var current] && (current == StateValue.Missing || current == NumLockOff || current == NumLockOn)
            ? null : UnknownNumLock;
    }

    // Только предпочтение Windows для текущего пользователя. Обработчик клавиши не проверяем.
    private static readonly Tweak PrintScreen = TweakCatalog.Find("PRINTSCREEN_SNIPPING")!;
    private static readonly TweakValue PrintEntry = PrintScreen.Values.Single();
    private static readonly string PrintTarget = Targets.Reg(PrintEntry.Key, PrintEntry.Name);
    private static readonly string PrintLongKey = PrintEntry.Key.Replace(@"HKCU\", @"HKEY_CURRENT_USER\");
    private static readonly StateValue PrintOn = StateValue.DWord(1), PrintOff = StateValue.DWord(0);
    private const string UnknownPrint = "Не удалось проверить настройку Print Screen. Opti её не изменит.";

    private static bool CheckPrintScreenScope(Tweak t)
    {
        if (t.Id == PrintScreen.Id && t.MinBuild == PrintScreen.MinBuild &&
            t.Values is [var entry] && entry == PrintEntry) return true;
        if (string.Equals(t.Id, PrintScreen.Id, StringComparison.OrdinalIgnoreCase) || t.Values.Any(v =>
            string.Equals(v.Name, PrintEntry.Name, StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(v.Key, PrintEntry.Key, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(v.Key, PrintLongKey, StringComparison.OrdinalIgnoreCase))))
            throw new ChangeAbortedException("Неизвестный вариант настройки Print Screen.");
        return false;
    }

    public static string? PrintScreenRestriction(Tweak t, IReadOnlyList<StateValue> values)
    {
        if (t.Id != PrintScreen.Id) return null;
        return values is [var value] && (value == StateValue.Missing || value == PrintOff || value == PrintOn)
            ? null : UnknownPrint;
    }

    private static readonly Tweak Menus = TweakCatalog.Find("FAST_MENUS")!;
    private static readonly TweakValue MenuEntry = Menus.Values.Single();
    private static readonly string MenuTarget = Targets.Reg(MenuEntry.Key, MenuEntry.Name);
    private static readonly string FullMenuKey = MenuEntry.Key.Replace(@"HKCU\", @"HKEY_CURRENT_USER\");
    private const string UnknownDelay = "Задержка подменю имеет неизвестный формат. Opti её не изменит.";

    private static bool CheckMenuScope(Tweak t)
    {
        if (t.Id == Menus.Id && t.Values is [var entry] && entry == MenuEntry) return true;
        if (string.Equals(t.Id, Menus.Id, StringComparison.OrdinalIgnoreCase) || t.Values.Any(v =>
            string.Equals(v.Name, MenuEntry.Name, StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(v.Key, MenuEntry.Key, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(v.Key, FullMenuKey, StringComparison.OrdinalIgnoreCase))))
            throw new ChangeAbortedException("Неизвестный вариант настройки задержки подменю.");
        return false;
    }

    // Хранится именно десятичная строка. Отсутствие значения не означает 400 мс.
    internal static int? MenuMilliseconds(StateValue? current) =>
        current is { Exists: true, Kind: "String", Value: { } text } &&
        int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ms)
        && text == ms.ToString(System.Globalization.CultureInfo.InvariantCulture) ? ms : null;

    public static string? MenuDelayRestriction(Tweak t, IReadOnlyList<StateValue> values)
    {
        if (t.Id != Menus.Id) return null;
        var current = values is [var value] ? value : null;
        if (current == StateValue.Missing) return null;
        if (MenuMilliseconds(current) is not int ms) return UnknownDelay;
        return ms < 100 ? $"Задано {ms} мс. Opti сохранит более короткую задержку подменю." : null;
    }

    private static readonly Tweak Minimize = TweakCatalog.Find("INSTANT_MINIMIZE")!;
    private static readonly TweakValue AnimationEntry = Minimize.Values.Single();
    private static readonly string AnimationTarget = Targets.Reg(AnimationEntry.Key, AnimationEntry.Name);
    private static readonly string FullAnimationKey = AnimationEntry.Key.Replace(@"HKCU\", @"HKEY_CURRENT_USER\");
    private static readonly StateValue WithoutAnimation = StateValue.Str(AnimationEntry.On);
    private const string UnknownAnimation = "Не удалось подтвердить настройку анимации окон. Opti её не изменит.";

    private static bool CheckAnimationScope(Tweak t)
    {
        if (t.Id == Minimize.Id && t.Values is [var entry] && entry == AnimationEntry) return true;
        if (string.Equals(t.Id, Minimize.Id, StringComparison.OrdinalIgnoreCase) || t.Values.Any(v =>
            string.Equals(v.Name, AnimationEntry.Name, StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(v.Key, AnimationEntry.Key, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(v.Key, FullAnimationKey, StringComparison.OrdinalIgnoreCase))))
            throw new ChangeAbortedException("Неизвестный вариант настройки анимации окон.");
        return false;
    }

    // MinAnimate — строка, не DWORD. Отсутствие допускает явный выбор, но не считается отключением.
    private static bool KnownAnimation(StateValue? value) => value == StateValue.Missing ||
        value is { Exists: true, Kind: "String", Value: "0" or "1" };

    public static string? AnimationRestriction(Tweak t, IReadOnlyList<StateValue> values) =>
        t.Id == Minimize.Id && (values is not [var current] || !KnownAnimation(current)) ? UnknownAnimation : null;

    // Именно HKCU\...\Search, не одноимённая по смыслу политика. См. Taskbar.Get:
    // https://github.com/microsoft/winget-dsc/blob/main/resources/Microsoft.Windows.Developer/Microsoft.Windows.Developer.psm1#L304-L314
    // На ранних Windows 11 набор режимов зависел от обновлений. Номера базовой сборки недостаточно.
    private static readonly Tweak TaskbarSearch = TweakCatalog.Find("NO_SEARCH_BOX")!;
    private static readonly TweakValue SearchEntry = TaskbarSearch.Values.Single();
    private static readonly string SearchTarget = Targets.Reg(SearchEntry.Key, SearchEntry.Name);
    private static readonly string SearchLongKey = SearchEntry.Key.Replace(@"HKCU\", @"HKEY_CURRENT_USER\");
    private static readonly StateValue SearchHidden = StateValue.DWord(0);
    private const string UnknownSearch = "Не удалось подтвердить режим поиска на панели задач. Opti его не изменит.";
    private static bool KnownSearchBuild(int build) => build is 19045 or 22631 or 26100 or 26200 or 28000;

    private static bool CheckTaskbarSearchScope(Tweak t)
    {
        if (t.Id == TaskbarSearch.Id && t.Values is [var entry] && entry == SearchEntry) return true;
        if (string.Equals(t.Id, TaskbarSearch.Id, StringComparison.OrdinalIgnoreCase) || t.Values.Any(v =>
            string.Equals(v.Name, SearchEntry.Name, StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(v.Key, SearchEntry.Key, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(v.Key, SearchLongKey, StringComparison.OrdinalIgnoreCase))))
            throw new ChangeAbortedException("Неизвестный вариант настройки поиска на панели задач.");
        return false;
    }

    public static string? TaskbarSearchRestriction(Tweak t, IReadOnlyList<StateValue> values, int build)
    {
        if (t.Id != TaskbarSearch.Id) return null;
        if (!KnownSearchBuild(build) || values is not [var mode]) return UnknownSearch;
        // 0 — скрыто, 1 — значок, 2 — поле. Значок с подписью (3) не предлагаем на Windows 10.
        return mode == StateValue.Missing || mode is { Exists: true, Kind: "DWord", Value: "0" or "1" or "2" }
            || (build != 19045 && mode == StateValue.DWord(3)) ? null : UnknownSearch;
    }

    private static readonly Tweak TaskView = TweakCatalog.Find("NO_TASKVIEW_BUTTON")!;
    private static readonly TweakValue TaskViewEntry = TaskView.Values.Single();
    private static readonly string TaskViewTarget = Targets.Reg(TaskViewEntry.Key, TaskViewEntry.Name);
    private static readonly string FullTaskViewKey = TaskViewEntry.Key.Replace(@"HKCU\", @"HKEY_CURRENT_USER\");
    private static readonly StateValue HiddenButton = StateValue.DWord(0);
    private const string UnknownTaskView = "Не удалось проверить видимость кнопки «Представление задач». Opti её не изменит.";

    private static bool CheckTaskViewScope(Tweak t)
    {
        if (t.Id == TaskView.Id && t.Values is [var entry] && entry == TaskViewEntry) return true;
        if (string.Equals(t.Id, TaskView.Id, StringComparison.OrdinalIgnoreCase) || t.Values.Any(v =>
            string.Equals(v.Name, TaskViewEntry.Name, StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(v.Key, TaskViewEntry.Key, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(v.Key, FullTaskViewKey, StringComparison.OrdinalIgnoreCase))))
            throw new ChangeAbortedException("Неизвестный вариант настройки кнопки «Представление задач».");
        return false;
    }

    public static string? TaskViewRestriction(Tweak t, IReadOnlyList<StateValue> values)
    {
        if (t.Id != TaskView.Id) return null;
        return values is [var value] && (value == StateValue.Missing ||
            value is { Exists: true, Kind: "DWord", Value: "0" or "1" }) ? null : UnknownTaskView;
    }

    // Два независимых переключателя отображения. Файлы и саму историю не трогаем.
    private static readonly Tweak ExplorerRecent = TweakCatalog.Find("NO_RECENT_IN_QUICK_ACCESS")!;
    private static readonly TweakValue[] RecentValues = ExplorerRecent.Values.ToArray();
    private static readonly string[] RecentTargets = RecentValues.Select(v => Targets.Reg(v.Key, v.Name)).ToArray();
    private static readonly string FullExplorerKey = RecentValues[0].Key.Replace(@"HKCU\", @"HKEY_CURRENT_USER\");
    private static readonly StateValue HiddenInExplorer = StateValue.DWord(0);
    private const string UnknownRecent = "Не удалось проверить настройки показа недавних файлов и часто используемых папок. Opti не будет их менять.";

    private static bool CheckExplorerRecentScope(Tweak t)
    {
        if (t.Id == ExplorerRecent.Id && t.Values.SequenceEqual(RecentValues)) return true;
        if (string.Equals(t.Id, ExplorerRecent.Id, StringComparison.OrdinalIgnoreCase) || t.Values.Any(v =>
            (string.Equals(v.Key, RecentValues[0].Key, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(v.Key, FullExplorerKey, StringComparison.OrdinalIgnoreCase)) &&
             RecentValues.Any(value => string.Equals(value.Name, v.Name, StringComparison.OrdinalIgnoreCase))))
            throw new ChangeAbortedException("Неизвестный набор настроек главной страницы Проводника.");
        return false;
    }

    public static string? ExplorerRecentRestriction(Tweak t, IReadOnlyList<StateValue> values)
    {
        if (t.Id != ExplorerRecent.Id) return null;
        return values.Count == 2 && values.All(v => v == StateValue.Missing ||
            v is { Exists: true, Kind: "DWord", Value: "0" or "1" }) ? null : UnknownRecent;
    }

    // Только настройка окон папок текущего пользователя. Процессы Проводника не трогаем.
    private static readonly Tweak ExplorerProcess = TweakCatalog.Find("EXPLORER_SEPARATE_PROCESS")!;
    private static readonly TweakValue SeparateEntry = ExplorerProcess.Values.Single();
    private static readonly string SeparateTarget = Targets.Reg(SeparateEntry.Key, SeparateEntry.Name);
    private static readonly string SeparateLongKey = SeparateEntry.Key.Replace(@"HKCU\", @"HKEY_CURRENT_USER\");
    private static readonly StateValue SeparateOn = StateValue.DWord(1), SeparateOff = StateValue.DWord(0);
    private const string UnknownSeparate = "Не удалось проверить настройку запуска окон папок. Opti её не изменит.";

    private static bool CheckExplorerProcessScope(Tweak t)
    {
        if (t.Id == ExplorerProcess.Id && t.Values is [var entry] && entry == SeparateEntry) return true;
        if (string.Equals(t.Id, ExplorerProcess.Id, StringComparison.OrdinalIgnoreCase) || t.Values.Any(v =>
            string.Equals(v.Name, SeparateEntry.Name, StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(v.Key, SeparateEntry.Key, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(v.Key, SeparateLongKey, StringComparison.OrdinalIgnoreCase))))
            throw new ChangeAbortedException("Неизвестный вариант настройки запуска окон папок.");
        return false;
    }

    public static string? ExplorerProcessRestriction(Tweak t, IReadOnlyList<StateValue> values)
    {
        if (t.Id != ExplorerProcess.Id) return null;
        return values is [var value] && (value == StateValue.Missing || value == SeparateOff || value == SeparateOn)
            ? null : UnknownSeparate;
    }

    // Только флаг заголовка. Пути к папкам для этой настройки не нужны.
    private static readonly Tweak ExplorerFullPath = TweakCatalog.Find("EXPLORER_FULL_PATH")!;
    private static readonly TweakValue FullPathEntry = ExplorerFullPath.Values.Single();
    private static readonly string FullPathTarget = Targets.Reg(FullPathEntry.Key, FullPathEntry.Name);
    private static readonly string FullPathLongKey = FullPathEntry.Key.Replace(@"HKCU\", @"HKEY_CURRENT_USER\");
    private static readonly StateValue ShowFullPath = StateValue.DWord(1);
    private const string UnknownFullPath = "Не удалось проверить настройку заголовка Проводника. Opti её не изменит.";

    private static bool CheckFullPathScope(Tweak t)
    {
        if (t.Id == ExplorerFullPath.Id && t.Values is [var entry] && entry == FullPathEntry) return true;
        if (string.Equals(t.Id, ExplorerFullPath.Id, StringComparison.OrdinalIgnoreCase) || t.Values.Any(v =>
            string.Equals(v.Name, FullPathEntry.Name, StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(v.Key, FullPathEntry.Key, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(v.Key, FullPathLongKey, StringComparison.OrdinalIgnoreCase))))
            throw new ChangeAbortedException("Неизвестный вариант настройки заголовка Проводника.");
        return false;
    }

    public static string? ExplorerFullPathRestriction(Tweak t, IReadOnlyList<StateValue> values)
    {
        if (t.Id != ExplorerFullPath.Id) return null;
        return values is [var value] && (value == StateValue.Missing ||
            value is { Exists: true, Kind: "DWord", Value: "0" or "1" }) ? null : UnknownFullPath;
    }

    public bool IsOn(Tweak t)
    {
        try
        {
            var reg = _backends.Get(ChangeType.Registry);
            if (CheckExplorerProcessScope(t)) return reg.Read(SeparateTarget) == SeparateOn;
            if (CheckFullPathScope(t)) return reg.Read(FullPathTarget) == ShowFullPath;
            if (CheckExplorerRecentScope(t)) return RecentTargets.All(target => reg.Read(target) == HiddenInExplorer);
            if (CheckTaskbarSearchScope(t)) return reg.Read(SearchTarget) == SearchHidden;
            if (CheckTaskViewScope(t)) return reg.Read(TaskViewTarget) == HiddenButton;
            if (CheckAnimationScope(t)) return reg.Read(AnimationTarget) == WithoutAnimation;
            if (CheckNumLockScope(t)) return reg.Read(NumLockTarget) == NumLockOn;
            if (CheckPrintScreenScope(t)) return reg.Read(PrintTarget) == PrintOn;
            if (CheckMenuScope(t)) return reg.Read(MenuTarget) == StateValue.Str(MenuEntry.On);
            if (t.Id == Sharing.Id) return reg.Read(SharingTarget) == Lan;
            if (CheckKeyRepeatScope(t)) return RepeatTargets.Select(reg.Read).SequenceEqual(FastRepeat);
            if (CheckThemeScope(t)) return ThemeTargets.All(target => reg.Read(target) == Dark);
            return t.Values.All(v => reg.Read(Targets.Reg(v.Key, v.Name)) is { Exists: true } s && string.Equals(s.Value, v.On, StringComparison.Ordinal));
        }
        catch { return false; }
    }

    /// <param name="sessionId">Сессия журнала: у «Максимума оптимизации» это сессия оптимизации, чтобы откат сессии вернул и твики.</param>
    public void Enable(Tweak t, string? sessionId = null) => EnableIfNeeded(t, sessionId);

    /// <summary>True, только если именно этот вызов изменил и проверил хотя бы одно значение.
    /// Уже настроено или защищён другой режим обмена — false; ошибка или неподтверждённая запись вызывают исключение.</summary>
    public bool EnableIfNeeded(Tweak t, string? sessionId = null) => EnableCore(t, sessionId, null);

    // В автоцикле у этих двух переключателей цель — именно DWORD 0, а не строка «0».
    private static readonly Tweak GameButton = TweakCatalog.Find("NO_GAMEBAR_BUTTON")!;
    private static readonly Tweak Transparency = TweakCatalog.Find("NO_TRANSPARENCY")!;
    private static readonly TweakValue ButtonEntry = GameButton.Values.Single();
    private static readonly TweakValue TransparencyEntry = Transparency.Values.Single();

    private static string? ImmediateGamingTarget(Tweak t)
    {
        var entry = ReferenceEquals(t, GameButton) ? ButtonEntry :
            ReferenceEquals(t, Transparency) ? TransparencyEntry : null;
        return entry is { Kind: "DWord", On: "0" } && t.Values is [var value] && value == entry
            ? Targets.Reg(entry.Key, entry.Name) : null;
    }

    private static bool KnownImmediateGamingValue(StateValue? state) =>
        state == StateValue.Missing || state is { Exists: true, Kind: "DWord", Value: "0" or "1" };

    public static string? ImmediateGamingRestriction(Tweak t, IReadOnlyList<StateValue> values)
    {
        if (t.Id != GameButton.Id && t.Id != Transparency.Id) return null;
        return values is [var state] && KnownImmediateGamingValue(state)
            ? null : "Неизвестное значение игровой настройки. Opti не будет его менять.";
    }

    /// <summary>Точное значение двух игровых переключателей. null — не подтверждено, а не «выключено».</summary>
    public StateValue? ReadImmediateGaming(Tweak t)
    {
        if (ImmediateGamingTarget(t) is not { } target) return null;
        try
        {
            var state = _backends.Get(ChangeType.Registry).Read(target);
            return KnownImmediateGamingValue(state) ? state : null;
        }
        catch { return null; }
    }

    /// <summary>Перед записью не подменяем проверенное отсутствие явным выбором или наоборот.</summary>
    public bool EnableImmediateGamingIfCurrent(Tweak t, StateValue observed, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || ImmediateGamingTarget(t) is not { } target ||
            (observed != StateValue.Missing && observed != StateValue.DWord(1)))
            throw new ChangeAbortedException("Не подтверждено исходное значение игровой настройки.");
        var current = ReadImmediateGaming(t);
        if (current == StateValue.DWord(0)) return false;
        if (current != observed) throw new ChangeAbortedException("Игровая настройка изменилась или недоступна.");
        return EnableCore(t, sessionId, null, game: (target, observed));
    }

    // В ручном списке исходное значение уже сверено перед вызовом. Сравним с ним и при чтении для журнала.
    public bool EnableReviewedImmediateGaming(Tweak t, StateValue reviewed)
    {
        if (ImmediateGamingTarget(t) is not { } target || (reviewed != StateValue.Missing && reviewed != StateValue.DWord(1)))
            throw new ChangeAbortedException("Не подтверждено исходное значение игровой настройки.");
        return EnableCore(t, null, null, game: (target, reviewed));
    }

    /// <summary>Включить тёмную тему только для пары значений, которую пользователь видел в списке.</summary>
    public bool EnableReviewedTheme(IReadOnlyList<StateValue> reviewed) =>
        EnableCore(Theme, null, reviewed ?? throw new ArgumentNullException(nameof(reviewed)));

    public bool EnableReviewedKeyRepeat(IReadOnlyList<StateValue> reviewed) =>
        EnableCore(KeyRepeat, null, reviewed ?? throw new ArgumentNullException(nameof(reviewed)));

    public bool EnableReviewedNumLock(StateValue reviewed) =>
        EnableCore(NumLock, null, null, reviewed ?? throw new ArgumentNullException(nameof(reviewed)));

    public bool EnableReviewedPrintScreen(StateValue reviewed, int osBuild)
    {
        if (!IsAvailable(PrintScreen, osBuild))
            throw new ChangeAbortedException($"Для настройки Print Screen нужна сборка Windows {PrintScreen.MinBuild} или новее.");
        return EnableCore(PrintScreen, null, null, reviewed ?? throw new ArgumentNullException(nameof(reviewed)));
    }

    public bool EnableReviewedMenuDelay(StateValue reviewed) =>
        EnableCore(Menus, null, null, reviewed ?? throw new ArgumentNullException(nameof(reviewed)));

    public bool EnableReviewedMinimize(StateValue reviewed) =>
        EnableCore(Minimize, null, null, reviewed ?? throw new ArgumentNullException(nameof(reviewed)));

    public bool EnableReviewedTaskbarSearch(StateValue reviewed, int osBuild)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        if (TaskbarSearchRestriction(TaskbarSearch, [reviewed], osBuild) is { } reason)
            throw new ChangeAbortedException(reason);
        return EnableCore(TaskbarSearch, null, null, reviewed);
    }

    public bool EnableReviewedTaskView(StateValue reviewed) =>
        EnableCore(TaskView, null, null, reviewed ?? throw new ArgumentNullException(nameof(reviewed)));

    public bool EnableReviewedExplorerRecent(IReadOnlyList<StateValue> reviewed) =>
        EnableCore(ExplorerRecent, null, reviewed ?? throw new ArgumentNullException(nameof(reviewed)));

    public bool EnableReviewedExplorerProcess(StateValue reviewed) =>
        EnableCore(ExplorerProcess, null, null, reviewed ?? throw new ArgumentNullException(nameof(reviewed)));

    public bool EnableReviewedExplorerFullPath(StateValue reviewed) =>
        EnableCore(ExplorerFullPath, null, null, reviewed ?? throw new ArgumentNullException(nameof(reviewed)));

    private bool EnableCore(Tweak t, string? sessionId, IReadOnlyList<StateValue>? reviewedPair,
        StateValue? reviewedSingle = null, (string Target, StateValue Before)? game = null)
    {
        StateValue? search = null;
        if (CheckTaskbarSearchScope(t))
        {
            // Только EnableReviewedTaskbarSearch передаёт сюда одобренное значение для этой сборки.
            if (reviewedSingle is null) throw new ChangeAbortedException(UnknownSearch);
            try { search = _backends.Get(ChangeType.Registry).Read(SearchTarget); }
            catch (Exception ex) { throw new ChangeAbortedException(UnknownSearch, ex); }
            if (search != reviewedSingle)
                throw new ChangeAbortedException("Режим поиска изменился. Проверьте обновлённый список.");
            if (search == SearchHidden) return false;
        }

        StateValue[]? theme = null;
        if (CheckThemeScope(t))
        {
            try { theme = ThemeTargets.Select(_backends.Get(ChangeType.Registry).Read).ToArray(); }
            catch (Exception ex) { throw new ChangeAbortedException("Не удалось прочитать настройки темы.", ex); }
            if (ThemeRestriction(t, theme) is { } reason) throw new ChangeAbortedException(reason);
            if (reviewedPair is not null && !theme.SequenceEqual(reviewedPair))
                throw new ChangeAbortedException("Настройки темы изменились. Проверьте обновлённый список.");
            if (theme.All(v => v == Dark)) return false;
        }

        StateValue[]? repeat = null;
        if (CheckKeyRepeatScope(t))
        {
            try { repeat = RepeatTargets.Select(_backends.Get(ChangeType.Registry).Read).ToArray(); }
            catch (Exception ex) { throw new ChangeAbortedException(UnknownRepeat, ex); }
            if (KeyRepeatRestriction(t, repeat) is { } reason) throw new ChangeAbortedException(reason);
            if (reviewedPair is not null && !repeat.SequenceEqual(reviewedPair))
                throw new ChangeAbortedException("Настройки автоповтора изменились. Проверьте обновлённый список.");
            if (repeat.SequenceEqual(FastRepeat)) return false;
        }

        StateValue[]? recent = null;
        if (CheckExplorerRecentScope(t))
        {
            try { recent = RecentTargets.Select(_backends.Get(ChangeType.Registry).Read).ToArray(); }
            catch (Exception ex) { throw new ChangeAbortedException(UnknownRecent, ex); }
            if (ExplorerRecentRestriction(t, recent) is { } reason) throw new ChangeAbortedException(reason);
            if (reviewedPair is not null && !recent.SequenceEqual(reviewedPair))
                throw new ChangeAbortedException("Настройки Проводника изменились. Проверьте обновлённый список.");
            if (recent.All(v => v == HiddenInExplorer)) return false;
        }

        StateValue? indicators = null;
        if (CheckNumLockScope(t))
        {
            try { indicators = _backends.Get(ChangeType.Registry).Read(NumLockTarget); }
            catch (Exception ex) { throw new ChangeAbortedException(UnknownNumLock, ex); }
            if (NumLockRestriction(t, [indicators]) is { } reason) throw new ChangeAbortedException(reason);
            if (reviewedSingle is not null && indicators != reviewedSingle)
                throw new ChangeAbortedException("Настройка Num Lock изменилась. Проверьте обновлённый список.");
            if (indicators == NumLockOn) return false;
        }

        StateValue? print = null;
        if (CheckPrintScreenScope(t))
        {
            try { print = _backends.Get(ChangeType.Registry).Read(PrintTarget); }
            catch (Exception ex) { throw new ChangeAbortedException(UnknownPrint, ex); }
            if (PrintScreenRestriction(t, [print]) is { } reason) throw new ChangeAbortedException(reason);
            if (reviewedSingle is not null && print != reviewedSingle)
                throw new ChangeAbortedException("Настройка Print Screen изменилась. Проверьте обновлённый список.");
            if (print == PrintOn) return false;
        }

        StateValue? delay = null;
        if (CheckMenuScope(t))
        {
            try { delay = _backends.Get(ChangeType.Registry).Read(MenuTarget); }
            catch (Exception ex) { throw new ChangeAbortedException("Не удалось прочитать задержку подменю.", ex); }
            if (reviewedSingle is not null && delay != reviewedSingle)
                throw new ChangeAbortedException("Задержка подменю изменилась. Проверьте обновлённый список.");
            if (delay != StateValue.Missing)
            {
                if (MenuMilliseconds(delay) is not int ms) throw new ChangeAbortedException(UnknownDelay);
                if (ms <= 100) return false;
            }
        }

        StateValue? animation = null;
        if (CheckAnimationScope(t))
        {
            try { animation = _backends.Get(ChangeType.Registry).Read(AnimationTarget); }
            catch (Exception ex) { throw new ChangeAbortedException(UnknownAnimation, ex); }
            if (!KnownAnimation(animation)) throw new ChangeAbortedException(UnknownAnimation);
            if (reviewedSingle is not null && animation != reviewedSingle)
                throw new ChangeAbortedException("Настройка анимации изменилась. Проверьте обновлённый список.");
            if (animation == WithoutAnimation) return false;
        }

        StateValue? button = null;
        if (CheckTaskViewScope(t))
        {
            try { button = _backends.Get(ChangeType.Registry).Read(TaskViewTarget); }
            catch (Exception ex) { throw new ChangeAbortedException(UnknownTaskView, ex); }
            if (TaskViewRestriction(t, [button]) is { } reason) throw new ChangeAbortedException(reason);
            if (reviewedSingle is not null && button != reviewedSingle)
                throw new ChangeAbortedException("Видимость кнопки «Представление задач» изменилась. Проверьте обновлённый список.");
            if (button == HiddenButton) return false;
        }

        StateValue? separate = null;
        if (CheckExplorerProcessScope(t))
        {
            try { separate = _backends.Get(ChangeType.Registry).Read(SeparateTarget); }
            catch (Exception ex) { throw new ChangeAbortedException(UnknownSeparate, ex); }
            if (ExplorerProcessRestriction(t, [separate]) is { } reason) throw new ChangeAbortedException(reason);
            if (reviewedSingle is not null && separate != reviewedSingle)
                throw new ChangeAbortedException("Настройка запуска окон папок изменилась. Проверьте обновлённый список.");
            if (separate == SeparateOn) return false;
        }

        StateValue? fullPath = null;
        if (CheckFullPathScope(t))
        {
            try { fullPath = _backends.Get(ChangeType.Registry).Read(FullPathTarget); }
            catch (Exception ex) { throw new ChangeAbortedException(UnknownFullPath, ex); }
            if (ExplorerFullPathRestriction(t, [fullPath]) is { } reason) throw new ChangeAbortedException(reason);
            if (reviewedSingle is not null && fullPath != reviewedSingle)
                throw new ChangeAbortedException("Настройка заголовка Проводника изменилась. Проверьте обновлённый список.");
            if (fullPath == ShowFullPath) return false;
        }

        bool sharing = t.Id == Sharing.Id || t.Values.Any(v =>
            string.Equals(v.Name, SharingMode.Name, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(v.Key, SharingMode.Key, StringComparison.OrdinalIgnoreCase));
        if (sharing)
        {
            if (t.Id != Sharing.Id || t.Values is not [var mode] || mode != SharingMode)
                throw new ChangeAbortedException("Неизвестный вариант политики обмена.");
            StateValue current;
            try { current = _backends.Get(ChangeType.Registry).Read(SharingTarget); }
            catch (Exception ex) { throw new ChangeAbortedException("Не удалось прочитать политику обмена.", ex); }
            if (current == Lan || PreserveMode(current)) return false;
            if (current != Internet)
                throw new ChangeAbortedException("Режим «Интернет» не подтверждён. Политика обмена не изменена.");
        }

        var sid = sessionId ?? SessionId;
        if (!_journal.GetSessions().Any(s => s.SessionId == sid))
            _journal.SaveSession(new SessionInfo { SessionId = sid, Goal = "Твики", Notes = "Твики" });
        var ctx = new ChangeContext(_backends, _journal, sid, t.FixId, new SystemProfile());
        try
        {
            for (int i = 0; i < t.Values.Count; i++)
            {
                var v = t.Values[i];
                if (game is { } choice) ctx.SetIfCurrent(ChangeType.Registry, choice.Target, choice.Before, StateValue.DWord(0));
                else if (theme is not null) ctx.SetIfCurrent(ChangeType.Registry, ThemeTargets[i], theme[i], Dark);
                else if (repeat is not null) ctx.SetIfCurrent(ChangeType.Registry, RepeatTargets[i], repeat[i], FastRepeat[i]);
                else if (recent is not null) ctx.SetIfCurrent(ChangeType.Registry, RecentTargets[i], recent[i], HiddenInExplorer);
                else if (sharing) ctx.SetIfCurrent(ChangeType.Registry, SharingTarget, Internet, Lan);
                else if (indicators is not null) ctx.SetIfCurrent(ChangeType.Registry, NumLockTarget, indicators, NumLockOn);
                else if (print is not null) ctx.SetIfCurrent(ChangeType.Registry, PrintTarget, print, PrintOn);
                else if (delay is not null) ctx.SetIfCurrent(ChangeType.Registry, MenuTarget, delay, StateValue.Str(MenuEntry.On));
                else if (animation is not null) ctx.SetIfCurrent(ChangeType.Registry, AnimationTarget, animation, WithoutAnimation);
                else if (search is not null) ctx.SetIfCurrent(ChangeType.Registry, SearchTarget, search, SearchHidden);
                else if (button is not null) ctx.SetIfCurrent(ChangeType.Registry, TaskViewTarget, button, HiddenButton);
                else if (separate is not null) ctx.SetIfCurrent(ChangeType.Registry, SeparateTarget, separate, SeparateOn);
                else if (fullPath is not null) ctx.SetIfCurrent(ChangeType.Registry, FullPathTarget, fullPath, ShowFullPath);
                else ctx.Set(ChangeType.Registry, Targets.Reg(v.Key, v.Name), EnabledValue(v));
                if (ctx.Unverified.Count > 0) throw new ChangeAbortedException("Не удалось подтвердить изменение твика.");
            }
            // Первое значение могло измениться во время записи второго.
            if (theme is not null && !IsOn(Theme))
                throw new ChangeAbortedException("Не удалось подтвердить обе настройки темы.");
            if (repeat is not null && !IsOn(KeyRepeat))
                throw new ChangeAbortedException("Не удалось подтвердить обе настройки автоповтора клавиш.");
            if (recent is not null && !IsOn(ExplorerRecent))
                throw new ChangeAbortedException("Не удалось подтвердить обе настройки Проводника.");
        }
        catch (Exception ex)
        {
            // Сбой мог произойти уже после записи. Откат сам сверит фактическое состояние.
            if (ctx.Records.Count == 0) throw;
            var report = new RollbackService(_backends, _journal).RollbackRecords(ctx.Records);
            if (report.Errors.Count > 0 || report.SkippedChangedExternally.Count > 0)
                throw new ChangeAbortedException(ex.Message + " Полный откат не подтверждён. Проверьте журнал.", ex);
            throw;
        }
        return ctx.Records.Count > 0;
    }

    // У составного твика часть значений могла совпадать ещё до Opti. Старые записи об удалении
    // и записи с тем же FixId для других настроек тоже не подтверждают включение этого значения.
    public static bool Owns(Tweak t, ChangeRecord r) =>
        !r.RolledBack && r.Type == ChangeType.Registry && string.Equals(r.FixId, t.FixId, StringComparison.OrdinalIgnoreCase)
        && t.Values.Any(v => string.Equals(r.Target, Targets.Reg(v.Key, v.Name), StringComparison.OrdinalIgnoreCase)
                             && r.After == EnabledValue(v));

    /// <summary>Снимок для списка переключателей. Перед откатом журнал проверяется заново.</summary>
    public IReadOnlySet<string> GetOwnedIds()
    {
        var records = _journal.GetAll().ToLookup(r => r.FixId, StringComparer.OrdinalIgnoreCase);
        return TweakCatalog.All.Where(t => records[t.FixId].Any(r => Owns(t, r)))
            .Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Откатывает только включённые Opti значения. Без активной записи ничего не меняет и возвращает null.</summary>
    public RollbackReport? DisableOwned(Tweak t)
    {
        CheckThemeScope(t);
        CheckKeyRepeatScope(t);
        CheckExplorerRecentScope(t);
        CheckExplorerProcessScope(t);
        CheckFullPathScope(t);
        CheckNumLockScope(t);
        CheckPrintScreenScope(t);
        CheckMenuScope(t);
        CheckAnimationScope(t);
        CheckTaskbarSearchScope(t);
        CheckTaskViewScope(t);
        var active = _journal.GetAll().Where(r => Owns(t, r)).ToList();
        return active.Count == 0 ? null : new RollbackService(_backends, _journal).RollbackRecords(active);
    }

    public void Disable(Tweak t)
    {
        if (DisableOwned(t) is { Errors.Count: > 0 } report)
            throw new InvalidOperationException(string.Join("; ", report.Errors));
    }
}
