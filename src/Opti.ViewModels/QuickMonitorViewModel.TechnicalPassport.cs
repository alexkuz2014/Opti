using Opti.Analysis;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    // One run may transfer from its original owner to its existing registered review owner.
    // Reuse the exact one-transfer/lost-on-drift rule, separately for ordinary and Brain runs.
    private OwnProcessOwnerBinding? _passportRunOwner;
    private TuneSession? _passportOldReviewOwner;
    private PassportAcceptance? _pendingPassport, _acceptedPassport;
    private PassportOpenScope? _passportOpen;

    private sealed record PassportAcceptance(MonitoringResult Observation, TuneSession Owner,
        IMonitoringService Source, AnalysisResult Analysis, TechnicalPassportInventory? Inventory)
    {
        internal bool Matches(MonitoringResult? observation, TuneSession? owner, IMonitoringService? source) =>
            ReferenceEquals(Observation, observation) && ReferenceEquals(Owner, owner) &&
            ReferenceEquals(Source, source) && ReferenceEquals(Owner.Profile, Analysis.Profile) &&
            ReferenceEquals(Owner.Findings, Analysis.Findings);
    }

    // The local save is already an explicitly requested historical snapshot. Do not request
    // browser-open after an observed owner/source/result change (even if restored), or shutdown.
    private sealed class PassportOpenScope(MonitoringResult observation, TuneSession? owner,
        IMonitoringService? source, PassportAcceptance? accepted)
    {
        internal bool Lost { get; private set; }
        internal bool Check(MonitoringResult? currentObservation, TuneSession? currentOwner,
            IMonitoringService? currentSource, PassportAcceptance? currentAccepted, bool shutdown)
        {
            if (shutdown || !ReferenceEquals(observation, currentObservation) ||
                !ReferenceEquals(owner, currentOwner) || !ReferenceEquals(source, currentSource) ||
                !ReferenceEquals(accepted, currentAccepted))
                Lost = true;
            return !Lost;
        }
    }

    private bool PassportRunCurrent() => _passportRunOwner?.Check(main.Session,
        ReferenceEquals(_planSession, _passportOldReviewOwner) ? null : _planSession, _active,
        main.Services.SystemMonitoring, _shutdown) == true;

    private void BeginPassportRun(TuneSession? owner, CancellationTokenSource active, IMonitoringService source)
    {
        _pendingPassport = _acceptedPassport = null;
        // A prior run's remembered plan is not a newly registered owner of this run.
        _passportOldReviewOwner = _planSession;
        _passportRunOwner = new(owner, active, source);
        RefreshPassportOwnership();
    }

    private void RefreshPassportOwnership()
    {
        if (_passportRunOwner is not null && !PassportRunCurrent()) _pendingPassport = null;
        if (_pendingPassport is { } pending && !pending.Matches(_lastMonitoring, main.Session, main.Services.SystemMonitoring))
            _pendingPassport = null;
        if (_acceptedPassport is { } accepted && !accepted.Matches(_lastMonitoring, main.Session, main.Services.SystemMonitoring))
            _acceptedPassport = null;
        _passportOpen?.Check(_lastMonitoring, main.Session, main.Services.SystemMonitoring, _acceptedPassport, _shutdown);
    }

    private void CapturePassportAnalysis(MonitoringResult observation, TuneSession owner, AnalysisResult analysis,
        IMonitoringService source)
    {
        if (!PassportRunCurrent() || !ReferenceEquals(_lastMonitoring, observation) ||
            !ReferenceEquals(main.Session, owner) || !ReferenceEquals(_planSession, owner) ||
            !ReferenceEquals(main.Services.SystemMonitoring, source) ||
            !ReferenceEquals(owner.Profile, analysis.Profile) || !ReferenceEquals(owner.Findings, analysis.Findings))
            return;
        // Project only from the just accepted, locally acquired analysis. Never inspect a profile
        // belonging to a later/current session at HTML export. Missing/unqualified inventory is unknown.
        TechnicalPassportInventory? inventory = null;
        try { inventory = TechnicalPassportInventory.Capture(analysis); }
        catch (Exception) { /* optional projection cannot invalidate the independent passive result */ }
        if (PassportRunCurrent() && ReferenceEquals(main.Session, owner) && ReferenceEquals(_planSession, owner) &&
            ReferenceEquals(main.Services.SystemMonitoring, source) && ReferenceEquals(_lastMonitoring, observation) &&
            ReferenceEquals(owner.Profile, analysis.Profile) && ReferenceEquals(owner.Findings, analysis.Findings))
            _pendingPassport = new(observation, owner, source, analysis, inventory);
    }

    private void AcceptPassportResult(MonitoringResult observation, AnalysisResult? analysis, bool stopped)
    {
        RefreshPassportOwnership();
        _acceptedPassport = !stopped && PassportRunCurrent() && _pendingPassport is { } captured &&
            ReferenceEquals(observation, captured.Observation) && ReferenceEquals(analysis, captured.Analysis)
            ? captured : null;
        _pendingPassport = null;
    }

    private void EndPassportRun()
    {
        _passportRunOwner = null;
        _passportOldReviewOwner = null;
        _pendingPassport = null;
        if (_shutdown || !HasResult) _acceptedPassport = null;
        RefreshPassportOwnership();
    }

    private void ShutdownPassport()
    {
        _pendingPassport = _acceptedPassport = null;
        _passportRunOwner = null;
        _passportOldReviewOwner = null;
        RefreshPassportOwnership();
    }
}
