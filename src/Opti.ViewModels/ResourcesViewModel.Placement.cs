using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Native;
using Opti.Workflow.Resources;

namespace Opti.ViewModels;

public sealed partial class ResourcesViewModel
{
    private CpuSetDistribution? _placement;
    private CpuSetReview? _placementReview;
    private BackgroundFocusProcess? _reviewedPlacementTarget;

    public sealed record PlacementTarget(BackgroundFocusProcess Identity)
    {
        public string Display => $"{(Identity.App == BackgroundFocusApp.Paint ? "Paint" : "Фотографии Windows")} (PID {Identity.ProcessId})";
    }

    [ObservableProperty] private IReadOnlyList<PlacementTarget> _placementTargets = [];
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ReviewCpuPlacementCommand))]
    private PlacementTarget? _selectedPlacementTarget;

    [ObservableProperty] private IReadOnlyList<CpuSetChoice> _placementChoices = [];
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ApplyCpuPlacementCommand))]
    private CpuSetChoice? _selectedPlacementChoice;

    [ObservableProperty] private string _placementObservation = "Назначение CPU Sets ещё не проверялось.";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ListPlacementTargetsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReviewCpuPlacementCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyCpuPlacementCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreCpuPlacementCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReviewFocusCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartFocusCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReviewTrimCommand))]
    [NotifyCanExecuteChangedFor(nameof(TrimWorkingSetCommand))]
    private bool _canRestorePlacement;

    private bool MayListPlacement() => !_focusClosed && !CanRestorePlacement && !CanStopFocus;
    private bool MayReviewPlacement() => MayListPlacement() && SelectedPlacementTarget is { } target
        && PlacementTargets.Any(t => ReferenceEquals(t, target));
    private bool MayApplyPlacement() => MayReviewPlacement() && _placementReview is not null
        && _reviewedPlacementTarget == SelectedPlacementTarget?.Identity
        && SelectedPlacementChoice is { } choice && PlacementChoices.Any(c => ReferenceEquals(c, choice));
    private bool MayRestorePlacement() => !_focusClosed && CanRestorePlacement;

    partial void OnSelectedPlacementTargetChanged(PlacementTarget? value)
    {
        if (!CanRestorePlacement) ClearPlacementPlan();
    }

    private void ClearPlacementPlan()
    {
        _placementReview = null;
        _reviewedPlacementTarget = null;
        SelectedPlacementChoice = null;
        PlacementChoices = [];
        if (!CanRestorePlacement)
        {
            _placement?.EndSession();
            _placement = null;
        }
    }

    private void ClearPlacementReview()
    {
        ClearPlacementPlan();
        SelectedPlacementTarget = null;
        PlacementTargets = [];
    }

    [RelayCommand(CanExecute = nameof(MayListPlacement))]
    private void ListPlacementTargets()
    {
        if (!MayListPlacement() || !ReferenceEquals(Main.CurrentPage, this)) return;
        ClearPlacementReview();
        var rows = Main.Services.Processes?.ListCpuSetCandidates();
        PlacementTargets = rows?.GroupBy(row => row.ProcessId).Where(g => g.Count() == 1)
            .Select(g => new PlacementTarget(g.Single())).ToArray() ?? [];
        PlacementObservation = PlacementTargets.Count > 0
            ? "Выберите один фоновый экземпляр, затем проверьте доступные классы."
            : "Подходящих фоновых экземпляров не найдено или проверка недоступна.";
    }

    [RelayCommand(CanExecute = nameof(MayReviewPlacement))]
    private void ReviewCpuPlacement()
    {
        if (!MayReviewPlacement() || !ReferenceEquals(Main.CurrentPage, this) || SelectedPlacementTarget is not { } target) return;
        ClearPlacementPlan();
        _placement = Main.Services.Processes?.CreateCpuSetPlacement(target.Identity);
        var review = _placement?.Review();
        _placementReview = review?.Status == CpuSetStatus.Ready ? review : null;
        _reviewedPlacementTarget = _placementReview is null ? null : target.Identity;
        PlacementChoices = _placementReview?.Choices.ToArray() ?? [];
        PlacementObservation = review?.Status switch
        {
            CpuSetStatus.Ready => "Доступны классы Windows, а не названия P- или E-ядер. Выбор сам ничего не меняет.",
            CpuSetStatus.UnsupportedTopology or CpuSetStatus.NoSafeChoice => "Не найдено подходящих разных классов в одной группе CPU.",
            CpuSetStatus.ExistingPolicy => "У приложения уже есть своя настройка размещения. Opti её не меняет.",
            _ => "Windows не подтвердила, что выбранному экземпляру можно задать CPU Sets.",
        };
    }

    [RelayCommand(CanExecute = nameof(MayApplyPlacement))]
    private async Task ApplyCpuPlacementAsync()
    {
        if (!MayApplyPlacement() || !ReferenceEquals(Main.CurrentPage, this) || _placement is not { } placement
            || _placementReview is not { } review || SelectedPlacementTarget is not { } target
            || SelectedPlacementChoice is not { } choice) return;

        bool confirmed = await Main.Services.ConfirmAsync("Временно настроить CPU Sets?",
            $"{target.Display}: класс {choice.EfficiencyClass}, логических процессоров: {choice.LogicalProcessors}. " +
            "Это настройка по умолчанию для потоков процесса, а не жёсткое закрепление ядер. Opti проверит возврат " +
            "через 10 минут, при выходе приложения на передний план или при обычном закрытии Opti. " +
            "При аварийном завершении Opti возврат не гарантирован.");
        if (!confirmed || !MayApplyPlacement() || !ReferenceEquals(Main.CurrentPage, this)
            || !ReferenceEquals(_placement, placement) || !ReferenceEquals(_placementReview, review)
            || !ReferenceEquals(SelectedPlacementTarget, target) || !ReferenceEquals(SelectedPlacementChoice, choice))
        {
            ClearPlacementPlan();
            return;
        }
        PublishPlacement(placement.Apply(review, choice.EfficiencyClass));
        ClearPlacementReview();
    }

    [RelayCommand(CanExecute = nameof(MayRestorePlacement))]
    private void RestoreCpuPlacement()
    {
        if (MayRestorePlacement() && ReferenceEquals(Main.CurrentPage, this) && _placement is { } placement)
            PublishPlacement(placement.Restore());
    }

    private void PollPlacement()
    {
        if (MayRestorePlacement() && _placement is { } placement) PublishPlacement(placement.Tick());
    }

    private void ClosePlacement()
    {
        if (_placement is { } placement) PublishPlacement(placement.EndSession());
        _placement = null;
        ClearPlacementReview();
    }

    private void PublishPlacement(CpuSetReceipt receipt)
    {
        CanRestorePlacement = receipt.HasLease;
        if (receipt.Status == CpuSetStatus.Active) return;
        PlacementObservation = receipt.Status switch
        {
            CpuSetStatus.Applied => "Windows подтвердила настройку CPU Sets. Прирост производительности не измерялся.",
            CpuSetStatus.Restored => "Возврат предыдущих CPU Sets подтверждён.",
            CpuSetStatus.AlreadyOriginal => "Предыдущая настройка уже наблюдается.",
            CpuSetStatus.Unverified => "Состояние CPU Sets не подтверждено. Если экземпляр ещё запущен, можно запросить возврат.",
            CpuSetStatus.OtherSelectionKept => "Наблюдается другая настройка. Opti её не менял.",
            CpuSetStatus.ProcessExited => "Выбранный экземпляр завершился.",
            CpuSetStatus.Unchanged => "После запроса изменений CPU Sets не наблюдалось.",
            _ => "CPU Sets не изменены: проверьте доступность и выбранный экземпляр заново.",
        };
    }
}
