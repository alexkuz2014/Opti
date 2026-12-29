using System.Security.Cryptography;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Core.Fixes;
using Opti.Core.Json;
using Opti.Core.Strategy;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public enum TestLevel { Full, Quick, None }

public sealed class TestLevelOption
{
    public required TestLevel Level { get; init; }
    public required string Title { get; init; }
    public required string Description { get; init; }
    public required string Icon { get; init; }
}

/// <summary>Явный выбор исправлений и замера после анализа. Не меняет политику одного клика на главной.</summary>
public sealed partial class AutoSetupViewModel : PageViewModel
{
    private const string StalePlan = "План изменился. Вернитесь в «Анализ» и откройте выбор заново.";
    private readonly TuneSession _session;
    private readonly UserGoal _goal;
    private readonly SessionStage _stage;
    private readonly HashSet<string> _excluded;
    private readonly byte[] _planKey;
    private readonly WindowsSetupViewModel? _windowsSetup;
    private bool _submitted;
    private bool _stale;

    public AutoSetupViewModel(MainViewModel main, TuneSession s) : this(main, s, null) { }

    internal AutoSetupViewModel(MainViewModel main, TuneSession s, WindowsSetupViewModel? windowsSetup) : base(main)
    {
        _windowsSetup = windowsSetup;
        _session = s;
        _goal = s.Goal;
        _stage = s.Stage;
        var st = main.Services.Settings;
        _excluded = st.ExcludedFixIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _planKey = PlanKey();
        var candidates = Candidates(main, s);
        if (_windowsSetup is not null)
            candidates.RemoveAll(f => !WindowsSetupViewModel.IsGameChoice(f.Planned));
        Fixes = candidates.AsReadOnly();
        ImmediateFixes = Fixes.Where(f => f.IsSelected && !f.RequiresReboot).ToList();
        RestartFixes = Fixes.Where(f => f.IsSelected && f.RequiresReboot).ToList();
        OptionalFixes = Fixes.Where(f => !f.IsSelected).ToList();
        // Группа «Без перезагрузки» не означает согласие пользователя.
        if (_windowsSetup is not null)
            foreach (var f in Fixes) f.IsSelected = false;
        foreach (var f in Fixes)
            f.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(FixItem.IsSelected)) Refresh(); };

        HasBefore = s.Before.Count > 0;
        var levels = new List<TestLevelOption>
        {
            new() { Level = TestLevel.Full, Icon = "\uE9D9", Title = HasBefore ? "Только замер «после»" : "Полный тест",
                Description = HasBefore ? "Использовать сохранённый замер «до». Исправления начнутся сразу после подтверждения."
                    : "3D-тест до и после исправлений. Число и длительность прогонов можно изменить." }
        };
        if (!HasBefore)
            levels.Add(new() { Level = TestLevel.Quick, Icon = "\uE916", Title = "Быстрый тест",
                Description = "2 × 20 с до и после. Небольшие изменения могут затеряться в шуме." });
        levels.Add(new() { Level = TestLevel.None, Icon = "\uE8BB", Title = "Без теста",
            Description = "Применить после подтверждения. Сравнения скорости не будет." });
        Levels = levels.AsReadOnly();
        _selectedLevel = Levels[0];
        _runs = HasBefore ? s.Before.Count : Math.Clamp(st.MeasureRuns, 1, 10);
        _duration = HasBefore && s.MeasureMode == MeasureMode.Game ? Math.Clamp(s.MeasureDurationSec ?? st.MeasureDurationSec, 10, 600)
            : Math.Clamp(HasBefore ? s.MeasureDurationSec ?? st.SyntheticDurationSec : st.SyntheticDurationSec, 10, 300);
        Refresh();
    }

    public override string Title => "Исправить автоматически";
    public override void OnShown() => Refresh();
    public string GoalText => _windowsSetup is null ? $"Цель: {_goal.Ru()}"
        : $"После установки Windows · только игровые настройки · цель: {_goal.Ru()}";

    /// <summary>Исправления с умеренным риском видны, но требуют явного выбора.</summary>
    public static List<FixItem> Candidates(MainViewModel main, TuneSession s) =>
        main.AutoCandidates(s)
            .Select(f => new FixItem(f) { IsSelected = AutoFixPolicy.IsUnattended(f) })
            .ToList();

    public IReadOnlyList<FixItem> Fixes { get; }
    public IReadOnlyList<FixItem> ImmediateFixes { get; }
    public IReadOnlyList<FixItem> RestartFixes { get; }
    public IReadOnlyList<FixItem> OptionalFixes { get; }
    public IReadOnlyList<TestLevelOption> Levels { get; }
    public bool HasBefore { get; }

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowTestSettings))] private TestLevelOption _selectedLevel;
    [ObservableProperty] private int _runs;
    [ObservableProperty] private int _duration;
    [ObservableProperty] private bool _showAdvanced;
    [ObservableProperty] private bool _canEdit;
    [ObservableProperty] private int _selectedCount;
    [ObservableProperty] private string? _planText;
    [ObservableProperty] private string? _testText;
    [ObservableProperty] private string? _notice;
    [ObservableProperty] private string? _startText;
    [ObservableProperty] private string? _startHint;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(BackCommand))] private bool _isBusy;
    public bool ShowTestSettings => !HasBefore && SelectedLevel?.Level is TestLevel.Full or TestLevel.Quick;

    partial void OnSelectedLevelChanged(TestLevelOption value)
    {
        if (!HasBefore && value is { Level: not TestLevel.None })
        {
            var st = Main.Services.Settings;
            (Runs, Duration) = value.Level == TestLevel.Quick
                ? (2, 20) : (Math.Clamp(st.MeasureRuns, 1, 10), Math.Clamp(st.SyntheticDurationSec, 10, 300));
        }
        Refresh();
    }

    partial void OnRunsChanged(int value) => Refresh();
    partial void OnDurationChanged(int value) => Refresh();

    private bool SkipTest => SelectedLevel?.Level == TestLevel.None;
    private MeasureMode Mode => HasBefore ? _session.MeasureMode : MeasureMode.Synthetic;
    private bool NeedsReview => _windowsSetup is not null || SkipTest || HasBefore || Runs < 2 ||
        Fixes.Any(f => f.IsSelected && f.RequiresReboot) || OptionalFixes.Any(f => f.IsSelected);

    private bool IsCurrent() => !_stale && ReferenceEquals(Main.Session, _session) && _session.Profile is not null
        && (_windowsSetup is null || _windowsSetup.OwnsReview(_session))
        && _goal == _session.Goal && _stage == _session.Stage && _stage < SessionStage.Applied
        && _session.Outcome != SessionOutcome.RolledBack
        && !_session.AbTests.Any(a => a.Phase is AbPhase.AwaitRebootB or AbPhase.MeasureB)
        && _excluded.SetEquals(Main.Services.Settings.ExcludedFixIds);

    // Одинаковые идентификаторы не гарантируют одинаковые цели записи (например, список игр).
    // Проверяем входные данные на старте и после диалога. Не копируем массивы кадров и не пишем снимок на диск.
    private byte[] PlanKey()
    {
        var s = _session;
        var st = Main.Services.Settings;
        return SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            s.Id, s.Profile, s.Findings, s.FixOptions, s.MeasureMode, s.GameProcess, s.MeasureDurationSec, s.BenchGpuLoad,
            Before = s.Before.Select(r => new { r.StartedAt, r.Source, r.Conditions, r.FrameTimesMs.Count }),
            GameDurationSec = st.MeasureDurationSec, st.MeasureWarmupSec, st.SyntheticDurationSec
        }, OptiJson.Options));
    }

    private string? BlockReason()
    {
        if (_submitted || !IsCurrent()) return StalePlan;
        if (Main.History.IsBusy || Main.Strategy.IsApplying || Main.Cleanup.CleanCommand.IsRunning ||
            Main.Game.PrepareCommand.IsRunning || Main.Home.IsAnalyzing) return "Дождитесь окончания текущей операции.";
        if (!Levels.Contains(SelectedLevel)) return "Выберите режим проверки.";
        if (SkipTest) return null;
        if (HasBefore && !AutoBaseline.CanUse(_session.Before)) return AutoBaseline.RetryNotice;
        if (Mode is not (MeasureMode.Synthetic or MeasureMode.Game) || !Main.Services.IsModeAvailable(Mode)
            || Mode == MeasureMode.Game && string.IsNullOrWhiteSpace(_session.GameProcess))
            return (HasBefore ? "Исходный режим замера недоступен." : "3D-тест недоступен.")
                + " Вернитесь в «Анализ» или явно выберите «Без теста».";
        return !HasBefore && (Runs is < 1 or > 10 || Duration is < 10 or > 300)
            ? "Укажите от 1 до 10 прогонов длительностью от 10 до 300 секунд." : null;
    }

    private string DescribeTest()
    {
        if (SkipTest) return HasBefore ? "Замера «после» не будет. По одному замеру «до» нельзя оценить эффект."
            : "Без замеров. Эффект исправлений не будет проверен.";
        var source = Mode == MeasureMode.Game ? $"Игра: {_session.GameProcess}" : "3D-тест";
        var text = HasBefore ? $"Замер «до» сохранён. {source} после исправлений: {Runs} × {Duration} с."
            : $"{source} до и после: {Runs} × {Duration} с в каждой серии, плюс прогрев.";
        return text + (Runs == 1 ? " Один прогон даёт только ориентир." : "");
    }

    private void Refresh()
    {
        SelectedCount = Fixes.Count(f => f.IsSelected);
        int reboot = Fixes.Count(f => f.IsSelected && f.RequiresReboot);
        int extra = OptionalFixes.Count(f => f.IsSelected);
        PlanText = SelectedCount == 0 ? "Отметьте хотя бы одно исправление."
            : $"Выбрано: {SelectedCount} · без перезагрузки: {SelectedCount - reboot} · с перезагрузкой: {reboot}"
              + (extra > 0 ? $". Из них по вашему выбору: {extra}." : "");
        TestText = DescribeTest();
        Notice = BlockReason();
        CanEdit = !IsBusy && !_submitted && IsCurrent();
        StartText = IsBusy ? "Подождите…" : NeedsReview ? "Проверить выбор" : "Запустить автоплан";
        StartHint = NeedsReview ? "Сначала вы увидите список для подтверждения."
            : "После теста «до» Opti применит отмеченное без повторного запроса.";
        StartCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand] private void ToggleAdvanced() => ShowAdvanced = !ShowAdvanced;

    [RelayCommand] private void SelectRecommended()
    {
        if (CanEdit) foreach (var f in Fixes) f.IsSelected = _windowsSetup is null && !OptionalFixes.Contains(f);
    }

    [RelayCommand] private void ClearAll()
    {
        if (CanEdit) foreach (var f in Fixes) f.IsSelected = false;
    }

    private bool CanStart() => !IsBusy && Main.CurrentPage == this && BlockReason() is null && Fixes.Any(f => f.IsSelected);

    private string Review(IReadOnlyList<FixItem> selected)
    {
        var rows = selected.Select(f => $"• {f.Title}" +
            (f.Id == FixIds.MpoReset ? " — удалить только найденное переопределение OverlayTestMode = 5. Если оно устраняет мерцание, сохраните его." : "") +
            (OptionalFixes.Contains(f) ? $" (по выбору, риск: {f.RiskText})" : "") +
            (f.RequiresReboot ? " · нужна перезагрузка" : ""));
        var when = HasBefore || SkipTest ? "Сразу после подтверждения" : "После замера «до» без повторного запроса";
        return $"{GoalText}\n{when} Opti применит выбранное:\n\n" + string.Join("\n", rows)
            + $"\n\n{DescribeTest()}" + (selected.Any(f => f.RequiresReboot)
                ? "\nКомпьютер не перезагрузится сам. Opti попытается продолжить при следующем входе после перезагрузки." : "");
    }

    private bool CheckPlan()
    {
        if (Main.CurrentPage != this) return false;
        if (!IsCurrent() || !_planKey.SequenceEqual(PlanKey())) _stale = true;
        Refresh();
        return Notice is null;
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        if (IsBusy || _submitted || Main.CurrentPage != this) return;
        IsBusy = true;
        try
        {
            if (!CheckPlan()) return;
            var selected = Fixes.Where(f => f.IsSelected).ToList();
            if (selected.Count == 0) return;
            var test = (SelectedLevel, Runs, Duration);
            if (NeedsReview)
            {
                if (!await Main.Services.ConfirmAsync("Запустить автоплан?", Review(selected))) return;
                if (!CheckPlan()) return;
                if (!selected.SequenceEqual(Fixes.Where(f => f.IsSelected)) || test != (SelectedLevel, Runs, Duration))
                {
                    Main.ShowMessage("Выбор изменился. Проверьте исправления и тест, затем подтвердите заново.");
                    return;
                }
            }
            _submitted = true;
            _session.SkipMeasure = SkipTest;
            if (!SkipTest && !HasBefore)
            {
                _session.MeasureRuns = Runs;
                _session.MeasureDurationSec = Duration;
            }
            await Main.RunAutoFlowAsync(_session, selected.Select(f => f.Id).ToList());
        }
        catch (Exception ex) { Main.ShowMessage(ex.Message, error: true); }
        finally
        {
            IsBusy = false;
            if (Main.CurrentPage == this) Refresh();
        }
    }

    [RelayCommand(CanExecute = nameof(CanBack))]
    private void Back()
    {
        if (!CanBack() || Main.CurrentPage != this) return;
        if (_windowsSetup is not null && _windowsSetup.OwnsReview(_session) && !_stale && !_submitted)
            Main.Navigate(_windowsSetup);
        else Main.Navigate(Main.Session?.Profile is null ? Main.Home : Main.Analysis);
    }

    private bool CanBack() => !IsBusy;
}
