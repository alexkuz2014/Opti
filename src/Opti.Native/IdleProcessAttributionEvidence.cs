using System.Text.Json.Serialization;

namespace Opti.Native;

// Fixed basename context only. Not signer, installed-program identity, actual role/activity or threat attribution.
public enum IdleProcessRoleHint { Unknown, ChromeNameMatch, RustDeskNameMatch, ObsNameMatch, SteamNameMatch, SpotifyNameMatch, WindowsMaintenanceNameMatch, WindowsSecurityNameMatch }
public enum IdleProcessPathCategory { Unknown, WindowsDirectoryText, ProgramFilesText, UserTempText }
public enum IdleProcessSignerCategory { Unknown }
public sealed record IdleProcessCoverage(int InitialCandidates, int AttemptedHandles, int PairedProcesses,
    int CpuCovered, int PrivateCommitCovered, int PrivateResidentCovered, int ReadTransferCovered, int WriteTransferCovered,
    int BothTransferCovered, IReadOnlyList<WorkloadResourcePairCount> Outcomes);
public sealed record IdleProcessMemoryPair(long FirstBytes,long LastBytes);

/// <summary>One selected same-held-lifetime pair. Arbitrary names are local UI only; default serialization and ToString do not reveal them.</summary>
public sealed record IdleProcessAttributionRow(int Ordinal, [property:JsonIgnore] string? LocalSafeBasename,
    IdleProcessRoleHint RoleHint, IdleProcessPathCategory PathCategory, IdleProcessSignerCategory SignerCategory,
    double PairedMilliseconds, double? CpuCapacityPercent, IdleProcessMemoryPair? PrivateCommit, IdleProcessMemoryPair? PrivateResident,
    long? ReadTransferBytes, long? WriteTransferBytes, int? CpuRank, int? CommitRank, int? ResidentRank, int? TransferRank)
{
    public override string ToString() => $"Idle process row {Ordinal}";
}

/// <summary>Bounded observed initial cohort, not all processes. User-requested idle context is not measured idleness.
/// Independent top 3 positive readings by each covered metric, union max 12; skipped/unavailable evidence is never zero.
/// Aggregate transfer counters are not physical SSD/disk-device attribution.</summary>
public sealed class IdleProcessAttributionEvidence
{
    internal IdleProcessAttributionEvidence(WorkloadResourceState state, DateTimeOffset? started, DateTimeOffset? ended,
        double? elapsedMilliseconds, bool enumerationComplete, bool limitReached, int? logicalProcessorCount,
        IdleProcessCoverage? coverage, IReadOnlyList<IdleProcessAttributionRow> rows)
        => (State,StartedUtc,EndedUtc,ElapsedMilliseconds,EnumerationComplete,LimitReached,LogicalProcessorCount,Coverage,Rows)=
            (state,started,ended,elapsedMilliseconds,enumerationComplete,limitReached,logicalProcessorCount,coverage,rows);
    public WorkloadResourceState State { get; }
    public DateTimeOffset? StartedUtc { get; }
    public DateTimeOffset? EndedUtc { get; }
    public double? ElapsedMilliseconds { get; }
    public bool EnumerationComplete { get; }
    public bool LimitReached { get; }
    public int? LogicalProcessorCount { get; }
    public IdleProcessCoverage? Coverage { get; }
    public IReadOnlyList<IdleProcessAttributionRow> Rows { get; }
    public bool IsInitialCohortOnly => true;
    public bool ProvesIdleOrBackgroundActivity => false;
    public bool ProvesInstalledIdentityOrSigner => false;
    public bool ProvesPhysicalDiskOrNetworkAttribution => false;
    public bool ProvesGameFrameEffectOrCause => false;
    public bool CanAuthorizeProcessAction => false;
    internal static IdleProcessAttributionEvidence Empty(WorkloadResourceState state) =>
        new(state,null,null,null,false,state==WorkloadResourceState.BudgetExceeded,null,null,[]);
}

// Private adapter/fixture contract. Native paths and process identities do not leave this layer.
internal sealed record IdleProcessCandidate(int Pid,string? SafeSnapshotBasename,bool Ambiguous=false)
{
    public override string ToString()=>"Private initial process candidate";
}
internal sealed record IdleProcessEnumeration(bool Succeeded,bool Complete,bool LimitReached,long BeforeEnumerationFileTime,IReadOnlyList<IdleProcessCandidate> Candidates);
internal sealed record IdleProcessImageHint(string? SafeBasename,IdleProcessPathCategory PathCategory)
{
    public override string ToString()=>"Private image hint";
}
internal readonly record struct IdleProcessOpened(IIdleProcessReadHandle? Handle,WorkloadPairOutcome Failure);
internal interface IIdleProcessReadHandle : IDisposable
{
    WorkloadIdentity ReadIdentity();
    IdleProcessImageHint? ReadImageHint();
    WorkloadCounters ReadCounters();
}
internal interface IIdleProcessSource
{
    IdleProcessEnumeration Enumerate(long beforeEnumerationFileTime,Func<bool> stop);
    int? ReadLogicalProcessorCount();
    IdleProcessOpened Open(int pid);
}
