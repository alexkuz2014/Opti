using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    // UI-dispatcher owned. Only the existing passive loop may submit an accepted window.
    // No held game acquisition; every production startup entry is system-wide.
    private PassiveFlightRecorder? _flightRecorder;
    private object? _flightOwner;
    private TuneSession? _flightSession;
    private TimeProvider? _flightClock;
    private IMonitoringService? _flightSource;
    // Home may consume a retained system summary once per exact recorder lifecycle.
    // The acknowledgement contains no samples; later windows do not revive the initial route.
    private HomeFlightReviewReceipt? _pendingHomeFlightReview;
    private object? _acknowledgedHomeFlightReview;
    private sealed record HomeFlightReviewReceipt(PassiveFlightRecorder Recorder, object Owner,
        TuneSession? Session, TimeProvider Clock, IMonitoringService Source, FlightRecorderSummary History);

    // Used only as the immutable Home card's route identity. This is not a Brain
    // analysis receipt and cannot be used to authorize settings or process actions.
    internal object? AcknowledgedHomeFlightReviewToken() =>
        FlightContextMatches() ? _acknowledgedHomeFlightReview : null;

    internal object? PendingHomeFlightReviewToken()
    {
        // A mismatch that has been observed must retire the old recorder, not
        // merely hide its token until an owner/clock/source reference returns.
        if (!FlightContextMatches())
        {
            if (_flightRecorder is not null) CloseFlightRecorder();
            return null;
        }
        if (_acknowledgedHomeFlightReview is not null ||
            CurrentFlightRecorderHistory() is not { Windows.Count: > 0 } history ||
            history.Windows[^1].Coverage == FlightRecorderCoverage.Unknown)
        {
            _pendingHomeFlightReview = null;
            return null;
        }
        if (_pendingHomeFlightReview is { } cached &&
            ReferenceEquals(cached.Recorder, _flightRecorder) && ReferenceEquals(cached.Owner, _flightOwner) &&
            ReferenceEquals(cached.Session, _flightSession) && ReferenceEquals(cached.Clock, _flightClock) &&
            ReferenceEquals(cached.Source, _flightSource) && ReferenceEquals(cached.History, history))
            return cached;
        return _pendingHomeFlightReview = new(_flightRecorder!, _flightOwner!, _flightSession,
            _flightClock!, _flightSource!, history);
    }

    internal bool TryOpenHomeFlightReview(object? token)
    {
        // Re-evaluate the exact displayed history and context at click time.
        // Never start another monitoring provider or manufacture a Brain result.
        if (token is not HomeFlightReviewReceipt receipt || !ReferenceEquals(main.CurrentPage, main.Home) ||
            !main.CanBeginMonitoring() || !CanStart || !ReferenceEquals(PendingHomeFlightReviewToken(), receipt))
            return false;
        string? text = FlightRecorderSummaryPresentation.Format(receipt.History, receipt.Clock.GetUtcNow(),
            RecentFlightRecorderContextForBrain());
        if (text is null || !ReferenceEquals(PendingHomeFlightReviewToken(), receipt)) return false;
        _acknowledgedHomeFlightReview = new object();
        _pendingHomeFlightReview = null;
        FlightRecorderSummaryText = text; // open, never toggle off a previously opened summary
        RefreshFlightRecorderContext();
        return true;
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(FlightRecorderSummaryButtonText))] private string? _flightRecorderSummaryText;
    public string FlightRecorderSummaryButtonText => FlightRecorderSummaryText is null ? "Сводка без проверки" : "Скрыть сводку";

    private bool FlightContextMatches() => !_shutdown && _flightRecorder is not null && _flightOwner is not null &&
        ReferenceEquals(main.Session, _flightSession) && ReferenceEquals(main.Services.MonitoringClock, _flightClock) &&
        ReferenceEquals(main.Services.SystemMonitoring, _flightSource);

    private void EnsureFlightRecorder(IMonitoringService service)
    {
        if (_shutdown || !StartupObservationEnabled || !ReferenceEquals(main.Services.SystemMonitoring, service)) return;
        if (!FlightContextMatches())
        {
            CloseFlightRecorder();
            _flightClock = main.Services.MonitoringClock;
            _flightSource = service;
            _flightSession = main.Session;
            _flightOwner = new object();
            _flightRecorder = new PassiveFlightRecorder(_flightClock);
            _flightRecorder.Start(_flightOwner);
        }
        else if (_flightRecorder!.State == PassiveFlightRecorderState.Paused)
        {
            _pendingHomeFlightReview = null;
            _flightRecorder.Resume(_flightOwner!);
            RefreshFlightRecorderContext();
        }
    }

    private PassiveFlightRecorder.Ticket? BeginFlightRecorderWindow(IMonitoringService service)
    {
        EnsureFlightRecorder(service);
        return FlightContextMatches() && StartupObservationEnabled
            ? _flightRecorder!.BeginWindow(_flightOwner!) : null;
    }

    private void AcceptFlightRecorderWindow(PassiveFlightRecorder.Ticket? ticket, MonitoringResult result)
    {
        if (ticket is null) return;
        if (FlightContextMatches() && StartupObservationEnabled && _flightRecorder!.AcceptWindow(_flightOwner!, ticket, result))
        {
            // An already opened summary keeps its timestamp/meaning until the next explicit read.
            RefreshFlightRecorderContext();
        }
    }

    // Both temporary operation holds and cancelled windows discard only the in-flight ticket.
    // Completed history remains accessible without another provider call.
    private void AbandonFlightRecorderWindow(PassiveFlightRecorder.Ticket? ticket)
    {
        if (ticket is not null && _flightRecorder is { } recorder && _flightOwner is { } owner)
            recorder.AbandonWindow(owner, ticket);
    }

    private void BreakFlightRecorderRecurrence()
    {
        if (_flightRecorder is { } recorder && _flightOwner is { } owner) recorder.BreakRecurrence(owner);
    }

    // Consumers must not reuse historical context after an owner/source/clock change.
    public PassivePressureRecurrence? RecentFlightRecorderRecurrenceForBrain() => FlightContextMatches()
        ? _flightRecorder!.RecentRecurrence(_flightOwner!) : null;

    private void PauseFlightRecorder()
    {
        _pendingHomeFlightReview = null;
        if (_flightRecorder is { } recorder && _flightOwner is { } owner) recorder.Pause(owner);
        FlightRecorderSummaryText = null;
        RefreshFlightRecorderContext();
    }

    private void CloseFlightRecorder()
    {
        if (_flightRecorder is { } recorder && _flightOwner is { } owner) recorder.Close(owner);
        _flightRecorder = null; _flightOwner = null; _flightClock = null; _flightSource = null; _flightSession = null;
        _pendingHomeFlightReview = null; _acknowledgedHomeFlightReview = null;
        StartupObservationSummary = null;
        FlightRecorderSummaryText = null;
        OnPropertyChanged(nameof(HasFlightRecorderHistory));
        OpenFlightRecorderSummaryCommand.NotifyCanExecuteChanged();
    }

    private void RefreshFlightRecorderContext()
    {
        if (_flightRecorder is not null && !FlightContextMatches()) { CloseFlightRecorder(); return; }
        if (!HasFlightRecorderHistory)
        {
            _pendingHomeFlightReview = null;
            FlightRecorderSummaryText = null;
        }
        OnPropertyChanged(nameof(HasFlightRecorderHistory));
        OpenFlightRecorderSummaryCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Historical-only evidence. Never used to authorize configuration review, process
    /// action, or fabricate an explicit Brain run. Reading does not call any monitoring provider.</summary>
    public FlightRecorderWindowSummary? RecentFlightRecorderContextForBrain() => FlightContextMatches()
        ? _flightRecorder!.LatestForBrain(_flightOwner!) : null;

    private FlightRecorderSummary? CurrentFlightRecorderHistory() => FlightContextMatches()
        ? _flightRecorder!.Snapshot(_flightOwner!) : null;

    public bool HasFlightRecorderHistory => CurrentFlightRecorderHistory() is { Windows.Count: > 0 };
    private bool CanOpenFlightRecorderSummary() => HasFlightRecorderHistory;

    [RelayCommand(CanExecute = nameof(CanOpenFlightRecorderSummary))]
    private void OpenFlightRecorderSummary()
    {
        if (FlightRecorderSummaryText is not null)
        {
            FlightRecorderSummaryText = null;
            return;
        }
        if (CurrentFlightRecorderHistory() is not { Windows.Count: > 0 } history || _flightClock is not { } clock)
        {
            FlightRecorderSummaryText = null;
            RefreshFlightRecorderContext();
            return;
        }
        FlightRecorderSummaryText = FlightRecorderSummaryPresentation.Format(history, clock.GetUtcNow(), RecentFlightRecorderContextForBrain());
    }
}
