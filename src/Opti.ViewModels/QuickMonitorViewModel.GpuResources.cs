using Opti.Analysis;
using Opti.Native;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class QuickMonitorViewModel
{
    private CancellationTokenSource? _gpuFollowupCancellation, _gpuAttemptedActive;
    private static readonly TimeSpan GpuFollowupBudget = TimeSpan.FromSeconds(4);
    private sealed record GpuRequest(BrainAdviceReceipt Advice, AnalysisResult Analysis, MonitoringResult Final,
        BrainMonitoringReport Report, ReliabilityResult? Reliability, BrainObservationResult Observation,
        BrainReliabilitySummary? Overall, BrainHardwareReviewResult Hardware, DiagnosticDecisionResult Decision,
        IGpuResourceObservationService Source, byte[] Digest, DateTimeOffset RequestedAtUtc, long Timestamp,
        int OsBuild, int OsRevision);

    private void CancelPendingGpuFollowup()
    {
        var child = Interlocked.Exchange(ref _gpuFollowupCancellation, null);
        try { child?.Cancel(); } catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
    }

    // 'source' is the exact optional service captured and disclosed by the original Brain consent,
    // not a newly discovered capability. Create only after any earlier report attachment (e.g. workload).
    private GpuRequest? TryCreateGpuRequest(IGpuResourceObservationService? source, MonitoringResult final,
        AnalysisResult? analysis, CancellationTokenSource active)
    {
        if (source is null || analysis is null || ReferenceEquals(_gpuAttemptedActive, active) || !_brainMode ||
            _brainAdviceReceipt is not { } advice || _brainHardwareReview is not { } hardware || _lastDecision is not { } decision ||
            _lastBrainReport is not { Quality: BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds } report ||
            _brainObservation is not { AllowsCurrentConfigurationReview: true } observation ||
            _brainOverallReliability?.HasEarlierStabilityCue == true || _brainOverallReliability?.Coverage == BrainReliabilityCoverage.Invalid)
            return null;
        try
        {
            var owner = advice.Owner;
            var profile = analysis.Profile;
            if (profile is null || !ReferenceEquals(profile, advice.Profile) || profile.Os is not { Build: >= 19041 and <= 100_000, Ubr: >= 0 and <= 1_000_000 } ||
                analysis.Timings is not { Count: > 0 and <= 64 } timings || profile.CollectorErrors is not { Count: <= 256 } errors)
                return null;
            bool CollectorOk(string name)
            {
                var rows = timings.Where(t => t is not null && string.Equals(t.Name, name, StringComparison.Ordinal)).Take(2).ToArray();
                return rows is [var row] && row.Error is null && row.Elapsed >= TimeSpan.Zero && row.Elapsed <= ReviewAge &&
                    !errors.Any(e => e is null || e.StartsWith(name + ":", StringComparison.Ordinal) || e.StartsWith(name + " ", StringComparison.Ordinal));
            }
            if (!CollectorOk("Windows") || !CollectorOk("Видеокарты и экраны")) return null;
            var now = advice.Clock.GetUtcNow();
            var request = new GpuRequest(advice, analysis, final, report, _lastReliability, observation,
                _brainOverallReliability, hardware, decision, source, InputDigest(owner), now, advice.Clock.GetTimestamp(), profile.Os.Build, profile.Os.Ubr);
            return CurrentGpuContext(request, active) ? request : null;
        }
        catch (Exception ex) when (GpuContextError(ex)) { return null; }
    }

    private static bool GpuContextError(Exception ex) => ex is ArgumentException or InvalidOperationException or NullReferenceException
        or System.Text.Json.JsonException or NotSupportedException or OverflowException or IndexOutOfRangeException;

    private bool CurrentGpuContext(GpuRequest r, CancellationTokenSource active)
    {
        try
        {
            var owner = r.Advice.Owner; var profile = r.Advice.Profile;
            if (_shutdown || active.IsCancellationRequested || !ReferenceEquals(_active, active) || !_brainMode ||
                !ReferenceEquals(_brainAdviceReceipt, r.Advice) || !ReferenceEquals(main.Session, owner) ||
                !ReferenceEquals(_planSession, owner) || !ReferenceEquals(owner.Profile, profile) ||
                !ReferenceEquals(r.Analysis.Profile, profile) || !ReferenceEquals(owner.Findings, r.Analysis.Findings) ||
                !ReferenceEquals(_lastMonitoring, r.Final) || !ReferenceEquals(_lastBrainReport, r.Report) ||
                !ReferenceEquals(_lastReliability, r.Reliability) || !ReferenceEquals(r.Observation.LastWindow, r.Final) ||
                !ReferenceEquals(_brainObservation, r.Observation) || !ReferenceEquals(_brainOverallReliability, r.Overall) ||
                !ReferenceEquals(_brainHardwareReview, r.Hardware) || !ReferenceEquals(_lastDecision, r.Decision) ||
                !ReferenceEquals(main.Services.GpuResourceObservation, r.Source) ||
                !owner.MonitoringReviewOnly || owner.AutoMode || owner.Maximum || owner.AutomaticApplyPending ||
                owner.Stage != SessionStage.Analyzed || owner.Outcome != SessionOutcome.Unknown || owner.RebootRequired || owner.ResumeSuppressedByRollback ||
                owner.FailedFixes is not { Count: 0 } || owner.AppliedFixIds is not { Count: 0 } || owner.AbTests is not { Count: 0 } ||
                !main.CanPrepareMonitoringPlan(owner) || profile.Os is null || profile.Os.PendingReboot == true ||
                profile.Os.Build != r.OsBuild || profile.Os.Ubr != r.OsRevision)
                return false;
            var clock = main.Services.MonitoringClock;
            if (!ReferenceEquals(clock, r.Advice.Clock)) return false;
            var now = clock.GetUtcNow();
            var utcAge = now - r.Advice.AcceptedAtUtc;
            var monoAge = clock.GetElapsedTime(r.Advice.Timestamp, clock.GetTimestamp());
            return utcAge >= TimeSpan.Zero && utcAge <= ReviewAge && monoAge >= TimeSpan.Zero && monoAge <= ReviewAge &&
                (utcAge - monoAge).Duration() <= ClockTolerance && profile.CollectedAt >= r.Final.EndedUtc &&
                profile.CollectedAt <= r.RequestedAtUtc && now - profile.CollectedAt <= ReviewAge && r.RequestedAtUtc >= r.Final.EndedUtc &&
                r.RequestedAtUtc - r.Final.EndedUtc <= ReviewAge && CanMatchDigest(owner, r.Digest) &&
                BrainGpuResourceReport.NeedsFollowup(r.Decision, r.Hardware, r.Final, r.Reliability, now);
        }
        catch (Exception ex) when (GpuContextError(ex)) { return false; }
    }

    /// <summary>One separate observation with a four-second wait ceiling. No late result or new
    /// read on timeout/owner replacement. Caller attaches the returned immutable receipt only on
    /// OwnerAccepted and clears its stale config review if false.</summary>
    private async Task<(bool OwnerAccepted, BrainGpuResourceReport? Receipt)> ReadGpuFollowupAsync(GpuRequest r, CancellationTokenSource active)
    {
        if (!CurrentGpuContext(r, active)) return (false, null);
        if (ReferenceEquals(_gpuAttemptedActive, active)) return (true, null);
        _gpuAttemptedActive = active;
        var child = CancellationTokenSource.CreateLinkedTokenSource(active.Token);
        _gpuFollowupCancellation = child;
        StatusText = "Отдельно проверяю память видеоадаптеров…";
        RemainingText = "До четырёх секунд, без изменения настроек.";
        Task<GpuAdapterMemoryObservation>? task = null;
        GpuAdapterMemoryObservation? raw = null;
        bool timedOut = false;
        try
        {
            task = Task.Run(() => { child.Token.ThrowIfCancellationRequested(); return r.Source.ReadAsync(child.Token); }, CancellationToken.None);
            raw = await task.WaitAsync(GpuFollowupBudget, child.Token);
        }
        catch (TimeoutException)
        {
            timedOut = true;
            try { child.Cancel(); } catch (AggregateException) { }
        }
        catch (OperationCanceledException) when (child.IsCancellationRequested) { }
        catch (Exception) { raw = GpuAdapterMemoryObservation.Failed(); }
        finally
        {
            if (ReferenceEquals(_gpuFollowupCancellation, child)) _gpuFollowupCancellation = null;
            if (task is null) child.Dispose();
            else _ = task.ContinueWith(t => { _ = t.Exception; child.Dispose(); }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        if (!CurrentGpuContext(r, active)) return (false, null);
        try
        {
            var now = r.Advice.Clock.GetUtcNow();
            var elapsed = r.Advice.Clock.GetElapsedTime(r.Timestamp, r.Advice.Clock.GetTimestamp());
            bool clockUncertain = elapsed < TimeSpan.Zero || (now - r.RequestedAtUtc - elapsed).Duration() > ClockTolerance;
            var receipt = BrainGpuResourceReport.Capture(raw, r.Final, r.RequestedAtUtc, now, timedOut || elapsed > GpuFollowupBudget, clockUncertain);
            return (true, receipt);
        }
        catch (Exception ex) when (GpuContextError(ex)) { return (false, null); }
    }
}
