using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Workflow.Stutter;
using Opti.Workflow.Stutter.ExperimentalTrial;

namespace Opti.ViewModels;

/// <summary>A page-owned demonstration of the offline diagnostic flow, not a native capture or a trial on this PC.</summary>
public sealed partial class AntiStutterLabViewModel : ObservableObject
{
    private readonly Func<bool> _ownerCanRun;
    private readonly Func<AntiStutterLabMode, IProgress<AntiStutterLabStep>?, CancellationToken, Task<AntiStutterLabResult>> _runDemo;
    private CancellationTokenSource? _active;
    private bool _userCancelled;
    private bool _hasTargetDemoResult;
    private long _startedAt;
    private const int MaximumMarkers = 64;
    private readonly List<long> _markers = new();
    private AntiStutterLabMode _mode = AntiStutterLabMode.Game;

    public AntiStutterLabViewModel(Func<bool> ownerCanRun,
        Func<AntiStutterLabMode, IProgress<AntiStutterLabStep>?, CancellationToken, Task<AntiStutterLabResult>>? runDemo = null)
    {
        _ownerCanRun = ownerCanRun;
        _runDemo = runDemo ?? new AntiStutterOfflineLab().RunDemoAsync;
    }

    public sealed record ModeOption(AntiStutterLabMode Value, string Label);

    public IReadOnlyList<ModeOption> ModeOptions { get; } = Array.AsReadOnly(new[]
    {
        new ModeOption(AntiStutterLabMode.Game, "В игре"),
        new ModeOption(AntiStutterLabMode.Application, "В приложении"),
        new ModeOption(AntiStutterLabMode.MonitorAll, "Весь ПК"),
    });

    public AntiStutterLabMode Mode
    {
        get => _mode;
        set
        {
            if (!CanChooseMode || !ModeOptions.Any(o => o.Value == value) || _mode == value) return;
            _mode = value;
            ClearPresentation();
            OnPropertyChanged(nameof(Mode));
            OnPropertyChanged(nameof(TargetText));
            OnPropertyChanged(nameof(ComparisonPlan));
        }
    }

    public string TargetText => Mode switch
    {
        AntiStutterLabMode.Game => "Цель: условная игра (демонстрационные данные, игра не запускается).",
        AntiStutterLabMode.Application => "Цель: условное приложение (демонстрационные данные, приложение не запускается).",
        _ => "Режим всего ПК: условные события без выбранной игровой или программной цели.",
    };

    public string ComparisonPlan => Mode == AntiStutterLabMode.MonitorAll
        ? "Для всего ПК нет общей частоты кадров. Сначала выберите конкретную игру или приложение для целевого замера. Данные этого режима не образуют пару A/B."
        : "До: три независимых записи одной и той же сцены. После: три новые записи той же сцены, с теми же настройками, адаптером, питанием и температурными условиями. Сравнение возможно после проверки полноты и сопоставимости источников и шумов измерения.";

    public bool IsBusy => _active is not null;
    public bool CanChooseMode => !IsBusy && _ownerCanRun();
    public int MarkerCount => _markers.Count;
    [ObservableProperty] private string? _statusText;
    [ObservableProperty] private int _progressStep;
    [ObservableProperty] private string? _resultTitle;
    [ObservableProperty] private string? _resultSummary;
    [ObservableProperty] private string? _recommendation;
    [ObservableProperty] private string? _trialPreviewText;
    public bool HasTargetDemoResult => _hasTargetDemoResult;
#if DEV
    internal Action<AntiStutterLabResult>? DevDemoCompleted { get; set; }
#endif

    public const string NativeUnavailable =
        "Реальная запись пока недоступна: источники событий и безопасное завершение ещё не проверены на Windows.";

    public string NativeAvailabilityText => NativeUnavailable;

    private bool Owns(CancellationTokenSource active) =>
        ReferenceEquals(_active, active) && !active.IsCancellationRequested && _ownerCanRun();

    private bool CanStartDemo() => CanChooseMode;
    private bool CanCancelDemo() => _active is { IsCancellationRequested: false } && _ownerCanRun();
    private bool CanMarkDemo() => CanCancelDemo() && _markers.Count < MaximumMarkers;

    internal void NotifyOwnerAvailability()
    {
        OnPropertyChanged(nameof(CanChooseMode));
        StartDemoCommand.NotifyCanExecuteChanged();
        CancelDemoCommand.NotifyCanExecuteChanged();
        MarkDemoCommand.NotifyCanExecuteChanged();
        ShowTrialDemoCommand.NotifyCanExecuteChanged();
    }

    private void NotifyOperation()
    {
        OnPropertyChanged(nameof(IsBusy));
        NotifyOwnerAvailability();
    }

    internal void InvalidateContext()
    {
        _userCancelled = false;
        _active?.Cancel();
        ClearPresentation();
        NotifyOwnerAvailability();
    }

    private void ClearPresentation()
    {
        StatusText = ResultTitle = ResultSummary = Recommendation = TrialPreviewText = null;
        SetTargetDemoResult(false);
        ProgressStep = 0;
        _markers.Clear();
        OnPropertyChanged(nameof(MarkerCount));
        MarkDemoCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanStartDemo))]
    private async Task StartDemoAsync()
    {
        if (!CanStartDemo()) return;
        var mode = Mode;
        using var active = new CancellationTokenSource();
        _active = active;
        _userCancelled = false;
        _startedAt = Stopwatch.GetTimestamp();
        ClearPresentation();
        StatusText = "Готовим демонстрационные данные…";
        NotifyOperation();
        try
        {
            var progress = new Progress<AntiStutterLabStep>(step =>
            {
                if (!Owns(active)) return;
                ShowProgress(step);
            });
            var result = await _runDemo(mode, progress, active.Token);
            if (!Owns(active)) return;
            // This screen may only display the explicitly offline facade's result, never a native or comparable run.
            if (result.Mode != mode || result.HasNativeEvidence || result.IsComparable ||
                mode == AntiStutterLabMode.MonitorAll && result.ObservedIntervals is not null)
            {
                StatusText = "Нет подходящего результата для демонстрации.";
                return;
            }

            ProgressStep = 4;
            ResultTitle = result.Title;
            ResultSummary = result.Summary;
            Recommendation = result.Recommendation;
            SetTargetDemoResult(mode != AntiStutterLabMode.MonitorAll);
            StatusText = "Демонстрация завершена. Это не измерение вашего ПК.";
#if DEV
            DevDemoCompleted?.Invoke(result);
#endif
        }
        catch (OperationCanceledException) when (active.IsCancellationRequested) { }
        catch (Exception)
        {
            if (Owns(active)) StatusText = "Не удалось завершить демонстрацию. Повторите запуск.";
        }
        finally
        {
            if (_userCancelled && _ownerCanRun())
                StatusText = "Демонстрация остановлена, новых данных нет.";
            _active = null;
            NotifyOperation();
        }
    }

    private void SetTargetDemoResult(bool available)
    {
        if (_hasTargetDemoResult == available) return;
        _hasTargetDemoResult = available;
        OnPropertyChanged(nameof(HasTargetDemoResult));
        ShowTrialDemoCommand.NotifyCanExecuteChanged();
    }

    private bool CanShowTrialDemo() => HasTargetDemoResult && !IsBusy && _ownerCanRun()
        && Mode is AntiStutterLabMode.Game or AntiStutterLabMode.Application;

    [RelayCommand(CanExecute = nameof(CanShowTrialDemo))]
    private void ShowTrialDemo()
    {
        if (!CanShowTrialDemo()) return;
        // A separate fixed fixture, not a decision based on the displayed capture or an imported file.
        try
        {
            var receipt = ExperimentalTrialDemo.Run(TrialDemoScenario.VerifiedSyntheticImprovement);
            if (!receipt.IsSimulated || receipt.IsNativeEvidence || receipt.IsComparable)
            {
                TrialPreviewText = "Нет подходящей учебной квитанции.";
                return;
            }

            var intent = receipt.IntentConfirmed ? "подтверждено" : "не подтверждено";
            var applied = receipt.ApplyReadbackVerified ? "подтверждена" : "не подтверждена";
            var comparison = receipt.Comparison switch
            {
                TrialDemoComparison.HypotheticalImprovement => "условное улучшение",
                TrialDemoComparison.NoVerifiedImprovement => "условное улучшение не подтверждено",
                TrialDemoComparison.Insufficient => "недостаточно учебных данных",
                _ => "сравнение не выполнено",
            };
            var restored = receipt.RollbackReadbackVerified ? "подтверждено" : "не подтверждено";
            var journal = receipt.JournalRetired ? "закрыта" : "не закрыта";
            TrialPreviewText = $"В учебной модели: намерение — {intent}; проверка временного значения — {applied}.\n"
                + $"Результат сравнения — {comparison}. Возвращение исходного значения — {restored}; учебная запись журнала — {journal}.\n"
                + "Это отдельный пример. Настройки ПК и настоящий журнал Opti не изменялись.";
        }
        catch (Exception)
        {
            TrialPreviewText = "Не удалось показать учебную квитанцию. Изменения ПК не выполнялись.";
        }
    }

    private void ShowProgress(AntiStutterLabStep step)
    {
        var index = step switch
        {
            AntiStutterLabStep.Prepare => 1,
            AntiStutterLabStep.Capture => 2,
            AntiStutterLabStep.Correlate => 3,
            AntiStutterLabStep.Review => 4,
            _ => 0,
        };
        if (index == 0 || index < ProgressStep) return;
        ProgressStep = index;
        StatusText = step switch
        {
            AntiStutterLabStep.Prepare => "1 из 4 · Подготовка учебного сценария",
            AntiStutterLabStep.Capture => "2 из 4 · Чтение демонстрационных событий",
            AntiStutterLabStep.Correlate => "3 из 4 · Проверка согласованности данных",
            _ => "4 из 4 · Подготовка сводки",
        };
    }

    [RelayCommand(CanExecute = nameof(CanCancelDemo))]
    private void CancelDemo()
    {
        if (!CanCancelDemo()) return;
        _userCancelled = true;
        StatusText = "Останавливаем демонстрацию…";
        _active!.Cancel();
        NotifyOwnerAvailability();
    }

    [RelayCommand(CanExecute = nameof(CanMarkDemo))]
    private void MarkDemo()
    {
        if (!CanMarkDemo()) return;
        _markers.Add(Stopwatch.GetTimestamp() - _startedAt);
        OnPropertyChanged(nameof(MarkerCount));
        MarkDemoCommand.NotifyCanExecuteChanged();
        // Marks are local elapsed ticks, never passed to the facade or used to infer a cause.
    }
}
