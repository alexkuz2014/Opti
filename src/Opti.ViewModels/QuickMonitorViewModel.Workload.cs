using Opti.Analysis;
using Opti.Native;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    private CancellationTokenSource? _workloadFollowupCancellation;
    private PressureOwnerBinding? _pressureOwnerBinding;
    private sealed record PressureOwnerBinding(TuneSession? OriginalOwner, CancellationTokenSource Active,
        IWorkloadResourceObservationService Source, CancellationTokenSource Lifetime);

    private void CancelPressureIfOwnerChanged()
    {
        if (_pressureOwnerBinding is not { } b) return;
        if (_shutdown || !ReferenceEquals(_active, b.Active) || !ReferenceEquals(main.Session, b.OriginalOwner) ||
            !ReferenceEquals(main.Services.WorkloadResourceObservation, b.Source))
            try { b.Lifetime.Cancel(); } catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
    }
    private static readonly TimeSpan WorkloadFollowupBudget = TimeSpan.FromSeconds(9);
    private sealed record WorkloadRequest(BrainAdviceReceipt Advice, AnalysisResult Analysis, MonitoringResult Final,
        BrainMonitoringReport Report, IWorkloadResourceObservationService Source, byte[] Digest,
        DateTimeOffset RequestedAtUtc, long Timestamp, int OsBuild, int OsRevision);

    // Keep historical same-window reports readable; only offer a current practical card while
    // the same accepted advice owner still exists. The card conveys no action or comparison authority.
    private PracticalResolutionCard? WorkloadCard()
    {
        var report = _lastBrainReport?.WorkloadResources;
        // Pressure-following evidence belongs to the exact historical Brain attempt, not a
        // later static profile. It is read-only and can remain visible even if the late profile is quiet.
        if (report?.Scope == BrainWorkloadResourceReport.ObservationScope.FollowingCoveredPressurePolls)
            return _lastBrainReport?.WorkloadPracticalCard();
        return _brainAdviceReceipt is { } r && ReferenceEquals(main.Session, r.Owner) &&
            ReferenceEquals(_planSession, r.Owner) && ReferenceEquals(r.Owner.Profile, r.Profile)
            ? _lastBrainReport?.WorkloadPracticalCard() : null;
    }

    private void CancelPendingWorkloadFollowup()
    {
        var cts = Interlocked.Exchange(ref _workloadFollowupCancellation, null);
        try { cts?.Cancel(); } catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
    }

    private WorkloadRequest? TryCreateWorkloadRequest(IWorkloadResourceObservationService? source, MonitoringResult final,
        AnalysisResult? analysis, CancellationTokenSource active)
    {
        if (source is null || analysis is null || !_brainMode || _brainAdviceReceipt is not { } advice ||
            _brainObservation?.PressureCapture?.AttemptConsumed == true ||
            _lastBrainReport is not { Quality: BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds, WorkloadResources: null } report ||
            _brainObservation?.AllowsCurrentConfigurationReview != true ||
            _brainOverallReliability?.HasEarlierStabilityCue == true ||
            _brainHardwareReview?.NextStep is BrainHardwareNextStep.ReviewStability or BrainHardwareNextStep.ReviewCooling ||
            !BrainWorkloadResourceReport.NeedsFollowup(_lastDecision)) return null;
        try
        {
            var owner = advice.Owner;
            var profile = analysis.Profile;
            if (profile is null || !ReferenceEquals(profile, advice.Profile) || profile.Os.Build is <= 0 or > 100_000 ||
                profile.Os.Ubr is < 0 or > 1_000_000 ||
                analysis.Timings is not { Count: <= 64 }) return null;
            var windows = analysis.Timings.Where(t => t is not null && string.Equals(t.Name, "Windows", StringComparison.Ordinal)).Take(2).ToArray();
            if (windows is not [var os] || os.Error is not null || os.Elapsed < TimeSpan.Zero || os.Elapsed > ReviewAge) return null;
            var request = new WorkloadRequest(advice, analysis, final, report, source, InputDigest(owner),
                advice.Clock.GetUtcNow(), advice.Clock.GetTimestamp(), profile.Os.Build, profile.Os.Ubr);
            return CurrentWorkloadContext(request, active) ? request : null;
        }
        catch (Exception ex) when (WorkloadContextError(ex)) { return null; }
    }

    private static bool WorkloadContextError(Exception ex) => ex is ArgumentException or InvalidOperationException or NullReferenceException
        or System.Text.Json.JsonException or NotSupportedException or OverflowException or IndexOutOfRangeException;

    private bool CurrentWorkloadContext(WorkloadRequest r, CancellationTokenSource active)
    {
        var owner = r.Advice.Owner; var profile = r.Advice.Profile;
        if (_shutdown || active.IsCancellationRequested || !ReferenceEquals(_active, active) || !_brainMode ||
            !ReferenceEquals(_brainAdviceReceipt, r.Advice) || !ReferenceEquals(main.Session, owner) ||
            !ReferenceEquals(_planSession, owner) || !ReferenceEquals(owner.Profile, profile) ||
            !ReferenceEquals(r.Analysis.Profile, profile) || !ReferenceEquals(owner.Findings, r.Analysis.Findings) ||
            !ReferenceEquals(_lastMonitoring, r.Final) || !ReferenceEquals(_lastBrainReport, r.Report) ||
            !ReferenceEquals(main.Services.WorkloadResourceObservation, r.Source) ||
            !owner.MonitoringReviewOnly || owner.AutoMode || owner.Maximum || owner.AutomaticApplyPending ||
            owner.Stage >= SessionStage.Applied || owner.Outcome == SessionOutcome.RolledBack ||
            !main.CanPrepareMonitoringPlan(owner) ||
            profile.Os is null || profile.Os.Build != r.OsBuild || profile.Os.Ubr != r.OsRevision)
            return false;
        try
        {
            var clock = main.Services.MonitoringClock;
            if (!ReferenceEquals(clock, r.Advice.Clock)) return false;
            var now = clock.GetUtcNow();
            var utcAge = now - r.Advice.AcceptedAtUtc;
            var monotonicAge = clock.GetElapsedTime(r.Advice.Timestamp, clock.GetTimestamp());
            return utcAge >= TimeSpan.Zero && utcAge <= ReviewAge && monotonicAge >= TimeSpan.Zero && monotonicAge <= ReviewAge &&
                (utcAge - monotonicAge).Duration() <= ClockTolerance &&
                profile.CollectedAt >= r.Final.EndedUtc && profile.CollectedAt <= r.RequestedAtUtc &&
                now - profile.CollectedAt <= ReviewAge && r.RequestedAtUtc >= r.Final.EndedUtc &&
                r.RequestedAtUtc - r.Final.EndedUtc <= ReviewAge && CanMatchDigest(owner, r.Digest);
        }
        catch (Exception ex) when (WorkloadContextError(ex)) { return false; }
    }

    /// <summary>One cooperative bounded read. False means its original accepted context no longer
    /// exists; the caller must keep only the independent monitoring result, without the stale owner.</summary>
    private async Task<bool> ReadWorkloadFollowupAsync(WorkloadRequest r, CancellationTokenSource active)
    {
        if (!CurrentWorkloadContext(r, active)) return false;
        var child = CancellationTokenSource.CreateLinkedTokenSource(active.Token);
        _workloadFollowupCancellation = child;
        StatusText = "Отдельно проверяю ресурсы известных групп приложений…";
        RemainingText = "Короткий опрос без изменения настроек.";
        Task<WorkloadResourceEvidence?>? task = null;
        WorkloadResourceEvidence? raw = null;
        bool timedOut = false;
        try
        {
            // Retain the exact source agreed before the original Brain run. Keep even a
            // synchronously blocking implementation off the dispatcher and do not retry.
            task = Task.Run(() =>
            {
                child.Token.ThrowIfCancellationRequested();
                return r.Source.ReadAsync(r.OsBuild, r.OsRevision, child.Token);
            }, CancellationToken.None);
            raw = await task.WaitAsync(WorkloadFollowupBudget, child.Token);
        }
        catch (TimeoutException)
        {
            timedOut = true;
            try { child.Cancel(); } catch (AggregateException) { }
        }
        catch (OperationCanceledException) when (child.IsCancellationRequested) { }
        catch (Exception) { /* optional source failure, never raw exception text */ }
        finally
        {
            if (ReferenceEquals(_workloadFollowupCancellation, child)) _workloadFollowupCancellation = null;
            // A native call can return later. It has no publication continuation; keep its linked
            // token alive until it actually finishes and observe its eventual failure.
            if (task is null) child.Dispose();
            else _ = task.ContinueWith(t => { _ = t.Exception; child.Dispose(); }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        if (!CurrentWorkloadContext(r, active)) return false;
        try
        {
            var now = r.Advice.Clock.GetUtcNow();
            var elapsed = r.Advice.Clock.GetElapsedTime(r.Timestamp, r.Advice.Clock.GetTimestamp());
            bool clockUncertain = elapsed < TimeSpan.Zero || (now - r.RequestedAtUtc - elapsed).Duration() > ClockTolerance;
            var receipt = BrainWorkloadResourceReport.Capture(raw, r.Final, r.RequestedAtUtc, now, timedOut, clockUncertain);
            _lastBrainReport = r.Report.WithWorkloadResources(receipt);
        }
        catch (Exception ex) when (WorkloadContextError(ex)) { return false; }
        return true;
    }
}
