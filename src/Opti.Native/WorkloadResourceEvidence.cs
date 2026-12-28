namespace Opti.Native;

// Fixed executable basename classes; not signature, ownership, foreground/active role, or authorization.
public enum WorkloadResourceClass { Chrome, RustDesk, Obs, Steam, Spotify }
public enum WorkloadResourceState { Unavailable, Busy, Cancelled, ClockUncertain, BudgetExceeded, Partial, CompleteInitialCohort }
public enum WorkloadPairOutcome { Paired, AccessDenied, Exited, LifetimeChangedOrNew, AmbiguousClass, Unavailable, LimitSkipped, TimingUncertain }

public sealed record WorkloadResourcePairCount(WorkloadPairOutcome Outcome, int Processes);
public sealed record WorkloadResourceDelta(int CoveredProcesses, long? TransferBytes);
public sealed record WorkloadResourceMemory(int CoveredProcesses, long? FirstBytes, long? LastBytes);
public sealed record WorkloadResourceCpu(int CoveredProcesses, double? CapacityPercent, bool InconsistentAggregate)
{
    public bool ApproximateCapacityShare => true;
}
public sealed record WorkloadResourceGroup(WorkloadResourceClass Class, int InitialCandidates,
    IReadOnlyList<WorkloadResourcePairCount> Outcomes, double? MinimumPairedMilliseconds, double? MaximumPairedMilliseconds,
    WorkloadResourceCpu Cpu, WorkloadResourceDelta ReadIo, WorkloadResourceDelta WriteIo, WorkloadResourceDelta OtherIo,
    WorkloadResourceMemory PrivateResident, WorkloadResourceMemory PrivateCommit);

/// <summary>Only fixed-class aggregates from a bounded initial process cohort. Complete is relative to that
/// inspected cohort, never all application activity. Memory and I/O coverage are distinct; I/O accounting
/// does not identify a disk or network device. No lifetime IDs, per-process records or raw names survive.</summary>
public sealed class WorkloadResourceEvidence
{
    internal WorkloadResourceEvidence(WorkloadResourceState state, DateTimeOffset? started, DateTimeOffset? ended,
        double? elapsedMilliseconds, bool enumerationComplete, bool limitReached, int? logicalProcessorCount,
        IReadOnlyList<WorkloadResourceGroup> groups)
        => (State, StartedUtc, EndedUtc, ElapsedMilliseconds, EnumerationComplete, LimitReached, LogicalProcessorCount, Groups) =
            (state, started, ended, elapsedMilliseconds, enumerationComplete, limitReached, logicalProcessorCount, groups);

    public WorkloadResourceState State { get; }
    public DateTimeOffset? StartedUtc { get; }
    public DateTimeOffset? EndedUtc { get; }
    public double? ElapsedMilliseconds { get; }
    public bool EnumerationComplete { get; }
    public bool LimitReached { get; }
    public int? LogicalProcessorCount { get; }
    public IReadOnlyList<WorkloadResourceGroup> Groups { get; }
    public bool IsInitialCohortOnly => true;
    public bool UsesStaggeredReadBrackets => true;
    public bool ProvesAppActivityOrIdentity => false;
    public bool ProvesDiskOrNetworkAttribution => false;
    public bool ProvesGameFrameEffectOrCause => false;
    public bool CanAuthorizeProcessAction => false;

    internal static WorkloadResourceEvidence Empty(WorkloadResourceState state)
        => new(state, null, null, null, false, state == WorkloadResourceState.BudgetExceeded, null, []);
}

// The private adapter/fixture seam never exports raw process identity or source records.
internal sealed record WorkloadCandidate(int Pid, WorkloadResourceClass Class, bool Ambiguous = false);
internal sealed record WorkloadEnumeration(bool Succeeded, bool Complete, bool LimitReached, long BeforeEnumerationFileTime,
    IReadOnlyList<WorkloadCandidate> Candidates);
internal readonly record struct WorkloadLifetime(int Pid, long CreatedFileTime);
internal readonly record struct WorkloadIdentity(WorkloadLifetime? Lifetime, WorkloadPairOutcome Failure);
internal readonly record struct WorkloadCpuTimes(long Kernel100Ns, long User100Ns);
internal readonly record struct WorkloadIo(ulong? Read, ulong? Write, ulong? Other);
internal readonly record struct WorkloadCounters(WorkloadCpuTimes? Cpu, WorkloadIo? Io, ProcessMemoryCounters? Memory);
internal readonly record struct WorkloadOpened(IWorkloadResourceHandle? Handle, WorkloadPairOutcome Failure);
internal interface IWorkloadResourceHandle : IDisposable
{
    WorkloadIdentity ReadIdentity();
    WorkloadResourceClass? ReadClass();
    WorkloadCounters ReadCounters();
}
internal interface IWorkloadResourceSource
{
    WorkloadEnumeration Enumerate(long beforeEnumerationFileTime, Func<bool> stop);
    int? ReadLogicalProcessorCount();
    WorkloadOpened Open(int pid);
}
