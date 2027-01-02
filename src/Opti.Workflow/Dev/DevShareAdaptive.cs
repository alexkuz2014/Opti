using Opti.Core.Fixes;
using Opti.Fixes.Services;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Workflow.Dev;

/// <summary>Fixed local report section. No target, profile key, paths, journal identifiers or performance memory record.</summary>
internal static class DevShareAdaptive
{
    internal sealed record Value(int? RefreshHz,bool? GameModeEnabled,bool? WindowedOptimizationsEnabled,bool? VrrOptimizationsEnabled,AdaptiveGameGpuPreference? GameGpuPreference);
    internal sealed record Row(AdaptiveSettingKind Kind,Value Before,Value Expected,Value? Observed,AdaptiveSettingApplyState ApplyState,AdaptiveSettingReadbackState ReadbackState);
    internal sealed record Summary(bool ReceiptAccepted,AdaptiveRecheckState? State,AdaptiveRecheckReason? Reason,
        DateTimeOffset? BeforeCollectedUtc,DateTimeOffset? RecheckedUtc,IReadOnlyList<Row> Settings,
        int ConfirmedWrites,int ConfirmedAtRecheck,bool RestorePointWarningReported,bool RequiresReview,
        AdaptivePerformanceTrialState PerformanceTrialState,bool CanClaimPerformanceEffect,bool PerformanceProfileRetained,
        bool CanApplyAutomatically,bool CanRollbackAutomatically,PersonalTuneMemoryDisposition MemoryDisposition);

    private static string Fix(AdaptiveSettingKind kind)=>kind switch
    {
        AdaptiveSettingKind.DisplayRefresh=>FixIds.DisplayMaxHz, AdaptiveSettingKind.GameMode=>FixIds.GameModeOn,
        AdaptiveSettingKind.WindowedOptimizations=>FixIds.WindowedOptimizations,AdaptiveSettingKind.SingleGameGpuPreference=>FixIds.GpuPrefDgpu,_=>"",
    };
    private static Value Copy(AdaptiveSettingValue value)=>new(value.RefreshHz,value.GameModeEnabled,value.WindowedOptimizationsEnabled,value.VrrOptimizationsEnabled,value.GameGpuPreference);

    // Caller establishes exact live owner. This extra check prevents a different/changed Apply receipt from
    // being combined with confirmed setting rows even accidentally. It confers no new write authority.
    private static bool MatchesApply(AdaptiveFeedbackReport report,ApplyReport apply)
    {
        if(!report.ReceiptAccepted)return true;
        if(apply.Results.Count>report.Settings.Count || apply.Results.Any(row=>row is null||!report.Settings.Any(r=>Fix(r.Kind)==row.FixId))
            || apply.Results.Select(r=>r.FixId).Distinct(StringComparer.Ordinal).Count()!=apply.Results.Count
            || report.RestorePointWarningReported!=!string.IsNullOrWhiteSpace(apply.RestorePointWarning))return false;
        foreach(var setting in report.Settings)
        {
            var row=apply.Results.SingleOrDefault(r=>r.FixId==Fix(setting.Kind));
            if(setting.ApplyState==AdaptiveSettingApplyState.ConfirmedWrite)
            {
                if(row is not { Outcome:FixOutcome.Applied, Changes.Count:1, Unverified.Count:0, Error:null }
                    || row.Changes[0] is not { Id:>0,RolledBack:false } change || change.SessionId!=apply.SessionId || change.FixId!=row.FixId
                    || apply.UnrecordedReadbackCount!=0 || apply.RebootRequired)return false;
            }
            else if(setting.ApplyState==AdaptiveSettingApplyState.NoWrite && row is not { Outcome:FixOutcome.NothingToChange,Changes.Count:0 })return false;
        }
        return true;
    }

    internal static Summary Project(AdaptiveFeedbackReport report,DateTimeOffset? created,ApplyReport apply)
    {
        if(created is not { } at || report.BeforeCollectedUtc>at || report.RecheckedUtc>at || !MatchesApply(report,apply))
            report=AdaptiveFeedbackReport.Unconfirmed();
        var rows=report.Settings.Select(r=>new Row(r.Kind,Copy(r.Before),Copy(r.Expected),r.Observed is { } v?Copy(v):null,r.ApplyState,r.ReadbackState)).ToArray();
        return new(report.ReceiptAccepted,report.State,report.Reason,report.BeforeCollectedUtc,report.RecheckedUtc,Array.AsReadOnly(rows),
            report.ConfirmedWrites,report.ConfirmedAtRecheck,report.RestorePointWarningReported,report.RequiresReview,
            report.PerformanceTrialState,false,false,false,false,report.MemoryDisposition);
    }
}
