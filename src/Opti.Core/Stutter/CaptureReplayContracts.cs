namespace Opti.Core.Stutter;

// Contracts for an offline, normalized source. No native handles, process lookup or ETW session.
public enum ReplayMode { Game = 1, Application, MonitorAll }
public enum ReplayPresentSource { DxgiPresentCall = 1, D3d9PresentCall }
public enum ReplayActivity { Unknown, ActiveFocused, Inactive, Unfocused }
public enum ReplayEnd { Unreported, Exhausted, Cancelled, Faulted }
public enum ReplayConfirmation { Unreported, Confirmed, Failed }
public enum ReplayStatus { CompleteReplay, PartialReplay, CancelledReplay, NoEligibleData }

[Flags]
public enum ReplayIssue
{
    None = 0,
    UnverifiedIdentity = 1 << 0,
    TargetIdentityChanged = 1 << 1,
    ClockMismatch = 1 << 2,
    InvalidTimestamp = 1 << 3,
    OutsideWindow = 1 << 4,
    InvalidSequence = 1 << 5,
    SequenceGap = 1 << 6,
    TimelineRegression = 1 << 7,
    DuplicateObservation = 1 << 8,
    InactiveContext = 1 << 9,
    UnknownContext = 1 << 10,
    InputLimit = 1 << 11,
    IntervalLimit = 1 << 12,
    WindowNotCovered = 1 << 13,
    SourceEndUnconfirmed = 1 << 14,
    StopUnconfirmed = 1 << 15,
    DrainUnconfirmed = 1 << 16,
    SourceLossUnknown = 1 << 17,
    SourceReportedLoss = 1 << 18,
    Cancelled = 1 << 19,
}

/// <summary>Opaque, session-local clock domain and its frequency; a matching frequency alone is insufficient.</summary>
public readonly record struct ReplayClock(int Domain, long Frequency)
{
    public bool IsValid => Domain > 0 && Frequency > 0;
}

/// <summary>The creation token is from the same observation source as the PID; names are not identity.</summary>
public readonly record struct ReplayProcessIdentity(int Pid, long CreationToken)
{
    public bool IsValid => Pid > 0 && CreationToken > 0;
}

/// <summary>One explicitly selected stream of Present calls; no assertion that a call was displayed.</summary>
public readonly record struct ReplayStreamIdentity(ReplayProcessIdentity Process, ReplayPresentSource Source, ulong StreamToken)
{
    public bool IsValid => Process.IsValid && StreamToken > 0
        && Source is ReplayPresentSource.DxgiPresentCall or ReplayPresentSource.D3d9PresentCall;
}

/// <summary>Half-open tick window [StartTick, EndTick). BoundaryToleranceTicks is a fixture policy, not validated native coverage.</summary>
public sealed record ReplayCaptureRequest(ReplayMode Mode, ReplayStreamIdentity? SelectedStream, ReplayClock Clock,
    long StartTick, long EndTick, long BoundaryToleranceTicks, int MaxObservations = 100_000, int MaxIntervals = 50_000);

/// <summary>Sequence is per normalized stream, not global across processes. Missing values are unknown, not zero.</summary>
public readonly record struct ReplayObservation(ReplayStreamIdentity? Stream, ReplayClock Clock, long? Tick,
    long? Sequence, ReplayActivity Activity);

/// <summary>Independent reports from the fixture source. Exhaustion, stop, drain, and known zero losses are not interchangeable.</summary>
public readonly record struct ReplayCompletion(ReplayEnd End, ReplayConfirmation Stop, ReplayConfirmation Drain, long? SourceDroppedObservations);

/// <summary>Relative ticks of one interval between consecutive eligible Present calls; not a displayed frame or FPS.</summary>
public readonly record struct ReplayPresentInterval(long StartTick, long EndTick);
