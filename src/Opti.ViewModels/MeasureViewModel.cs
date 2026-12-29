using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Measure.Stats;
using Opti.Workflow;
using Opti.Workflow.Measuring;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public enum MeasurePhase { Before, After, AbA, AbB }

public sealed class ModeOption
{
    public required MeasureMode Mode { get; init; }
    public required string Title { get; init; }
    public required string Description { get; init; }
    public bool Recommended { get; init; }
    public bool Available { get; init; } = true;
}

/// <summary>Замер «до», «после» и варианты A/B. Синтетический тест — по умолчанию: воспроизводим и не требует игры.</summary>
public sealed partial class MeasureViewModel : PageViewModel
{
    private readonly TuneSession? _session;
    private readonly string? _sessionId;
    private readonly SessionStage? _stage;
    private readonly AbTestRecord? _ab;
    private readonly AbPhase? _abPhase;
    private readonly MeasurementRun[] _baseline;
    private enum TimingSource { None, Recorded, Legacy, Partial, Mixed, Unsupported }
    private readonly TimingSource _timing;
    private readonly ObservableCollection<RunSummary> _completed = new();
    private CancellationTokenSource? _cts;
    private bool _autoStarted;
    private bool _finished;
    private string? _beforeSaveWarning;
    private int _attempt;

    private MeasureViewModel(MainViewModel main, MeasurePhase phase, bool auto = false) : base(main)
    {
        Phase = phase;
        AutoRun = auto;
        var svc = main.Services;
        var st = svc.Settings;
        var s = _session = main.Session;
        _stage = s?.Stage;
        _sessionId = s?.Id;
        _ab = s?.AbTests.LastOrDefault(a => a.Phase != AbPhase.Decided);
        _abPhase = _ab?.Phase;
        _baseline = phase switch
        {
            MeasurePhase.After => s?.Before.ToArray() ?? [],
            MeasurePhase.AbB => _ab?.RunsA.ToArray() ?? [],
            _ => [],
        };
        var syntheticAvailable = svc.IsModeAvailable(MeasureMode.Synthetic);
        Modes = new[]
        {
            new ModeOption { Mode = MeasureMode.Synthetic, Title = "Синтетический тест", Recommended = syntheticAvailable,
                Available = syntheticAvailable,
                Description = "Встроенная 3D-сцена. Не нужно запускать игру. Это не замер FPS в вашей игре." },
            new ModeOption { Mode = MeasureMode.Game, Title = "Своя игра", Available = svc.IsModeAvailable(MeasureMode.Game),
                Description = svc.MeasureModeUnavailableReason(MeasureMode.Game) ??
                    "Играйте на одном и том же отрезке. Перед каждым прогоном будет 5 секунд, чтобы переключиться в игру." },
        };
        ModeLocked = phase is MeasurePhase.After or MeasurePhase.AbB;
        var wanted = ModeLocked || phase == MeasurePhase.AbA ? s?.MeasureMode ?? MeasureMode.Synthetic : MeasureMode.Synthetic;
        // Отсутствие 3D-теста не должно переключать даже ручную форму на запись другой программы.
        _selectedMode = Modes.FirstOrDefault(m => m.Mode == wanted) ?? (ModeLocked
            ? new ModeOption { Mode = wanted, Title = "Исходный режим недоступен", Description = "Нужен тот же источник кадров.", Available = false }
            : Modes[0]);
        _runsText = (ModeLocked ? _baseline.Length : Math.Clamp(s?.MeasureRuns ?? st.MeasureRuns, 1, 10)).ToString();
        int duration = IsGameMode ? st.MeasureDurationSec : st.SyntheticDurationSec;
        if (phase is MeasurePhase.Before or MeasurePhase.After && s?.MeasureDurationSec is { } saved)
            duration = Math.Clamp(saved, 10, IsGameMode ? 600 : 300);
        // Сумма интервалов — не задание теста, а прогрев уже отброшен. Смотрим на все прогоны
        // именно исходной серии (у B это A, а не «до» из основной сессии).
        var timing = ReadTiming(_baseline, IsGameMode ? 600 : 300);
        _timing = timing.Source;
        _durationText = timing.Duration?.ToString() ?? (NeedsTimingReview ? "" : duration.ToString());
        _warmupText = timing.Warmup?.ToString() ?? (NeedsTimingReview ? "" : (IsGameMode ? st.MeasureWarmupSec : 5).ToString());
        _showAdvanced = NeedsTimingReview;
        _processName = ModeLocked ? GameName(_baseline.FirstOrDefault()?.Conditions.ProcessName) : s?.GameProcess;
        BaselineText = DescribeBaseline();
        Completed = new(_completed);
        _completed.CollectionChanged += (_, _) => Refresh();
    }

    public static MeasureViewModel ForBefore(MainViewModel m, bool auto = false) => new(m, MeasurePhase.Before, auto);
    public static MeasureViewModel ForAfter(MainViewModel m, bool auto = false) => new(m, MeasurePhase.After, auto);
    public static MeasureViewModel ForAbA(MainViewModel m) => new(m, MeasurePhase.AbA);
    public static MeasureViewModel ForAbB(MainViewModel m) => new(m, MeasurePhase.AbB);

    public MeasurePhase Phase { get; }
    /// <summary>Запуститься сразу при показе и само перейти дальше (автоматический цикл).</summary>
    public bool AutoRun { get; }

    public override string Title => Phase switch
    {
        MeasurePhase.Before => "Замер до изменений",
        MeasurePhase.After => "Замер после изменений",
        MeasurePhase.AbA => "A/B: вариант A",
        _ => "A/B: вариант B",
    };
    public string Hint => Phase switch
    {
        MeasurePhase.Before => AutoRun && _session?.AutoMode == true ? "После полной серии Opti перейдёт к выбранным исправлениям."
            : "Сначала измерьте текущее состояние. Параметры фиксируются с первого прогона.",
        MeasurePhase.After => "Повторите прежнюю сцену и настройки игры. Разные условия могут помешать сравнению.",
        MeasurePhase.AbA => "Измерьте текущее состояние. Вариант B применится только по вашей команде.",
        MeasurePhase.AbB when _abPhase == AbPhase.AwaitRebootB =>
            "Перезагрузка не подтверждена. Если завершить проверку сейчас, Opti попытается отменить вариант B.",
        _ => "Проверяем изменённую настройку. Повторите сцену и условия варианта A.",
    };
    // Source travels with the actual on-screen recent-frame number. A synthetic
    // scene cannot acquire the appearance of a measurement in the user's game.
    public string LiveFramesHeading => SelectedMode.Mode switch
    {
        MeasureMode.Synthetic => "Кадры встроенной сцены (не FPS игры)",
        MeasureMode.Game => "Кадры выбранной игры",
        _ => "Кадры: исходный режим неизвестен",
    };
    public IReadOnlyList<ModeOption> Modes { get; }
    public bool ModeLocked { get; }
    public bool TimingEditable => !IsRunning && !IsFinishing && !_finished && Completed.Count == 0 && _timing != TimingSource.Recorded
        && (!AutoRun || NeedsTimingReview && _autoStarted && _session?.AutoMode == false);
    public bool ModeEditable => !ModeLocked && TimingEditable;
    public bool CanSkip => Phase == MeasurePhase.Before && !AutoRun;
    public string SkipText => _session?.Before.Count > 0 ? "К исправлениям" : "Продолжить без замера";
    public string? BaselineText { get; }
    private bool NeedsTimingReview => _timing is TimingSource.Partial or TimingSource.Mixed or TimingSource.Unsupported;
    public bool HasTimingWarning => NeedsTimingReview || _timing == TimingSource.Legacy;
    public string? BaselineTimingText
    {
        get
        {
            if (_timing == TimingSource.None) return null;
            if (_timing == TimingSource.Recorded) return $"Повторим заданные параметры: запись {Duration} с, прогрев {Warmup} с.";
            var issue = _timing switch
            {
                TimingSource.Legacy => "В исходной серии не записаны длительность и прогрев. Значения ниже — ориентир, совпадение не подтверждено.",
                TimingSource.Partial => "Длительность или прогрев записаны не во всех прогонах.",
                TimingSource.Mixed => "В исходных прогонах различались длительность или прогрев.",
                _ => "Длительность или прогрев исходной серии нельзя повторить с доступными параметрами.",
            };
            return issue + (Phase == MeasurePhase.AbB
                ? " Если улучшение не подтвердится, при завершении Opti попытается откатить B."
                : " Для проверки эффекта нужен новый замер «до».");
        }
    }
    public bool SeriesReady => Runs > 0 && Completed.Count == Runs;
    public string StartText => Completed.Count == 0 ? "Начать" : $"Продолжить · осталось: {Runs - Completed.Count}";
    public string FinishText => Phase switch
    {
        MeasurePhase.Before => "К исправлениям",
        MeasurePhase.After => "Показать результат",
        MeasurePhase.AbA => "Применить вариант B",
        _ => _abPhase == AbPhase.AwaitRebootB ? "Завершить с откатом B" : "Показать решение",
    };

    private static (TimingSource Source, int? Duration, int? Warmup) ReadTiming(MeasurementRun[] runs, int maxDuration)
    {
        if (runs.Length == 0) return default;
        var durations = runs.Select(r => r.Conditions.RequestedDurationSec).Distinct().ToArray();
        var warmups = runs.Select(r => r.Conditions.WarmupSec).Distinct().ToArray();
        if (durations is [null] && warmups is [null]) return (TimingSource.Legacy, null, null);

        // Не округляем дробные секунды и не достраиваем пару из двух неполных прогонов.
        static bool Valid(double value, int min, int max) => value >= min && value <= max && double.IsInteger(value);
        int? duration = durations is [{ } d] && Valid(d, 10, maxDuration) ? (int)d : null;
        int? warmup = warmups is [{ } w] && Valid(w, 0, 120) ? (int)w : null;
        var source = durations.Any(v => v.HasValue && !Valid(v.Value, 10, maxDuration))
                  || warmups.Any(v => v.HasValue && !Valid(v.Value, 0, 120)) ? TimingSource.Unsupported
            : durations.Contains(null) || warmups.Contains(null) ? TimingSource.Partial
            : durations.Length > 1 || warmups.Length > 1 ? TimingSource.Mixed
            : TimingSource.Recorded;
        return (source, duration, warmup);
    }

    private string? DescribeBaseline()
    {
        if (_baseline.Length == 0) return null;
        var name = Phase == MeasurePhase.AbB ? "Вариант A" : "Замер «до»";
        var sources = _baseline.Select(r => string.IsNullOrWhiteSpace(r.Source) ? "источник не записан" : r.Source).Distinct();
        string target = SelectedMode.Mode switch
        {
            MeasureMode.Game => string.IsNullOrEmpty(ProcessName) ? "игра не определена" : ProcessName + ".exe",
            MeasureMode.Synthetic => "3D-тест",
            MeasureMode.PresentMon => "запись PresentMon",
            _ => "исходный режим неизвестен",
        };
        var times = _baseline.Select(r => r.DurationSec).Where(t => double.IsFinite(t) && t > 0).ToArray();
        var span = times.Length != _baseline.Length ? "длительность неизвестна"
            : times.Max() - times.Min() < 0.1 ? $"по {times.Average():0.#} с" : $"{times.Min():0.#}–{times.Max():0.#} с";
        return $"{name}: {target} · {string.Join(", ", sources)} · прогонов: {_baseline.Length} · записано {span}.";
    }

    public string EstimateText
    {
        get
        {
            if (InputError is { } error) return error;
            if (SeriesReady) return $"Готово: {Runs} из {Runs}. Чтобы заменить прогон, удалите его из списка.";
            int left = Runs - Completed.Count;
            int seconds = left * (Duration + Warmup + (IsGameMode ? 5 : 0));
            string time = seconds < 60 ? $"{seconds} с" : $"{seconds / 60} мин {seconds % 60} с";
            return $"План: {left} × {Duration} с · прогрев: {Warmup} с · от {time}"
                + (Runs == 1 ? ". Один прогон даёт только ориентир." : "");
        }
    }

    private ModeOption _selectedMode;
    private string _runsText;
    private string _durationText;
    private string _warmupText;
    private string? _processName;
    public ModeOption SelectedMode
    {
        get => _selectedMode;
        set
        {
            if (!ModeEditable || !Modes.Contains(value) || !SetProperty(ref _selectedMode, value)) return;
            var st = Main.Services.Settings;
            Duration = IsGameMode ? st.MeasureDurationSec : st.SyntheticDurationSec;
            Warmup = IsGameMode ? st.MeasureWarmupSec : 5;
            OnPropertyChanged(nameof(IsGameMode));
            OnPropertyChanged(nameof(LiveFramesHeading));
            Refresh();
        }
    }

    // Храним ввод текстом: незаполненное поле не должно молча запустить тест со старым числом.
    public string RunsText
    {
        get => _runsText;
        set { if (ModeEditable && SetProperty(ref _runsText, value)) { OnPropertyChanged(nameof(Runs)); Refresh(); } }
    }
    public string DurationText
    {
        get => _durationText;
        set { if (TimingEditable && SetProperty(ref _durationText, value)) { OnPropertyChanged(nameof(Duration)); Refresh(); } }
    }
    public string WarmupText
    {
        get => _warmupText;
        set { if (TimingEditable && SetProperty(ref _warmupText, value)) { OnPropertyChanged(nameof(Warmup)); Refresh(); } }
    }
    public string? ProcessName
    {
        get => _processName;
        set { if (ModeEditable && SetProperty(ref _processName, value)) Refresh(); }
    }
    public int Runs { get => ParseNumber(RunsText); set => RunsText = value.ToString(); }
    public int Duration { get => ParseNumber(DurationText); set => DurationText = value.ToString(); }
    public int Warmup { get => ParseNumber(WarmupText); set => WarmupText = value.ToString(); }
    private static int ParseNumber(string value) => int.TryParse(value, out var seconds) ? seconds : -1;

    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isFinishing;
    [ObservableProperty] private bool _isStopping;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string? _status;
    [ObservableProperty] private IReadOnlyList<double> _liveFrameTimes = Array.Empty<double>();
    [ObservableProperty] private string? _liveFps;
    [ObservableProperty] private bool _showAdvanced;
    public bool IsGameMode => SelectedMode.Mode == MeasureMode.Game;
    public ReadOnlyObservableCollection<RunSummary> Completed { get; }

    // Как и в сборщике, отбрасываем только .exe, а не часть имени после произвольной точки.
    private static string? GameName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var file = Path.GetFileName(raw.Trim().Replace('\\', '/'));
        return file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file;
    }

    private static bool ValidGame(string? name) => !string.IsNullOrWhiteSpace(name) && name is not "." and not ".."
        && !name.StartsWith("pid ", StringComparison.OrdinalIgnoreCase)
        && !name.Any(c => char.IsControl(c) || "<>:\"|?*".Contains(c));

    public string GameHint => ModeLocked && !ValidGame(GameName(ProcessName)) ? "Игра не определена. Запись другого процесса не начнётся."
        : GameName(ProcessName) is { } game
        ? $"Игра: {game}.exe. Сопоставляется имя файла, не путь."
        : "Если оставить поле пустым, Opti попробует определить игру по кадрам и закрепит её имя для остальных прогонов.";

    private string? InputError
    {
        get
        {
            if (!SelectedMode.Available || !Main.Services.IsModeAvailable(SelectedMode.Mode))
                return Main.Services.MeasureModeUnavailableReason(SelectedMode.Mode) is { } reason
                    ? reason + " Автоматической замены теста не будет."
                    : ModeLocked || AutoRun ? "Нужный режим недоступен. Автоматической замены теста не будет."
                    : "Этот режим недоступен. Выберите другой режим или вернитесь в «Анализ».";
            if (ModeLocked && _baseline.Length == 0) return "Нет исходных прогонов для сравнения. Начните с нового анализа.";
            if (Phase == MeasurePhase.Before && _session?.Before.Count > 0)
                return "Замер «до» уже сохранён. Перейдите к исправлениям или начните новый анализ, чтобы не смешивать серии.";
            if (Runs is < 1 or > 10) return "Укажите число прогонов от 1 до 10.";
            if (Phase == MeasurePhase.AbA && Runs < 2) return "Для проверки A/B нужны хотя бы два прогона.";
            int max = IsGameMode ? 600 : 300;
            if (Duration < 10 || Duration > max) return $"Длительность прогона: от 10 до {max} целых секунд.";
            if (Warmup is < 0 or > 120) return "Прогрев: от 0 до 120 целых секунд.";
            if (!IsGameMode) return null;
            var game = GameName(ProcessName);
            if (ModeLocked && (!ValidGame(game) || (Phase == MeasurePhase.After && GameName(_session?.GameProcess) is { } expected
                    && !string.Equals(game, expected, StringComparison.OrdinalIgnoreCase)) || _baseline.Any(r =>
                    !string.Equals(GameName(r.Conditions.ProcessName), game, StringComparison.OrdinalIgnoreCase))))
                return "Не удалось подтвердить одну игру в исходных прогонах. Нужен новый замер с указанием игры.";
            return game is not null && !ValidGame(game) ? "Укажите имя файла игры, например cs2.exe, без кавычек и масок." : null;
        }
    }

    private bool OwnsPage => Main.CurrentPage == this && ReferenceEquals(_session, Main.Session)
        && _session is not null && _session.Id == _sessionId;
    private bool Current => OwnsPage && !_finished && !Main.History.IsBusy && _session!.Stage == _stage
        && _session.Stage is not (SessionStage.AwaitingReboot or SessionStage.Closed)
        && _session.Outcome != SessionOutcome.RolledBack && (!ModeLocked || _session.MeasureMode == SelectedMode.Mode)
        && (Phase switch
        {
            MeasurePhase.AbA => _ab?.Phase == AbPhase.MeasureA && _session.AbTests.LastOrDefault(a => a.Phase != AbPhase.Decided) == _ab,
            // До перезагрузки DecideAb не может оставить B: доступно только явное завершение с откатом.
            MeasurePhase.AbB => _ab is { Phase: AbPhase.MeasureB or AbPhase.AwaitRebootB } && _ab.Phase == _abPhase
                && _session.AbTests.LastOrDefault(a => a.Phase != AbPhase.Decided) == _ab && _ab.RunsA.SequenceEqual(_baseline),
            MeasurePhase.Before => _session.Stage < SessionStage.Applied,
            _ => _session.Before.SequenceEqual(_baseline),
        });

    partial void OnIsRunningChanged(bool value) => Refresh();
    partial void OnIsFinishingChanged(bool value) => Refresh();
    partial void OnIsStoppingChanged(bool value) => CancelCommand.NotifyCanExecuteChanged();

    private void Refresh()
    {
        OnPropertyChanged(nameof(TimingEditable));
        OnPropertyChanged(nameof(ModeEditable));
        OnPropertyChanged(nameof(EstimateText));
        OnPropertyChanged(nameof(GameHint));
        OnPropertyChanged(nameof(StartText));
        OnPropertyChanged(nameof(SeriesReady));
        StartCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
        FinishCommand.NotifyCanExecuteChanged();
        SkipCommand.NotifyCanExecuteChanged();
        RemoveRunCommand.NotifyCanExecuteChanged();
    }

    public override async void OnShown()
    {
        Refresh();
        if (!AutoRun || _autoStarted || !OwnsPage) return;
        _autoStarted = true;
        if (NeedsTimingReview)
        {
            Status = "Автоматический замер приостановлен. Проверьте параметры и запустите тест вручную.";
            StopAutomaticCycle(_session);
            Refresh();
            return;
        }
        if (!StartCommand.CanExecute(null))
        {
            Status = "Замер недоступен. Автоматический цикл приостановлен.";
            StopAutomaticCycle(_session);
            return;
        }
        await StartCommand.ExecuteAsync(null);
        if (Current && FinishCommand.CanExecute(null)) await FinishCommand.ExecuteAsync(null);
        else if (ReferenceEquals(Main.Session, _session)) StopAutomaticCycle(_session);
    }

    private void StopAutomaticCycle(TuneSession? session)
    {
        if (session?.AutoMode == true && ReferenceEquals(Main.Session, session))
        {
            session.AutoMode = false;
            try { Main.Services.Workflow.Store.Save(session); }
            catch (Exception ex) { Main.ShowMessage("Не удалось сохранить остановку сеанса: " + ex.Message, error: true); }
        }
        Main.Services.KeepAwake(false);
        OnPropertyChanged(nameof(Hint));
    }

    private bool Idle => !IsRunning && !IsFinishing && Current;
    private bool CanStart() => Idle && InputError is null && Completed.Count < Runs;
    private bool CanFinish() => Idle && SeriesReady;
    private bool CanCancel() => IsRunning && !IsStopping && _cts is { IsCancellationRequested: false };
    private bool CanRemove(RunSummary? run) => Idle && run is not null && Completed.Contains(run);
    private bool CanSkipNow() => Idle && CanSkip;

    private void ShowFrames(IReadOnlyList<double> frames)
    {
        LiveFrameTimes = frames;
        var mean = frames.Count == 0 ? 0 : frames.Average();
        LiveFps = mean > 0 && double.IsFinite(mean) ? $"{1000.0 / mean:0} FPS" : null;
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        if (!CanStart()) return;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsRunning = true;
        Progress = 0;
        ShowFrames([]);
        try
        {
            // Every real runner (manual, A/B or auto) waits for the shared passive lane to drain.
            // Holding this lease until the runner returns prevents it from restarting mid-measurement.
            using var startupHold = await Main.QuickMonitor.SuspendStartupObservationAsync(cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (startupHold is null)
                throw new InvalidOperationException("Не удалось приостановить фоновое наблюдение для замера.");
            if (!Current) throw new OperationCanceledException();
            var runner = Main.Services.CreateRunner(SelectedMode.Mode);
            // Нагрузка синтетического теста подбирается один раз на сессию.
            var calibrated = runner as ILoadCalibrated;
            if (calibrated is not null && _session is { } cs)
            {
                bool legacy = cs.BenchGpuLoad is null && (cs.Before.Count > 0 || Phase != MeasurePhase.Before);
                calibrated.AutoCalibrate = !legacy;
                calibrated.CalibratedGpuLoad = cs.BenchGpuLoad;
                if (!legacy && cs.BenchGpuLoad is null) Status = "Подбираю нагрузку теста под ваш компьютер…";
            }
            while (Completed.Count < Runs)
            {
                var attempt = ++_attempt;
                int number = Completed.Count + 1;
                Progress = 0;
                if (IsGameMode)
                    for (int c = 5; c > 0; c--)
                    {
                        Status = $"Переключитесь в игру · прогон {number} из {Runs} через {c} с";
                        await Task.Delay(1000, cts.Token);
                    }
                cts.Token.ThrowIfCancellationRequested();
                if (!Current) throw new OperationCanceledException();
                Status = $"Прогон {number} из {Runs}";
                var progress = new Progress<MeasureProgress>(p =>
                {
                    // Progress<T> публикует асинхронно, иногда уже после остановки или начала следующего прогона.
                    if (!ReferenceEquals(_cts, cts) || attempt != _attempt || cts.IsCancellationRequested || !Current) return;
                    Progress = p.TotalSec > 0 ? Math.Clamp(100 * p.ElapsedSec / p.TotalSec, 0, 100) : 0;
                    if (p.RecentFrameTimesMs.Count > 0) ShowFrames(p.RecentFrameTimesMs);
                    Status = $"Прогон {number} из {Runs} · {(p.Warmup ? "прогрев" : "запись")} {p.ElapsedSec:0} / {p.TotalSec:0} с";
                });
                var label = Phase switch { MeasurePhase.Before => "до", MeasurePhase.After => "после", MeasurePhase.AbA => "A", _ => "B" };
                int slot = Enumerable.Range(1, Runs).FirstOrDefault(n => Completed.All(r => r.Label != $"{label} #{n}"), number);
                var game = IsGameMode ? GameName(ProcessName) : null;
                var run = await runner.RunAsync(new MeasureRequest($"{label} #{slot}", Duration, Warmup, game,
                    IsGameMode ? "игра" : "синтетика"), progress, cts.Token);
                _attempt++;
                cts.Token.ThrowIfCancellationRequested();
                if (!Current) throw new OperationCanceledException();
                // Старый исполнитель может не указывать оба поля. Не смешиваем такой прогон
                // с новыми и не продолжаем автоцикл при явном расхождении с запросом.
                var timing = run.Conditions;
                bool legacy = timing is { RequestedDurationSec: null, WarmupSec: null };
                if ((!legacy && (timing.RequestedDurationSec != Duration || timing.WarmupSec != Warmup)) ||
                    (Completed.Count > 0 && legacy != (Completed[0].Run.Conditions.RequestedDurationSec is null)))
                    throw new InvalidOperationException("Параметры записи или прогрева не совпадают. Повторите прогон в тех же условиях.");
                if (IsGameMode)
                {
                    var actual = GameName(run.Conditions.ProcessName);
                    if (!ValidGame(actual) || game is not null && !string.Equals(actual, game, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Запись нужной игры не подтверждена. Проверьте имя процесса и повторите прогон.");
                    if (game is null)
                    {
                        _processName = actual;
                        OnPropertyChanged(nameof(ProcessName));
                    }
                }
                if (AutoRun && Phase == MeasurePhase.Before && _session?.AutoMode == true && !AutoBaseline.IsUsable(run))
                    throw new InvalidOperationException(AutoBaseline.RetryNotice);
                if (calibrated?.CalibratedGpuLoad is { } load) _session!.BenchGpuLoad = load;
                _completed.Add(new RunSummary(run));
                ShowFrames(run.FrameTimesMs.TakeLast(100).ToArray());
                if (cts.IsCancellationRequested)
                {
                    _completed.RemoveAt(Completed.Count - 1);
                    throw new OperationCanceledException();
                }
            }
            Status = $"Серия завершена: {Completed.Count} из {Runs}.";
#if DEV
            // Publish only after the complete series; no disk activity between measurement runs.
            DevCompletion.Measurement(Main.Services, Completed.Select(r => r.Run).ToArray());
#endif
        }
        catch (OperationCanceledException)
        {
            Status = $"Замер остановлен. Готово: {Completed.Count} из {Runs}."
                + (AutoRun ? " Автоматический цикл приостановлен." : "");
        }
        catch (Exception ex)
        {
            Status = AutoRun ? "Замер не завершён. Автоматический цикл приостановлен." : "Прогон не сохранён. Проверьте условия и повторите.";
            if (OwnsPage) Main.ShowMessage(ex.Message, error: true);
        }
        finally
        {
            _cts = null;
            Progress = SeriesReady ? 100 : 0;
            if (!SeriesReady) ShowFrames([]);
            IsStopping = false;
            IsRunning = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        if (!CanCancel()) return;
        IsStopping = true;
        Status = "Останавливаю замер. Дождитесь завершения сбора данных.";
        _cts!.Cancel();
    }

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private void RemoveRun(RunSummary run)
    {
        if (!CanRemove(run)) return;
        _completed.Remove(run);
        Progress = 0;
        ShowFrames([]);
        Status = Completed.Count == 0 ? null : $"Готово: {Completed.Count} из {Runs}. Запустите недостающие прогоны.";
    }

    [RelayCommand] private void ToggleAdvanced() => ShowAdvanced = !ShowAdvanced;

    private bool TryRecordBefore(TuneWorkflow wf, TuneSession s, List<MeasurementRun> runs)
    {
        var previous = (s.Stage, s.MeasureMode, s.GameProcess, s.MeasureDurationSec);
        int offset = s.Before.Count;
        s.MeasureMode = SelectedMode.Mode;
        s.GameProcess = IsGameMode ? GameName(runs[0].Conditions.ProcessName) : null;
        if (!AutoRun) s.MeasureDurationSec = Duration;
        try { wf.RecordBefore(s, runs); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or System.Text.Json.JsonException or ArgumentException or NotSupportedException
            or System.Security.SecurityException)
        {
            // RecordBefore добавляет прогоны и меняет этап до сохранения. Черновик остаётся в Completed.
            if (s.Before.Skip(offset).Take(runs.Count).SequenceEqual(runs))
                s.Before.RemoveRange(offset, runs.Count);
            (s.Stage, s.MeasureMode, s.GameProcess, s.MeasureDurationSec) = previous;
            if (AutoRun && s.AutoMode && ReferenceEquals(Main.Session, s) && s.Id == _sessionId)
            {
                // Не вызываем StopAutomaticCycle: после конфликта нельзя повторять запись без запроса.
                s.AutoMode = false;
                Main.Services.KeepAwake(false);
                OnPropertyChanged(nameof(Hint));
            }
            if (OwnsPage)
            {
                Status = (AutoRun ? "Автоматический цикл приостановлен. " : "") +
                    "Сохранение не подтверждено. Прогоны остались на этом экране.";
                _beforeSaveWarning ??= $"Не удалось сохранить замер «до». Проверьте доступ к истории и нажмите «{FinishText}». " +
                    "Если сессию изменили в другом окне, повторите анализ.";
                Main.ShowMessage(_beforeSaveWarning, error: true);
            }
            return false;
        }
        // При явном повторе убираем только собственное, всё ещё показанное сообщение об ошибке.
        if (_beforeSaveWarning is not null && OwnsPage && Main.ToastColor == Palette.Bad && ReferenceEquals(Main.Toast, _beforeSaveWarning))
            Main.Toast = null;
        return true;
    }

    [RelayCommand(CanExecute = nameof(CanFinish))]
    private async Task FinishAsync()
    {
        if (!CanFinish() || Main.Session is not { } s) return;
        IsFinishing = true;
        var wf = Main.Services.Workflow;
        var runs = Completed.Select(r => r.Run).ToList();
        try
        {
            switch (Phase)
            {
                case MeasurePhase.Before:
                    if (!TryRecordBefore(wf, s, runs)) return;
                    if (AutoRun && s.AutoMode)
                    {
                        Status = "Проверяю и применяю подходящие изменения…";
                        await Main.ApplyRecommendedAsync();
                    }
                    else
                    {
                        Main.Strategy.Load(s);
                        Main.Navigate(Main.Strategy);
                    }
                    break;
                case MeasurePhase.After:
                    Status = "Сопоставляю замеры…";
                    wf.RecordAfter(s, runs);
                    var comparison = wf.Compare(s);
                    if (s.Maximum && s.AutoMode && comparison.Result.Reliable &&
                        comparison.Result.Overall == Verdict.Worse && ReferenceEquals(Main.Session, s) &&
                        ReferenceEquals(Main.CurrentPage, this))
                    {
                        Status = "Замер подтвердил ухудшение. Возвращаю изменения этой сессии…";
                        using var hold = Main.HoldForApply();
                        var rollback = await Task.Run(() => wf.RollbackSession(s));
#if DEV
                        DevCompletion.Rollback(Main.Services, rollback);
#endif
                        bool incomplete = rollback.RequiresReview || s.Outcome != SessionOutcome.RolledBack;
                        comparison = comparison with
                        {
                            Message = $"После изменений стало хуже. Восстановлено настроек: {rollback.Restored.Count}." +
                                (rollback.SkippedSupersededBy.Count > 0
                                    ? $" Сохранены более поздние изменения: {rollback.SkippedSupersededBy.Count}." : "") +
                                (incomplete ? " Полный откат не подтверждён. Проверьте записи в «Истории»."
                                    : " Изменения этой сессии отменены.")
                        };
                    }
                    if (ReferenceEquals(Main.Session, s) && ReferenceEquals(Main.CurrentPage, this))
                        Main.ShowCompare(CompareViewModel.ForSession(Main, s, comparison));
                    break;
                case MeasurePhase.AbA:
                    s.MeasureMode = SelectedMode.Mode;
                    wf.RecordAbA(s, runs);
                    Status = "Проверяю и применяю вариант B…";
#if DEV
                    var abScheduleCapture = Opti.Workflow.Dev.DevShareResumeTasks.Begin(s);
#endif
                    var report = await Task.Run(() => wf.ApplyAbB(s, Main.Services.ResumeExePath));
#if DEV
                    DevCompletion.Action(Main.Services, report, resumeTasks: abScheduleCapture.Complete(ReferenceEquals(Main.Session,s) ? s : null));
#endif
                    if (OwnsPage) Main.Navigate(new ApplyViewModel(Main, report, abMode: true));
                    break;
                case MeasurePhase.AbB:
#if DEV
                    var abCleanupCapture = Opti.Workflow.Dev.DevShareResumeTasks.Begin(s);
#endif
                    // This terminal step may perform rollback and bounded Task Scheduler cleanup.
                    // Do not block the dispatcher or allow a window close during that operation.
                    using (Main.HoldForApply())
                    {
                        var (ab, result, rollbackB) = await Task.Run(() => wf.DecideAb(s, runs));
#if DEV
                        var abCleanupTasks = abCleanupCapture.Complete(ReferenceEquals(Main.Session,s) ? s : null);
                        if (rollbackB is not null) DevCompletion.Rollback(Main.Services, rollbackB, abCleanupTasks);
#endif
                        if (ReferenceEquals(Main.Session,s) && ReferenceEquals(Main.CurrentPage,this))
                            Main.ShowCompare(CompareViewModel.ForAb(Main, s, ab, result));
                    }
                    break;
            }
            _finished = true;
        }
        catch (Exception ex) { Main.ShowMessage(ex.Message, error: true); }
        finally { IsFinishing = false; }
    }

    [RelayCommand(CanExecute = nameof(CanSkipNow))]
    private void Skip()
    {
        if (!CanSkipNow()) return;
        Main.Strategy.Load(Main.Session!);
        Main.Navigate(Main.Strategy);
    }
}
