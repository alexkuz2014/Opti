using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    // Presentation only. The accepted passport owns the exact observation, session,
    // source, profile and findings; without that witness retain the global status.
    private bool HasAcceptedCurrentObservation => !_shutdown &&
        _brainObservation is { CompletedWindows: > 0 } && _lastMonitoring is { Cancelled: false } &&
        _acceptedPassport is { } accepted && accepted.Matches(_lastMonitoring, main.Session, main.Services.SystemMonitoring);

    // Only the exact qualified outcome gets a short factual label. A different
    // reason or historical/unowned result keeps its original wording. ResultText
    // retains the actual original observation in the expanded MonitorDetails.
    public string? HomeObservationSummary => HasAcceptedCurrentObservation && !IsRunning && !IsStopping &&
        !IsAdaptiveRechecking && !IsTrialActive && !ShowGlobalTrialStatus && _brainObservation?.Reason == BrainObservationReason.QualifiedSystemEvidence
        ? "Проверка завершена." : BrainObservationText;

    // Last observed guidance only: the existing order and content remain authoritative.
    // The full bounded cards (including warnings and tradeoffs) stay in the details.
    public IReadOnlyList<PracticalResolutionCard> HomeBriefCards => BrainResolutionCards.Take(3).ToArray();

    // The compact Home result renders HomeObservationSummary only when practical
    // cards exist; otherwise it renders ResultText. Authorize hiding a duplicate
    // only by the EXACT original text/accepted receipt (not a translated string,
    // substring, successful review plan, or permission to apply a fix).
    public bool HideDuplicateCompletedStatusOnHome
    {
        get
        {
            if (_shutdown || !ReferenceEquals(main.CurrentPage, main.Home) || !HasResult || IsRunning || IsStopping ||
                IsAdaptiveRechecking || IsTrialActive || ShowGlobalTrialStatus ||
                !HasAcceptedCurrentObservation ||
                string.IsNullOrWhiteSpace(StatusText)) return false;
            string? matchingOriginal = HomeObservationSummary is not null && BrainResolutionCards.Count > 0
                ? BrainObservationText : ResultText;
            return string.Equals(StatusText, matchingOriginal, StringComparison.Ordinal);
        }
    }

    internal void RefreshGlobalMonitorPresentation()
    {
        OnPropertyChanged(nameof(HomeObservationSummary));
        OnPropertyChanged(nameof(HideDuplicateCompletedStatusOnHome));
    }

    internal void OnGlobalMonitorStateChanged(string? propertyName)
    {
        // Observe only actual source property notifications. This never runs a
        // collector or changes the accepted receipt, status, command, or page.
        if (propertyName == nameof(BrainResolutionCards)) OnPropertyChanged(nameof(HomeBriefCards));
        if (propertyName is nameof(StatusText) or nameof(ResultText) or nameof(HasResult) or
            nameof(BrainObservationText) or nameof(BrainResolutionCards) or nameof(IsRunning) or nameof(IsStopping) or
            nameof(IsAdaptiveRechecking) or nameof(IsTrialActive) or nameof(ShowGlobalTrialStatus) or nameof(HasReviewPlan))
            RefreshGlobalMonitorPresentation();
    }
}
