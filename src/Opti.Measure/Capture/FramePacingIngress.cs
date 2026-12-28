using System.Text.Json.Serialization;
using Opti.Core.Stutter;

namespace Opti.Measure.Capture;

public enum FramePacingIngressDelivery { Accepted, AcceptedIncomplete, IgnoredOtherStream, Rejected, LimitReached, Cancelled, Closed, Unavailable }
public enum FramePacingIngressState { Unavailable, Partial, Cancelled, FrozenCandidate }

[Flags]
public enum FramePacingIngressIssue
{
    None = 0,
    ScopeUnavailable = 1 << 0,
    SelectedStreamUnverified = 1 << 1,
    InputLimit = 1 << 2,
    IdentityUnverified = 1 << 3,
    TargetIdentityChanged = 1 << 4,
    ClockMismatch = 1 << 5,
    TimestampUnverified = 1 << 6,
    SequenceUnverified = 1 << 7,
    ActivityUnconfirmed = 1 << 8,
    ActivityInvalid = 1 << 9,
    Cancelled = 1 << 10,
    CompletionUnconfirmed = 1 << 11,
    LossUnknown = 1 << 12,
    LossReported = 1 << 13,
    SourceUnconfirmed = 1 << 14,
    ClockUnconfirmed = 1 << 15,
    NoObservations = 1 << 16,
    NoActivity = 1 << 17,
    FinalIdentityUnconfirmed = 1 << 18,
}

/// <summary>Separate source receipt, not a proof of native ownership. Logger loss is not interchangeable with normalizer loss.</summary>
public readonly record struct FramePacingIngressSourceReport(FramePacingCaptureQuality Acquisition, long? LogBuffersLost,
    ReplayProcessIdentity? FinalProcessIdentity, bool? ActivitySourceConfirmed);

/// <summary>Sealed local ingress handoff. Its private normalized contract and receipt are not shareable reports.</summary>
public sealed class FramePacingIngressResult
{
    internal FramePacingIngressResult(FramePacingIngressState state, FramePacingIngressIssue issues, int examinedObservations,
        int retainedObservations, int ignoredOtherObservations, int examinedActivitySegments, int retainedActivitySegments,
        FramePacingIngressSourceReport sourceReport, FramePacingContract? localContract)
        => (State, Issues, ExaminedObservations, RetainedObservations, IgnoredOtherObservations, ExaminedActivitySegments,
            RetainedActivitySegments, SourceReport, LocalContract) = (state, issues, examinedObservations, retainedObservations,
            ignoredOtherObservations, examinedActivitySegments, retainedActivitySegments, sourceReport, localContract);

    public FramePacingIngressState State { get; }
    public FramePacingIngressIssue Issues { get; }
    /// <summary>Only deliveries actually examined inside the cap, not an estimate of unseen or late source records.</summary>
    public int ExaminedObservations { get; }
    public int RetainedObservations { get; }
    public int IgnoredOtherObservations { get; }
    public int ExaminedActivitySegments { get; }
    public int RetainedActivitySegments { get; }
    [JsonIgnore] public FramePacingIngressSourceReport SourceReport { get; }
    [JsonIgnore] public FramePacingContract? LocalContract { get; }
    public bool IsNativeEvidence => false;
    public bool IsComparable => false;
}

/// <summary>Bounded, thread-safe custody of already normalized metadata. No callback pointer, payload, name, or native reader.
/// The caller controls acquisition/stop/drain; this class only accepts typed observations and independently reported activity,
/// then freezes a detached input for FramePacingAnalyzer. It does not choose a stream, reorder/number its observations or compute cadence.
/// </summary>
public sealed class FramePacingIngress
{
    private readonly object _sync = new();
    private readonly FramePacingOrigin _origin;
    private readonly ReplayMode _mode;
    private readonly ReplayStreamIdentity? _selected;
    private readonly FramePacingRange _capture;
    private readonly FramePacingPolicy _policy;
    private readonly List<FramePacingObservation> _observations = new();
    private readonly List<FramePacingSegment> _activity = new();
    private FramePacingIngressIssue _issues;
    private FramePacingIngressResult? _frozen;
    private int _examinedObservations, _ignoredOtherObservations, _examinedActivity;
    private bool _scopeUnavailable, _limitReached, _cancelled, _identityChanged, _clockMismatch, _activityInvalid;

    public FramePacingIngress(FramePacingOrigin reportedOrigin, ReplayMode mode, ReplayStreamIdentity? selectedStream,
        FramePacingRange capture, FramePacingPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (!Enum.IsDefined(reportedOrigin) || !Enum.IsDefined(mode) || !ValidRange(capture)
            || (capture.EndTick - capture.StartTick) / (decimal)capture.Clock.Frequency > CaptureReplayCollector.MaximumWindowSeconds
            || policy.MaxObservations is < 1 or > FramePacingAnalyzer.MaximumObservations
            || policy.MaxSegments is < 1 or > FramePacingAnalyzer.MaximumSegments)
            throw new ArgumentException("Invalid or unbounded normalized ingress configuration.");
        (_origin, _mode, _selected, _capture, _policy) = (reportedOrigin, mode, selectedStream, capture, policy);
        if (mode == ReplayMode.MonitorAll) { _scopeUnavailable = true; _issues |= FramePacingIngressIssue.ScopeUnavailable; }
        else if (selectedStream is not { IsValid: true }) { _scopeUnavailable = true; _issues |= FramePacingIngressIssue.SelectedStreamUnverified; }
    }

    public bool Cancel()
    {
        lock (_sync)
        {
            if (_frozen is not null) return false;
            _cancelled = true;
            _issues |= FramePacingIngressIssue.Cancelled;
            return true;
        }
    }

    public FramePacingIngressDelivery TryRecord(FramePacingObservation observation, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            if (Refusal(cancellationToken) is { } refusal) return refusal;
            if (_examinedObservations == _policy.MaxObservations) return ReachLimit();
            _examinedObservations++;
            var target = _selected!.Value;
            // A confirmed new lifetime for the same PID must halt ingress, even if its stream token is unknown.
            if (observation.Stream is { } reported && reported.Process.IsValid && reported.Process.Pid == target.Process.Pid
                && reported.Process != target.Process)
            {
                _identityChanged = true;
                _issues |= FramePacingIngressIssue.TargetIdentityChanged;
                return FramePacingIngressDelivery.Unavailable;
            }
            if (observation.Stream is not { IsValid: true } stream)
            {
                // Preserve one unknown delivery boundary for the analyzer, not an invented target, time or ordinal.
                _issues |= FramePacingIngressIssue.IdentityUnverified;
                _observations.Add(new(null, default, null, null));
                return FramePacingIngressDelivery.AcceptedIncomplete;
            }
            if (stream != target)
            {
                // Normalized unrelated streams are not retained, but do consume the delivery budget.
                _ignoredOtherObservations++;
                return FramePacingIngressDelivery.IgnoredOtherStream;
            }
            if (observation.Clock != _capture.Clock)
            {
                _clockMismatch = true;
                _issues |= FramePacingIngressIssue.ClockMismatch;
                return FramePacingIngressDelivery.Unavailable;
            }
            bool incomplete = false;
            if (observation.Tick is not { } tick || tick < _capture.StartTick || tick >= _capture.EndTick)
            {
                observation = observation with { Tick = null };
                _issues |= FramePacingIngressIssue.TimestampUnverified;
                incomplete = true;
            }
            if (observation.Sequence is not >= 0)
            {
                observation = observation with { Sequence = null };
                _issues |= FramePacingIngressIssue.SequenceUnverified;
                incomplete = true;
            }
            // Preserve original delivery order and known ordinals verbatim; gaps/regressions remain the analyzer's job.
            _observations.Add(observation);
            return incomplete ? FramePacingIngressDelivery.AcceptedIncomplete : FramePacingIngressDelivery.Accepted;
        }
    }

    public FramePacingIngressDelivery TryRecordActivity(FramePacingSegment segment, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            if (Refusal(cancellationToken) is { } refusal) return refusal;
            if (_examinedActivity == _policy.MaxSegments) return ReachLimit();
            _examinedActivity++;
            if (segment.Stream != _selected || !Within(segment.Range, _capture))
            {
                // Do not repair, reassign or trim another source's activity. Unknown activity source cannot authorize cadence.
                _activityInvalid = true;
                _issues |= FramePacingIngressIssue.ActivityInvalid;
                return FramePacingIngressDelivery.Rejected;
            }
            bool incomplete = !Enum.IsDefined(segment.Activity) || segment.Activity == FramePacingActivity.Unknown;
            if (incomplete)
            {
                _issues |= FramePacingIngressIssue.ActivityUnconfirmed;
                segment = segment with { Activity = FramePacingActivity.Unknown };
            }
            // Independently supplied range/order is preserved for the analyzer, never derived from Present deliveries.
            _activity.Add(segment);
            return incomplete ? FramePacingIngressDelivery.AcceptedIncomplete : FramePacingIngressDelivery.Accepted;
        }
    }

    private FramePacingIngressDelivery? Refusal(CancellationToken token)
    {
        if (_frozen is not null) return FramePacingIngressDelivery.Closed;
        if (token.IsCancellationRequested) { _cancelled = true; _issues |= FramePacingIngressIssue.Cancelled; }
        if (_cancelled) return FramePacingIngressDelivery.Cancelled;
        if (_scopeUnavailable || _identityChanged || _clockMismatch) return FramePacingIngressDelivery.Unavailable;
        if (_limitReached) return FramePacingIngressDelivery.LimitReached;
        return null;
    }
    private FramePacingIngressDelivery ReachLimit()
    {
        _limitReached = true;
        _issues |= FramePacingIngressIssue.InputLimit;
        return FramePacingIngressDelivery.LimitReached;
    }

    private static bool ValidRange(FramePacingRange range) => range.Clock.IsValid && range.StartTick >= 0 && range.EndTick > range.StartTick;
    private static bool Within(FramePacingRange actual, FramePacingRange outer) => ValidRange(actual) && actual.Clock == outer.Clock
        && actual.StartTick >= outer.StartTick && actual.EndTick <= outer.EndTick;

    /// <summary>Linearization point: late callbacks and repeated close cannot change this first receipt or its arrays.
    /// This does not stop or drain a native session; those facts must be independently reported by its owner.</summary>
    public FramePacingIngressResult Close(FramePacingIngressSourceReport sourceReport, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            if (_frozen is not null) return _frozen;
            var quality = sourceReport.Acquisition;
            var completion = quality.Completion;
            if (cancellationToken.IsCancellationRequested || completion.End == ReplayEnd.Cancelled)
            { _cancelled = true; _issues |= FramePacingIngressIssue.Cancelled; }
            if (quality.SourceEnabled != true) _issues |= FramePacingIngressIssue.SourceUnconfirmed;
            if (quality.ClockContinuous != true || _clockMismatch) _issues |= FramePacingIngressIssue.ClockUnconfirmed;
            if (completion.End != ReplayEnd.Exhausted || completion.Stop != ReplayConfirmation.Confirmed || completion.Drain != ReplayConfirmation.Confirmed)
                _issues |= FramePacingIngressIssue.CompletionUnconfirmed;
            foreach (var loss in new[] { quality.ProviderEventsLost, quality.RealTimeBuffersLost, sourceReport.LogBuffersLost,
                quality.ConsumerDrops, completion.SourceDroppedObservations })
            {
                if (loss is not >= 0) _issues |= FramePacingIngressIssue.LossUnknown;
                else if (loss > 0) _issues |= FramePacingIngressIssue.LossReported;
            }
            if (!_scopeUnavailable && sourceReport.FinalProcessIdentity != _selected!.Value.Process)
                _issues |= FramePacingIngressIssue.FinalIdentityUnconfirmed;
            if (sourceReport.ActivitySourceConfirmed != true || _activityInvalid) _issues |= FramePacingIngressIssue.ActivityUnconfirmed;
            if (_observations.Count == 0) _issues |= FramePacingIngressIssue.NoObservations;
            if (_activity.Count == 0) _issues |= FramePacingIngressIssue.NoActivity;

            FramePacingContract? contract = null;
            int retainedActivity = 0;
            if (!_scopeUnavailable)
            {
                // No count from an unrelated loss channel may be substituted for a normalizer count. Where additional loss
                // accounting is unresolved, use unknown, preserving the source's original receipt separately.
                bool unresolvedNormalization = _limitReached || _issues.HasFlag(FramePacingIngressIssue.IdentityUnverified)
                    || _identityChanged || _clockMismatch || sourceReport.LogBuffersLost is not 0;
                long? effectiveNormalizationLoss = completion.SourceDroppedObservations >= 0 ? completion.SourceDroppedObservations : null;
                if (unresolvedNormalization && effectiveNormalizationLoss is 0) effectiveNormalizationLoss = null;
                var effectiveEnd = _cancelled ? ReplayEnd.Cancelled : completion.End;
                if (_issues != FramePacingIngressIssue.None && effectiveEnd == ReplayEnd.Exhausted) effectiveEnd = ReplayEnd.Unreported;
                var effectiveCompletion = new ReplayCompletion(effectiveEnd, completion.Stop, completion.Drain, effectiveNormalizationLoss);
                var effectiveQuality = quality with { ClockContinuous = _clockMismatch ? false : quality.ClockContinuous, Completion = effectiveCompletion };
                IReadOnlyList<FramePacingSegment>? activity = sourceReport.ActivitySourceConfirmed == true && !_activityInvalid
                    ? Array.AsReadOnly(_activity.ToArray()) : null;
                retainedActivity = activity?.Count ?? 0;
                contract = new(_origin, _mode, _selected, _capture, effectiveQuality, _policy, activity,
                    Array.AsReadOnly(_observations.ToArray()));
            }

            var state = _cancelled ? FramePacingIngressState.Cancelled
                : _scopeUnavailable || quality.SourceEnabled != true || quality.ClockContinuous != true || _clockMismatch
                    || sourceReport.ActivitySourceConfirmed != true || _activityInvalid ? FramePacingIngressState.Unavailable
                : _issues != FramePacingIngressIssue.None ? FramePacingIngressState.Partial : FramePacingIngressState.FrozenCandidate;
            return _frozen = new(state, _issues, _examinedObservations, contract?.Observations?.Count ?? 0, _ignoredOtherObservations,
                _examinedActivity, retainedActivity, sourceReport, contract);
        }
    }
}
