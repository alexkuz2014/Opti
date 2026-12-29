using Opti.Native;

namespace Opti.Workflow.Monitoring;

/// <summary>Same original consent/run lifetime. The OS build is current platform information;
// revision is intentionally unknown until the independent static profile exists.</summary>
public sealed record BrainPressureCaptureRequest(IWorkloadResourceObservationService Source, int OsBuild,
    CancellationToken OwnerLifetimeToken);

public interface IBrainPressureMonitoringService : IBrainMonitoringService
{
    Task<BrainObservationResult> RunBrainWithPressureAsync(BrainObservationBudget budget, BrainPressureCaptureRequest request,
        IProgress<BrainObservationProgress>? progress = null, CancellationToken cancellationToken = default);
}

public enum BrainPressureCaptureState { NotTriggered, Accepted, Unavailable, LateDiscarded, UnconfirmedWindow, ContextCancelled }

/// <summary>Only fixed global values from the triggering covered poll and a bounded preceding
/// three-slot ledger; the subsequent process observation is not the same poll or a peak attribution.</summary>
public sealed record BrainPressureTrigger(DateTimeOffset WindowStartedUtc, DateTimeOffset? WindowEndedUtc,
    DateTimeOffset TriggeredAtUtc, int FirstSlot, int TriggerSlot, int CoveredPolls, int CpuPressurePolls,
    int MemoryPressurePolls, int PageInputCoveredPolls, int PressureAndPageInputPolls, double CpuPercent, double RamUsedPercent,
    double CommitUsedPercent, double? PagesInputPerSecond, double? AvailableMemoryMiB);

/// <summary>One attempt disposition, sealed by the actual accepted Brain window; no raw process identity.
/// Uncompleted reads have no retained values and never authorize a second post-run read.</summary>
public sealed class BrainPressureCaptureResult
{
    internal BrainPressureCaptureResult(BrainPressureCaptureState state, bool attemptConsumed, BrainPressureTrigger? trigger = null,
        MonitoringResult? sourceWindow = null, WorkloadResourceEvidence? evidence = null,
        DateTimeOffset? requestedUtc = null, DateTimeOffset? completedUtc = null)
        => (State, AttemptConsumed, Trigger, SourceWindow, Evidence, RequestedUtc, CompletedUtc) =
            (state, attemptConsumed, trigger, sourceWindow, evidence, requestedUtc, completedUtc);
    public BrainPressureCaptureState State { get; }
    public bool AttemptConsumed { get; }
    public BrainPressureTrigger? Trigger { get; }
    internal MonitoringResult? SourceWindow { get; }
    internal WorkloadResourceEvidence? Evidence { get; }
    internal DateTimeOffset? RequestedUtc { get; }
    internal DateTimeOffset? CompletedUtc { get; }
    internal static BrainPressureCaptureResult Cancelled() => new(BrainPressureCaptureState.ContextCancelled, true);
}

/// <summary>Pure small accepted-slot gate and one-shot asynchronous read coordinator. Only the
/// monitoring runner calls it; no awaiting or native process enumeration on the polling path.
/// A completed source window and the entire run must remain valid to release the receipt.</summary>
internal sealed class BrainPressureCaptureCoordinator(TimeProvider clock, BrainPressureCaptureRequest request,
    CancellationToken runToken) : IDisposable
{
    private const int CoveredPolls = 3;
    private const double CpuReviewPercent = 85; // consistent with DEC/Congestion Radar review threshold
    private static readonly TimeSpan SeparationBudget = TimeSpan.FromSeconds(9), ClockTolerance = TimeSpan.FromSeconds(1);
    internal sealed record Window(DateTimeOffset StartedUtc, long StartedAt);
    private sealed record Poll(int Index, DateTimeOffset At, double Cpu, double Ram, double Commit, double? Pages, double? AvailableMiB);
    private sealed record Acquisition(WorkloadResourceEvidence? Evidence, DateTimeOffset RequestedUtc, DateTimeOffset CompletedUtc, bool TimingValid);
    private readonly Queue<Poll> _recent = new(CoveredPolls);
    private Window? _activeWindow, _triggerWindow;
    private BrainPressureTrigger? _trigger;
    private long _triggerTimestamp;
    private CancellationTokenSource? _capture;
    private Task<Acquisition>? _task;
    private Task? _cancelTask;
    private MonitoringResult? _returnedWindow, _acceptedWindow;
    private bool _lateDiscarded, _gateFailed;

    // Internal lifecycle receipt allows deterministic fake clocks to coordinate without
    // any production poll awaiting this task.
    internal Task? PendingCapture => _task;
    private bool ContextCancelled => runToken.IsCancellationRequested || request.OwnerLifetimeToken.IsCancellationRequested;
    internal Window BeginWindow(DateTimeOffset start, long ticks)
    {
        _recent.Clear();
        return _activeWindow = new Window(start, ticks);
    }

    internal void Observe(Window window, int slot, MonitoringSample sample, DateTimeOffset completedUtc, long completedAt)
    {
        if (_task is not null || _gateFailed || ContextCancelled || !ReferenceEquals(window, _activeWindow) ||
            request.OsBuild is <= 0 or > 100_000) return;
        bool Read(MonitoringMetric m, out double value)
        {
            var r = sample[m];
            value = r.Value.GetValueOrDefault();
            return r.Availability == MonitoringAvailability.Available && r.Value.HasValue &&
                MetricAccumulator.IsValidValue(m, value) && value <= 1e15;
        }
        var elapsed = clock.GetElapsedTime(window.StartedAt, completedAt);
        var due = MonitoringRunner.Interval * slot;
        if (window.StartedUtc.UtcDateTime.Year is < 2000 or > 2100 || completedUtc < window.StartedUtc ||
            slot is < 0 or >= 60 || elapsed < due || elapsed > due + MonitoringRunner.Interval ||
            (completedUtc - window.StartedUtc - elapsed).Duration() > ClockTolerance ||
            !Read(MonitoringMetric.CpuPercent, out var cpu) || !Read(MonitoringMetric.MemoryUsedPercent, out var ram) ||
            !Read(MonitoringMetric.CommitUsedPercent, out var commit))
        {
            _recent.Clear();
            return;
        }
        if (_recent.Count > 0 && (slot != _recent.Last().Index + 1 || completedUtc <= _recent.Last().At)) _recent.Clear();
        if (_recent.Count == CoveredPolls) _recent.Dequeue();
        double? available = Read(MonitoringMetric.MemoryAvailableMiB, out var mib) && mib <= 1_000_000_000 ? mib : null;
        // Missing optional page-input evidence does not erase the covered CPU/RAM/commit sequence.
        // Count only actual valid page-input readings, and never replace absent pages with zero.
        double? pages = Read(MonitoringMetric.MemoryPagesInputPerSecond, out var pageInput) ? pageInput : null;
        _recent.Enqueue(new(slot, completedUtc, cpu, ram, commit, pages, available));
        if (_recent.Count != CoveredPolls || TimeSpan.FromMinutes(5) - elapsed < SeparationBudget) return;
        int cpuHigh = _recent.Count(p => p.Cpu >= CpuReviewPercent);
        int memoryHigh = _recent.Count(p => MemoryReadEvidence.Pressure(p.Ram, p.Commit));
        if (!(cpu >= CpuReviewPercent && cpuHigh >= 2) && !(MemoryReadEvidence.Pressure(ram, commit) && memoryHigh >= 2)) return;
        int pageCovered = _recent.Count(p => p.Pages.HasValue);
        int joint = _recent.Count(p => MemoryReadEvidence.Pressure(p.Ram, p.Commit) && p.Pages is > 0);
        _trigger = new(window.StartedUtc, null, completedUtc, _recent.Peek().Index, slot,
            CoveredPolls, cpuHigh, memoryHigh, pageCovered, joint, cpu, ram, commit, pages, available);
        _triggerWindow = window;
        _triggerTimestamp = completedAt;
        _recent.Clear();
        _capture = CancellationTokenSource.CreateLinkedTokenSource(runToken, request.OwnerLifetimeToken);
        _capture.CancelAfter(SeparationBudget);
        var token = _capture.Token;
        // The only native-capable call is on a distinct asynchronous worker. Even a source
        // that synchronously blocks before returning its task never blocks this poll.
        _task = Task.Run(() => AcquireAsync(token), CancellationToken.None);
    }

    private async Task<Acquisition> AcquireAsync(CancellationToken token)
    {
        var requested = clock.GetUtcNow();
        var started = clock.GetTimestamp();
        var trigger = _trigger!.TriggeredAtUtc;
        var dispatch = clock.GetElapsedTime(_triggerTimestamp, started);
        if (token.IsCancellationRequested || requested < trigger || requested - trigger > ClockTolerance ||
            dispatch < TimeSpan.Zero || dispatch > ClockTolerance || (requested - trigger - dispatch).Duration() > ClockTolerance)
            return new(null, requested, requested, false);
        WorkloadResourceEvidence? result = null;
        try
        {
            token.ThrowIfCancellationRequested();
            // The late static profile is NOT evidence about this moment. UBR=0 conservatively
            // leaves private-resident EX2 unavailable on builds whose exact update is unknown.
            result = await request.Source.ReadAsync(request.OsBuild, 0, token).ConfigureAwait(false);
        }
        catch (Exception) { /* fixed unavailable state only */ }
        var completed = clock.GetUtcNow();
        var elapsed = clock.GetElapsedTime(started);
        bool valid = !token.IsCancellationRequested && completed >= requested && completed - requested <= SeparationBudget &&
            elapsed >= TimeSpan.Zero && elapsed <= SeparationBudget && (completed - requested - elapsed).Duration() <= ClockTolerance;
        return new(valid ? result : null, requested, completed, valid);
    }

    internal void FailClosed()
    {
        _gateFailed = true;
        _recent.Clear();
        CancelWithoutWaiting();
    }

    internal void RecordWindowResult(Window window, MonitoringResult result)
    {
        if (!ReferenceEquals(window, _triggerWindow)) return;
        _returnedWindow = result;
        if (_task is not { IsCompletedSuccessfully: true })
        {
            // The workload sample must finish inside its own triggering window; no late
            // result can be recovered in a later window or by waiting at session completion.
            _lateDiscarded = true;
            CancelWithoutWaiting();
        }
    }

    internal void ConfirmAcceptedWindow(MonitoringResult result)
    {
        if (ReferenceEquals(result, _returnedWindow)) _acceptedWindow = result;
    }

    internal BrainPressureCaptureResult Complete(BrainObservationResult run)
    {
        if (ContextCancelled || run.Reason is BrainObservationReason.Cancelled or BrainObservationReason.InvalidWindow or
            BrainObservationReason.TimedOut or BrainObservationReason.ProviderUnavailable)
            return BrainPressureCaptureResult.Cancelled();
        if (_gateFailed) return new(BrainPressureCaptureState.UnconfirmedWindow, true);
        if (_task is null) return new(BrainPressureCaptureState.NotTriggered, false);
        var w = _acceptedWindow;
        var trigger = _trigger;
        if (w is null || trigger is null || w.Cancelled || trigger.WindowStartedUtc != w.StartedUtc ||
            run.OverallStartedUtc is not DateTimeOffset start || run.OverallEndedUtc is not DateTimeOffset end ||
            run.LastWindow is null || end != run.LastWindow.EndedUtc || w.StartedUtc < start || w.EndedUtc > end ||
            trigger.TriggeredAtUtc < w.StartedUtc || trigger.TriggeredAtUtc >= w.EndedUtc)
            return new(BrainPressureCaptureState.UnconfirmedWindow, true);
        trigger = trigger with { WindowEndedUtc = w.EndedUtc };
        if (_lateDiscarded || !_task.IsCompletedSuccessfully)
            return new(BrainPressureCaptureState.LateDiscarded, true, trigger, w);
        var returned = _task.Result; // already successfully completed, never waits for a source
        if (!returned.TimingValid || returned.Evidence is not { } raw || returned.RequestedUtc < trigger.TriggeredAtUtc ||
            returned.CompletedUtc > w.EndedUtc)
            return new(BrainPressureCaptureState.Unavailable, true, trigger, w);
        bool measured = raw.State is WorkloadResourceState.CompleteInitialCohort or WorkloadResourceState.Partial;
        if (measured && (raw.StartedUtc is not DateTimeOffset rawStart || raw.EndedUtc is not DateTimeOffset rawEnd ||
            rawStart < returned.RequestedUtc || rawStart - trigger.TriggeredAtUtc > TimeSpan.FromSeconds(2) ||
            rawEnd < rawStart || rawEnd > returned.CompletedUtc))
            return new(BrainPressureCaptureState.Unavailable, true, trigger, w);
        return new(measured ? BrainPressureCaptureState.Accepted : BrainPressureCaptureState.Unavailable, true, trigger, w,
            raw, returned.RequestedUtc, returned.CompletedUtc);
    }

    private void CancelWithoutWaiting()
    {
        if (_capture is { } cts)
            _ = (_cancelTask ??= cts.CancelAsync()).ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public void Dispose()
    {
        if (_capture is not { } cts) return;
        _capture = null;
        // Keep the linked token alive until even an uncooperative source returns. Neither
        // native cleanup nor linked-token callbacks re-enter/stop a future polling window.
        var cancel = _cancelTask ??= cts.CancelAsync();
        var read = (Task?)_task ?? Task.CompletedTask;
        _ = Task.WhenAll(cancel, read).ContinueWith(t => { _ = t.Exception; cts.Dispose(); }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
