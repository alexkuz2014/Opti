using System.Text.Json.Serialization;
using Opti.Core.Profile;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Workflow.Dev;

/// <summary>Explicitly selected historical aggregate only. Never serialize the actual profile,
/// input tracker, process cohort, hardware identity or any raw sample.</summary>
internal static class DevShareIdleHardware
{
    internal enum TrendScope { LastReturnedWindow,CompletedWindows }
    internal sealed record Counter(MonitoringMetric Metric,int CoveredSlots,double? Average);
    internal sealed record IdleMinute(int RelativeMinuteIndex,int AttemptedSlots,int IdleSlots,int ActiveSlots,int UnknownInputSlots,
        int IdleJointCoreCoveredSlots,double? IdleCpuAverage,double? IdleRamAverage,double? IdleCommitAverage,
        int IdleCpuCoveredSlots,int IdleDiskContextCoveredSlots,int IdleCommitCoveredSlots,
        int IdleHighCpuSlots,int IdleDiskPressureSlots,int IdleCommitPressureSlots,
        int IdleAcSlots,int IdleBatterySlots,int IdleUnknownPowerSlots,IReadOnlyList<Counter> IdleCounters);
    internal sealed record Trend(TrendScope Scope,IdleHardwareTrendCoverage Coverage,int IdleSlots,int ActiveSlots,int UnknownInputSlots,
        int LongestIdleRun,int LongestIdleHighCpuRun,int LongestIdleDiskPressureRun,int LongestIdleCommitPressureRun,
        bool SustainedIdleHighCpu,bool SustainedIdleDiskPressure,bool SustainedIdleCommitPressure,
        IReadOnlyList<IdleMinute> Minutes,bool ContinuousCoverageEstablished,bool HumanPresenceEstablished,bool CauseEstablished,bool ActionAuthorized);
    internal sealed record CpuClock(int Ordinal,int? ReportedCurrentMhz,int? ReportedMaximumMhz);
    internal sealed record Disk(int Ordinal,DiskMediaType MediaType,HardwareDiskBus Bus,HardwareDiskHealth? Health,
        IReadOnlyList<HardwareDiskOperation>? OperationalStatus,HardwareSnapshotCoverage ReliabilityCoverage,
        int? TemperatureC,int? ReportedTemperatureLimitC,int? WearPercent);
    internal sealed record Memory(long? PhysicalTotalBytes,long? PhysicalAvailableBytes,long? CommitTotalBytes,long? CommitLimitBytes);
    internal sealed record Power(bool? OnAcPower,bool? BatteryPresentReported,int? BatteryChargePercent);
    internal sealed record Hardware(BrainHardwareBehaviorResolution.Quality State,DateTimeOffset StartedUtc,DateTimeOffset EndedUtc,DateTimeOffset AcceptedUtc,
        HardwareSnapshotCoverage CpuCoverage,IReadOnlyList<CpuClock>? CpuClocks,
        HardwareSnapshotCoverage DiskCoverage,IReadOnlyList<Disk>? Disks,
        HardwareSnapshotCoverage MemoryCoverage,Memory? Memory,HardwareSnapshotCoverage PowerCoverage,Power? Power,
        HardwareSnapshotCoverage AcpiCoverage,double? WarmestAcpiZoneC,
        HardwareSnapshotCoverage GpuTemperatureCoverage,HardwareSnapshotCoverage GpuPowerCoverage,
        HardwareSnapshotCoverage FanCoverage,HardwareSnapshotCoverage CpuPackageTemperatureCoverage,
        bool SeparateFromMonitoringWindow,bool ThrottleEstablished,bool CauseEstablished,bool ActionAuthorized);
    internal sealed record Summary(
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] Trend? IdleTrend,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] Hardware? HardwareBehavior);

    internal static Summary? Project(BrainMonitoringReport report,MonitoringResult observation,ReliabilityResult? reliability,DateTimeOffset created)
    {
        if(!report.Matches(observation,reliability)||report.Quality!=BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds||
            report.OverallEndedUtc!=observation.EndedUtc||created<observation.EndedUtc||report.CompletedWindows is not (>=1 and <=12))return null;
        var trend=ProjectTrend(report);
        var hardware=ProjectHardware(report.HardwareBehavior,observation,created);
        return trend is null&&hardware is null?null:new(trend,hardware);
    }
    private static double? Rounded(double? value)=>value is double n?Math.Round(n,3,MidpointRounding.ToEven):null;
    private static Trend? ProjectTrend(BrainMonitoringReport report)
    {
        // IdleTrend is a detached, validated getter-only assessment bound to this exact report.
        // Never reconstruct history from independent means or from a copied monitoring receipt.
        if(report.IdleTrend is not {Coverage:IdleHardwareTrendCoverage.Covered or IdleHardwareTrendCoverage.Partial,Summary:{ } trend} accepted||
            trend.Minutes is not {Count:>=5 and <=60} minutes||minutes.Count!=5&&minutes.Count!=5*report.CompletedWindows)return null;
        var rows=minutes.Select(m=>new IdleMinute(m.MinuteIndex,m.AttemptedSlots,m.Idle.Slots,m.Active.Slots,m.Unknown.Slots,
            m.Idle.CoreCoveredSlots,Rounded(m.Idle.CpuAverage),Rounded(m.Idle.RamAverage),Rounded(m.Idle.CommitAverage),
            m.Idle.CpuCoveredSlots,m.Idle.DiskContextCoveredSlots,m.Idle.CommitCoveredSlots,
            m.Idle.HighCpuSlots,m.Idle.DiskPressureSlots,m.Idle.CommitPressureSlots,m.Idle.AcSlots,m.Idle.BatterySlots,m.Idle.UnknownPowerSlots,
            m.Idle.Counters.Select(c=>new Counter(c.Metric,c.CoveredSlots,Rounded(c.Average))).ToArray())).ToArray();
        return new(minutes.Count==5?TrendScope.LastReturnedWindow:TrendScope.CompletedWindows,accepted.Coverage,trend.IdleSlots,trend.ActiveSlots,trend.UnknownSlots,
            trend.LongestIdleRun,trend.LongestIdleHighCpuRun,trend.LongestIdleDiskPressureRun,trend.LongestIdleCommitPressureRun,
            accepted.HasSustainedIdleHighCpu,accepted.HasSustainedIdleDiskPressure,accepted.HasSustainedIdleCommitPressure,rows,false,false,false,false);
    }
    private static Hardware? ProjectHardware(BrainHardwareBehaviorResolution? accepted,MonitoringResult observation,DateTimeOffset created)
    {
        // Snapshot lists and scalars were copied and validated at accepted follow-up capture.
        // Timestamp ordering guards historical export; it is not a new freshness assertion.
        if(accepted is not {Snapshot:{ } s,AcceptedUtc:DateTimeOffset acceptedUtc}||!accepted.Matches(observation)||
            s.StartedUtc<observation.EndedUtc||s.EndedUtc<s.StartedUtc||acceptedUtc<s.EndedUtc||created<acceptedUtc)return null;
        return new(accepted.State,s.StartedUtc.ToUniversalTime(),s.EndedUtc.ToUniversalTime(),acceptedUtc.ToUniversalTime(),
            s.CpuCoverage,s.CpuClocks?.Select(c=>new CpuClock(c.Ordinal,c.ReportedCurrentMhz,c.ReportedMaximumMhz)).ToArray(),
            s.DiskCoverage,s.Disks?.Select(d=>new Disk(d.Ordinal,d.MediaType,d.Bus,d.Health,d.OperationalStatus?.ToArray(),d.ReliabilityCoverage,
                d.TemperatureC,d.ReportedTemperatureLimitC,d.WearPercent)).ToArray(),
            s.MemoryCoverage,s.Memory is { } m?new(m.PhysicalTotalBytes,m.PhysicalAvailableBytes,m.CommitTotalBytes,m.CommitLimitBytes):null,
            s.PowerCoverage,s.Power is { } p?new(p.OnAcPower,p.BatteryPresentReported,p.BatteryChargePercent):null,
            s.AcpiCoverage,Rounded(s.WarmestAcpiZoneC),s.GpuTemperatureCoverage,s.GpuPowerCoverage,s.FanCoverage,s.CpuPackageTemperatureCoverage,
            true,false,false,false);
    }
}
