using CommunityToolkit.Mvvm.Input;
using Opti.Workflow.Adaptive;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    // One UI-owned approval/cancellation of the existing actor. These objects
    // are not authorities to prepare candidates, choose targets, or restore.
    private sealed record TrialRun(ClosedLoopTrialUiSession Actor, CancellationTokenSource Cancellation)
    {
        internal readonly TaskCompletionSource Settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed record AcceptedTrialScope(ClosedLoopTrialUiSession Actor, object Owner, TuneSession? Session,
        BrainObservationResult Brain, MonitoringResult Final, ReliabilityResult Reliability);
    private ClosedLoopTrialUiSession? _observingTrialActor;
    private AcceptedTrialScope? _acceptedTrial;
    private sealed record TrialUiState(ClosedLoopTrialOffer? Offer, ClosedLoopTrialReceipt? Receipt,
        ClosedLoopTrialPhase Phase, bool Active, bool Stopping);
    private TrialRun? _trialRun;
    private ClosedLoopTrialUiSession? _trialReceiptActor;
    private ClosedLoopTrialUiSession? _trialStopActor;
    private Task<ClosedLoopTrialReceipt?>? _trialStopTask;
    private ClosedLoopTrialOffer? _presentedTrialOffer, _invalidatedTrialOffer;
    private CancellationTokenSource? _trialOfferExpiry;
    private TrialUiState? _notifiedTrialUi;
    private bool _trialStopRequested, _trialCloseRequested, _trialCloseWaitExpired, _trialShutdownRequested;

    private ClosedLoopTrialUiSession? TrialActor => main.Services.ClosedLoopTrialSession;
    private ClosedLoopTrialUiSession? ActiveTrialActor => _trialRun?.Actor ??
        (_trialReceiptActor is { IsActive: true } prior ? prior : TrialActor is { IsActive: true } actor ? actor : null);
    public bool IsTrialActive => ActiveTrialActor is not null;
    public bool IsTrialStopping => IsTrialActive && (_trialStopRequested || ActiveTrialActor?.IsStopping == true);
    public ClosedLoopTrialPhase TrialPhase => (ActiveTrialActor ?? TrialActor)?.Phase ?? ClosedLoopTrialPhase.Unavailable;

    public ClosedLoopTrialOffer? CurrentTrialOffer
    {
        get
        {
            if (_shutdown || !_brainMode || !HasResult || IsRunning || IsTrialActive ||
                !ReferenceEquals(main.CurrentPage, main.Home) || !main.CanBeginMonitoring() ||
                !main.Home.CanStartNewSession || main.Home.HistoryIssue is not null ||
                _acceptedTrial is not { } accepted || !ReferenceEquals(TrialActor, accepted.Actor) ||
                !ReferenceEquals(main.Session, accepted.Session) || !ReferenceEquals(_brainObservation, accepted.Brain) ||
                !ReferenceEquals(_lastMonitoring, accepted.Final) || !ReferenceEquals(_lastReliability, accepted.Reliability) ||
                ClosedLoopTrialPresentation.RequiresAttention(LastTrialReceipt)) return null;
            // The owner token was frozen only at actual Brain acceptance, never
            // derived anew from a later session or newly supplied actor.
            var offer = accepted.Actor.OfferForAcceptedObservation(accepted.Owner, accepted.Brain, accepted.Final, accepted.Reliability);
            return ReferenceEquals(offer, _invalidatedTrialOffer) ? null : offer;
        }
    }

    private void BeginClosedLoopTrialObservation()
    {
        _acceptedTrial = null;
        _observingTrialActor = TrialActor;
    }

    private void CaptureAcceptedClosedLoopTrialObservation(bool eligible, TuneSession? acceptedSession)
    {
        if (!eligible || _observingTrialActor is not { } actor || !ReferenceEquals(TrialActor, actor) ||
            !ReferenceEquals(main.Session, acceptedSession) || _brainObservation is not { } brain ||
            _lastMonitoring is not { } final || !ReferenceEquals(brain.LastWindow, final) ||
            _lastReliability is not { } reliability || _lastBrainReport?.Quality != BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds) return;
        object owner = acceptedSession is not null ? acceptedSession : brain;
        _acceptedTrial = new(actor, owner, acceptedSession, brain, final, reliability);
    }

    public ClosedLoopTrialReceipt? LastTrialReceipt
    {
        get
        {
            // An unresolved prior actor cannot be silently replaced by a newer
            // source or hidden by a page/session change.
            var prior = _trialReceiptActor?.LastReceipt;
            return ClosedLoopTrialPresentation.RequiresAttention(prior) ? prior :
                (ActiveTrialActor ?? TrialActor)?.LastReceipt;
        }
    }

    public ClosedLoopTrialApprovalCard? TrialApprovalCard => ClosedLoopTrialPresentation.Approval(CurrentTrialOffer);
    public bool HasTrialApproval => TrialApprovalCard is not null;
    public string? TrialReceiptText => ClosedLoopTrialPresentation.Receipt(LastTrialReceipt);
    public bool HasTrialRecoveryAttention => ClosedLoopTrialPresentation.RequiresAttention(LastTrialReceipt);
    public bool ShowGlobalTrialStatus => IsTrialActive || HasTrialRecoveryAttention;
    public string? TrialStatusText => IsTrialActive ? ClosedLoopTrialPresentation.Phase(TrialPhase, IsTrialStopping)
        : ClosedLoopTrialPresentation.RecoveryAttention(LastTrialReceipt);

    private bool CanApproveClosedLoopTrial(ClosedLoopTrialOffer? offer) =>
        offer is not null && ReferenceEquals(CurrentTrialOffer, offer) &&
        ClosedLoopTrialPresentation.Approval(offer) is not null;

    [RelayCommand(CanExecute = nameof(CanApproveClosedLoopTrial))]
    private async Task ApproveClosedLoopTrialAsync(ClosedLoopTrialOffer? offer)
    {
        if (!CanApproveClosedLoopTrial(offer) || offer is null || TrialActor is not { } actor ||
            _acceptedTrial is not { } accepted || !ReferenceEquals(actor, accepted.Actor) || _trialRun is not null) return;
        // Exact card parameter, not a second lookup by process name or ID.
        // Set the busy gate before dispatching the one existing approval actor.
        using var cancellation = new CancellationTokenSource();
        var run = new TrialRun(actor, cancellation);
        _trialRun = run;
        _trialReceiptActor = actor;
        _trialStopActor = null;
        _trialStopTask = null;
        _trialStopRequested = _trialCloseRequested = _trialCloseWaitExpired = false;
        try
        {
            RefreshClosedLoopTrialPresentation();
            var work = Task.Run(() => actor.ApproveAsync(offer, cancellation.Token));
            // The coordinator owns all bounded work and restoration. This only
            // refreshes actual phases during the approved operation; never starts
            // a read, writes a policy, retries an action, or invents a percent.
            while (!work.IsCompleted && !_shutdown && ReferenceEquals(_trialRun, run))
            {
                await Task.WhenAny(work, Task.Delay(150));
                RefreshClosedLoopTrialPresentation();
            }
            var receipt = await work;
            if (!_shutdown && ReferenceEquals(_trialRun, run) && actor.LastReceipt is null &&
                receipt.Outcome == ClosedLoopTrialOutcome.NotStarted &&
                ReferenceEquals(main.CurrentPage, main.Home))
                main.ShowMessage("Проба не началась. Предложение больше не действует.");
        }
        catch (Exception)
        {
            // Never fabricate a terminal restoration receipt from an exception.
            if (!_shutdown) main.ShowMessage("Итог пробы не подтверждён. Не запускайте её повторно.", error: true);
        }
        finally
        {
            try
            {
                if (ReferenceEquals(_trialRun, run))
                {
                    _trialRun = null;
                    _trialStopRequested = false;
                    RefreshClosedLoopTrialPresentation();
                }
            }
            finally { run.Settled.TrySetResult(); }
        }
    }

    private bool CanStopClosedLoopTrial() => IsTrialActive && !IsTrialStopping;

    [RelayCommand(CanExecute = nameof(CanStopClosedLoopTrial))]
    private async Task StopClosedLoopTrialAsync()
    {
        if (!CanStopClosedLoopTrial()) return;
        if (RequestTrialStop() is { } stop && (await stop) is null && !_shutdown && IsTrialActive)
            main.ShowMessage("Остановку и возврат значения пока подтвердить не удалось.", error: true);
        RefreshClosedLoopTrialPresentation();
    }

    private Task<ClosedLoopTrialReceipt?>? RequestTrialStop()
    {
        if (ActiveTrialActor is not { } actor) return null;
        if (ReferenceEquals(_trialStopActor, actor) && _trialStopTask is { } pending && (!pending.IsCompleted || !actor.IsActive)) return pending;
        _trialStopRequested = true;
        // CancelAsync marks queued approval cancelled without blocking the UI on
        // callbacks; the same coordinator actor handles the one restoration.
        if (_trialRun is { } run) ObserveTrialTask(run.Cancellation.CancelAsync());
        _trialStopActor = actor;
        _trialStopTask = Task.Run(async () =>
        {
            try { return await actor.StopAsync().ConfigureAwait(false); }
            catch (Exception) { return null; }
        });
        RefreshClosedLoopTrialPresentation();
        return _trialStopTask;
    }

    private static void ObserveTrialTask(Task task) =>
        _ = task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    // Used only by the existing standard window-close gate. Bounded *UI wait*
    // is not a guarantee of native completion or process/session-end recovery.
    internal bool TryDeferClosedLoopTrialClose()
    {
        if (!IsTrialActive || _trialCloseWaitExpired) return false;
        if (!_trialCloseRequested)
        {
            _trialCloseRequested = true;
            if (RequestTrialStop() is { } stop)
            {
                main.ShowMessage("Остановка пробы запрошена. Дождитесь проверки возврата, затем закройте окно.");
                _ = WaitForTrialCloseAsync(stop, _trialRun?.Settled.Task ?? Task.CompletedTask);
            }
        }
        return true;
    }

    private async Task WaitForTrialCloseAsync(Task<ClosedLoopTrialReceipt?> stop, Task approvalSettled)
    {
        // A stop that races queued consent may return before its VM operation
        // settles. Await both, within one finite UI wait, not a second restore.
        var settled = Task.WhenAll(stop, approvalSettled);
        var completed = await Task.WhenAny(settled, Task.Delay(TimeSpan.FromSeconds(10)));
        if (_shutdown || !ReferenceEquals(stop, _trialStopTask)) return;
        if (completed != settled || IsTrialActive)
        {
            _trialCloseWaitExpired = true;
            main.ShowMessage("Возврат не подтверждён за время ожидания. Повторное закрытие завершит Opti; восстановление не гарантировано.", error: true);
        }
        else
        {
            var receipt = await stop;
            main.ShowMessage(receipt is null || ClosedLoopTrialPresentation.RequiresAttention(receipt)
                ? "Остановка завершилась без подтверждённого возврата. Проверьте результат перед закрытием."
                : "Проба завершилась. Теперь можно закрыть окно.");
        }
        RefreshClosedLoopTrialPresentation();
    }

    internal void OnClosedLoopTrialContextChanged()
    {
        // A displayed offer cannot revive on return to a previous page or owner.
        if (_presentedTrialOffer is { } prior) _invalidatedTrialOffer = prior;
        if (IsTrialActive && !ReferenceEquals(main.CurrentPage, main.Home) && RequestTrialStop() is { } stop)
            ObserveTrialTask(stop);
        RefreshClosedLoopTrialPresentation();
    }

    internal void OnClosedLoopTrialOwnerChanged()
    {
        _acceptedTrial = null;
        if (_presentedTrialOffer is { } prior) _invalidatedTrialOffer = prior;
        if (IsTrialActive && RequestTrialStop() is { } stop) ObserveTrialTask(stop);
        RefreshClosedLoopTrialPresentation();
    }

    internal void ShutdownClosedLoopTrial()
    {
        CancelTrialOfferExpiry();
        _acceptedTrial = null;
        _observingTrialActor = null;
        if (_trialShutdownRequested) return;
        _trialShutdownRequested = true;
        if (_trialRun is { } run) ObserveTrialTask(run.Cancellation.CancelAsync());
        var pendingActor = ClosedLoopTrialPresentation.RequiresAttention(_trialReceiptActor?.LastReceipt) ? _trialReceiptActor : null;
        if ((ActiveTrialActor ?? pendingActor ?? TrialActor ?? _trialReceiptActor) is { } actor)
            ObserveTrialTask(Task.Run(actor.ShutdownAsync));
        // No synchronous wait during dispatcher/session shutdown. A crash or
        // forced exit is not proof of restoration, and production remains off.
    }

    internal void RefreshClosedLoopTrialPresentation()
    {
        // Latch even a startup recovery receipt without an approved run. A
        // later provider replacement is not evidence that recovery completed.
        if (TrialActor is { } actor && ClosedLoopTrialPresentation.RequiresAttention(actor.LastReceipt) &&
            !ClosedLoopTrialPresentation.RequiresAttention(_trialReceiptActor?.LastReceipt))
            _trialReceiptActor = actor;
        var state = new TrialUiState(CurrentTrialOffer, LastTrialReceipt, TrialPhase, IsTrialActive, IsTrialStopping);
        if (_notifiedTrialUi == state) return;
        var previous = _notifiedTrialUi;
        _notifiedTrialUi = state;
        if (!ReferenceEquals(_presentedTrialOffer, state.Offer))
        {
            CancelTrialOfferExpiry();
            _presentedTrialOffer = state.Offer;
            if (state.Offer is { } offer)
            {
                var expiry = _trialOfferExpiry = new CancellationTokenSource();
                _ = ExpireTrialOfferAsync(offer, expiry);
            }
        }
        if (_shutdown) return;
        if (!ReferenceEquals(previous?.Offer, state.Offer))
        {
            OnPropertyChanged(nameof(CurrentTrialOffer));
            OnPropertyChanged(nameof(TrialApprovalCard));
            OnPropertyChanged(nameof(HasTrialApproval));
            ApproveClosedLoopTrialCommand.NotifyCanExecuteChanged();
        }
        if (previous?.Receipt != state.Receipt)
        {
            OnPropertyChanged(nameof(LastTrialReceipt));
            OnPropertyChanged(nameof(TrialReceiptText));
            OnPropertyChanged(nameof(HasTrialRecoveryAttention));
            OnPropertyChanged(nameof(ShowGlobalTrialStatus));
        }
        if (previous?.Phase != state.Phase) OnPropertyChanged(nameof(TrialPhase));
        if (previous?.Active != state.Active)
        {
            OnPropertyChanged(nameof(IsTrialActive));
            OnPropertyChanged(nameof(ShowGlobalTrialStatus));
            OnPropertyChanged(nameof(CanStart));
            OnPropertyChanged(nameof(HasReviewPlan));
            StartBrainCommand.NotifyCanExecuteChanged();
            StartQuickCommand.NotifyCanExecuteChanged();
            StartBackgroundCommand.NotifyCanExecuteChanged();
            ReviewPlanCommand.NotifyCanExecuteChanged();
            OpenHtmlCommand.NotifyCanExecuteChanged();
            ApproveClosedLoopTrialCommand.NotifyCanExecuteChanged();
            main.Home.OnMonitoringChanged();
            main.Strategy.RefreshMonitoringReviewState();
        }
        if (previous?.Stopping != state.Stopping) OnPropertyChanged(nameof(IsTrialStopping));
        if (previous?.Active != state.Active || previous?.Stopping != state.Stopping)
            StopClosedLoopTrialCommand.NotifyCanExecuteChanged();
        if (previous?.Phase != state.Phase || previous?.Active != state.Active ||
            previous?.Stopping != state.Stopping || previous?.Receipt != state.Receipt)
            OnPropertyChanged(nameof(TrialStatusText));
    }

    private void CancelTrialOfferExpiry()
    {
        var expiry = Interlocked.Exchange(ref _trialOfferExpiry, null);
        try { expiry?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task ExpireTrialOfferAsync(ClosedLoopTrialOffer offer, CancellationTokenSource expiry)
    {
        try
        {
            // One finite display refresh, only when an actual offer exists.
            var delay = offer.ApprovalExpiresAtUtc - main.Services.MonitoringClock.GetUtcNow();
            if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
            if (delay > TimeSpan.FromSeconds(15)) delay = TimeSpan.FromSeconds(15);
            await Task.Delay(delay, expiry.Token);
            if (!_shutdown && ReferenceEquals(expiry, _trialOfferExpiry) && ReferenceEquals(offer, _presentedTrialOffer))
            {
                _invalidatedTrialOffer = offer;
                RefreshClosedLoopTrialPresentation();
            }
        }
        catch (OperationCanceledException) when (expiry.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!_shutdown && ReferenceEquals(expiry, _trialOfferExpiry))
            {
                _invalidatedTrialOffer = offer;
                RefreshClosedLoopTrialPresentation();
            }
        }
        finally
        {
            if (ReferenceEquals(expiry, _trialOfferExpiry)) _trialOfferExpiry = null;
            expiry.Dispose();
        }
    }
}
