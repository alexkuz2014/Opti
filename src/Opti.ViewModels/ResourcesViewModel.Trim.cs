using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Workflow.Game;

namespace Opti.ViewModels;

public sealed partial class ResourcesViewModel
{
    private WorkingSetTrim? _trim;
    [ObservableProperty] private IReadOnlyList<WorkingSetTrimChoice> _trimChoices = [];
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(TrimWorkingSetCommand))]
    private WorkingSetTrimChoice? _selectedTrimChoice;
    [ObservableProperty] private string _trimObservation = "Подходящие экземпляры ещё не проверялись.";

    private bool MayReviewTrim() => !_focusClosed && !CanStopFocus && !CanRestorePlacement;
    private bool MayTrim() => MayReviewTrim() && SelectedTrimChoice is { } choice
        && TrimChoices.Any(item => ReferenceEquals(item, choice));

    private void ClearTrimReview()
    {
        _trim?.ClearReview();
        SelectedTrimChoice = null;
        TrimChoices = [];
    }

    [RelayCommand(CanExecute = nameof(MayReviewTrim))]
    private void ReviewTrim()
    {
        if (!MayReviewTrim() || !ReferenceEquals(Main.CurrentPage, this)) return;
        ClearTrimReview();
        _trim ??= Main.Services.Processes?.CreateWorkingSetTrim();
        var result = _trim?.Review();
        TrimChoices = result?.Choices ?? [];
        TrimObservation = result?.Outcome switch
        {
            WorkingSetReviewOutcome.Ready => "Выберите один фоновый экземпляр. Выбор не уменьшает рабочий набор.",
            WorkingSetReviewOutcome.Empty => "Подходящие фоновые экземпляры Paint / Фотографий Windows не найдены.",
            WorkingSetReviewOutcome.Busy => "Сначала завершите другой режим управления ресурсами.",
            _ => "Разовый запрос для рабочих наборов недоступен.",
        };
    }

    [RelayCommand(CanExecute = nameof(MayTrim))]
    private async Task TrimWorkingSetAsync()
    {
        if (!MayTrim() || !ReferenceEquals(Main.CurrentPage, this) || _trim is not { } trim
            || SelectedTrimChoice is not { } choice) return;
        if (trim.Prepare(choice) is not { } preview)
        {
            ClearTrimReview();
            TrimObservation = "Экземпляр не прошёл повторную проверку. Память не менялась.";
            return;
        }

        bool confirmed = await Main.Services.ConfirmAsync("Разово уменьшить рабочий набор?",
            $"{choice.Name} (PID {choice.ProcessId}): в ОЗУ сейчас {DescribeBytes(preview.WorkingSetBytes)}. " +
            "Приложение не закроется. Windows может снова загрузить страницы, из-за чего возврат в приложение иногда замедляется. " +
            "Это не очистка всей ОЗУ и не гарантия прироста FPS.");
        if (!ReferenceEquals(Main.CurrentPage, this) || !MayTrim() || !ReferenceEquals(SelectedTrimChoice, choice))
        {
            ClearTrimReview();
            return;
        }

        var receipt = trim.Execute(preview, confirmed);
        ClearTrimReview();
        TrimObservation = receipt.Outcome switch
        {
            WorkingSetTrimOutcome.DecreaseObserved => $"Рабочий набор приложения сразу после запроса: {DescribeBytes(receipt.BeforeBytes)} → {DescribeBytes(receipt.AfterBytes)}. Это не прирост свободной памяти во всей системе.",
            WorkingSetTrimOutcome.NoDecreaseObserved => $"Уменьшение не наблюдалось: {DescribeBytes(receipt.BeforeBytes)} → {DescribeBytes(receipt.AfterBytes)}.",
            WorkingSetTrimOutcome.ReadBackUnavailable => "Windows приняла запрос, но повторный замер недоступен.",
            WorkingSetTrimOutcome.RequestUnconfirmed => "Windows не подтвердила запрос. Результат неизвестен.",
            WorkingSetTrimOutcome.Declined => "Отменено. Запрос не выполнялся.",
            WorkingSetTrimOutcome.Busy => "Сначала завершите другой режим управления ресурсами.",
            _ => "Экземпляр не прошёл повторную проверку. Запрос не выполнялся.",
        };
    }

    private static string DescribeBytes(long? value) => value is long bytes ? $"{bytes / 1048576d:N1} МиБ" : "неизвестно";
}
