using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Workflow.Dev;

/// <summary>Optional anonymous numeric aggregate of the exact accepted post-window follow-up.
/// No local process name, role hint, path category, PID, signer, raw identity or profile.</summary>
internal static class DevShareIdleProcesses
{
    internal enum OrdinalScope { SelectedRowsInThisFollowup }
    internal sealed record Coverage(int InitialCandidates,int Attempted,int Paired,int CpuCovered,int ResidentCovered,int CommitCovered,
        int ReadCovered,int WriteCovered,int TransferCovered,bool EnumerationComplete,bool LimitReached);
    internal sealed record Row(int Ordinal,double PairedMilliseconds,double? CpuCapacityPercent,long? PrivateResidentLastBytes,
        long? PrivateCommitLastBytes,long? ReadTransferBytes,long? WriteTransferBytes,
        int? CpuRank,int? ResidentRank,int? CommitRank,int? TransferRank);
    internal sealed record Summary(DateTimeOffset StartedUtc,DateTimeOffset EndedUtc,DateTimeOffset AcceptedUtc,
        OrdinalScope Ordinals,Coverage Coverage,IReadOnlyList<Row> Rows,bool InitialCohortOnly,bool SeparateFromSystemWindow,
        bool HumanPresenceEstablished,bool ProcessIdentityEstablished,bool PhysicalDiskAttribution,bool NetworkAttribution,bool CauseEstablished,
        bool GameFrameEvidence,bool ActionAuthorized);

    internal static Summary? Project(BrainMonitoringReport report,MonitoringResult observation,ReliabilityResult? reliability,DateTimeOffset created)
    {
        if(!report.Matches(observation,reliability)||report.Quality!=BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds||
            report.OverallEndedUtc!=observation.EndedUtc||report.IdleProcesses is not { } accepted||
            !accepted.Matches(observation,reliability)||accepted.StartedUtc<observation.EndedUtc||accepted.EndedUtc<accepted.StartedUtc||
            accepted.AcceptedUtc<accepted.EndedUtc||created<accepted.AcceptedUtc)return null;
        // Capture already checked the complete bounded typed coverage and rank/metric coherence,
        // then detached the selected rows. Only its explicit internal numeric view is projected.
        var c=accepted.Coverage;
        var rows=accepted.AnonymousRows();
        if(rows.Count>12)return null;
        return new(accepted.StartedUtc.ToUniversalTime(),accepted.EndedUtc.ToUniversalTime(),accepted.AcceptedUtc.ToUniversalTime(),
            OrdinalScope.SelectedRowsInThisFollowup,new(c.InitialCandidates,c.Attempted,c.Paired,c.CpuCovered,c.ResidentCovered,c.CommitCovered,
                c.ReadCovered,c.WriteCovered,c.TransferCovered,c.EnumerationComplete,c.LimitReached),
            rows.Select(r=>new Row(r.Ordinal,Math.Round(r.PairedMilliseconds,3,MidpointRounding.ToEven),r.CpuCapacityPercent,
                r.PrivateResidentLastBytes,r.PrivateCommitLastBytes,r.ReadTransferBytes,r.WriteTransferBytes,
                r.CpuRank,r.ResidentRank,r.CommitRank,r.TransferRank)).ToArray(),
            true,true,false,false,false,false,false,false,false);
    }
}
