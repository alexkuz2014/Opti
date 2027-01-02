using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Core.Games;
using Opti.Fixes.Services;
using Opti.Workflow.Game;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class AppChoice : ObservableObject
{
    public AppChoice(AppGroup g, bool isChecked)
    {
        Group = g;
        _isChecked = isChecked;
    }
    public AppGroup Group { get; }
    public string Name => Group.Name;
    public string CountText => Group.Count > 1 ? $"×{Group.Count}" : "";
    public string MemoryText => FormatMemory(Group.Bytes);
    public string HelpText => $"Процессов в группе: {Group.Count}. Рабочая память: {MemoryText}.";
    internal static string FormatMemory(long bytes) => bytes >= 1L << 30
        ? $"{bytes / (double)(1L << 30):0.0} ГБ" : $"{bytes / (1024 * 1024)} МБ";
    [ObservableProperty] private bool _isChecked;
}

/// <summary>Диск с играми в списке «Где лежат ваши игры»: тип, место, игры и вывод простыми словами.</summary>
public sealed class GameDriveItem
{
    public GameDriveItem(GameDrive d)
    {
        Title = $"{d.Letter}  ·  {d.KindText}";
        Detail = $"{d.SpaceText}  ·  " + string.Join(", ", d.Games.Select(g => g.Name).Take(5)) + (d.Games.Count > 5 ? $" и ещё {d.Games.Count - 5}" : "");
        (Verdict, Color) = d switch
        {
            { IsNearlyFull: true } => ("Мало свободного места. Проверьте, хватит ли его для обновлений и кеша игры.", Palette.Warn),
            { Kind: StorageKind.Hdd } => ("Если игра долго загружается, можно перенести её на SSD через лаунчер.", Palette.Warn),
            { Kind: StorageKind.Usb } => ("USB указывает на подключение. Скорость по нему определить нельзя.", Palette.Neutral),
            { Kind: StorageKind.Unknown } => ("Тип диска определить не удалось.", Palette.Neutral),
            { FreeGb: null } => ("Проверьте свободное место на этом разделе в Проводнике.", Palette.Neutral),
            _ => ("Установка на SSD не гарантирует высокий FPS. Проверьте его в самой игре.", Palette.Neutral),
        };
    }
    public string Title { get; }
    public string Detail { get; }
    public string Verdict { get; }
    public string Color { get; }
}

/// <summary>Программа автозагрузки с переключателем: включено — запускается вместе с Windows.</summary>
public sealed partial class StartupToggle : ObservableObject
{
    private readonly GameViewModel _owner;
    private bool _suppress;
    public StartupToggle(GameViewModel owner, Opti.Core.Profile.StartupItem item)
    {
        _owner = owner;
        Item = item;
        _isOn = item.Enabled;
    }
    public Opti.Core.Profile.StartupItem Item { get; }
    public string Name => Item.Name;
    public string Detail => Item.Command is { Length: > 70 } c ? c[..70] + "…" : Item.Command ?? "";
    public bool CanToggle => _owner.Main.Services.Startup is not null && StartupService.IsUserEntry(Item);
    // При ошибке IsOn возвращает переключатель в прежнее положение, но не подтверждает состояние записи.
    internal bool IsUnconfirmed { get; set; }
    public string StateText => (IsUnconfirmed ? "Состояние не подтверждено" : IsOn ? "Включено" : "Выключено")
        + (CanToggle ? "" : " · только просмотр");
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StateText))] private bool _isOn;
    [ObservableProperty] private string? _error;

    partial void OnIsOnChanged(bool value)
    {
        if (_suppress) return;
        Error = _owner.ToggleStartup(this, value);
        if (Error is not null) { _suppress = true; IsOn = !value; _suppress = false; }
    }
}

/// <summary>Страница «Игра»: «Перед игрой» (закрыть выбранные фоновые программы) и «Приглушать фон во время игры».</summary>
public sealed partial class GameViewModel : PageViewModel
{
    private GamePrep? _prep;
    private BackgroundThrottler? _throttler;
    private bool _loading, _closed;
    private PageViewModel? _reviewPage;
    private TuneSession? _reviewSession;

    public GameViewModel(MainViewModel main) : base(main) { }
    public override string Title => "Игра";

    public ObservableCollection<AppChoice> Apps { get; } = new();
    public ObservableCollection<GameDriveItem> Drives { get; } = new();
    public ObservableCollection<StartupToggle> StartupItems { get; } = new();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StartupInfo))] private string? _startupSummary;
    public string StartupInfo => StartupSummary is null
        ? "Список недоступен или нет видимых записей. Проверьте вкладку «Автозагрузка» в Диспетчере задач."
        : "Переключатель сразу меняет автозапуск при входе в Windows для текущего пользователя. Программа не удаляется. Общие записи доступны только для просмотра.";
    [ObservableProperty] private bool _hasDrives;
    [ObservableProperty] private string? _driveSummary;
    [ObservableProperty] private string? _selectionSummary;
    [ObservableProperty] private string? _settingsNotice;
    [ObservableProperty] private string _prepTone = Palette.Neutral;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand), nameof(PrepareCommand))]
    private bool _isPreparing;
    public bool IsIdle => !IsPreparing && !_closed;
    [ObservableProperty] private bool _isAvailable;
    [ObservableProperty] private bool _throttleBackground;
    [ObservableProperty] private string? _throttleStatus;
    [ObservableProperty] private string? _ownPollingStatus;
    // The existing opt-in alone decides whether our own dispatcher timer needs to run.
    // This is independent of mandatory passive Brain monitoring and rollback status.
    public bool BackgroundPollingRequested => !_closed && Main.Services.Settings.ThrottleBackground;
    [ObservableProperty] private string? _verifyReturnText;
    [ObservableProperty] private string? _prepResult;
    [ObservableProperty] private string? _appsSummary;

    /// <summary>Службы создаются при первом обращении: в тестах и на системах без доступа к процессам страница просто недоступна.</summary>
    private bool Ensure()
    {
        if (_prep is not null) return true;
        var procs = Main.Services.Processes;
        if (procs is null) return false;
        _prep = new GamePrep(procs);
        _throttler = new BackgroundThrottler(procs);
        return true;
    }

    public override void OnShown()
    {
        if (!IsIdle) { _reviewPage = null; return; }
        IsAvailable = Ensure();
        _loading = true;
        ThrottleBackground = Main.Services.Settings.ThrottleBackground;
        _loading = false;
        OnPropertyChanged(nameof(BackgroundPollingRequested));
        LoadDrives();
        LoadStartup();
        Refresh();
    }

    private void LoadStartup()
    {
        StartupItems.Clear();
        try
        {
            foreach (var i in Main.Services.ReadStartupItems().OrderByDescending(i => i.Enabled).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
                StartupItems.Add(new StartupToggle(this, i));
        }
        catch { StartupItems.Clear(); }
        UpdateStartupSummary();
    }

    private void UpdateStartupSummary()
    {
        int total = StartupItems.Count;
        if (total == 0) { StartupSummary = null; return; }
        int unknown = StartupItems.Count(i => i.IsUnconfirmed);
        int enabled = StartupItems.Count(i => !i.IsUnconfirmed && i.IsOn);
        StartupSummary = unknown == 0 ? $"Включено: {enabled} из {total} доступных записей"
            : $"Доступно записей: {total}. Без подтверждения: {unknown}." +
              (unknown < total ? $" Среди остальных включено: {enabled} из {total - unknown}." : "");
    }

    internal string? ToggleStartup(StartupToggle t, bool on)
    {
        if (!IsIdle || !StartupItems.Contains(t)) return "Откройте страницу заново и проверьте список.";
        var svc = Main.Services.Startup;
        if (svc is null || !t.CanToggle) return "Эта запись доступна только для просмотра.";
        try
        {
            if (on) svc.Enable(t.Item); else svc.Disable(t.Item);
            t.Item.Enabled = on;
        }
        catch
        {
            t.IsUnconfirmed = true;
            UpdateStartupSummary();
            return "Не удалось проверить настройку. Переключатель показывает прежнее положение.";
        }
        t.IsUnconfirmed = false;
        UpdateStartupSummary();
        return null;
    }

    private void LoadDrives()
    {
        Drives.Clear();
        HasDrives = false;
        if (Main.Session?.Profile is not { } p)
        {
            DriveSummary = "Чтобы найти установленные игры, запустите диагностику на главной странице.";
            return;
        }

        var results = GameStorage.Analyze(p);
        foreach (var d in results) Drives.Add(new GameDriveItem(d));
        HasDrives = Drives.Count > 0;
        int mapped = results.Sum(d => d.Games.Count);
        DriveSummary = p.Games.Count == 0 ? "Во время последнего анализа игры не обнаружены. Список может быть неполным."
            : !HasDrives ? "Игры найдены, но определить буквы дисков по их путям не удалось."
            : $"Последний анализ: {p.CollectedAt.LocalDateTime:dd.MM.yyyy HH:mm} · Буква диска известна для {mapped} из {p.Games.Count} игр.";
    }

    // Не предлагаем закрыть игру, которую распознал анализ или выбрал пользователь для замера.
    private IEnumerable<string> GameExecutables()
    {
        foreach (var e in Main.Session?.Profile?.Games.SelectMany(g => g.Executables) ?? [])
            if (!string.IsNullOrWhiteSpace(e)) yield return e;
        if (Main.Session?.GameProcess is { Length: > 0 } game) yield return game;
    }

    private HashSet<string> GameNames() =>
        GameExecutables().Select(BackgroundThrottler.ExeName).ToHashSet(StringComparer.OrdinalIgnoreCase);

    [RelayCommand(CanExecute = nameof(IsIdle))]
    public void Refresh()
    {
        if (!IsIdle) return;
        PrepResult = null;
        LoadApps(remember: true);
    }

    private void LoadApps(bool remember)
    {
        _reviewPage = null;
        Apps.Clear();
        IsAvailable = Ensure();
        AppsSummary = null;
        try
        {
            if (!IsAvailable) return;
            var remembered = Main.Services.Settings.PrepareCloseList.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var games = GameNames();
            foreach (var g in _prep!.Scan().Where(g => !games.Contains(BackgroundThrottler.ExeName(g.Name))))
            {
                var item = new AppChoice(g, remember && remembered.Contains(g.Name));
                item.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(AppChoice.IsChecked)) UpdateSelection(); };
                Apps.Add(item);
            }
            _reviewPage = Main.CurrentPage;
            _reviewSession = Main.Session;
            AppsSummary = Apps.Count == 0 ? "Подходящих программ с окном не найдено."
                : $"Программ в списке: {Apps.Count} · Память их процессов: {AppChoice.FormatMemory(Apps.Sum(a => a.Group.Bytes))}";
        }
        catch
        {
            Apps.Clear();
            AppsSummary = "Не удалось прочитать список программ. Попробуйте обновить его.";
        }
        finally { UpdateSelection(); }
    }

    private void UpdateSelection()
    {
        SelectionSummary = Apps.Count == 0 ? null : $"Отмечено программ: {Apps.Count(a => a.IsChecked)} из {Apps.Count}";
        PrepareCommand.NotifyCanExecuteChanged();
    }

    partial void OnThrottleBackgroundChanged(bool value)
    {
        if (_loading || _closed) return;
        if (value && (!IsIdle || !IsAvailable || !ReferenceEquals(Main.CurrentPage, this)))
        {
            _loading = true;
            ThrottleBackground = Main.Services.Settings.ThrottleBackground;
            _loading = false;
            return;
        }
        Main.Services.Settings.ThrottleBackground = value;
        OnPropertyChanged(nameof(BackgroundPollingRequested));
        Save();
        if (value) Tick();
        else ReturnBackground();
    }

    [RelayCommand]
    private void VerifyReturn()
    {
        if (IsIdle && VerifyReturnText is not null && ReferenceEquals(Main.CurrentPage, this))
            ReturnBackground();
    }

    private void ReturnBackground()
    {
        if (_closed || _throttler is null) return;
        try { Publish(_throttler.Restore()); }
        catch { ThrottleStatus = "Не удалось проверить возврат режима эффективности."; }
    }

    private void Publish(ThrottleStatus status)
    {
        var receipt = status.Receipt;
        VerifyReturnText = receipt?.FollowUp switch
        {
            BackgroundFocusFollowUp.CheckOnly => "Проверить возврат",
            BackgroundFocusFollowUp.CheckThenRestore => "Перепроверить и вернуть",
            _ => null,
        };
        ThrottleStatus = receipt?.Outcome switch
        {
            BackgroundFocusOutcome.RestoreUnconfirmed =>
                "Не удалось подтвердить возврат EcoQoS. Проверьте режим эффективности в Диспетчере задач.",
            BackgroundFocusOutcome.Restored when receipt?.End == BackgroundFocusEnd.LowCpuPressure =>
                "ЦП ≤70 % три интервала подряд. Системный режим возвращён; эффект EcoQoS не доказан.",
            BackgroundFocusOutcome.Restored when receipt?.End == BackgroundFocusEnd.OtherOptiWork =>
                "Для другой операции Opti Windows подтвердила возврат системного режима.",
            BackgroundFocusOutcome.Restored => "Windows подтвердила возврат системного режима.",
            BackgroundFocusOutcome.ExternalPolicyLeftAlone => "Внешняя настройка изменилась. Opti её не перезаписывал.",
            BackgroundFocusOutcome.OriginalObserved => "Системный режим уже действует. Кто его вернул, неизвестно.",
            BackgroundFocusOutcome.Exited => "Выбранный экземпляр завершился.",
            BackgroundFocusOutcome.ApplyUnconfirmed => "Windows не подтвердила EcoQoS. Проверьте режим в Диспетчере задач.",
            BackgroundFocusOutcome.Active => status.Evidence?.Summary + " Windows подтвердила EcoQoS. Изменение FPS не измерялось.",
            BackgroundFocusOutcome.LeaseInUse => "Ресурсы уже заняты другой операцией. Игровой режим не применён.",
            BackgroundFocusOutcome.NotStarted => "Игра или фоновое окно не прошли повторную проверку. Режим не включён.",
            _ when !Main.Services.Settings.ThrottleBackground => null,
            _ when !status.Available => "Режим недоступен. Нужна поддержка EcoQoS в Windows 11.",
            _ when Main.Stutter.IsRunning => "Идёт проверка фризов. Новые изменения фона приостановлены.",
            _ when status.Suppression == ThrottleSuppression.AlreadyTriedGameLifetime =>
                "Для этого запуска игры режим уже проверялся. Повторных изменений нет.",
            _ when status.Suppression == ThrottleSuppression.ExternalTargetPolicy =>
                "Внешний выбор режима фонового приложения сохранён.",
            _ when status.Suppression == ThrottleSuppression.HistoryFull =>
                "Лимит временных заявок достигнут. Новых изменений нет.",
            _ when status.GameRunning => $"{status.GameName}: проверяем нагрузку. Оснований для изменения пока нет.",
            _ => "Нет подтверждённых показаний для игры на переднем плане. Настройки не менялись.",
        };
    }

    /// <summary>Диспетчерский таймер каждые пять секунд. Для активной заявки возврат важнее нового запроса.</summary>
    public void Tick()
    {
        if (_closed || !Main.Services.Settings.ThrottleBackground || !Ensure()) return;
        try
        {
            _throttler!.SetGames(GameExecutables());
            // The one-primary Brain monitor is independent of Home.IsAnalyzing. Reuse
            // the common operation boundary and also require that no monitor is running.
            bool allowStart = IsIdle && Main.CanBeginMonitoring() && !Main.QuickMonitor.IsRunning;
            Publish(_throttler.Tick(allowStart));
        }
        catch
        {
            try { Publish(_throttler!.Restore()); }
            catch { ThrottleStatus = "Не удалось проверить фон и возврат EcoQoS. Сверьте режим в Диспетчере задач."; }
        }
    }

    public void Shutdown()
    {
        _closed = true;
        OnPropertyChanged(nameof(BackgroundPollingRequested));
        _throttler?.Shutdown();
    }

    private bool CanPrepare() => IsIdle && IsAvailable && Apps.Any(a => a.IsChecked);

    [RelayCommand(CanExecute = nameof(CanPrepare))]
    private async Task PrepareAsync()
    {
        if (!CanPrepare() || _prep is not { } prep) return;
        var chosen = Apps.Where(a => a.IsChecked).ToArray();
        var names = chosen.Select(a => a.Name).ToArray();
        bool requested = false, remember = false;
        IsPreparing = true;
        PrepResult = null;
        try
        {
            if (!await Main.Services.ConfirmAsync("Запросить закрытие программ?",
                $"Отмечены: {string.Join(", ", names)}.\n\nСохраните работу. Opti попросит приложения закрыться обычным способом, без принудительного завершения. Проверьте, не ждут ли они ответа в окне сохранения.")) return;

            var games = GameNames();
            if (_closed || !ReferenceEquals(Main.CurrentPage, _reviewPage) || !ReferenceEquals(Main.Session, _reviewSession)
                || !chosen.SequenceEqual(Apps.Where(a => a.IsChecked)) || names.Any(n => games.Contains(BackgroundThrottler.ExeName(n))))
            {
                PrepTone = Palette.Warn;
                PrepResult = "Список или выбор изменился. Обновите список и проверьте отметки заново.";
                return;
            }

            // Scan хранит проверенные экземпляры окон. До возврата Close повторный Scan запрещён.
            requested = true;
            var result = await Task.Run(() => prep.Close(names));
            if (_closed) return;
            remember = result.Failed == 0 && result.Closed > 0;
            if (remember)
            {
                Main.Services.Settings.PrepareCloseList = names.ToList();
                Save();
            }
            PrepTone = remember ? Palette.Good : Palette.Warn;
            PrepResult = $"Закрыто процессов: {result.Closed}." +
                (result.Failed > 0 ? $" Не закрыто: {result.Failed}. Проверьте окна сохранения и обновите список."
                    : result.Closed == 0 ? " Нет подтверждённых закрытий. Обновите список." : "");
        }
        catch
        {
            PrepTone = Palette.Bad;
            PrepResult = "Не удалось подтвердить закрытие программ. Проверьте окна и обновите список.";
        }
        finally
        {
            if (requested && !_closed) LoadApps(remember);
            IsPreparing = false;
        }
    }

    private void Save()
    {
        try
        {
            Main.Services.Settings.Save(Path.Combine(Main.Services.DataDir, "settings.json"));
            SettingsNotice = null;
        }
        catch { SettingsNotice = "Настройки не сохранены на диск. После перезапуска Opti могут вернуться прежние значения."; }
    }
}
