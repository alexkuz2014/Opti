namespace Opti.Workflow.Monitoring;

public enum SteamCooperativePauseObservation
{
    Unknown, ManualPauseOfSameUnfinishedDownload, AutomaticPauseOrGameLaunch, DownloadCompletedOrPatchPhaseChanged,
}
public enum SteamLatencyDirection { Read, Write }
public enum SteamCooperativeOutcome { Unconfirmed, NoClearChange, FewerElevatedReadPolls, MoreElevatedReadPolls, FewerElevatedWritePolls, MoreElevatedWritePolls }
public sealed record SteamCooperativeGuide(string Title, string Instructions, Uri OfficialSupport);
public sealed record SteamCooperativeComparison(SteamCooperativeOutcome Outcome,
    int? BeforeMeasured = null, int? BeforeElevated = null, int? AfterMeasured = null, int? AfterElevated = null,
    SteamLatencyDirection? Direction = null)
{
    public bool CanAttributeSteamCause => false;
    public bool CanAttributePauseEffect => false;
    public bool CanClaimSharedPhysicalDiskContention => false;
    public bool CanClaimFpsBenefit => false;
    public bool CanClaimProtectedQualityMeasured => false;
}

/// <summary>Detached owner-bound cooperative Steam review over existing exact ordinary
/// passive Windows worker results. No process access, Steam inspection or setting changes.
/// The user confirms an active download, manual pause of the same unfinished download, comparable workload and protected apps.
/// One terminal comparison; the caller retires this object on owner/source/session changes.</summary>
public sealed class SteamCooperativeReview
{
    private enum Stage { Idle, Approved, Paused, Retired }
    private readonly record struct ClockPoint(long Timestamp, DateTimeOffset Utc);
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(2), MaxTrial = TimeSpan.FromMinutes(15);
    private readonly object _gate = new(), _owner;
    private readonly IMonitoringService _source;
    private readonly TimeProvider _clock;
    private readonly long _frequency;
    private readonly PassiveLatencySteamReview _review;
    private Stage _stage;
    private ClockPoint? _lastClock;
    private ClockPoint _approved, _paused;
    private PassiveLatencySteamReview.OfferToken? _offer;

    public SteamCooperativeReview(IMonitoringService source, TimeProvider clock, object owner)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        try { _frequency = clock.TimestampFrequency; } catch { _frequency = 0; }
        _review = new(clock, owner);
    }

    private bool Aligned(ClockPoint from, ClockPoint to, TimeSpan maximum)
    {
        if (_frequency <= 0 || from.Timestamp < 0 || to.Timestamp < from.Timestamp || from.Utc == default ||
            to.Utc == default || from.Utc.Offset != TimeSpan.Zero || to.Utc.Offset != TimeSpan.Zero || to.Utc < from.Utc)
            return false;
        decimal ticks = ((decimal)to.Timestamp - from.Timestamp) * TimeSpan.TicksPerSecond / _frequency;
        var wall = to.Utc-from.Utc;
        return ticks <= maximum.Ticks && wall <= maximum && Math.Abs(ticks-wall.Ticks) <= TimeSpan.FromSeconds(2).Ticks;
    }

    private bool TryClock(out ClockPoint point)
    {
        point = default;
        try
        {
            if (_frequency <= 0 || _clock.TimestampFrequency != _frequency) return false;
            var sample = new ClockPoint(_clock.GetTimestamp(), _clock.GetUtcNow());
            if (_clock.TimestampFrequency != _frequency || sample.Timestamp < 0 || sample.Utc == default ||
                sample.Utc.Offset != TimeSpan.Zero || _lastClock is { } last && !Aligned(last,sample,MaxTrial)) return false;
            _lastClock = point = sample;
            return true;
        }
        catch (Exception) { return false; }
    }

    private MonitoringReadDomain? ExactDomain(MonitoringResult result) =>
        result is not null && _source is WindowsMonitoringService windows ? windows.OrdinaryReadDomainFor(result, _clock) : null;
    private bool Current(object owner, Stage stage) => ReferenceEquals(owner,_owner) && _stage == stage;
    private void RetireCore() { _stage = Stage.Retired; _offer = null; }

    /// <summary>Read-only pressure preview. A possible offer is not an observation that Steam is downloading.</summary>
    public bool CanOffer(object owner, MonitoringResult result) => PreviewDirection(owner,result) is not null;

    public SteamLatencyDirection? PreviewDirection(object owner, MonitoringResult result)
    {
        lock (_gate)
        {
            if (!Current(owner,Stage.Idle) || ExactDomain(result) is not { } domain) return null;
            if (!TryClock(out _)) { RetireCore(); return null; }
            return _review.PreviewPressure(owner,result,domain);
        }
    }

    /// <summary>Explicit human confirmation of active Steam download during the same workload and approval to see the guide.</summary>
    public SteamCooperativeGuide? ConfirmDownloadingAndApprove(object owner, MonitoringResult result)
    {
        lock (_gate)
        {
            if (!Current(owner,Stage.Idle) || ExactDomain(result) is not { } domain) return null;
            if (!TryClock(out _)) { RetireCore(); return null; }
            // One attempted confirmation for this exact owner. Even stale evidence cannot be retried under it.
            var offer = _review.Offer(owner,result,domain,PassiveLatencySteamState.DownloadingDuringGame,true);
            if (offer is null) { RetireCore(); return null; }
            var guide = _review.Approve(owner,offer,true,PassiveLatencySteamState.DownloadingDuringGame);
            if (guide is null || !TryClock(out _approved)) { RetireCore(); return null; }
            _offer = offer; _stage = Stage.Approved;
            return new(guide.Title,guide.Instructions,guide.OfficialSupport);
        }
    }

    /// <summary>Explicit human observation of a manual pause of the same unfinished download.
    /// Automatic pause, completion, install/copy/phase changes, unknown state and a changed
    /// workload or required-app use retire the trial. No Steam state is measured by Opti.</summary>
    public bool ConfirmPaused(object owner, SteamCooperativePauseObservation observation, bool userConfirmedSameWorkloadAndProtectedApps)
    {
        lock (_gate)
        {
            if (!Current(owner,Stage.Approved)) return false;
            if (observation != SteamCooperativePauseObservation.ManualPauseOfSameUnfinishedDownload ||
                !userConfirmedSameWorkloadAndProtectedApps) { RetireCore(); return false; }
            if (!TryClock(out var now) || !Aligned(_approved,now,Fresh)) { RetireCore(); return false; }
            _paused = now; _stage = Stage.Paused; return true;
        }
    }

    private static bool CompleteWindow(MonitoringResult result, MonitoringReadDomain domain, out MonitoringTimingLedger? ledger)
    {
        ledger = MonitoringTimingLedger.ForExactResult(result);
        return ledger is not null && ledger.MatchesClockOwner(domain) && result.Duration == MonitoringDuration.Minutes5 &&
            !result.Cancelled && result.ExpectedSamples == 60 && result.AttemptedSamples == 60 && result.SkippedSamples == 0 &&
            ledger.Slots.Count == 60 && ledger.Slots.All(slot => slot.State == MonitoringSlotState.Completed && slot.ActualRead is not null);
    }

    /// <summary>Only the next complete, fresh, same-source window begun strictly after the actual
    /// human pause confirmation may be compared; partial/preconfirmation results do not consume it.</summary>
    public SteamCooperativeComparison? ObserveNext(object owner, MonitoringResult result)
    {
        lock (_gate)
        {
            if (!Current(owner,Stage.Paused) || _offer is not { } offer || ExactDomain(result) is not { } domain) return null;
            if (!TryClock(out var now) || !Aligned(_approved,now,MaxTrial) || !Aligned(_paused,now,MaxTrial))
            { RetireCore(); return new(SteamCooperativeOutcome.Unconfirmed); }
            if (!CompleteWindow(result,domain,out var ledger) ||
                ledger is null || ledger.Frequency != _frequency) return null;
            var start = new ClockPoint(ledger.StartTick,result.StartedUtc);
            var end = new ClockPoint(ledger.EndTick,result.EndedUtc);
            if (start.Timestamp <= _paused.Timestamp || start.Utc <= _paused.Utc ||
                !Aligned(_paused,start,MaxTrial) || !Aligned(start,end,TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(5))) ||
                !Aligned(end,now,Fresh)) return null;
            // Consume only once, immediately before the existing low-level terminal Verify.
            RetireCore();
            var compared = _review.Verify(owner,offer,result,domain,PassiveLatencySteamState.ManualPauseOfSameUnfinishedDownload,true,true);
            if (!TryClock(out var terminal) || !Aligned(_approved,terminal,MaxTrial) || !Aligned(end,terminal,Fresh))
                return new(SteamCooperativeOutcome.Unconfirmed);
            var outcome = compared.Outcome switch
            {
                PassiveLatencySteamOutcome.FewerElevatedReadPolls => SteamCooperativeOutcome.FewerElevatedReadPolls,
                PassiveLatencySteamOutcome.MoreElevatedReadPolls => SteamCooperativeOutcome.MoreElevatedReadPolls,
                PassiveLatencySteamOutcome.FewerElevatedWritePolls => SteamCooperativeOutcome.FewerElevatedWritePolls,
                PassiveLatencySteamOutcome.MoreElevatedWritePolls => SteamCooperativeOutcome.MoreElevatedWritePolls,
                PassiveLatencySteamOutcome.NoClearChange => SteamCooperativeOutcome.NoClearChange,
                _ => SteamCooperativeOutcome.Unconfirmed,
            };
            return outcome == SteamCooperativeOutcome.Unconfirmed ? new(outcome) :
                new(outcome,compared.BeforeMeasured,compared.BeforeElevated,compared.AfterMeasured,compared.AfterElevated,compared.Direction);
        }
    }

    public void Retire() { lock (_gate) RetireCore(); }
}
