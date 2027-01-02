using Opti.Core.Stutter;
using Opti.Native;
using Opti.Workflow.Adaptive.EcoQos;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Workflow.Adaptive;

/// <summary>One actual owner-scoped trial actor over the durable lease port. The currently available
/// provider is null: this state machine is executable only with independently supplied, internal
/// fixture ports until exact native custody, same-target post-EcoQoS reads, protected quality and host
/// lifecycle are qualified. No global process loop, raw PID control or automatic provider registration.</summary>
internal sealed class ClosedLoopTrialCoordinator
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ApprovalLifetime = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan AdmissionAge = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CleanupReserve = TimeSpan.FromSeconds(8);
    private static readonly ReliabilitySource[] Stability = [ReliabilitySource.Hardware, ReliabilitySource.Disk,
        ReliabilitySource.StorageController, ReliabilitySource.FileSystem];
    private readonly IEcoQosTrialLeasePort _lease;
    private readonly IClosedLoopObservationPort _source;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    // Only the recent accepted observation references, never process or durable IDs. Stale input cannot be replayed.
    private readonly List<MonitoringResult> _consumed = [];
    private ClosedLoopTrialOffer? _offer;
    private ClosedLoopTrialReceipt? _last;
    private ClosedLoopTrialAdmission? _lastAdmission;
    private ActiveRun? _active;
    // A read may ignore cooperative cancellation. Restoration must not wait for it, but a new
    // admission/claim must not overlap it. Retain the exact task (never use its late result).
    private Task? _retiringRead;
    private volatile bool _shutdown;
    private Task<EcoQosLeaseReceipt>? _portShutdownTask;
    private ClosedLoopTrialPhase _phase = ClosedLoopTrialPhase.Unavailable;

    private sealed class ActiveRun
    {
        internal readonly CancellationTokenSource Stop = new();
        internal readonly TaskCompletionSource<ClosedLoopTrialReceipt> Completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal GameReserveRecoveryTrigger? StopReason;
        internal EcoQosLeaseReceipt? LastLease;
        internal EcoQosLeaseHandle? Handle;
        internal long ClaimTick;
        internal DateTimeOffset ClaimUtc;
        internal bool ClaimAttempted;
        internal bool RestoreAttempted;
        internal bool ClaimUncertain;
        internal bool InconsistentStart;
    }

    internal ClosedLoopTrialCoordinator(IEcoQosTrialLeasePort lease, IClosedLoopObservationPort source, TimeProvider clock)
        => (_lease,_source,_clock) = (lease,source,clock);

    // Deliberate production hard gate, not a feature flag or an invitation to instantiate fixture ports in the UI.
    internal static ClosedLoopTrialCoordinator? CreateProduction() => null;
    internal ClosedLoopTrialOffer? CurrentOffer
    {
        get
        {
            lock (_gate)
            {
                if (!_shutdown && _active is null && !HasRetiringRead() && OfferCurrent(_offer)) return _offer;
                if (_offer is not null) { _offer=null;if(_phase==ClosedLoopTrialPhase.AwaitingApproval)_phase=ClosedLoopTrialPhase.Finished; }
                return null;
            }
        }
    }
    internal ClosedLoopTrialReceipt? LastReceipt
    {
        get
        {
            lock (_gate)
            {
                // A pending recovery is global to the owning port. A non-pending historical receipt
                // is shown only in its still-current accepted Brain owner, never a later session.
                if (_last is null || _last.PendingJournal || _lastAdmission is null) return _last;
                try { return !_lastAdmission.OwnerLifetime.IsCancellationRequested && _lastAdmission.OwnerStillCurrent() ? _last : null; }
                catch (Exception) { return null; }
            }
        }
    }
    internal ClosedLoopTrialPhase Phase { get { lock (_gate) return _phase; } }
    internal bool IsActive { get { lock (_gate) return _active is not null; } }
    internal bool IsStopping { get { lock (_gate) return _active?.StopReason is not null || _phase == ClosedLoopTrialPhase.Restoring; } }

    /// <summary>Read-only admission. No observation is started here: the source supplies a baseline
    /// already recorded within the exact accepted Brain window. No offer when the live capability is absent.</summary>
    internal ClosedLoopTrialOffer? Prepare(ClosedLoopTrialAdmission admission)
    {
        lock (_gate)
        {
            if (_shutdown || _active is not null || HasRetiringRead()) return null;
            _offer = null;
            if (admission is null) return NoOffer();
            if (_last?.PendingJournal != true && _lastAdmission is not null &&
                (!ReferenceEquals(_lastAdmission.Owner,admission.Owner) || !ReferenceEquals(_lastAdmission.Final,admission.Final)))
            { _last=null;_lastAdmission=null; }
            _phase = ClosedLoopTrialPhase.Preparing;
            try
            {
                if (!_source.IsReady || _last?.PendingJournal == true || !ValidAdmission(admission)) return NoOffer();
                var startup = _lease.ReviewStartup();
                if (startup is null || startup.PendingJournal || startup.Outcome == EcoQosLeaseOutcome.RecoveryRequired)
                {
                    _last = new(ClosedLoopTrialOutcome.RecoveryRequired,ClosedLoopTrialEffect.NotMeasured,
                        ClosedLoopTrialRestoration.Unconfirmed,false,true);
                    return NoOffer();
                }
                if (startup.Outcome != EcoQosLeaseOutcome.Idle || startup.CanContinue) return NoOffer();
                var now = _clock.GetUtcNow();
                _consumed.RemoveAll(x => now >= x.EndedUtc && now - x.EndedUtc > AdmissionAge);
                if (_consumed.Count >= 4 || _consumed.Any(x => ReferenceEquals(x,admission.Final))) return NoOffer();
                // Consume this exact accepted source once, even if subsequent eligibility/quality is insufficient.
                _consumed.Add(admission.Final);
                if (!admission.TakeEligibility(out var game,out var target) || !ValidTarget(game,target)) return NoOffer();
                var scope = new ClosedLoopTrialScope(admission,game,target);
                var baseline = Freeze(_source.TryReadAcceptedBaseline(scope));
                if (!ClosedLoopResourceAcceptance.ValidBaseline(baseline,scope,_clock) || !ScopeCurrent(scope,baseline!)) return NoOffer();
                var review = _lease.Review(target,LeaseDuration);
                if (review is null || review.Target != target || review.Duration != LeaseDuration ||
                    review.Context.Game != new ReplayProcessIdentity(game.ProcessId,game.CreatedFileTime) ||
                    review.Context.Owner.InteractiveSession != target.SessionId || !review.Context.Eligible ||
                    !ScopeCurrent(scope,baseline!)) return NoOffer();
                now = _clock.GetUtcNow();
                long tick = _clock.GetTimestamp();
                if (now < review.ReviewedUtc || now - review.ReviewedUtc > TimeSpan.FromSeconds(2) ||
                    tick < review.ReviewedTick || _clock.GetElapsedTime(review.ReviewedTick,tick) > TimeSpan.FromSeconds(2)) return NoOffer();
                _offer = new(scope,baseline!,review,tick,now.Add(ApprovalLifetime),(int)LeaseDuration.TotalSeconds);
                _phase = ClosedLoopTrialPhase.AwaitingApproval;
                return _offer;
            }
            catch (Exception) { return NoOffer(); } // no untrusted provider error text and no write
        }
    }

    private ClosedLoopTrialOffer? NoOffer()
    {
        _phase = ClosedLoopTrialPhase.Unavailable;
        return null;
    }

    private bool ValidAdmission(ClosedLoopTrialAdmission admission)
    {
        if (admission is null || admission.Owner is null || !admission.OwnerLifetime.CanBeCanceled ||
            admission.OwnerLifetime.IsCancellationRequested || !admission.OwnerStillCurrent() ||
            admission.Brain is not { AllowsCurrentConfigurationReview: true } brain ||
            !ReferenceEquals(brain.LastWindow,admission.Final) ||
            admission.AcceptedReport.Quality != BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds ||
            admission.AcceptedReport.CompletedWindows != brain.CompletedWindows ||
            !admission.AcceptedReport.Matches(admission.Final,admission.Reliability) ||
            admission.Decision.StabilityStop || admission.Decision.NextSteps.Any(s=>s.Priority==DiagnosticStepPriority.StabilityFirst)) return false;
        var now=_clock.GetUtcNow();var final=admission.Final;
        if (final.Cancelled || final.Duration!=MonitoringDuration.Minutes5 || final.EndedUtc>now || now-final.EndedUtc>AdmissionAge ||
            final.Elapsed<TimeSpan.FromMinutes(5) || final.Elapsed>TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(5))) return false;
        var details=DiagnosticDecisionEngine.ValidatedDetails(final,admission.Reliability,now);
        if (!details.LedgerValid || !details.ClockAligned ||
            new[]{MonitoringMetric.CpuPercent,MonitoringMetric.MemoryUsedPercent,MonitoringMetric.CommitUsedPercent}.Any(m=>
                !details.Metrics.Any(r=>r.Metric==m && r.ValidSamples>=12 && r.CoveragePercent>=80)) ||
            Stability.Any(source=>!details.Sources.Any(s=>s.Source==source && s.State==ReliabilityQueryState.CompleteRetained &&
                s.Events.All(e=>e.Count24h==0 && e.CountDuring==0)))) return false;
        if (brain.CompletedWindows>1 && (admission.AcceptedReport.RetainedEvents is not { Coverage: BrainReliabilityCoverage.CompleteRetained } earlier ||
            earlier.Earlier is null || earlier.Earlier.Any(r=>Stability.Contains(r.Source) && r.EarlierRecords>0))) return false;
        return true;
    }

    private static bool ValidTarget(ForegroundGame game, BackgroundFocusProcess target) =>
        target.IsValid && target.App is BackgroundFocusApp.Paint or BackgroundFocusApp.Photos &&
        game.ProcessId>0 && game.ProcessId!=Environment.ProcessId && game.ProcessId!=target.ProcessId &&
        game.CreatedFileTime>0 && game.SessionId==target.SessionId && game.Window!=0 && game.Window!=target.Window;

    private bool ScopeCurrent(ClosedLoopTrialScope scope,ClosedLoopBaseline baseline)
    {
        try { return !_shutdown && !scope.Admission.OwnerLifetime.IsCancellationRequested && !baseline.ScopeLost.IsCancellationRequested &&
            scope.Admission.OwnerStillCurrent() && _source.IsReady; }
        catch (Exception) { return false; }
    }

    private bool OfferCurrent(ClosedLoopTrialOffer? offer)
    {
        if (offer is null) return false;
        try
        {
            var now=_clock.GetUtcNow();long tick=_clock.GetTimestamp();
            return now>=offer.ApprovalExpiresAtUtc-ApprovalLifetime && now<offer.ApprovalExpiresAtUtc &&
                tick>=offer.PreparedTick && _clock.GetElapsedTime(offer.PreparedTick,tick)<ApprovalLifetime &&
                ScopeCurrent(offer.Scope,offer.Baseline) && ValidAdmission(offer.Scope.Admission) &&
                ClosedLoopResourceAcceptance.ValidBaseline(offer.Baseline,offer.Scope,_clock);
        }
        catch (Exception) { return false; }
    }

    /// <summary>The one explicit, expiring, same-object consent for one attempt. Replays, declined,
    /// stale or busy offers never reach Authorize/ClaimAndApply. No separate automatic approval.</summary>
    internal Task<ClosedLoopTrialReceipt> ApproveAsync(ClosedLoopTrialOffer offer,bool explicitlyApproved,CancellationToken ct=default)
    {
        ActiveRun active;
        lock (_gate)
        {
            if (_shutdown || _active is not null || HasRetiringRead() || offer is null || _offer is null || !ReferenceEquals(offer,_offer)) return Task.FromResult(NotStarted());
            _offer=null;
            if (!explicitlyApproved || ct.IsCancellationRequested || !OfferCurrent(offer))
            { _phase=ClosedLoopTrialPhase.Finished;_lastAdmission=offer.Scope.Admission;return Task.FromResult(_last=NotStarted()); }
            _active=active=new();_phase=ClosedLoopTrialPhase.Applying;
        }
        // Actual host integration must call this actor off the UI thread after explicit consent;
        // the fixture port performs bounded managed calls. No hidden Task.Run or second claim.
        _ = RunAsync(offer,active,ct);
        return active.Completed.Task;
    }

    private static ClosedLoopTrialReceipt NotStarted() => new(ClosedLoopTrialOutcome.NotStarted,
        ClosedLoopTrialEffect.NotMeasured,ClosedLoopTrialRestoration.NotRequired,false,false);

    private void SetPhase(ActiveRun active,ClosedLoopTrialPhase phase)
    {
        lock(_gate) if(ReferenceEquals(active,_active)) _phase=phase;
    }

    private async Task RunAsync(ClosedLoopTrialOffer offer,ActiveRun active,CancellationToken outer)
    {
        ClosedLoopTrialEffect effect=ClosedLoopTrialEffect.NotMeasured;
        int pairs=0;bool retained=false,applied=false,stopped=false;
        var restoration=ClosedLoopTrialRestoration.NotRequired;
        bool pending=false;
        CancellationTokenSource? linked=null;
        CancellationToken token=outer;
        try
        {
            linked=CancellationTokenSource.CreateLinkedTokenSource(outer,active.Stop.Token,
                offer.Scope.Admission.OwnerLifetime,offer.Baseline.ScopeLost);
            token=linked.Token;
            if (token.IsCancellationRequested || !OfferCurrent(offer)) return;
            var consent=_lease.Authorize(offer.LeaseReview,explicitlyApproved:true);
            if (consent is null || !ReferenceEquals(consent.Review,offer.LeaseReview) || token.IsCancellationRequested || !OfferCurrent(offer)) return;
            active.ClaimTick=_clock.GetTimestamp();active.ClaimUtc=_clock.GetUtcNow();active.ClaimAttempted=true;active.ClaimUncertain=true;
            var start=await _lease.ClaimAndApplyAsync(consent,token).ConfigureAwait(false);
            active.LastLease=start.Receipt;active.Handle=start.Lease;active.ClaimUncertain=false;
            applied=start.Receipt.AppliedReadbackConfirmed;
            if (active.Handle is null || !start.Receipt.CanContinue || start.Receipt.Outcome!=EcoQosLeaseOutcome.Active ||
                active.Handle.Id==Guid.Empty || active.Handle.DeadlineUtc<=active.ClaimUtc ||
                active.Handle.DeadlineUtc-active.ClaimUtc>LeaseDuration)
            { active.InconsistentStart=active.Handle is not null || start.Receipt.CanContinue;return; }
            if (token.IsCancellationRequested || !ScopeCurrent(offer.Scope,offer.Baseline)) { stopped=true;return; }
            SetPhase(active,ClosedLoopTrialPhase.Comparing);
            var first=await ObserveBounded(offer,active,ClosedLoopObservationStage.CandidateFirst,token).ConfigureAwait(false);
            if (first is null) { effect=ClosedLoopTrialEffect.RegressionOrQualityUnconfirmed;return; }
            var second=await ObserveBounded(offer,active,ClosedLoopObservationStage.CandidateSecond,token).ConfigureAwait(false);
            if (second is null) { effect=ClosedLoopTrialEffect.RegressionOrQualityUnconfirmed;return; }
            effect=ClosedLoopResourceAcceptance.Compare(offer.Baseline,first,second,offer.Scope,_clock);
            if(effect is ClosedLoopTrialEffect.RepeatedResourceRelief or ClosedLoopTrialEffect.Inconclusive) pairs=2;
            if (effect!=ClosedLoopTrialEffect.RepeatedResourceRelief || token.IsCancellationRequested || !ScopeCurrent(offer.Scope,offer.Baseline)) return;
            // A single short additional monitored hold is the ONLY retention, within the original
            // lease deadline. It is not a permanent setting, new consent, retry or unmonitored delay.
            if (Remaining(active)<=CleanupReserve+ClosedLoopResourceAcceptance.MinimumWindow) return;
            SetPhase(active,ClosedLoopTrialPhase.RetainingWithinLease);
            var hold=await ObserveBounded(offer,active,ClosedLoopObservationStage.Retention,token).ConfigureAwait(false);
            if (ClosedLoopResourceAcceptance.RetentionStillQualified(offer.Baseline,first,second,hold,offer.Scope,_clock)) retained=true;
            else effect=ClosedLoopTrialEffect.RegressionOrQualityUnconfirmed;
        }
        catch (OperationCanceledException) when(token.IsCancellationRequested) { stopped=true; }
        catch (Exception) { effect=ClosedLoopTrialEffect.RegressionOrQualityUnconfirmed; } // never repeat uncertain claim
        finally
        {
            stopped |= token.IsCancellationRequested || RequestedStop(active) is not null || !ScopeCurrent(offer.Scope,offer.Baseline);
            if (active.ClaimAttempted)
            {
                SetPhase(active,ClosedLoopTrialPhase.Restoring);
                // A terminal receipt from Poll already ended the lease. Never issue a second restore
                // after a terminal/uncertain restoration attempt; the durable port owns retirement.
                try
                {
                    if (!active.RestoreAttempted && active.Handle is { } handle && (active.LastLease is null || active.LastLease.CanContinue ||
                        active.LastLease.Outcome==EcoQosLeaseOutcome.Active))
                    {
                        active.RestoreAttempted=true;
                        var trigger=StopTrigger(active,offer,token);
                        active.LastLease=trigger==GameReserveRecoveryTrigger.Shutdown
                            ? await ShutdownPortOnceAsync().ConfigureAwait(false)
                            : await _lease.RestoreAsync(handle,trigger).ConfigureAwait(false);
                    }
                    else if (!active.RestoreAttempted && (active.LastLease is null || active.InconsistentStart))
                    {
                        // Claim threw or returned an impossible Active-without-handle receipt. Only
                        // the same owning port may reconcile it; do not guess an identity/write.
                        active.ClaimUncertain=true;active.RestoreAttempted=true;
                        active.LastLease=await ShutdownPortOnceAsync().ConfigureAwait(false);
                    }
                }
                catch (Exception) { active.LastLease=null; } // durable recovery remains required
                applied |= active.LastLease?.AppliedReadbackConfirmed==true;
                (restoration,pending)=Restoration(active.LastLease);
                if ((active.ClaimUncertain || applied || active.Handle is not null) && restoration==ClosedLoopTrialRestoration.NotRequired)
                    (restoration,pending)=(ClosedLoopTrialRestoration.Unconfirmed,true);
            }
            stopped |= token.IsCancellationRequested || RequestedStop(active) is not null;
            if (pending || restoration==ClosedLoopTrialRestoration.Unconfirmed)
            { effect=ClosedLoopTrialEffect.RegressionOrQualityUnconfirmed;retained=false; }
            if (stopped && effect==ClosedLoopTrialEffect.RepeatedResourceRelief && !retained)
                effect=ClosedLoopTrialEffect.Inconclusive;
            var outcome=pending || restoration==ClosedLoopTrialRestoration.Unconfirmed ? ClosedLoopTrialOutcome.RecoveryRequired :
                !applied ? ClosedLoopTrialOutcome.NotStarted :
                stopped ? ClosedLoopTrialOutcome.Stopped : ClosedLoopTrialOutcome.Completed;
            var receipt=new ClosedLoopTrialReceipt(outcome,effect,restoration,applied,pending,pairs,retained);
            lock (_gate)
            {
                if(ReferenceEquals(_active,active)) { _active=null;_last=receipt;_lastAdmission=offer.Scope.Admission;_phase=ClosedLoopTrialPhase.Finished; }
            }
            active.Completed.TrySetResult(receipt);
            linked?.Dispose();active.Stop.Dispose();
        }
    }

    private TimeSpan Remaining(ActiveRun a)
    {
        try
        {
            if (a.Handle is null) return TimeSpan.Zero;
            long now=_clock.GetTimestamp();var utc=_clock.GetUtcNow();
            if(now<a.ClaimTick || utc<a.ClaimUtc) return TimeSpan.Zero;
            var monotonic=LeaseDuration-_clock.GetElapsedTime(a.ClaimTick,now);
            var wall=a.Handle.DeadlineUtc-utc;
            return monotonic<wall ? monotonic : wall;
        }
        catch(Exception) { return TimeSpan.Zero; } // clock uncertainty forces recovery, not another window
    }

    private async Task<ClosedLoopResourceWindow?> ObserveBounded(ClosedLoopTrialOffer offer,ActiveRun active,
        ClosedLoopObservationStage stage,CancellationToken token)
    {
        if (active.Handle is not { } handle || token.IsCancellationRequested || !ScopeCurrent(offer.Scope,offer.Baseline) ||
            Remaining(active)<=CleanupReserve+ClosedLoopResourceAcceptance.MinimumWindow) return null;
        // One actor; independently check held lease/context before and after each bounded read.
        active.LastLease=await _lease.PollAsync(handle,GameReserveRecoveryTrigger.ActiveForeground,token).ConfigureAwait(false);
        if (!active.LastLease.CanContinue || token.IsCancellationRequested || !ScopeCurrent(offer.Scope,offer.Baseline)) return null;
        var budget=Remaining(active)-CleanupReserve;
        if(budget>ClosedLoopResourceAcceptance.MaximumWindow) budget=ClosedLoopResourceAcceptance.MaximumWindow;
        if(budget<ClosedLoopResourceAcceptance.MinimumWindow) return null;
        long started=_clock.GetTimestamp();var startedUtc=_clock.GetUtcNow();
        using var readCts=CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<ClosedLoopResourceWindow?>? read=null;
        ClosedLoopResourceWindow? observed;
        try
        {
            read=_source.ObserveAsync(offer.Scope,stage,budget,readCts.Token).AsTask();
            // Dispatch may itself spend part (or all) of the native provider's
            // budget before returning its task. Never replenish that budget at
            // the await boundary or consume the reserve required for restoration.
            long dispatched=_clock.GetTimestamp();
            if(dispatched<started) throw new InvalidOperationException("Observation clock regressed.");
            var remaining=budget-_clock.GetElapsedTime(started,dispatched);
            var leaseRemaining=Remaining(active)-CleanupReserve;
            if(leaseRemaining<remaining) remaining=leaseRemaining;
            if(remaining<TimeSpan.Zero || remaining==TimeSpan.Zero && !read.IsCompleted)
                throw new TimeoutException();
            observed=Freeze(await read.WaitAsync(remaining,_clock,readCts.Token).ConfigureAwait(false));
        }
        catch (Exception ex) when (read is not null)
        {
            if(ex is TimeoutException) { lock(_gate) active.StopReason ??= GameReserveRecoveryTrigger.Deadline; }
            // A late read has no mutation authority and its result is discarded. Do not await it
            // before exact recovery, but quarantine this exact pending read until actual completion.
            RetireRead(read);
            try { readCts.Cancel(); } catch(Exception) { }
            return null;
        }
        if (token.IsCancellationRequested || !ScopeCurrent(offer.Scope,offer.Baseline) || observed is null ||
            _clock.GetElapsedTime(started,_clock.GetTimestamp())>budget || observed.StartedTick<started ||
            observed.StartedUtc<startedUtc || Remaining(active)<=CleanupReserve ||
            !ClosedLoopResourceAcceptance.ValidWindow(observed,offer.Scope,stage,BackgroundEfficiency.EcoQoS,_clock) ||
            !ClosedLoopResourceAcceptance.SafeObservedContext(offer.Baseline,observed)) return null;
        active.LastLease=await _lease.PollAsync(handle,GameReserveRecoveryTrigger.ActiveForeground,token).ConfigureAwait(false);
        return active.LastLease.CanContinue && !token.IsCancellationRequested && ScopeCurrent(offer.Scope,offer.Baseline) ? observed : null;
    }

    // Called only under _gate. Check actual completion, not the provider's general readiness or
    // whether cancellation was requested. A completed read cannot quarantine a later fresh admission.
    private bool HasRetiringRead()
    {
        if (_retiringRead is null) return false;
        if (!_retiringRead.IsCompleted) return true;
        _retiringRead=null;
        return false;
    }

    private void RetireRead(Task read)
    {
        lock(_gate) if (!read.IsCompleted) _retiringRead=read;
        // Observe late faults, release this exact task, never publish its completion/result. A late
        // continuation may not clear a different task quarantined by a subsequent owner.
        _=read.ContinueWith(t=>
        {
            _=t.Exception;
            lock(_gate) if(ReferenceEquals(_retiringRead,t)) _retiringRead=null;
        },CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
    }

    private GameReserveRecoveryTrigger? RequestedStop(ActiveRun active) { lock(_gate) return active.StopReason; }

    private GameReserveRecoveryTrigger StopTrigger(ActiveRun active,ClosedLoopTrialOffer offer,CancellationToken token)
    {
        if(RequestedStop(active) is { } reason) return reason;
        if (_shutdown) return GameReserveRecoveryTrigger.Shutdown;
        if (offer.Baseline.ScopeLost.IsCancellationRequested || !ScopeCurrent(offer.Scope,offer.Baseline)) return GameReserveRecoveryTrigger.FocusLost;
        if (token.IsCancellationRequested) return GameReserveRecoveryTrigger.Stop;
        return Remaining(active)<=CleanupReserve ? GameReserveRecoveryTrigger.Deadline : GameReserveRecoveryTrigger.Stop;
    }

    private static (ClosedLoopTrialRestoration State,bool Pending) Restoration(EcoQosLeaseReceipt? receipt)
    {
        if (receipt is null || receipt.PendingJournal || receipt.Outcome==EcoQosLeaseOutcome.RecoveryRequired) return (ClosedLoopTrialRestoration.Unconfirmed,true);
        if (receipt.Restored) return (ClosedLoopTrialRestoration.Restored,false);
        if (receipt.Outcome==EcoQosLeaseOutcome.OriginalObserved && receipt.Reason==EcoQosLeaseReason.OriginalVerified && receipt.JournalRetired)
            return (ClosedLoopTrialRestoration.OriginalObserved,false);
        if (receipt.Outcome==EcoQosLeaseOutcome.ProcessExited && receipt.JournalRetired) return (ClosedLoopTrialRestoration.ProcessExited,false);
        if ((receipt.Outcome is EcoQosLeaseOutcome.Idle or EcoQosLeaseOutcome.NotStarted or EcoQosLeaseOutcome.Unavailable) &&
            !receipt.AppliedReadbackConfirmed && (!receipt.IntentDurable || receipt.JournalRetired)) return (ClosedLoopTrialRestoration.NotRequired,false);
        return (ClosedLoopTrialRestoration.Unconfirmed,true);
    }

    internal async Task<ClosedLoopTrialReceipt?> StopAsync(GameReserveRecoveryTrigger reason=GameReserveRecoveryTrigger.Stop)
    {
        ActiveRun? active;
        lock(_gate)
        {
            _offer=null;active=_active;
            if(active is null) { if(_phase==ClosedLoopTrialPhase.AwaitingApproval)_phase=ClosedLoopTrialPhase.Finished;return LastReceipt; }
            if(reason is GameReserveRecoveryTrigger.ActiveForeground or GameReserveRecoveryTrigger.StartupRecovery || !Enum.IsDefined(reason)) reason=GameReserveRecoveryTrigger.Stop;
            if(active.StopReason is null || reason==GameReserveRecoveryTrigger.Shutdown) active.StopReason=reason;
        }
        try { active.Stop.Cancel(); } catch(Exception) { }
        // The same actor performs recovery, even when the caller's stop token is cancelled; never
        // invoke Restore concurrently with Claim, Poll or the actor's finally path.
        return await active.Completed.Task.ConfigureAwait(false);
    }

    private Task<EcoQosLeaseReceipt> ShutdownPortOnceAsync()
    {
        lock(_gate)
        {
            if (_portShutdownTask is not null) return _portShutdownTask;
            try { return _portShutdownTask=_lease.ShutdownAsync().AsTask(); }
            catch(Exception ex) { return _portShutdownTask=Task.FromException<EcoQosLeaseReceipt>(ex); }
        }
    }

    internal async Task<ClosedLoopTrialReceipt?> ShutdownAsync()
    {
        ActiveRun? active;
        lock(_gate) { _shutdown=true;_offer=null;active=_active; }
        if(active is not null) await StopAsync(GameReserveRecoveryTrigger.Shutdown).ConfigureAwait(false);
        // The owning port closes any held resources (including a poisoned handle), never a guessed
        // restoration. If the actor already invoked Shutdown, this is the same task, not a second call.
        EcoQosLeaseReceipt? closing=null;
        try { closing=await ShutdownPortOnceAsync().ConfigureAwait(false); } catch(Exception) { }
        lock(_gate)
        {
            if (closing is null || closing.PendingJournal || closing.Outcome==EcoQosLeaseOutcome.RecoveryRequired)
                _last=new(ClosedLoopTrialOutcome.RecoveryRequired,ClosedLoopTrialEffect.RegressionOrQualityUnconfirmed,
                    ClosedLoopTrialRestoration.Unconfirmed,_last?.ApplyReadbackConfirmed==true,true);
            // Never replace a prior unresolved receipt by the later absence of a pending marker.
            _phase=ClosedLoopTrialPhase.Finished;
            return _last;
        }
    }

    private static ClosedLoopResourceWindow? Freeze(ClosedLoopResourceWindow? source)
    {
        if(source?.ProtectedMetrics is not { Count: <=16 } rows) return null;
        try
        {
            var copy=new ClosedLoopProtectedMetric[rows.Count];
            for(int i=0;i<copy.Length;i++) { if(rows[i] is not { } row)return null; copy[i]=row; }
            return source with { ProtectedMetrics=Array.AsReadOnly(copy) };
        }
        catch(Exception) { return null; }
    }
    private static ClosedLoopBaseline? Freeze(ClosedLoopBaseline? baseline) => baseline is not null &&
        Freeze(baseline.First) is { } a && Freeze(baseline.Second) is { } b ? new(a,b,baseline.ScopeLost) : null;
}
