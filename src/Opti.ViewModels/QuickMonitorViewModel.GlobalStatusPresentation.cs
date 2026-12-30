namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    // Presentation only. The accepted passport owns the exact observation, session,
    // source, profile and findings; without that witness retain the global status.
    // The compact Home result uses BrainObservationText only when practical cards
    // exist; otherwise it renders ResultText. Match the actual visible text, not a
    // substring, successful review plan, or permission to apply a fix.
    public bool HideDuplicateCompletedStatusOnHome
    {
        get
        {
            if (_shutdown || !ReferenceEquals(main.CurrentPage, main.Home) || !HasResult || IsRunning || IsStopping ||
                IsAdaptiveRechecking || IsTrialActive || ShowGlobalTrialStatus ||
                _brainObservation is not { CompletedWindows: > 0 } || _lastMonitoring is not { Cancelled: false } ||
                _acceptedPassport is not { } accepted ||
                !accepted.Matches(_lastMonitoring, main.Session, main.Services.SystemMonitoring) ||
                string.IsNullOrWhiteSpace(StatusText)) return false;
            string? visible = BrainObservationText is not null && BrainResolutionCards.Count > 0
                ? BrainObservationText : ResultText;
            return string.Equals(StatusText, visible, StringComparison.Ordinal);
        }
    }

    internal void RefreshGlobalMonitorPresentation() => OnPropertyChanged(nameof(HideDuplicateCompletedStatusOnHome));

    internal void OnGlobalMonitorStateChanged(string? propertyName)
    {
        // Observe only actual source property notifications. This never runs a
        // collector or changes the accepted receipt, status, command, or page.
        if (propertyName is nameof(StatusText) or nameof(ResultText) or nameof(HasResult) or
            nameof(BrainObservationText) or nameof(BrainResolutionCards) or nameof(IsRunning) or nameof(IsStopping) or
            nameof(IsAdaptiveRechecking) or nameof(IsTrialActive) or nameof(ShowGlobalTrialStatus) or nameof(HasReviewPlan))
            RefreshGlobalMonitorPresentation();
    }
}
