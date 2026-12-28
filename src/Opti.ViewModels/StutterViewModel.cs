using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Core.Profile;
using Opti.Core.Stutter;
using Opti.Workflow.Game;

namespace Opti.ViewModels;

/// <summary>У счётчиков, записи ETW и тестового потока разные единицы и разная полнота данных.</summary>
public sealed record StutterSource(string Title, string Reading, string Detail, bool Incomplete)
{
    public string Tone => Incomplete ? Palette.Warn : Palette.Neutral;

    public static StutterSource Counters(StutterInfo info, int requested)
    {
        bool shortRun = info.Seconds < requested || info.Seconds < StutterAnalyzer.MinSeconds;
        string detail = info.Seconds < StutterAnalyzer.MinSeconds
            ? $"Недостаточно данных для полной проверки. Нужно не менее {StutterAnalyzer.MinSeconds} замеров."
            : shortRun ? "Недостаточно данных для полной проверки. В части опросов системных показаний не было."
            : "Учитываются опросы хотя бы с одним системным показанием, а не секунды непрерывной нагрузки.";
        if (info.CoverageNotes.Count > 0) detail += " " + string.Join(" ", info.CoverageNotes);
        return new("Системные счётчики", $"Замеров с показаниями: {info.Seconds} из {requested}", detail,
            shortRun || info.CoverageNotes.Count > 0);
    }

    public static StutterSource DriverTrace(DpcLatencyInfo? trace, int requested, string? unavailableReason = null)
    {
        const string title = "Отдельная запись длительности DPC/ISR";
        if (trace is null)
            return new(title, "Отдельная запись недоступна", (unavailableReason ?? "Для записи могут потребоваться права администратора.")
                + " Проценты времени ЦП не заменяют эти данные.", true);
        if (trace.DurationSec <= 0 || !double.IsFinite(trace.DurationSec))
            return new(title, "Длительность записи неизвестна", "По такой записи нельзя оценить пики вызовов.", true);
        if (trace.Drivers is not { Count: > 0 } rows)
            return new(title, "Нет записей вызовов", "Отсутствие записей не означает, что задержек не было.", true);

        // Только проверка пригодности строк, как в DpcLatencyDetector. Порог и выводы остаются у детектора.
        double limit = Math.Min(1_000_000, trace.DurationSec * 1_000_000);
        int usable = rows.Count(d => d is { DpcCount: > 0 } && !string.IsNullOrWhiteSpace(d.Driver)
            && d.MaxDpcUs >= 0 && d.MaxDpcUs <= limit && d.MaxIsrUs >= 0 && d.MaxIsrUs <= limit
            && Math.Max(d.MaxDpcUs, d.MaxIsrUs) > 0);
        if (usable == 0)
            return new(title, "Нет пригодных пиков", "Нельзя подтвердить длительность вызовов. По этим данным не стоит менять драйвер.", true);

        bool shortTrace = trace.DurationSec < requested - 0.001;
        var duration = trace.DurationSec < 0.001 ? "< 0,001" : $"{trace.DurationSec:0.###}";
        var detail = (shortTrace ? "Запись короче запрошенной. " : "")
                     + "Это время отдельных вызовов, не задержка ввода и не время кадра.";
        return new(title, $"Запись: {duration} с · строк с пиками: {usable} из {rows.Count}", detail, shortTrace || usable < rows.Count);
    }

    public static StutterSource Probe(StallSummary? stalls, int requested)
    {
        const string title = "Паузы тестового потока";
        if (stalls is null || !double.IsFinite(stalls.Seconds) || stalls.Seconds <= 0)
            return new(title, "Нет данных о паузах", "Короткие паузы могли не попасть в секундные опросы системы.", true);
        string detail = "Opti наблюдает свой поток с перерывами. Это не время кадров игры и не доказательство зависания всего ПК.";
        return new(title, $"За {stalls.Seconds:0.###} с: от 4 мс — {Math.Max(stalls.Over4Ms, stalls.Over16Ms)}, из них от 16 мс — {stalls.Over16Ms}",
            detail, stalls.Seconds < requested - 0.001);
    }
}

/// <summary>Проверка вручную. Повторный запуск доступен только после завершения всех источников предыдущей проверки.</summary>
public sealed partial class StutterViewModel : PageViewModel
{
    private CancellationTokenSource? _cts;
    private PageViewModel? _shownOn;

    public AntiStutterLabViewModel OfflineLab { get; }

    public StutterViewModel(MainViewModel main) : base(main)
    {
        OfflineLab = new(() => ReferenceEquals(Main.CurrentPage, this) && !IsRunning && !IsImportingStuttometer && !IsSavingStuttometerHtml);
#if DEV
        OfflineLab.DevDemoCompleted = result => DevCompletion.Demo(Main.Services, result);
#endif
        OfflineLab.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(AntiStutterLabViewModel.IsBusy)) return;
            StartCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(CanImportStuttometerReport));
            OpenStuttometerHtmlCommand.NotifyCanExecuteChanged();
        };
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(CanImportStuttometerReport) or nameof(HasStuttometerLocalDetails))
                NotifyStuttometerBrainCheck();
        };
        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not (nameof(MainViewModel.CurrentPage) or nameof(MainViewModel.Session))) return;
            if (IsRunning) Cancel();
            OfflineLab.InvalidateContext();
            InvalidateStuttometerImport();
            if (e.PropertyName == nameof(MainViewModel.Session)) ClearReport();
            StartCommand.NotifyCanExecuteChanged();
        };
    }

    public override string Title => "Фризы";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StartText)), NotifyCanExecuteChangedFor(nameof(StartCommand))]
    private int _seconds = 60;
    public ObservableCollection<FindingItem> Findings { get; } = new();
    public bool HasFindings => Findings.Count > 0;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(StartCommand))] private bool _isAvailable;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(CancelCommand)),
        NotifyPropertyChangedFor(nameof(CanImportStuttometerReport))]
    private bool _isRunning;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(CancelCommand))] private bool _isStopping;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string? _status;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Summary), nameof(StartText))] private string? _headline;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Summary))] private IReadOnlyList<StutterSource> _sources = [];
    [ObservableProperty] private string? _nextStep;
    [ObservableProperty] private string? _captureText;
    [ObservableProperty] private bool _hasResult;
    [ObservableProperty] private bool _hasGamePressure;

    [RelayCommand]
    private void OpenGamePolicy()
    {
        if (IsRunning || !HasGamePressure || !ReferenceEquals(Main.CurrentPage, this)) return;
        var item = Main.Nav.SingleOrDefault(n => ReferenceEquals(n.Page(), Main.Game));
        if (item?.IsEnabled == true) Main.NavigateToCommand.Execute(item);
    }

    public string? Summary => Headline is null ? null : string.Join(" ", Sources.Select(s => $"{s.Title}: {s.Reading}. {s.Detail}").Prepend(Headline));
    public string? DpcCaptureUnavailableReason => Main.Services.DpcCaptureUnavailableReason;
    public string StartText => (Headline is null ? "Начать системный опрос" : "Повторить системный опрос") + $" · {Seconds} с";

    public override void OnShown()
    {
        _shownOn = Main.CurrentPage;
        BindStuttometerBrainCheck();
        NotifyStuttometerBrainCheck();
        CheckAvailability();
    }

    [RelayCommand]
    private void CheckAvailability()
    {
        if (IsRunning) return;
        IsAvailable = Main.Services.StutterSampler is not null;
        StartCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsRunningChanged(bool value) { OfflineLab.NotifyOwnerAvailability(); OpenStuttometerHtmlCommand.NotifyCanExecuteChanged(); }

    private bool CanStart() => !IsRunning && !IsImportingStuttometer && !IsSavingStuttometerHtml && !OfflineLab.IsBusy && _cts is null && IsAvailable && Seconds > 0
        && ReferenceEquals(_shownOn, Main.CurrentPage);
    private bool CanCancel() => IsRunning && !IsStopping && _cts is not null;

    private void ClearReport()
    {
        Findings.Clear();
        OnPropertyChanged(nameof(HasFindings));
        HasGamePressure = false;
        HasResult = false;
        Headline = NextStep = CaptureText = null;
        Sources = [];
        Progress = 0;
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        // ExecuteAsync может быть вызван напрямую, в обход CanExecute. Не подменяем токен активной проверки.
        if (!CanStart()) return;
        if (Main.Services.StutterSampler is not { } sampler) { IsAvailable = false; return; }
        int seconds = Seconds;
        var profile = Main.Session?.Profile;
        using var cts = new CancellationTokenSource();
        var token = cts.Token;
        _cts = cts;
        IsRunning = true;
        ClearReport();
        Status = "Начинаем системный опрос. Воспроизведите сцену с рывками.";
        var started = DateTimeOffset.Now;
        try
        {
            token.ThrowIfCancellationRequested();
            var games = new HashSet<string>(BackgroundThrottler.KnownGames, StringComparer.OrdinalIgnoreCase);
            foreach (var e in profile?.Games.SelectMany(g => g.Executables) ?? Enumerable.Empty<string>())
                if (!string.IsNullOrWhiteSpace(e)) games.Add(BackgroundThrottler.ExeName(e));
            if (Main.Session?.GameProcess is { Length: > 0 } selected) games.Add(BackgroundThrottler.ExeName(selected));
            var progress = new Progress<int>(s =>
            {
                if (!ReferenceEquals(_cts, cts) || token.IsCancellationRequested) return;
                Progress = 100.0 * s / seconds;
                Status = s < seconds ? $"Опросов: {s} из {seconds}. Продолжайте играть или работать как обычно."
                    : "Счётчики опрошены. Дожидаемся завершения остальных источников.";
            });
            var result = await StutterCheck.RunAsync(sampler,
                DpcCaptureUnavailableReason is null ? Main.Services.CaptureDpcAsync : null, seconds, games.Contains,
                profile?.Memory.TotalMb ?? 0, progress, token, stallProbe: Main.Services.StallProbe, gameProcesses: Main.Services.Processes);
            if (token.IsCancellationRequested || !ReferenceEquals(profile, Main.Session?.Profile))
            {
                Stopped();
                return;
            }
            Show(result, seconds, started);
#if DEV
            DevCompletion.Observation(Main.Services, result);
#endif
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { Stopped(); }
        catch (Exception)
        {
            ClearReport();
            Headline = "Не удалось завершить системный опрос.";
            NextStep = "Повторите проверку в той же сцене. Сбоем измерения нельзя объяснить рывки в игре.";
        }
        finally
        {
            _cts = null;
            Status = null;
            IsStopping = false;
            IsRunning = false;
        }
    }

    private void Show(StutterResult result, int seconds, DateTimeOffset started)
    {
        foreach (var f in result.Findings) Findings.Add(new FindingItem(f));
        OnPropertyChanged(nameof(HasFindings));
        var counters = StutterSource.Counters(result.Info, seconds);
        var dpc = StutterSource.DriverTrace(result.Dpc, seconds, DpcCaptureUnavailableReason);
        var probe = StutterSource.Probe(result.Info.Stalls, seconds);
        Sources = [counters, dpc, probe];
        HasGamePressure = result.GameCpu is not null;
        if (result.GameCpu is { } pressure)
            Sources = [.. Sources, new("Фон при активной игре", pressure.Summary,
                "Игра была на переднем плане при опросах. Это совпадение нагрузки, не доказательство причины фризов и не замер кадров.", false)];
        HasResult = HasGamePressure || HasFindings || !counters.Incomplete;
        Progress = 100;
        CaptureText = $"Системный опрос · начало: {started:dd.MM.yyyy HH:mm:ss} · запрошено {seconds} с";
        Headline = HasGamePressure ? "Во время игры замечена повторяющаяся нагрузка фона."
            : HasFindings ? $"Наблюдений: {Findings.Count}. Они не доказывают причину рывков."
            : counters.Incomplete ? "Данных для вывода по системным счётчикам недостаточно."
            : "По доступным счётчикам перегрузок системы не нашли. Короткие паузы могли не попасть в замер.";
        NextStep = HasGamePressure
            ? "В разделе «Игра» можно отдельно включить временный EcoQoS. Нужен свежий замер нагрузки. Сравните ту же сцену при том же питании до и после."
            : HasFindings
            ? "Сравните ту же сцену при том же питании с отрезком без рывков. Не меняйте драйвер по одному пику."
            : counters.Incomplete ? "Повторите проверку во время рывков. Если показаний снова не будет, сверьте нагрузку в «Диспетчере задач»."
            : "Если рывки видны в игре, повторите проверку в той же сцене и сравните её с замером времени кадров.";
    }

    private void Stopped()
    {
        ClearReport();
        Headline = "Проверка системных счётчиков остановлена.";
        NextStep = "Незавершённые данные не учитываются. Начните новую проверку в момент рывков.";
    }

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        if (!CanCancel()) return;
        IsStopping = true;
        Status = "Останавливаем системный опрос. Новый опрос можно начать после завершения текущего.";
        _cts!.Cancel();
    }
}
