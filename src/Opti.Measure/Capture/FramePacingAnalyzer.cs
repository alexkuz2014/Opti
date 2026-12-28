using Opti.Core.Stutter;
using Opti.Measure.Stats;

namespace Opti.Measure.Capture;

public sealed record FramePacingThresholdCounts(int Above33Ms, int Above50Ms, int Above100Ms, int Above250Ms);
public sealed record FramePacingPercentiles(double? MedianMs, double? P95Ms, double? P99Ms, double? P999Ms);
/// <summary>A bounded, disjoint episode of adjacent intervals strictly over the provisional 33 ms threshold.</summary>
public sealed record FramePacingEpisode(long StartTick, long EndTick, int LongIntervals, double DurationMs, double MaxIntervalMs);
/// <summary>A coarse temporal association with qualified input, not a causal diagnosis.</summary>
public sealed record FramePacingHypothesis(FramePacingContextKind Kind, int MatchedEpisodes, FramePacingAssociation Association);

/// <summary>Descriptive Present-call evidence only, deliberately distinct from MeasurementRun and displayed FPS.</summary>
public sealed class FramePacingEvidence
{
    internal FramePacingEvidence(FramePacingOrigin? origin, ReplayMode? mode, FramePacingStatus status, FramePacingIssue issues,
        int observations, int eligibleIntervals, int otherObservations, double? knownActiveDurationMs, double? observedActiveDurationMs,
        FramePacingThresholdCounts? thresholds, double? maxIntervalMs, FramePacingPercentiles percentiles, int? observedEpisodeCount,
        IReadOnlyList<FramePacingEpisode> episodes, int droppedEpisodeDetails, double? episodesPerMinute,
        FramePacingContextStatus contextStatus, IReadOnlyList<FramePacingHypothesis> hypotheses, long? relativeTickFrequency)
    {
        ReportedOrigin = origin; Mode = mode; Status = status; Issues = issues;
        Observations = observations; EligibleIntervals = eligibleIntervals; OtherObservations = otherObservations;
        KnownActiveDurationMs = knownActiveDurationMs; ObservedActiveDurationMs = observedActiveDurationMs;
        ObservedThresholds = thresholds; MaxPresentIntervalMs = maxIntervalMs; Percentiles = percentiles;
        ObservedEpisodeCount = observedEpisodeCount; Episodes = episodes; DroppedEpisodeDetails = droppedEpisodeDetails;
        EpisodesPerMinute = episodesPerMinute; ContextStatus = contextStatus; Hypotheses = hypotheses;
        RelativeTickFrequency = relativeTickFrequency;
    }
    public string Kind => "opti-frame-pacing-evidence";
    public FramePacingOrigin? ReportedOrigin { get; }
    public ReplayMode? Mode { get; }
    public FramePacingStatus Status { get; }
    public FramePacingIssue Issues { get; }
    public int Observations { get; }
    public int EligibleIntervals { get; }
    public int OtherObservations { get; }
    /// <summary>Duration of known active spans only, not the denominator of episode rate.</summary>
    public double? KnownActiveDurationMs { get; }
    /// <summary>Sum of the disjoint eligible intervals; null when no valid interval was observed.</summary>
    public double? ObservedActiveDurationMs { get; }
    /// <summary>Only counts in observed eligible intervals. In a partial source this is a descriptive subset, not the trace total.</summary>
    public FramePacingThresholdCounts? ObservedThresholds { get; }
    public double? MaxPresentIntervalMs { get; }
    public FramePacingPercentiles Percentiles { get; }
    public int? ObservedEpisodeCount { get; }
    public IReadOnlyList<FramePacingEpisode> Episodes { get; }
    public int DroppedEpisodeDetails { get; }
    public double? EpisodesPerMinute { get; }
    public long? RelativeTickFrequency { get; }
    public FramePacingContextStatus ContextStatus { get; }
    public IReadOnlyList<FramePacingHypothesis> Hypotheses { get; }
    public bool IsComparable => false;
    // The analytical consumer cannot certify native acquisition/ownership from its caller's provenance enum.
    public bool IsNativeEvidence => false;
}

/// <summary>Serial, bounded analyzer of already-normalized typed observations; no ETW/native I/O or process lookup.</summary>
public static class FramePacingAnalyzer
{
    public const int MaximumObservations = 1_000_000;
    public const int MaximumSegments = 10_000;
    public const int MaximumEpisodes = 10_000;
    public const int MaximumContextSignals = 10_000;
    private static readonly FramePacingPercentiles AbsentPercentiles = new(null, null, null, null);

    public static FramePacingEvidence Analyze(FramePacingContract contract, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var origin = Enum.IsDefined(contract.ReportedOrigin) ? contract.ReportedOrigin : (FramePacingOrigin?)null;
        var mode = Enum.IsDefined(contract.Mode) ? contract.Mode : (ReplayMode?)null;
        var issues = FramePacingIssue.None;
        FramePacingEvidence Empty(FramePacingStatus status, int observations = 0, double? activeMs = null) =>
            new(origin, mode, status, issues, observations, 0, 0, activeMs, null, null, null, AbsentPercentiles, null,
                Array.Empty<FramePacingEpisode>(), 0, null, contract.Context is null ? FramePacingContextStatus.NotSupplied
                    : FramePacingContextStatus.Unverified, Array.Empty<FramePacingHypothesis>(), null);
        if (cancellationToken.IsCancellationRequested || contract.Quality.Completion.End == ReplayEnd.Cancelled)
        {
            issues |= FramePacingIssue.Cancelled;
            return Empty(FramePacingStatus.Cancelled);
        }
        if (contract.Mode == ReplayMode.MonitorAll)
        {
            issues = FramePacingIssue.MonitorAll;
            return Empty(FramePacingStatus.Unavailable);
        }
        if (origin is null || contract.Mode is not (ReplayMode.Game or ReplayMode.Application) || !ValidRange(contract.Capture)
            || Duration(contract.Capture) / (decimal)contract.Capture.Clock.Frequency > CaptureReplayCollector.MaximumWindowSeconds
            || !ValidPolicy(contract.Policy))
        {
            issues = FramePacingIssue.InvalidContract;
            return Empty(FramePacingStatus.Unavailable);
        }
        if (contract.SelectedStream is not { IsValid: true } target)
        {
            issues = FramePacingIssue.TargetUnverified;
            return Empty(FramePacingStatus.Unavailable);
        }
        var policy = contract.Policy;
        int observationCount = contract.Observations?.Count ?? 0, segmentCount = contract.Segments?.Count ?? 0,
            contextCount = contract.Context?.Count ?? 0;
        if (observationCount < 0 || observationCount > policy.MaxObservations || segmentCount < 0 || segmentCount > policy.MaxSegments
            || contextCount < 0 || contextCount > policy.MaxContextSignals)
        {
            issues = FramePacingIssue.InputLimit;
            return Empty(FramePacingStatus.Unavailable);
        }
        issues |= QualityIssues(contract.Quality);
        if (contract.Quality.SourceEnabled != true || contract.Quality.ClockContinuous != true || contract.Observations is null)
        {
            if (contract.Observations is null) issues |= FramePacingIssue.SourceUnavailable;
            return Empty(FramePacingStatus.Unavailable);
        }

        // The activity partition comes from a distinct source. Do not repair overlaps or infer active spans from Presents.
        var segments = new FramePacingSegment[segmentCount];
        long latestSegmentEnd = contract.Capture.StartTick, knownActiveTicks = 0;
        for (int i = 0; i < segmentCount; i++)
        {
            var segment = contract.Segments![i];
            if (segment.Stream != target || !Within(segment.Range, contract.Capture) || segment.Range.StartTick < latestSegmentEnd)
            {
                issues |= FramePacingIssue.ActivityTimelineInvalid;
                return Empty(FramePacingStatus.Unavailable);
            }
            if (segment.Range.StartTick > latestSegmentEnd) issues |= FramePacingIssue.ActivityCoverageUnknown;
            latestSegmentEnd = segment.Range.EndTick;
            if (!Enum.IsDefined(segment.Activity) || segment.Activity == FramePacingActivity.Unknown) issues |= FramePacingIssue.UnknownActivity;
            if (segment.Activity == FramePacingActivity.ActiveFocused) knownActiveTicks += Duration(segment.Range);
            segments[i] = segment;
        }
        if (segmentCount == 0 || latestSegmentEnd != contract.Capture.EndTick) issues |= FramePacingIssue.ActivityCoverageUnknown;
        double? knownActiveMs = (segmentCount == 0 || knownActiveTicks == 0 &&
            (issues & (FramePacingIssue.ActivityCoverageUnknown | FramePacingIssue.UnknownActivity)) != 0)
            ? null : ToMs(knownActiveTicks, contract.Capture.Clock.Frequency);

        int processed = 0, other = 0, segmentIndex = 0;
        long? lastTick = null, lastSequence = null, activePrevious = null;
        int previousSegment = -1;
        bool replaced = false;
        var occupied = new bool[segmentCount];
        var accumulator = new Accumulator(contract.Capture, policy.MaxEpisodes);
        for (int i = 0; i < observationCount; i++)
        {
            if (cancellationToken.IsCancellationRequested) { issues |= FramePacingIssue.Cancelled; break; }
            var observation = contract.Observations[i];
            processed++;
            // A positively identified reused PID invalidates the pinned lifetime, even without a verified new chain.
            if (observation.Stream is { } reported && reported.Process.IsValid && reported.Process.Pid == target.Process.Pid
                && reported.Process != target.Process)
            {
                replaced = true; issues |= FramePacingIssue.TargetIdentityChanged; activePrevious = null; continue;
            }
            if (observation.Stream is not { IsValid: true } stream)
            { issues |= FramePacingIssue.TargetUnverified; activePrevious = null; continue; }
            if (stream != target) { other++; continue; }
            if (replaced) { activePrevious = null; continue; }
            if (observation.Clock != contract.Capture.Clock)
            { issues |= FramePacingIssue.ObservationClockMismatch; activePrevious = null; continue; }
            if (observation.Tick is not { } tick || tick < contract.Capture.StartTick || tick >= contract.Capture.EndTick)
            { issues |= FramePacingIssue.InvalidTimestamp; activePrevious = null; continue; }
            if (observation.Sequence is not >= 0)
            { issues |= FramePacingIssue.SequenceUnverified; activePrevious = null; continue; }
            long sequence = observation.Sequence.Value;
            if (lastTick is { } older && lastSequence is { } ordinal)
            {
                if (tick == older || sequence == ordinal)
                { issues |= FramePacingIssue.DuplicateObservation; activePrevious = null; continue; }
                if (tick < older || sequence < ordinal)
                { issues |= FramePacingIssue.TimelineRegression; activePrevious = null; continue; }
                if (sequence - ordinal != 1)
                { issues |= FramePacingIssue.SequenceGap; activePrevious = null; }
            }
            lastTick = tick; lastSequence = sequence;
            while (segmentIndex < segments.Length && tick >= segments[segmentIndex].Range.EndTick) segmentIndex++;
            if (segmentIndex >= segments.Length || tick < segments[segmentIndex].Range.StartTick
                || segments[segmentIndex].Activity != FramePacingActivity.ActiveFocused)
            { activePrevious = null; continue; }
            if (activePrevious is { } previous && previousSegment == segmentIndex)
            {
                accumulator.Add(previous, tick, segmentIndex);
                occupied[segmentIndex] = true;
            }
            activePrevious = tick; previousSegment = segmentIndex;
        }
        accumulator.Finish();
        if (cancellationToken.IsCancellationRequested) issues |= FramePacingIssue.Cancelled;
        for (int i = 0; i < segments.Length; i++)
            if (segments[i].Activity == FramePacingActivity.ActiveFocused && !occupied[i]) issues |= FramePacingIssue.ActiveSegmentWithoutIntervals;
        if (accumulator.DroppedDetails > 0) issues |= FramePacingIssue.EpisodeDetailLimit;

        bool data = accumulator.Count > 0;
        var status = issues.HasFlag(FramePacingIssue.Cancelled) ? FramePacingStatus.Cancelled
            : issues != FramePacingIssue.None ? FramePacingStatus.Partial
            : data ? FramePacingStatus.CompleteObserved : FramePacingStatus.NoEligibleData;
        // Partial counts refer only to retained, eligible observed intervals; no whole-source rate/percentile or diagnosis.
        double? observed = data ? ToMs(accumulator.TotalTicks, contract.Capture.Clock.Frequency) : null;
        var percentiles = status == FramePacingStatus.CompleteObserved ? accumulator.Percentiles(policy) : AbsentPercentiles;
        double? episodeRate = status == FramePacingStatus.CompleteObserved && observed is > 0
            ? accumulator.EpisodeCount * 60_000d / observed.Value : null;
        var (contextStatus, hypotheses) = Context(contract, target, segments, accumulator.Episodes, status, contextCount);
        return new(origin, mode, status, issues, processed, accumulator.Count, other, knownActiveMs, observed,
            data ? accumulator.Thresholds : null, data ? accumulator.MaximumMs : null, percentiles,
            data ? accumulator.EpisodeCount : null, Array.AsReadOnly(accumulator.Episodes.ToArray()), accumulator.DroppedDetails,
            episodeRate, contextStatus, hypotheses, data ? contract.Capture.Clock.Frequency : null);
    }

    private static bool ValidPolicy(FramePacingPolicy? p) => p is not null && p.LongRule == FramePacingLongRule.StrictAbove33Ms
        && p.MinMedianSamples is >= 3 && p.MinP95Samples >= 20 && p.MinP99Samples >= 100 && p.MinP999Samples >= 1000
        && p.MinMedianSamples <= p.MinP95Samples && p.MinP95Samples <= p.MinP99Samples && p.MinP99Samples <= p.MinP999Samples
        && p.MinP999Samples <= MaximumObservations && p.MaxObservations is >= 1 and <= MaximumObservations
        && p.MaxSegments is >= 1 and <= MaximumSegments && p.MaxEpisodes is >= 1 and <= MaximumEpisodes
        && p.MaxContextSignals is >= 1 and <= MaximumContextSignals;
    private static bool ValidRange(FramePacingRange r) => r.Clock.IsValid && r.StartTick >= 0 && r.EndTick > r.StartTick;
    private static long Duration(FramePacingRange r) => r.EndTick - r.StartTick;
    private static bool Within(FramePacingRange r, FramePacingRange outer) => ValidRange(r) && r.Clock == outer.Clock
        && r.StartTick >= outer.StartTick && r.EndTick <= outer.EndTick;
    private static double ToMs(long ticks, long frequency) => (double)((decimal)ticks * 1000m / frequency);
    private static bool AboveMs(long delta, long frequency, int threshold) => (decimal)delta * 1000m > (decimal)frequency * threshold;

    private static FramePacingIssue QualityIssues(FramePacingCaptureQuality quality)
    {
        var issue = FramePacingIssue.None;
        if (quality.SourceEnabled != true) issue |= FramePacingIssue.SourceUnavailable;
        if (quality.ClockContinuous != true) issue |= FramePacingIssue.ClockUnconfirmed;
        var completion = quality.Completion;
        if (completion.End != ReplayEnd.Exhausted || completion.Stop != ReplayConfirmation.Confirmed || completion.Drain != ReplayConfirmation.Confirmed)
            issue |= FramePacingIssue.CompletionUnconfirmed;
        if (completion.End == ReplayEnd.Cancelled) issue |= FramePacingIssue.Cancelled;
        foreach (var loss in new[] { quality.ProviderEventsLost, quality.RealTimeBuffersLost, quality.ConsumerDrops, completion.SourceDroppedObservations })
        {
            if (loss is not >= 0) issue |= FramePacingIssue.SourceLossUnknown;
            else if (loss > 0) issue |= FramePacingIssue.SourceReportedLoss;
        }
        return issue;
    }

    private sealed class Accumulator(FramePacingRange capture, int maxEpisodes)
    {
        private readonly List<double> _durations = new();
        private long? _episodeStart;
        private long _episodeEnd;
        private int _episodeSegment = -1, _episodeIntervals, _over33, _over50, _over100, _over250;
        private double _episodeMax;
        internal int Count => _durations.Count;
        internal long TotalTicks { get; private set; }
        internal double MaximumMs { get; private set; }
        internal int EpisodeCount { get; private set; }
        internal List<FramePacingEpisode> Episodes { get; } = new();
        internal int DroppedDetails => EpisodeCount - Episodes.Count;
        internal FramePacingThresholdCounts Thresholds => new(_over33, _over50, _over100, _over250);

        internal void Add(long previous, long now, int segment)
        {
            long delta = now - previous;
            TotalTicks = checked(TotalTicks + delta); // strictly increasing, non-overlapping validated intervals
            double ms = ToMs(delta, capture.Clock.Frequency);
            _durations.Add(ms);
            MaximumMs = Math.Max(MaximumMs, ms);
            if (AboveMs(delta, capture.Clock.Frequency, 50)) _over50++;
            if (AboveMs(delta, capture.Clock.Frequency, 100)) _over100++;
            if (AboveMs(delta, capture.Clock.Frequency, 250)) _over250++;
            if (!AboveMs(delta, capture.Clock.Frequency, 33)) { Finish(); return; }
            _over33++;
            if (_episodeStart is not null && (_episodeEnd != previous || _episodeSegment != segment)) Finish();
            if (_episodeStart is null) { _episodeStart = previous; _episodeSegment = segment; }
            _episodeEnd = now; _episodeIntervals++; _episodeMax = Math.Max(_episodeMax, ms);
        }
        internal void Finish()
        {
            if (_episodeStart is not { } start) return;
            EpisodeCount++;
            if (Episodes.Count < maxEpisodes)
                Episodes.Add(new(start - capture.StartTick, _episodeEnd - capture.StartTick,
                    _episodeIntervals, ToMs(_episodeEnd - start, capture.Clock.Frequency), _episodeMax));
            _episodeStart = null; _episodeIntervals = 0; _episodeMax = 0;
        }
        internal FramePacingPercentiles Percentiles(FramePacingPolicy policy)
        {
            var sorted = _durations.ToArray(); Array.Sort(sorted);
            double? Value(int minimum, double p) => sorted.Length >= minimum ? Metrics.PercentileSorted(sorted, p) : null;
            return new(Value(policy.MinMedianSamples, 50), Value(policy.MinP95Samples, 95),
                Value(policy.MinP99Samples, 99), Value(policy.MinP999Samples, 99.9));
        }
    }

    // Already validated non-overlapping ordered activity spans allow bounded lookup for each context observation.
    private static bool InActiveSegment(FramePacingRange range, FramePacingSegment[] segments)
    {
        int lo = 0, hi = segments.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            var candidate = segments[mid];
            if (range.StartTick < candidate.Range.StartTick) hi = mid - 1;
            else if (range.StartTick >= candidate.Range.EndTick) lo = mid + 1;
            else return candidate.Activity == FramePacingActivity.ActiveFocused && Within(range, candidate.Range);
        }
        return false;
    }

    private static (FramePacingContextStatus, IReadOnlyList<FramePacingHypothesis>) Context(FramePacingContract contract,
        ReplayStreamIdentity target, FramePacingSegment[] segments, List<FramePacingEpisode> episodes,
        FramePacingStatus status, int count)
    {
        var empty = Array.Empty<FramePacingHypothesis>();
        if (contract.Context is null || count == 0) return (FramePacingContextStatus.NotSupplied, empty);
        if (status != FramePacingStatus.CompleteObserved) return (FramePacingContextStatus.Unverified, empty);
        // Only a separately qualified normalized target signal can enter the timeline. Do not assign arbitrary system totals to the target.
        var identities = new HashSet<ulong>();
        var targetSignals = new List<FramePacingContextEvidence>();
        for (int i = 0; i < count; i++)
        {
            var signal = contract.Context[i];
            if (signal.Scope is FramePacingContextScope.OtherTarget or FramePacingContextScope.WholeSystem) continue;
            if (signal.Scope != FramePacingContextScope.ExactTarget || signal.Stream != target || signal.ObservationIdentity == 0
                || !identities.Add(signal.ObservationIdentity) || !Enum.IsDefined(signal.Kind) || signal.Kind == FramePacingContextKind.Unknown
                || signal.Qualification != FramePacingQualification.QualifiedByIndependentSource || QualityIssues(signal.Quality) != FramePacingIssue.None
                || !Within(signal.Range, contract.Capture)
                || !InActiveSegment(signal.Range, segments))
                return (FramePacingContextStatus.Unverified, empty);
            targetSignals.Add(signal);
        }
        if (targetSignals.Count == 0) return (FramePacingContextStatus.Unverified, empty);
        var matched = new List<FramePacingHypothesis>();
        foreach (var group in targetSignals.GroupBy(s => s.Kind).OrderBy(g => g.Key))
        {
            // One signal may corroborate at most one episode. Require distinct, non-overlapping signal windows for repeated association.
            int episode = 0, matches = 0;
            long priorMatchedEnd = contract.Capture.StartTick;
            foreach (var signal in group.OrderBy(s => s.Range.StartTick).ThenBy(s => s.Range.EndTick))
            {
                if (signal.Range.StartTick < priorMatchedEnd) continue;
                while (episode < episodes.Count && episodes[episode].EndTick + contract.Capture.StartTick <= signal.Range.StartTick) episode++;
                if (episode >= episodes.Count) break;
                if (episodes[episode].StartTick + contract.Capture.StartTick >= signal.Range.EndTick) continue;
                matches++; episode++; priorMatchedEnd = signal.Range.EndTick;
            }
            if (matches > 0) matched.Add(new(group.Key, matches, matches >= 2
                ? FramePacingAssociation.RepeatedIndependentOverlap : FramePacingAssociation.ObservedOverlap));
        }
        return (matched.Count > 0 ? FramePacingContextStatus.ObservedOverlap : FramePacingContextStatus.NoQualifiedOverlap,
            Array.AsReadOnly(matched.ToArray()));
    }
}
