using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Workflow.Game;

namespace Opti.ViewModels;

public sealed partial class ResourcesViewModel
{
    private BackgroundFocus? _focus;
    private bool _focusClosed;
    private BackgroundFocusReceipt? _lastFocusReceipt;

    [ObservableProperty]
    private IReadOnlyList<BackgroundFocusChoice> _focusChoices = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartFocusCommand))]
    private BackgroundFocusChoice? _selectedFocusChoice;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReviewFocusCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartFocusCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopFocusCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReviewTrimCommand))]
    [NotifyCanExecuteChangedFor(nameof(TrimWorkingSetCommand))]
    [NotifyCanExecuteChangedFor(nameof(ListPlacementTargetsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReviewCpuPlacementCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyCpuPlacementCommand))]
    private bool _canStopFocus;

    [ObservableProperty]
    private string _focusObservation = "Подходящие фоновые экземпляры ещё не проверялись.";

    [ObservableProperty]
    private string _focusFollowUpText = "Запросить возврат";

    internal void ClearFocusReview()
    {
        ClearTrimReview();
        ClearPlacementReview();
        _focus?.ClearReview();
        SelectedFocusChoice = null;
        FocusChoices = [];
        if (!CanStopFocus && (_lastFocusReceipt is null || _lastFocusReceipt.Outcome == BackgroundFocusOutcome.Idle))
            FocusObservation = "Подходящие фоновые экземпляры ещё не проверялись.";
    }

    private bool CanReviewFocus() => !CanStopFocus && !CanRestorePlacement;
    private bool CanStartFocus() => CanReviewFocus() && SelectedFocusChoice is { } choice
        && FocusChoices.Any(item => ReferenceEquals(item, choice));
    private bool MayStopFocus() => CanStopFocus;

    [RelayCommand(CanExecute = nameof(CanReviewFocus))]
    private void ReviewFocus()
    {
        if (_focusClosed || !CanReviewFocus() || !ReferenceEquals(Main.CurrentPage, this)) return;
        SelectedFocusChoice = null;
        _focus ??= Main.Services.Processes?.CreateBackgroundFocus();
        var review = _focus?.Review();
        FocusChoices = review?.Choices ?? [];
        FocusObservation = review?.Outcome switch
        {
            BackgroundFocusReviewOutcome.Ready => "Выберите предложенный фоновый экземпляр. Сам выбор ничего не меняет.",
            BackgroundFocusReviewOutcome.Empty => "Подходящие фоновые экземпляры Paint / Фотографий Windows не найдены.",
            BackgroundFocusReviewOutcome.LeaseInUse => "Новый запуск недоступен, пока Opti проверяет предыдущий режим.",
            _ => "Временный режим эффективности сейчас недоступен.",
        };
    }

    [RelayCommand(CanExecute = nameof(CanStartFocus))]
    private async Task StartFocusAsync()
    {
        if (_focusClosed || !ReferenceEquals(Main.CurrentPage, this) || !CanStartFocus()
            || _focus is not { } focus || SelectedFocusChoice is not { } choice) return;

        if (!await Main.Services.ConfirmAsync("Временно включить режим эффективности?",
            $"{choice.Name} (PID {choice.ProcessId}). Windows получит рекомендацию EcoQoS. Через 10 минут Opti попытается вернуть настройку, когда интерфейс снова сможет ответить. " +
            "Это не заморозка и не лимит загрузки. Opti также попробует вернуть настройку при выходе приложения на передний план " +
            "или обычном закрытии Opti. При аварийном завершении Opti возврат не гарантирован."))
        {
            ClearFocusReview();
            return;
        }

        if (_focusClosed || !ReferenceEquals(Main.CurrentPage, this) || !CanStartFocus()
            || !ReferenceEquals(SelectedFocusChoice, choice)) return;
        try { PublishFocus(focus.Start(choice)); }
        finally
        {
            SelectedFocusChoice = null;
            FocusChoices = [];
        }
    }

    [RelayCommand(CanExecute = nameof(MayStopFocus))]
    private void StopFocus()
    {
        if (!_focusClosed && ReferenceEquals(Main.CurrentPage, this) && CanStopFocus && _focus is { } focus)
            PublishFocus(focus.Stop());
    }

    // Window owns scheduling; no reads when a user never starts a lease.
    public void ObserveBackgroundFocus()
    {
        PollPlacement();
        if (!_focusClosed && CanStopFocus && _focus is { } focus)
            PublishFocus(focus.Poll());
    }

    public void ShutdownBackgroundFocus()
    {
        _focusClosed = true;
        ClosePlacement();
        ClearTrimReview();
        _trim?.Shutdown();
        if (_focus is { } focus) PublishFocus(focus.Shutdown());
    }

    private void PublishFocus(BackgroundFocusReceipt receipt)
    {
        if (receipt == _lastFocusReceipt) return;
        _lastFocusReceipt = receipt;
        CanStopFocus = receipt.CanStop;
        FocusFollowUpText = receipt.FollowUp switch
        {
            BackgroundFocusFollowUp.CheckOnly => "Проверить состояние",
            BackgroundFocusFollowUp.CheckThenRestore => "Перепроверить и вернуть",
            _ => "Запросить возврат",
        };
        FocusObservation = receipt.Outcome switch
        {
            BackgroundFocusOutcome.Active => $"{receipt.Choice?.Name}: Windows подтвердила EcoQoS. Это не остановка процесса.",
            BackgroundFocusOutcome.NotStarted => "Opti не включил режим: выбор устарел или приложение не прошло повторную проверку.",
            BackgroundFocusOutcome.ApplyUnconfirmed => "Windows не подтвердила включение EcoQoS. Результат неизвестен.",
            BackgroundFocusOutcome.Restored => "Возврат системного режима подтверждён.",
            BackgroundFocusOutcome.OriginalObserved => "Системный режим уже наблюдается. Opti не подтверждает, кто его вернул.",
            BackgroundFocusOutcome.ExternalPolicyLeftAlone => "Обнаружена другая настройка, Opti её не менял.",
            BackgroundFocusOutcome.Exited => "Выбранный экземпляр завершился.",
            BackgroundFocusOutcome.RestoreUnconfirmed => "Возврат системного режима не подтверждён.",
            _ => "Нет активного режима эффективности.",
        };
    }
}
