using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Core.Json;
using Opti.Core.Network;
using Opti.Core.Strategy;
using Opti.Workflow;

namespace Opti.ViewModels;

public sealed partial class SettingsViewModel : PageViewModel
{
    private bool _loading;
    private bool _saveFailed;

    public SettingsViewModel(MainViewModel main) : base(main)
    {
        foreach (var fix in main.Services.Workflow.Catalog)
        {
            var choice = new ChoiceItem { Name = fix.Id, Detail = fix.Title };
            choice.PropertyChanged += (_, _) => RefreshDraft();
            ExcludedFixes.Add(choice);
        }
        Reload();
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(DefaultGoal) or nameof(MeasureRuns) or nameof(MeasureDurationText)
                or nameof(MeasureWarmupText) or nameof(SyntheticDurationText) or nameof(PresentMonPath)
                or nameof(ObsConfigDir) or nameof(NetworkTarget) or nameof(RollbackWhenNoEffect)
                or nameof(CheckForUpdates) or nameof(NetworkCheckInAnalysis))
                RefreshDraft();
        };
    }

    public override string Title => "Настройки";

    // У трёх общих целей одинаковые названия и порядок здесь и на главной.
    public IReadOnlyList<GoalOption> Goals { get; } = GoalOption.Presets
        .Concat(GoalOption.All.Where(g => !GoalOption.Presets.Any(p => p.Goal == g.Goal))).ToArray();
    public IReadOnlyList<int> RunCounts { get; } = Enumerable.Range(1, 10).ToArray();
    public ObservableCollection<ChoiceItem> ExcludedFixes { get; } = new();
    [ObservableProperty] private GoalOption? _defaultGoal;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(MeasurementTime), nameof(SingleRun))] private int _measureRuns;
    // Текст хранится до сохранения: при пустом поле или опечатке WPF иначе оставляет в модели
    // старое число, и кнопка «Сохранить» подтверждает не то, что видно на экране.
    [ObservableProperty, NotifyPropertyChangedFor(nameof(MeasurementTime), nameof(MeasureDuration))]
    private string _measureDurationText = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(MeasurementTime), nameof(MeasureWarmup))]
    private string _measureWarmupText = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(MeasurementTime), nameof(SyntheticDuration))]
    private string _syntheticDurationText = "";
    public int MeasureDuration { get => Seconds(MeasureDurationText); set => MeasureDurationText = value.ToString(); }
    public int MeasureWarmup { get => Seconds(MeasureWarmupText); set => MeasureWarmupText = value.ToString(); }
    public int SyntheticDuration { get => Seconds(SyntheticDurationText); set => SyntheticDurationText = value.ToString(); }
    private static int Seconds(string text) => int.TryParse(text, out var seconds) ? seconds : 0;

    [ObservableProperty] private string? _presentMonPath;
    [ObservableProperty] private string? _obsConfigDir;
    [ObservableProperty] private string? _networkTarget;
    [ObservableProperty] private bool _rollbackWhenNoEffect;
    [ObservableProperty] private bool _checkForUpdates;
    [ObservableProperty] private bool _networkCheckInAnalysis = true;
    [ObservableProperty] private string? _updateStatus;
    public string Version => Main.Services.AppVersion;
    public string DataDir => Main.Services.DataDir;
    // Как и UpdateChecker: у тестовых сборок нет канала обновлений из GitHub Releases.
    public bool HasUpdateChannel => Main.Services.HasUpdateChannel;

    public string ServiceChecks => "Подключение по TCP: " + string.Join(", ", ServiceTargets.All.Select(t => t.Name)) + ".";
    public string ActiveChecks
    {
        get
        {
            var s = Main.Services.Settings;
            string network = s.NetworkCheckInAnalysis ? "Сейчас сетевые тесты включены." : "Сейчас сетевые тесты выключены.";
            if (!HasUpdateChannel) return network;
            return network + (s.CheckForUpdates
                ? " Поиск обновлений при запуске включён."
                : " Поиск обновлений при запуске выключен.");
        }
    }

    private string? InputError => !int.TryParse(SyntheticDurationText, out _) ? "3D-тест: введите целое число секунд."
        : !int.TryParse(MeasureDurationText, out _) ? "Запись в игре: введите целое число секунд."
        : !int.TryParse(MeasureWarmupText, out _) ? "Прогрев в игре: введите целое число секунд." : null;
    public bool HasChanges { get; private set; }
    private bool CanSave => HasChanges && InputError is null;
    public string DraftStatus => InputError ?? (_saveFailed ? "Не сохранено. Повторите попытку или отмените правки."
        : HasChanges ? "Правки вступят в силу после сохранения." : "Нет несохранённых изменений.");
    public string DraftTone => InputError is not null || _saveFailed ? Palette.Bad : HasChanges ? Palette.Warn : Palette.Neutral;

    private int Runs => Math.Clamp(MeasureRuns, 1, 10);
    private int GameSeconds => Math.Clamp(MeasureDuration, 10, 600);
    private int GameWarmup => Math.Clamp(MeasureWarmup, 0, 120);
    private int SyntheticSeconds => Math.Clamp(SyntheticDuration, 10, 300);
    public bool SingleRun => Runs == 1;
    public string MeasurementTime
    {
        get
        {
            if (InputError is not null) return InputError;
            static string Time(int seconds) => seconds < 60 ? $"{seconds} с"
                : seconds % 60 == 0 ? $"{seconds / 60} мин" : $"{seconds / 60} мин {seconds % 60} с";
            // MeasureViewModel: у 3D-теста 5 с прогрева, у игры 5 с на переключение перед каждым прогоном.
            int total = 2 * Runs;
            return $"На «до» и «после» с прогревом и отсчётом: 3D-тест от {Time(total * (SyntheticSeconds + 5))}, " +
                   $"в игре от {Time(total * (GameSeconds + GameWarmup + 5))}. Подготовка и применение изменений займут дополнительное время.";
        }
    }

    private void RefreshDraft()
    {
        if (_loading) return;
        var s = Main.Services.Settings;
        HasChanges = DefaultGoal?.Goal != s.DefaultGoal || MeasureRuns != s.MeasureRuns
            || MeasureDurationText != s.MeasureDurationSec.ToString() || MeasureWarmupText != s.MeasureWarmupSec.ToString()
            || SyntheticDurationText != s.SyntheticDurationSec.ToString() || PresentMonPath != s.PresentMonPath
            || ObsConfigDir != s.ObsConfigDir || NetworkTarget != s.NetworkTarget
            || RollbackWhenNoEffect != s.RollbackWhenNoEffect || NetworkCheckInAnalysis != s.NetworkCheckInAnalysis
            || (HasUpdateChannel && CheckForUpdates != s.CheckForUpdates)
            || ExcludedFixes.Any(x => x.IsChecked != s.ExcludedFixIds.Contains(x.Name, StringComparer.OrdinalIgnoreCase));
        if (!HasChanges) _saveFailed = false;
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(DraftStatus));
        OnPropertyChanged(nameof(DraftTone));
        SaveCommand.NotifyCanExecuteChanged();
        DiscardCommand.NotifyCanExecuteChanged();
    }

    private void Reload()
    {
        var s = Main.Services.Settings;
        _loading = true;
        DefaultGoal = Goals.FirstOrDefault(g => g.Goal == s.DefaultGoal) ?? Goals.First(g => g.Goal == UserGoal.Smoothness);
        MeasureRuns = s.MeasureRuns;
        MeasureDuration = s.MeasureDurationSec;
        MeasureWarmup = s.MeasureWarmupSec;
        SyntheticDuration = s.SyntheticDurationSec;
        PresentMonPath = s.PresentMonPath;
        ObsConfigDir = s.ObsConfigDir;
        NetworkTarget = s.NetworkTarget;
        RollbackWhenNoEffect = s.RollbackWhenNoEffect;
        CheckForUpdates = s.CheckForUpdates;
        NetworkCheckInAnalysis = s.NetworkCheckInAnalysis;
        foreach (var item in ExcludedFixes)
            item.IsChecked = s.ExcludedFixIds.Contains(item.Name, StringComparer.OrdinalIgnoreCase);
        _loading = false;
        _saveFailed = false;
        RefreshDraft();
        OnPropertyChanged(nameof(ActiveChecks));
    }

    [RelayCommand(CanExecute = nameof(HasChanges))]
    private void Discard()
    {
        if (!HasChanges) return;
        Reload();
        Main.ShowMessage("Несохранённые правки отменены.");
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private void Save()
    {
        if (!CanSave) return;
        var live = Main.Services.Settings;
        // Сохраняем исключения, которых нет в каталоге этой сборки.
        var visible = ExcludedFixes.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var excluded = live.ExcludedFixIds.Where(id => !visible.Contains(id))
            .Concat(ExcludedFixes.Where(x => x.IsChecked).Select(x => x.Name)).ToList();

        void ApplyDraft(OptiSettings s)
        {
            s.DefaultGoal = DefaultGoal?.Goal ?? s.DefaultGoal;
            s.MeasureRuns = Runs;
            s.MeasureDurationSec = GameSeconds;
            s.MeasureWarmupSec = GameWarmup;
            s.SyntheticDurationSec = SyntheticSeconds;
            if (PresentMonPath != s.PresentMonPath)
                s.PresentMonPath = string.IsNullOrWhiteSpace(PresentMonPath) ? null : PresentMonPath.Trim('"', ' ');
            s.ObsConfigDir = string.IsNullOrWhiteSpace(ObsConfigDir) ? null : ObsConfigDir.Trim('"', ' ');
            s.NetworkTarget = string.IsNullOrWhiteSpace(NetworkTarget) ? "1.1.1.1" : NetworkTarget.Trim();
            s.RollbackWhenNoEffect = RollbackWhenNoEffect;
            if (HasUpdateChannel) s.CheckForUpdates = CheckForUpdates;
            s.NetworkCheckInAnalysis = NetworkCheckInAnalysis;
            s.ExcludedFixIds = excluded;
        }

        try
        {
            // Копируем актуальные настройки других страниц. Общий объект читают и анализ, и план
            // исправлений: публикуем правки в нём только после успешной замены файла.
            var pending = OptiJson.Deserialize<OptiSettings>(OptiJson.Serialize(live));
            ApplyDraft(pending);
            pending.Save(Path.Combine(DataDir, "settings.json"));
        }
        catch (Exception ex)
        {
            _saveFailed = true;
            RefreshDraft();
            Main.ShowMessage("Настройки не изменены. Не удалось сохранить: " + ex.Message, error: true);
            return;
        }
        ApplyDraft(live);
        Reload();
        Main.ShowMessage("Настройки сохранены.");
    }

    [RelayCommand(CanExecute = nameof(HasUpdateChannel))]
    private async Task CheckUpdatesAsync()
    {
        if (!HasUpdateChannel) return;
        UpdateStatus = "Проверяю…";
        var u = await Main.Services.CheckForUpdatesAsync();
        UpdateStatus = u is null ? "Не удалось получить список версий Opti с GitHub."
                     : u.IsNewer ? $"Доступна версия {u.LatestVersion}." : "Новых версий Opti не найдено.";
        if (u is { IsNewer: true })
        {
            Main.UpdateMessage = $"Доступна новая версия {u.LatestVersion}";
            Main.UpdateUrl = u.Url;
        }
    }

    [RelayCommand] private void OpenDataDir() => Main.Services.OpenPath(DataDir);
    [RelayCommand(CanExecute = nameof(HasUpdateChannel))]
    private void OpenReleases()
    {
        if (HasUpdateChannel) Main.Services.OpenPath(Opti.Workflow.AppInfo.ReleasesUrl);
    }
}
