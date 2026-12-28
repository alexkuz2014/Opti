namespace Opti.Core.Stutter;

// Normalized offline fixture evidence only. These IDs are not resolved against Windows or external traces.
public enum GpuReplayScope { Unknown, TargetProcess, CollectorSelf, OtherProcess, AdapterAggregate }
public enum GpuReplayArchitecture { Unknown, Discrete, Uma }
public enum GpuReplaySegment { Unknown, Local, NonLocal }
public enum GpuReplayMemoryKind { Unknown, DiscreteLocal, DiscreteNonLocal, UmaLocalShared }
public enum GpuReplayAdapterRole { Unknown, VerifiedRender, OutputOnly, Ambiguous }
public enum GpuReplayBudgetOrigin { Unknown, TargetProcessBudgetQuery, CollectorSelfBudgetQuery, CounterUsageOnly, AdapterCapacity }
public enum GpuReplayResidencyKind { Unknown, Paging, Demotion, Eviction }
public enum GpuReplayResidencyState { Unverified, ObservedCompleted, ReportedOnly }
public enum GpuReplaySymptomKind { Unverified, ConsecutivePresentInterval, MarkerOnly }
public enum GpuReplayContext { Unknown, ActiveFocused, Idle, Unfocused, Transition, Inactive }
public enum GpuReplayCoverageState { Unknown, Complete, Partial }
public enum GpuReplayContinuity { Unknown, ContinuousInFixture, Discontinuous }
public enum GpuReplayAlternativeState { Unknown, CheckedNotObserved, CompetingSignalObserved }
public enum GpuReplayPressureRule { CurrentUsageAbovePositiveBudget = 1 }
public enum GpuReplayConclusion { InsufficientEvidence, PossibleReportedPressure, RepeatedAlignedReplayEvidence }

[Flags]
public enum GpuReplayIssue
{
    None = 0,
    InvalidRequest = 1 << 0,
    InputLimit = 1 << 1,
    MonitorAll = 1 << 2,
    TargetUnverified = 1 << 3,
    MemoryDomainUnverified = 1 << 4,
    RenderUnverified = 1 << 5,
    InvalidWindow = 1 << 6,
    OverlappingOrRegressingWindow = 1 << 7,
    ClockMismatch = 1 << 8,
    CoverageUnconfirmed = 1 << 9,
    ContinuityUnconfirmed = 1 << 10,
    SourceLossUnknown = 1 << 11,
    SourceReportedLoss = 1 << 12,
    ContextUnverified = 1 << 13,
    AlternativeUnverified = 1 << 14,
    CompetingAlternative = 1 << 15,
    InvalidSymptom = 1 << 16,
    SymptomBelowPolicy = 1 << 17,
    BudgetMismatch = 1 << 18,
    InvalidBudget = 1 << 19,
    TargetBudgetMissing = 1 << 20,
    DuplicateBudget = 1 << 21,
    MixedPressure = 1 << 22,
    PressureNotObserved = 1 << 23,
    PressureNotBracketed = 1 << 24,
    ResidencyMismatch = 1 << 25,
    ResidencyUnverified = 1 << 26,
    DuplicateResidency = 1 << 27,
    ResidencyNotAligned = 1 << 28,
    TimelineRegression = 1 << 29,
}

/// <summary>Session-local adapter LUID plus physical adapter index, not an engine ordinal or display number.</summary>
public readonly record struct GpuReplayAdapterNode(ulong Luid, int PhysicalNode)
{
    public bool IsValid => Luid != 0 && PhysicalNode >= 0;
}

public readonly record struct GpuReplayMemoryDomain(GpuReplayAdapterNode Adapter, GpuReplayArchitecture Architecture, GpuReplaySegment Segment)
{
    public GpuReplayMemoryKind Kind => !Adapter.IsValid ? GpuReplayMemoryKind.Unknown : (Architecture, Segment) switch
    {
        (GpuReplayArchitecture.Discrete, GpuReplaySegment.Local) => GpuReplayMemoryKind.DiscreteLocal,
        (GpuReplayArchitecture.Discrete, GpuReplaySegment.NonLocal) => GpuReplayMemoryKind.DiscreteNonLocal,
        (GpuReplayArchitecture.Uma, GpuReplaySegment.Local) => GpuReplayMemoryKind.UmaLocalShared,
        _ => GpuReplayMemoryKind.Unknown,
    };
}

/// <summary>One declared QPC-shaped fixture timebase; deliberately distinct from P2 replay-relative ticks.</summary>
public readonly record struct GpuReplayQpcClock(int Domain, long Frequency)
{
    public bool IsValid => Domain > 0 && Frequency > 0;
}

/// <summary>Half-open tick range on the declared QPC fixture timebase. No wall-clock inference.</summary>
public readonly record struct GpuReplayTime(GpuReplayQpcClock Clock, long StartTick, long EndTick);

/// <summary>Declared render association for the selected stream, not where Windows happens to display it.</summary>
public readonly record struct GpuReplayRenderBinding(ReplayStreamIdentity? Stream, GpuReplayAdapterNode? Adapter,
    GpuReplayArchitecture Architecture, GpuReplayAdapterRole Role, GpuReplayTime ObservedRange);

public readonly record struct GpuReplaySymptom(ReplayStreamIdentity? Stream, GpuReplayTime Time,
    GpuReplaySymptomKind Kind, GpuReplayContext Context);

/// <summary>Two nullable byte values from the same observation. Capacity or self-query cannot supply a target budget.</summary>
public readonly record struct GpuReplayBudgetSnapshot(GpuReplayScope Scope, ReplayProcessIdentity? Process,
    GpuReplayMemoryDomain? Domain, GpuReplayBudgetOrigin Origin, GpuReplayQpcClock Clock, long? Tick,
    ulong? CurrentUsageBytes, ulong? BudgetBytes);

/// <summary>One normalized residency operation with a fixture-local identity; a report label is not an observed completion.</summary>
public readonly record struct GpuReplayResidencyOperation(ulong OperationIdentity, GpuReplayScope Scope,
    ReplayStreamIdentity? Stream, GpuReplayMemoryDomain? Domain, GpuReplayTime Time,
    GpuReplayResidencyKind Kind, GpuReplayResidencyState State);

/// <summary>Coverage report for one source. Continuous sampling/transport is not continuous physical GPU pressure.</summary>
public readonly record struct GpuReplayCoverage(GpuReplayTime Range, GpuReplayCoverageState State,
    GpuReplayContinuity Continuity, ReplayCompletion Completion);

/// <summary>Every alternative is explicit; a missing signal or sensor does not count as checked.</summary>
public readonly record struct GpuReplayAlternatives(GpuReplayAlternativeState Cpu, GpuReplayAlternativeState SystemMemory,
    GpuReplayAlternativeState DiskOrIo, GpuReplayAlternativeState ShaderOrLoading, GpuReplayAlternativeState ThermalOrPower,
    GpuReplayAlternativeState FocusTransition);

public sealed record GpuReplayWindow(GpuReplayTime Range, GpuReplaySymptom? Symptom, GpuReplayRenderBinding? Render,
    GpuReplayCoverage? FrameCoverage, GpuReplayCoverage? BudgetCoverage, GpuReplayCoverage? ResidencyCoverage,
    GpuReplayCoverage? AlternativeCoverage, GpuReplayAlternatives Alternatives,
    IReadOnlyList<GpuReplayBudgetSnapshot>? Budgets, IReadOnlyList<GpuReplayResidencyOperation>? Residency);

/// <summary>Fixture-selected minimum symptom duration and explicit pressure rule. Not a calibrated native threshold.</summary>
public sealed record GpuReplayPolicy(GpuReplayPressureRule PressureRule, long MinimumSymptomTicks,
    int MaxWindows = 64, int MaxBudgetSnapshots = 2048, int MaxResidencyOperations = 2048);

public sealed record GpuReplayRequest(ReplayMode Mode, ReplayStreamIdentity? SelectedStream,
    GpuReplayMemoryDomain? RenderMemoryDomain, GpuReplayTime Capture, GpuReplayPolicy? Policy);
