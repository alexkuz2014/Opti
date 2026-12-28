namespace Opti.Core.Stutter;

public enum FramePacingOrigin { OfflineReplay = 1, NormalizedEtwPresentCalls }
public enum FramePacingActivity { Unknown, ActiveFocused, Idle, Loading, Transition, Unfocused, Inactive }
public enum FramePacingLongRule { StrictAbove33Ms = 1 }
public enum FramePacingStatus { Unavailable, NoEligibleData, Partial, Cancelled, CompleteObserved }
public enum FramePacingContextKind { Unknown, GpuResidency, GpuPipeline, CpuContention, SystemMemory, DiskOrIo, Dpc, ThermalOrPower }
public enum FramePacingContextScope { Unknown, ExactTarget, OtherTarget, WholeSystem }
public enum FramePacingQualification { Unverified, QualifiedByIndependentSource, ReportLabelOnly }
public enum FramePacingContextStatus { NotSupplied, Unverified, NoQualifiedOverlap, ObservedOverlap }
public enum FramePacingAssociation { ObservedOverlap, RepeatedIndependentOverlap }

[Flags]
public enum FramePacingIssue
{
    None = 0,
    InvalidContract = 1 << 0,
    InputLimit = 1 << 1,
    MonitorAll = 1 << 2,
    TargetUnverified = 1 << 3,
    SourceUnavailable = 1 << 4,
    ClockUnconfirmed = 1 << 5,
    SourceLossUnknown = 1 << 6,
    SourceReportedLoss = 1 << 7,
    CompletionUnconfirmed = 1 << 8,
    Cancelled = 1 << 9,
    ActivityTimelineInvalid = 1 << 10,
    ActivityCoverageUnknown = 1 << 11,
    UnknownActivity = 1 << 12,
    TargetIdentityChanged = 1 << 13,
    ObservationClockMismatch = 1 << 14,
    InvalidTimestamp = 1 << 15,
    DuplicateObservation = 1 << 16,
    TimelineRegression = 1 << 17,
    SequenceUnverified = 1 << 18,
    SequenceGap = 1 << 19,
    ActiveSegmentWithoutIntervals = 1 << 20,
    EpisodeDetailLimit = 1 << 21,
}

/// <summary>One declared normalized monotonic clock domain; no implicit join with a replay-relative or wall clock.</summary>
public readonly record struct FramePacingClock(int Domain, long Frequency)
{
    public bool IsValid => Domain > 0 && Frequency > 0;
}

/// <summary>Half-open tick window. Timestamp origin is local to this source, not a calendar time.</summary>
public readonly record struct FramePacingRange(FramePacingClock Clock, long StartTick, long EndTick);

/// <summary>One observed Present-call start, not a displayed frame. Sequence is per exact stream; don't renumber lost deliveries.</summary>
public readonly record struct FramePacingObservation(ReplayStreamIdentity? Stream, FramePacingClock Clock, long? Tick, long? Sequence);

/// <summary>Independently reported activity interval; the presence or absence of Presents does not prove focused activity.</summary>
public readonly record struct FramePacingSegment(ReplayStreamIdentity? Stream, FramePacingRange Range, FramePacingActivity Activity);

/// <summary>Independent acquisition facts: source, clock, three loss channels and reported stop/drain/normalization loss.</summary>
public readonly record struct FramePacingCaptureQuality(bool? SourceEnabled, bool? ClockContinuous,
    long? ProviderEventsLost, long? RealTimeBuffersLost, long? ConsumerDrops, ReplayCompletion Completion);

/// <summary>Explicit provisional descriptive policy. Threshold counts are strict, nested (not additive) comparisons in milliseconds.</summary>
public sealed record FramePacingPolicy(FramePacingLongRule LongRule, int MinMedianSamples = 3, int MinP95Samples = 20,
    int MinP99Samples = 100, int MinP999Samples = 1000, int MaxObservations = 100_000, int MaxSegments = 1000,
    int MaxEpisodes = 1000, int MaxContextSignals = 2000);

/// <summary>An upstream-qualified, already normalized signal with exact target and its own acquisition coverage.
/// A source label, a system-wide counter or an aggregate without clock/identity is not qualification.</summary>
public readonly record struct FramePacingContextEvidence(ulong ObservationIdentity, FramePacingContextKind Kind,
    FramePacingContextScope Scope, ReplayStreamIdentity? Stream, FramePacingRange Range,
    FramePacingQualification Qualification, FramePacingCaptureQuality Quality);

public sealed record FramePacingContract(FramePacingOrigin ReportedOrigin, ReplayMode Mode, ReplayStreamIdentity? SelectedStream,
    FramePacingRange Capture, FramePacingCaptureQuality Quality, FramePacingPolicy Policy,
    IReadOnlyList<FramePacingSegment>? Segments, IReadOnlyList<FramePacingObservation>? Observations,
    IReadOnlyList<FramePacingContextEvidence>? Context = null);
