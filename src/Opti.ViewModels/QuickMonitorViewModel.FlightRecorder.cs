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
            _flightRecorder.Resume(_flightOwner!);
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

    private void PauseFlightRecorder()
    {
        if (_flightRecorder is { } recorder && _flightOwner is { } owner) recorder.Pause(owner);
        FlightRecorderSummaryText = null;
        RefreshFlightRecorderContext();
    }

    private void CloseFlightRecorder()
    {
        if (_flightRecorder is { } recorder && _flightOwner is { } owner) recorder.Close(owner);
        _flightRecorder = null; _flightOwner = null; _flightClock = null; _flightSource = null; _flightSession = null;
        FlightRecorderSummaryText = null;
        OnPropertyChanged(nameof(HasFlightRecorderHistory));
        OpenFlightRecorderSummaryCommand.NotifyCanExecuteChanged();
    }

    private void RefreshFlightRecorderContext()
    {
        if (_flightRecorder is not null && !FlightContextMatches()) { CloseFlightRecorder(); return; }
        if (!HasFlightRecorderHistory) FlightRecorderSummaryText = null;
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
