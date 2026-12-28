using System.Text.Json.Serialization;
using Opti.Core.Stutter;

namespace Opti.Measure.Capture;

/// <summary>Selected-stream observations, available only for an explicitly pinned Game/Application fixture.</summary>
public sealed class ReplayTargetEvidence
{
    internal ReplayTargetEvidence(ReplayStreamIdentity requestedStream, long frequency, int activeObservations,
        int otherObservations, int excludedObservations, int droppedIntervals, IReadOnlyList<ReplayPresentInterval> intervals)
        => (RequestedStream, Frequency, ActiveObservations, OtherObservations, ExcludedObservations, DroppedIntervals, Intervals)
            = (requestedStream, frequency, activeObservations, otherObservations, excludedObservations, droppedIntervals, intervals);

    // Only the local consumer may inspect identity; never serialize a PID, creation token or chain token here.
    [JsonIgnore] public ReplayStreamIdentity RequestedStream { get; }
    public long Frequency { get; }
    public int ActiveObservations { get; }
    public int OtherObservations { get; }
    public int ExcludedObservations { get; }
    public int DroppedIntervals { get; }
    public IReadOnlyList<ReplayPresentInterval> Intervals { get; }
}

/// <summary>Deliberately not a MeasurementRun. No native source, FPS, causal verdict or action output.</summary>
public sealed class ReplayCaptureEvidence
{
    internal ReplayCaptureEvidence(ReplayMode mode, ReplayStatus status, ReplayIssue issues, int observations,
        long rejectedByLimit, ReplayCompletion completion, ReplayTargetEvidence? target)
        => (Mode, Status, Issues, Observations, RejectedByLimit, Completion, Target)
            = (mode, status, issues, observations, rejectedByLimit, completion, target);

    public string Kind => "opti-offline-capture-replay";
    public ReplayMode Mode { get; }
    /// <summary>CompleteReplay means checks over delivered fixture observations passed, not continuous focused coverage.</summary>
    public ReplayStatus Status { get; }
    public ReplayIssue Issues { get; }
    public int Observations { get; }
    /// <summary>Only deliveries actually rejected after the input cap, not an estimate of unseen events.</summary>
    public long RejectedByLimit { get; }
    public ReplayCompletion Completion { get; }
    public ReplayTargetEvidence? Target { get; }
    public bool IsComparable => false;
    public bool IsNativeCapture => false;
}

/// <summary>
/// Serial, synchronous collector for bounded normalized replay fixtures. The caller must stop delivering when
/// TryRecord returns false and independently report source completion. It neither owns nor starts/stops a native
/// trace, never resolves a PID, and never turns a replay into a causal diagnosis or real measurement.
/// </summary>
public sealed class CaptureReplayCollector
{
    public const int MaximumObservations = 1_000_000;
    public const int MaximumIntervals = 100_000;
    public const int MaximumWindowSeconds = 900;

    private readonly ReplayCaptureRequest _request;
    private readonly List<ReplayPresentInterval> _intervals = new();
    private ReplayIssue _issues;
    private bool _finished, _targetReplaced;
    private int _observations, _active, _other, _excluded, _droppedIntervals;
    private long _rejectedByLimit;
    private long? _lastSequence, _lastTick, _previousActive, _firstActive, _lastActive;

    public CaptureReplayCollector(ReplayCaptureRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Mode is not (ReplayMode.Game or ReplayMode.Application or ReplayMode.MonitorAll)
            || request.Mode == ReplayMode.MonitorAll && request.SelectedStream is not null
            || request.Mode != ReplayMode.MonitorAll && request.SelectedStream is not { IsValid: true })
            throw new ArgumentException("Target mode requires exactly one valid pinned stream; MonitorAll requires none.", nameof(request));
        if (!request.Clock.IsValid || request.StartTick < 0 || request.EndTick <= request.StartTick
            || (request.EndTick - request.StartTick) / (decimal)request.Clock.Frequency > MaximumWindowSeconds
            || request.BoundaryToleranceTicks <= 0 || request.BoundaryToleranceTicks > (request.EndTick - request.StartTick) / 2
            || request.MaxObservations is < 1 or > MaximumObservations || request.MaxIntervals is < 1 or > MaximumIntervals)
            throw new ArgumentException("Invalid or unbounded replay window, clock or capacity.", nameof(request));
        _request = request;
    }

    public void Cancel()
    {
        RequireOpen();
        Flag(ReplayIssue.Cancelled);
    }

    /// <summary>True means the collector will accept another delivery, not that this observation supplied an interval.</summary>
    public bool TryRecord(ReplayObservation observation, CancellationToken cancellationToken = default)
    {
        RequireOpen();
        if (cancellationToken.IsCancellationRequested) Flag(ReplayIssue.Cancelled);
        if ((_issues & ReplayIssue.Cancelled) != 0) return false;
        if (_observations >= _request.MaxObservations)
        {
            Flag(ReplayIssue.InputLimit);
            if (_rejectedByLimit != long.MaxValue) _rejectedByLimit++;
            return false;
        }
        _observations++;

        // MonitorAll counts delivered observations only; never choose a target or compute a frame interval.
        if (_request.Mode == ReplayMode.MonitorAll)
        {
            CheckTime(observation);
            return true;
        }
        RecordTarget(observation, _request.SelectedStream!.Value);
        return true;
    }

    private void RecordTarget(ReplayObservation observation, ReplayStreamIdentity requested)
    {
        // A verified replacement invalidates the pinned lifetime even if that new process has no usable stream.
        if (observation.Stream is { } reported && reported.Process.IsValid
            && reported.Process.Pid == requested.Process.Pid && reported.Process != requested.Process)
        {
            _targetReplaced = true;
            Exclude(ReplayIssue.TargetIdentityChanged);
            return;
        }
        if (observation.Stream is not { IsValid: true } stream)
        {
            Exclude(ReplayIssue.UnverifiedIdentity);
            return;
        }
        if (stream != requested) { _other++; return; }
        if (_targetReplaced) { Exclude(ReplayIssue.TargetIdentityChanged); return; }
        if (!CheckTime(observation)) { _excluded++; BreakInterval(); return; }
        long tick = observation.Tick!.Value;
        if (observation.Sequence is not >= 0)
        {
            Exclude(ReplayIssue.InvalidSequence);
            return;
        }
        long sequence = observation.Sequence.Value;

        if (_lastSequence is { } lastSequence && _lastTick is { } lastTick)
        {
            if (sequence == lastSequence || tick == lastTick)
            {
                Exclude(ReplayIssue.DuplicateObservation);
                return;
            }
            if (sequence < lastSequence || tick < lastTick)
            {
                Exclude(ReplayIssue.TimelineRegression);
                return;
            }
            // Nonnegative increasing ordinals: subtraction cannot overflow.
            if (sequence - lastSequence != 1)
            {
                Flag(ReplayIssue.SequenceGap);
                BreakInterval();
            }
        }
        _lastSequence = sequence;
        _lastTick = tick;
        if (observation.Activity != ReplayActivity.ActiveFocused)
        {
            Exclude(observation.Activity is ReplayActivity.Inactive or ReplayActivity.Unfocused
                ? ReplayIssue.InactiveContext : ReplayIssue.UnknownContext);
            return;
        }

        _firstActive ??= tick;
        _lastActive = tick;
        _active++;
        if (_previousActive is { } previous)
        {
            if (_intervals.Count == _request.MaxIntervals)
            {
                Flag(ReplayIssue.IntervalLimit);
                _droppedIntervals++;
            }
            else _intervals.Add(new(previous - _request.StartTick, tick - _request.StartTick));
        }
        _previousActive = tick;
    }

    private bool CheckTime(ReplayObservation observation)
    {
        if (observation.Clock != _request.Clock) { Flag(ReplayIssue.ClockMismatch); return false; }
        if (observation.Tick is not >= 0) { Flag(ReplayIssue.InvalidTimestamp); return false; }
        if (observation.Tick < _request.StartTick || observation.Tick >= _request.EndTick)
        {
            Flag(ReplayIssue.OutsideWindow);
            return false;
        }
        return true;
    }

    private void Flag(ReplayIssue issue) => _issues |= issue;
    private void BreakInterval() => _previousActive = null;
    private void Exclude(ReplayIssue issue) { Flag(issue); _excluded++; BreakInterval(); }
    private void RequireOpen()
    {
        if (_finished) throw new InvalidOperationException("Replay has already been completed.");
    }

    /// <summary>One immutable descriptive result. Independent completion reports cannot erase collector-side losses.</summary>
    public ReplayCaptureEvidence Complete(ReplayCompletion completion, CancellationToken cancellationToken = default)
    {
        RequireOpen();
        _finished = true;
        if (cancellationToken.IsCancellationRequested) Flag(ReplayIssue.Cancelled);
        // Invalid reports remain unknown; neither an unknown nullable loss count nor failure implies measured zero.
        completion = new(Enum.IsDefined(completion.End) ? completion.End : ReplayEnd.Unreported,
            Enum.IsDefined(completion.Stop) ? completion.Stop : ReplayConfirmation.Unreported,
            Enum.IsDefined(completion.Drain) ? completion.Drain : ReplayConfirmation.Unreported,
            completion.SourceDroppedObservations >= 0 ? completion.SourceDroppedObservations : null);
        if (completion.End == ReplayEnd.Cancelled) Flag(ReplayIssue.Cancelled);
        if (completion.End != ReplayEnd.Exhausted) Flag(ReplayIssue.SourceEndUnconfirmed);
        if (completion.Stop != ReplayConfirmation.Confirmed) Flag(ReplayIssue.StopUnconfirmed);
        if (completion.Drain != ReplayConfirmation.Confirmed) Flag(ReplayIssue.DrainUnconfirmed);
        if (completion.SourceDroppedObservations is null) Flag(ReplayIssue.SourceLossUnknown);
        else if (completion.SourceDroppedObservations > 0) Flag(ReplayIssue.SourceReportedLoss);

        ReplayTargetEvidence? target = null;
        if (_request.SelectedStream is { } stream)
        {
            if (_firstActive is { } first && _lastActive is { } last
                && (first - _request.StartTick > _request.BoundaryToleranceTicks
                    || _request.EndTick - last > _request.BoundaryToleranceTicks))
                Flag(ReplayIssue.WindowNotCovered);
            target = new(stream, _request.Clock.Frequency, _active, _other, _excluded, _droppedIntervals,
                Array.AsReadOnly(_intervals.ToArray()));
        }
        bool hasData = target is null ? _observations > 0 : target.Intervals.Count > 0;
        var status = (_issues & ReplayIssue.Cancelled) != 0 ? ReplayStatus.CancelledReplay
            : _issues != ReplayIssue.None ? ReplayStatus.PartialReplay
            : hasData ? ReplayStatus.CompleteReplay : ReplayStatus.NoEligibleData;
        return new(_request.Mode, status, _issues, _observations, _rejectedByLimit, completion, target);
    }
}
