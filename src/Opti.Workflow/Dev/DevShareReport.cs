using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Stutter;
using Opti.Core.Profile;
using Opti.Core.Tweaks;
using Opti.Fixes.Services;
using Opti.Measure.Stats;
using Opti.Workflow.Game;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;
using Opti.Workflow.Stutter;

namespace Opti.Workflow.Dev;

[Flags]
public enum DevShareSections
{
    None=0, Hardware=1, CollectorStatus=2, Diagnostics=4, Measurements=8,
    Actions=16, SyntheticDemo=32, SystemObservation=64, Monitoring=128, ReliabilityEvidence=256, BrowserMemory=512, Adaptive=1024, WorkloadResources=2048, UiIssues=4096, ResumeTasks=8192, GpuResources=16384, IdleHardwareEvidence=32768, SecurityEvidence=65536,
    // Legacy broad selection deliberately excludes the separately opted-in input activity summary.
    All=Hardware|CollectorStatus|Diagnostics|Measurements|Actions|SyntheticDemo|SystemObservation|Monitoring|ReliabilityEvidence|BrowserMemory|Adaptive|WorkloadResources|UiIssues|ResumeTasks|GpuResources|SecurityEvidence,
}

public enum DevShareStage
{
    Unknown, Startup, AnalysisCompleted, MeasurementCompleted, ActionCompleted,
    RollbackCompleted, StartupFailed, ManualPreview, SystemObservationCompleted, SyntheticDemoCompleted, RuntimeFailed, MonitoringCompleted, UiIssueObserved, ResumeTaskCompleted,
}

/// <summary>Immutable, local, allowlisted snapshot of already supplied diagnostic results.
/// No collection, disk access, logging, transport, or authority to act. Null means missing or unverifiable.
/// This is not a profile export and cannot be imported as a measurement or journal.</summary>
public sealed class DevShareReport
{
    public const int MaximumUtf8Bytes = 256 * 1024;
    private const int MaxStatusRows=256, MaxFindings=128, MaxFixReferences=128, MaxActionRows=128,
        MaxMeasurements=24, MaxIntervals=100_000, MaxCount=1_000_000, MaxTotalFixReferences=512;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues:false) },
    };
    private readonly string _json;
    private DevShareReport(ReportDto dto)
    {
        _json=JsonSerializer.Serialize(dto, JsonOptions);
        if (Encoding.UTF8.GetByteCount(_json)>MaximumUtf8Bytes)
            throw new InvalidOperationException("Safe diagnostic snapshot exceeds its fixed size limit.");
    }
    public string ToJson() => _json;

    public static DevShareReport Build(AnalysisResult? analysis, DevShareBuildIdentity build, DateTimeOffset createdAt,
        DateTimeOffset? collectedAt=null, DevShareSections sections=DevShareSections.All,
        DevShareStage stage=DevShareStage.ManualPreview, IReadOnlyList<MeasurementRun>? measurements=null,
        ApplyReport? applyReport=null, RollbackReport? rollbackReport=null, AntiStutterLabResult? demo=null,
        StutterResult? observation=null, MonitoringResult? monitoring=null, ReliabilityResult? reliability=null, AdaptiveFeedbackReport? adaptive=null, BrainMonitoringReport? brain=null, DevUiIssueSummary? uiIssues=null, DevShareResumeTasks? resumeTasks=null)
    {
        sections &= DevShareSections.All | DevShareSections.IdleHardwareEvidence;
        // A standalone UI notification is deliberately metadata + fixed issue counts only.
        // It must not pretend the previous hardware/measurement/action belongs to this notification.
        if (stage is DevShareStage.UiIssueObserved or DevShareStage.ResumeTaskCompleted)
        {
            analysis = null; collectedAt = null; measurements = null; applyReport = null; rollbackReport = null;
            demo = null; observation = null; monitoring = null; reliability = null; adaptive = null; brain = null;
        }
        bool Include(DevShareSections s) => (sections & s)==s;
        var creation=Utc(createdAt);
        var collection=analysis is not null && creation.HasValue && Utc(collectedAt) is { } time && time<=creation.Value ? time : (DateTimeOffset?)null;
        var collectors=analysis is null ? null : Collectors(analysis);
        return new(new ReportDto(
            "opti.dev.share.v1", creation, collection, Enum.IsDefined(stage) ? stage : DevShareStage.Unknown,
            build ?? DevShareBuildIdentity.Unknown, sections,
            Include(DevShareSections.Hardware) && analysis?.Profile is { } p
                ? DevShareHardware.Build(p, collectors?.Rows.Any(row => row.Collector==CollectorKind.Device && row.Status==CollectorStatus.ReportedNoException)==true) : null,
            Include(DevShareSections.CollectorStatus) ? collectors : null,
            Include(DevShareSections.Diagnostics) && analysis is not null ? Diagnostics(analysis.Findings) : null,
            Include(DevShareSections.Measurements) && measurements is not null ? Measurements(measurements) : null,
            Include(DevShareSections.Actions) && (applyReport is not null || rollbackReport is not null)
                ? new(Actions(applyReport), Rollback(rollbackReport)) : null,
            Include(DevShareSections.SyntheticDemo) && demo is not null ? Demo(demo) : null,
            Include(DevShareSections.SystemObservation) && observation is not null ? Observation(observation) : null,
            Include(DevShareSections.Monitoring) && monitoring is not null ? DevShareMonitoring.Project(monitoring, creation) : null,
            Include(DevShareSections.ReliabilityEvidence) && monitoring is not null && reliability is not null
                ? DevShareReliability.Project(reliability, monitoring, creation) : null,
            Include(DevShareSections.BrowserMemory) && analysis?.Profile?.Memory?.ProcessMemory is { } browserMemory
                ? BrowserMemoryReportProjection.Project(browserMemory, creation) : null,
            Include(DevShareSections.Adaptive) && stage == DevShareStage.ActionCompleted && applyReport is not null && adaptive is not null
                ? DevShareAdaptive.Project(adaptive,creation,applyReport) : null,
            Include(DevShareSections.Monitoring) && stage == DevShareStage.MonitoringCompleted && monitoring is not null && brain is not null
                ? DevShareBrain.Project(brain, monitoring, reliability, creation, Include(DevShareSections.ReliabilityEvidence), Include(DevShareSections.WorkloadResources), Include(DevShareSections.GpuResources), Include(DevShareSections.SecurityEvidence), Include(DevShareSections.IdleHardwareEvidence)) : null,
            Include(DevShareSections.UiIssues) && build?.DevBuild == true && stage is not (DevShareStage.Startup or DevShareStage.StartupFailed)
                ? uiIssues : null,
            Include(DevShareSections.ResumeTasks) && build?.DevBuild == true &&
                (stage == DevShareStage.ActionCompleted && applyReport is not null ||
                 stage == DevShareStage.RollbackCompleted && rollbackReport is not null ||
                 stage == DevShareStage.ResumeTaskCompleted) ? resumeTasks : null));
    }
    private sealed record ReportDto(string Schema, DateTimeOffset? CreatedAtUtc, DateTimeOffset? AnalysisCollectedAtUtc,
        DevShareStage Stage, DevShareBuildIdentity Build, DevShareSections IncludedSections, SafeHardware? Hardware,
        CollectorSummary? CollectorStatus, DiagnosticSummary? Diagnostics, MeasurementSummary? Measurements,
        ActionSummary? Actions, SyntheticSummary? SyntheticDemo, ObservationSummary? SystemObservation,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] DevShareMonitoring.Summary? Monitoring,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] DevShareReliability.Summary? ReliabilityEvidence,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] BrowserMemoryReportProjection.Summary? BrowserMemory,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] DevShareAdaptive.Summary? Adaptive,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] DevShareBrain.Summary? BrainObservation,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] DevUiIssueSummary? UiIssues,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] DevShareResumeTasks? ResumeTasks);

    private static DateTimeOffset? Utc(DateTimeOffset? value) => value is { } v && v.UtcDateTime.Year is >=2000 and <=2100 ? v.ToUniversalTime() : null;
    private static int? Count(int? n, int max=MaxCount) => n is >=0 && n<=max ? n : null;
    private static int? Positive(int? n,int max) => n is >0 && n<=max ? n : null;
    private static double? Number(double? x,double minimum,double maximum) => x is double n && double.IsFinite(n)
        && n>=minimum && n<=maximum ? Math.Round(n,3,MidpointRounding.ToEven) : null;
    private static double? PositiveNumber(double? x,double maximum) => x is >0 && Number(x,0,maximum) is >0 and var n ? n : null;
    private static T? KnownEnum<T>(T value) where T:struct,Enum => Enum.IsDefined(value) ? value : null;

    private enum CollectorKind
    {
        Device,OperatingSystem,Cpu,GraphicsDisplay,Memory,Storage,Power,Thermal,TimersSecurity,GraphicsSettings,
        Background,Obs,Network,Games,InputDrivers,DriversAudit,AdapterCapabilities,StorageActivity,NetworkQuality,ServiceReachability,
    }
    private enum CollectorStatus { NotRecorded, ReportedNoException, ReportedFailure, Ambiguous, NotExaminedLimit }
    private static readonly Dictionary<string,CollectorKind> CollectorNames = new(StringComparer.Ordinal)
    {
        ["Устройство"]=CollectorKind.Device, ["Windows"]=CollectorKind.OperatingSystem, ["Процессор"]=CollectorKind.Cpu,
        ["Видеокарты и экраны"]=CollectorKind.GraphicsDisplay, ["Память"]=CollectorKind.Memory, ["Диски"]=CollectorKind.Storage,
        ["Питание"]=CollectorKind.Power, ["Температуры"]=CollectorKind.Thermal, ["Таймеры и безопасность"]=CollectorKind.TimersSecurity,
        ["Графические настройки Windows"]=CollectorKind.GraphicsSettings, ["Фоновые программы"]=CollectorKind.Background, ["OBS"]=CollectorKind.Obs,
        ["Сеть"]=CollectorKind.Network, ["Игры"]=CollectorKind.Games, ["Драйверы и настройки ввода"]=CollectorKind.InputDrivers,
        ["Драйверы и реестр"]=CollectorKind.DriversAudit, ["NVIDIA: BAR1 и PCIe"]=CollectorKind.AdapterCapabilities,
        ["Нагрузка на диск"]=CollectorKind.StorageActivity, ["Качество сети"]=CollectorKind.NetworkQuality,
        ["Доступность сервисов"]=CollectorKind.ServiceReachability,
    };
    private sealed record CollectorRow(CollectorKind Collector,CollectorStatus Status,double? ElapsedMs);
    private sealed record CollectorSummary(int? TimingRows,int? KnownRows,int? OtherRows,int? ReportedFailureRows,
        int? ProfileErrorCount,IReadOnlyList<CollectorRow> Rows,bool InputLimitReached);
    private static CollectorSummary Collectors(AnalysisResult a)
    {
        var list=a.Timings;
        bool limited=list?.Count>MaxStatusRows;
        var known=new Dictionary<CollectorKind,List<CollectorTiming>>();
        int knownCount=0, failures=0;
        if(!limited && list is not null)
        {
            foreach(var timing in list)
            {
                if(timing is null) continue;
                if(timing.Error is not null) failures++;
                if(timing.Name is not {Length:>0 and <=64} name || !CollectorNames.TryGetValue(name,out var kind)) continue;
                knownCount++;
                if(!known.TryGetValue(kind,out var rows)) known[kind]=rows=[];
                rows.Add(timing);
            }
        }
        var result=Enum.GetValues<CollectorKind>().Select(kind =>
        {
            if(limited) return new CollectorRow(kind,CollectorStatus.NotExaminedLimit,null);
            if(!known.TryGetValue(kind,out var rows)) return new CollectorRow(kind,CollectorStatus.NotRecorded,null);
            if(rows.Count!=1) return new CollectorRow(kind,CollectorStatus.Ambiguous,null);
            return new CollectorRow(kind,rows[0].Error is null ? CollectorStatus.ReportedNoException : CollectorStatus.ReportedFailure,
                Number(rows[0].Elapsed.TotalMilliseconds,0,1_800_000));
        }).ToArray();
        return new(limited ? null : list?.Count, limited || list is null ? null : knownCount,
            limited || list is null ? null : list.Count-knownCount, limited || list is null ? null : failures,
            Count(a.Profile?.CollectorErrors?.Count),result,limited);
    }

    private static readonly HashSet<string> FindingIds = new(StringComparer.Ordinal)
    {
        "DISP_LOW_HZ","HYBRID_GAME_ON_IGPU","HYBRID_NO_MUX_INFO","DRIVER_OLD","DRIVERS_UPDATE","REGISTRY_AUDIT","BIOS_OLD",
        "VIRTUAL_MACHINE","SYSTEM_RESTORE_OFF","RAM_MIXED_MODULES","DISP_PRIMARY_SLOW","DISP_60HZ_CAP_TIP","DISP_RES_HEAVY","BOOT_LIMITS",
        "GAME_GTA5_PROFILE","GPU_PANEL_TIPS","GPU_REBAR_CHECK","PERIPHERAL_SOFTWARE","DISK_BUSY","GAME_DISK_FULL","GAME_LOAD_TIPS",
        "GPU_PCIE_WIDTH","DISK_NVME_HOT","GPU_MSI_OFF","NET_RSS_OFF","NET_SERVICES","STUTTER_CAUSES","NET_WIFI_CROWDED","BATTERY_WORN",
        "AV_MULTIPLE","RAM_BELOW_RATED","RAM_SINGLE_CHANNEL","RAM_PRESSURE","THERMAL_THROTTLE","DISK_FULL","DISK_HEALTH","HW_WEAK",
        "OS_UPDATES_STALE","OS_END_OF_SUPPORT","GPU_LEGACY","POWER_ON_BATTERY","BG_CPU_HOG","GAME_ON_HDD","NET_UNSTABLE","NET_HIGH_PING",
        "NET_WIFI_WEAK","NET_LINK_SLOW","NET_VPN_PROXY","NET_BACKGROUND_TRAFFIC","NET_AUTOTUNING_OFF","NET_EEE_ON","NET_NAGLE_CANDIDATE",
        "OBS_DISPLAY_CAPTURE_HYBRID","OBS_ADMIN","OBS_REPLAY_BUFFER_BIG","OBS_RECORDING_X264","OVERLAY_HEAVY","NET_WIFI_GAMING","NET_ADAPTER_POWER_SAVING",
        "NET_BUFFERBLOAT","GPU_DRIVER_MISSING","DEVICES_WITHOUT_DRIVERS","MONITOR_ON_IGPU","FRESH_WINDOWS","AMD_X3D_DRIVER","INTEL_HYBRID_WIN10",
        "PENDING_REBOOT","PAGEFILE_DISABLED","INPUT_SETTINGS","POWER_BATTERY_PLAN","BCD_RISKY_TIMERS","MPO_KEY_SET","HVCI_ON","DPC_LATENCY_HIGH",
        "STARTUP_HEAVY","WIN_GAME_SETTINGS","HAGS_AB_CANDIDATE","TIMER_RES_AB_CANDIDATE",
    };
    private static readonly HashSet<string> AllowedFixIds = new(new string[]
    {
        FixIds.DisplayMaxHz,FixIds.GpuPrefDgpu,FixIds.WindowedOptimizations,FixIds.GameModeOn,FixIds.GameDvrOff,FixIds.MpoReset,
        FixIds.HagsAb,FixIds.PowerSchemePerf,FixIds.PowerAcTuning,FixIds.PowerThrottlingOff,FixIds.BcdTimersReset,FixIds.TimerResGlobal,
        FixIds.ObsGameCapture,FixIds.ObsNoAdmin,FixIds.StartupDisable,FixIds.NetAdapterPowerOff,FixIds.MouseAccelOff,FixIds.AccessibilityHotkeysOff,
        FixIds.PageFileAuto,FixIds.RegistryPerfDefaults,FixIds.RegistrySecurityDefaults,FixIds.NetNagleOff,FixIds.NetEeeOff,FixIds.TrimOn,
        FixIds.BcdBootLimitsReset,FixIds.NetRssOn,
    }.Concat(TweakCatalog.All.Select(t=>t.FixId)),StringComparer.Ordinal);
    private static string? KnownId(HashSet<string> set,string? value) => value is {Length:>0 and <=96} && set.TryGetValue(value,out var canonical) ? canonical : null;
    private sealed record DiagnosticRow(string Id,Severity? ReportedSeverity,bool IsHardwareLimitation,IReadOnlyList<string>? CatalogFixReferences,
        int? OtherFixReferenceCount);
    private sealed record DiagnosticSummary(int? FindingRows,int? OmittedRows,IReadOnlyList<DiagnosticRow>? Rows,bool InputLimitReached);
    private static DiagnosticSummary Diagnostics(IReadOnlyList<Finding>? findings)
    {
        if(findings is null || findings.Count>MaxFindings) return new(null,null,null,findings?.Count>MaxFindings);
        // Entire individual reference list is omitted if beyond its bound; no arbitrary names are copied.
        var rows=new List<DiagnosticRow>();
        bool limit=false;
        int remainingReferences=MaxTotalFixReferences;
        foreach(var f in findings)
        {
            if(f is null || KnownId(FindingIds,f.Id) is not { } id) continue;
            var refs=f.FixIds;
            bool tooMany=refs?.Count>MaxFixReferences || refs?.Count>remainingReferences; limit|=tooMany;
            if(refs is not null && !tooMany) remainingReferences-=refs.Count;
            string[]? known=refs is null || tooMany ? null : refs.Select(x=>KnownId(AllowedFixIds,x)).OfType<string>().ToArray();
            rows.Add(new(id,KnownEnum(f.Severity),f.IsHardwareLimitation,known?.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                known is null ? null : refs!.Count-known.Length));
        }
        return new(findings.Count,findings.Count-rows.Count,rows.OrderBy(r=>r.Id,StringComparer.Ordinal).ToArray(),limit);
    }

    private enum MeasurementSource { Unknown, EtwPresentCalls, PresentMon, OptiBenchSyntheticScene }
    private enum IntervalQuality { Unavailable, UnsupportedSource, InvalidOrOverLimit, ReportedIntervals }
    private sealed record MeasurementRow(MeasurementSource Source,bool? SyntheticScene,int? IntervalRows,IntervalQuality Quality,
        double? SummedIntervalSeconds,double? MedianMs,double? P95Ms,double? P99Ms,double? P999Ms,
        int? WarningCount,bool ReportedThermalThrottled,double? RequestedDurationSec,double? WarmupSec,
        int? Width,int? Height,int? RefreshHz,bool? OnAcPower,double? IndependentFlipShare,
        double? AvgFrameStartToDisplayMs,double? AvgPresentCallToDisplayMs,double? AvgPcLatencyMs);
    private sealed record MeasurementSummary(IReadOnlyList<MeasurementRow>? Rows,bool InputLimitReached);
    private static MeasurementSummary Measurements(IReadOnlyList<MeasurementRun> runs)
    {
        if(runs.Count>MaxMeasurements || runs.Any(r=>r is null)) return new(null,runs.Count>MaxMeasurements);
        return new(runs.Select(Measurement).ToArray(),false);
    }
    private static MeasurementRow Measurement(MeasurementRun run)
    {
        var source=run.Source switch { "ETW"=>MeasurementSource.EtwPresentCalls, "PresentMon"=>MeasurementSource.PresentMon,
            "Opti.Bench"=>MeasurementSource.OptiBenchSyntheticScene, _=>MeasurementSource.Unknown };
        var intervals=run.FrameTimesMs;
        double[]? sorted=null;
        double? seconds=null;
        var quality=IntervalQuality.Unavailable;
        if(source==MeasurementSource.Unknown) quality=IntervalQuality.UnsupportedSource;
        else if(intervals is {Count:>0})
        {
            quality=IntervalQuality.InvalidOrOverLimit;
            if(intervals.Count<=MaxIntervals && intervals.All(n=>double.IsFinite(n) && n>0 && n<=120_000))
            {
                var duration=intervals.Sum()/1000d;
                if(Number(duration,0,3600) is { } accepted && accepted>0)
                {
                    sorted=intervals.ToArray(); Array.Sort(sorted); seconds=accepted; quality=IntervalQuality.ReportedIntervals;
                }
            }
        }
        double? P(int min,double percentile) => sorted?.Length>=min ? PositiveNumber(Metrics.PercentileSorted(sorted,percentile),120_000) : null;
        var c=run.Conditions;
        bool presentMon=source==MeasurementSource.PresentMon;
        return new(source,source==MeasurementSource.Unknown ? null : source==MeasurementSource.OptiBenchSyntheticScene,
            Count(intervals?.Count,MaxIntervals),quality,seconds,P(3,50),P(20,95),P(100,99),P(1000,99.9),
            Count(run.Warnings?.Count),run.ThermalThrottled,PositiveNumber(c?.RequestedDurationSec,3600),Number(c?.WarmupSec,0,3600),
            Positive(c?.Width,65_536),Positive(c?.Height,65_536),Positive(c?.RefreshHz,2000),c?.OnAcPower,
            presentMon && quality==IntervalQuality.ReportedIntervals ? Number(run.IndependentFlipShare,0,1) : null,
            presentMon && quality==IntervalQuality.ReportedIntervals && run.PresentMonDisplayColumns?.DisplayLatency==true ? PositiveNumber(run.AvgFrameStartToDisplayMs,120_000) : null,
            presentMon && quality==IntervalQuality.ReportedIntervals && run.PresentMonDisplayColumns?.MsUntilDisplayed==true ? PositiveNumber(run.AvgPresentCallToDisplayMs,120_000) : null,
            presentMon && quality==IntervalQuality.ReportedIntervals ? PositiveNumber(run.AvgPcLatencyMs,120_000) : null);
    }

    private sealed record ActionSummary(ApplySummary? Apply,RollbackSummary? Rollback);
    private sealed record ApplySummary(int? ResultRows,int? UnknownFixRows,IReadOnlyList<ApplyRow>? Rows,bool InputLimitReached,
        bool ReportedRebootRequired,bool RestorePointReceiptPresent,bool RestorePointWarningPresent,int? UnrecordedReadbackCount);
    private sealed record ApplyRow(string? CatalogFixId,FixOutcome? Outcome,int? ChangeRows,int? UnverifiedRows,bool ErrorReported,RollbackSummary? Compensation,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] BcdFailureSummary? BcdFailure);
    private sealed record BcdFailureSummary(BcdFailurePhase Phase,BcdFailureReason Reason,int? ProcessExitCode);
    private static BcdFailureSummary? BcdFailure(FixApplyResult result)
    {
        // Only supported catalog BCD fixes with an actual failing/unverified outcome, defined enums and a bounded exit value.
        if (result.FixId is not (FixIds.BcdTimersReset or FixIds.BcdBootLimitsReset) ||
            result.Outcome is not (FixOutcome.Failed or FixOutcome.Unverified) ||
            result.BcdFailure is not { } failure || !Enum.IsDefined(failure.Phase) || !Enum.IsDefined(failure.Reason)) return null;
        var code = BcdFailureEvidence.BoundedExitCode(failure.ProcessExitCode);
        // Only a process result supplies a numeric status. Do not retain contradictory or invented codes.
        code = failure.Reason == BcdFailureReason.NonzeroExit && code > 0 ? code :
            failure.Reason is BcdFailureReason.OutputUnusable or BcdFailureReason.SnapshotUnrecognized or BcdFailureReason.InvalidRequest && code == 0 ? code : null;
        return new(failure.Phase,failure.Reason,code);
    }
    private sealed record RollbackSummary(int? RestoredRows,int? SkippedSupersededRows,int? SkippedExternallyChangedRows,int? ErrorRows,bool RequiresReview);
    private static ApplySummary? Actions(ApplyReport? report)
    {
        if(report is null) return null;
        bool limit=report.Results.Count>MaxActionRows;
        ApplyRow[]? rows=limit || report.Results.Any(r=>r is null) ? null : report.Results.Select(r=>new ApplyRow(
            KnownId(AllowedFixIds,r.FixId),KnownEnum(r.Outcome),Count(r.Changes?.Count),Count(r.Unverified?.Count),r.Error is not null,Rollback(r.Compensation),BcdFailure(r))).ToArray();
        return new(limit ? null : report.Results.Count,rows?.Count(r=>r.CatalogFixId is null),rows,limit,report.RebootRequired,
            !string.IsNullOrWhiteSpace(report.RestorePoint),report.RestorePointWarning is not null,Count(report.UnrecordedReadbackCount));
    }
    private static RollbackSummary? Rollback(RollbackReport? report) => report is null ? null :
        new(Count(report.Restored.Count),Count(report.SkippedSupersededBy.Count),Count(report.SkippedChangedExternally.Count),
            Count(report.Errors.Count),report.RequiresReview);

    private sealed record SyntheticSummary(AntiStutterLabMode? Mode,bool Synthetic,bool HasNativeEvidence,bool IsComparable,int? ReportedObservations,
        int? ObservedIntervals,int? SyntheticGpuAlignedWindows,int? SyntheticLongEpisodeCount);
    private static SyntheticSummary Demo(AntiStutterLabResult result)
    {
        var mode=KnownEnum(result.Mode);
        bool hasTarget=mode is AntiStutterLabMode.Game or AntiStutterLabMode.Application;
        int? observations=Count(result.ReportedObservations);
        return new(mode,true,false,false,observations,
            hasTarget && result.ObservedIntervals<=observations ? Count(result.ObservedIntervals) : null,
            hasTarget ? Count(result.SyntheticGpuAlignedWindows) : null,hasTarget ? Count(result.SyntheticLongEpisodeCount) : null);
    }

    private enum ObservationKind { Dpc, Disk, Memory, CpuBackground, CpuGame }
    private sealed record CounterObservation(ObservationKind Kind,int? ReportedMatchingSamples);
    private sealed record StallObservation(double? ObservedSeconds,int? PausesAtLeast4Ms,int? PausesAtLeast16Ms,double? MaxTestThreadPauseMs);
    private sealed record DpcObservation(double? ObservedSeconds,int? DriverRows,double? MaxReportedDpcUs,double? MaxReportedIsrUs);
    private sealed record ObservationSummary(int? SamplesWithSystemCounters,int? CoverageNoteCount,
        IReadOnlyList<CounterObservation>? ReportedCounterObservations,StallObservation? TestThread,DpcObservation? DpcIsr,
        bool TargetFrameEvidence,bool CauseEstablished);
    private static ObservationSummary Observation(StutterResult result)
    {
        var info=result.Info;
        int? samples=Count(info?.Seconds);
        CounterObservation[]? observations=null;
        if(info?.Causes is {Count:<=64} causes)
        {
            var known=causes.Where(c=>c is not null).Select(c=>(Kind:c.Kind switch
                {
                    "dpc"=>(ObservationKind?)ObservationKind.Dpc,"disk"=>ObservationKind.Disk,"memory"=>ObservationKind.Memory,
                    "cpu-background"=>ObservationKind.CpuBackground,"cpu-game"=>ObservationKind.CpuGame,_=>null,
                },Count:c.Seconds)).Where(c=>c.Kind.HasValue);
            observations=known.GroupBy(c=>c.Kind!.Value).OrderBy(g=>g.Key).Select(g=>new CounterObservation(g.Key,
                g.Count()==1 && g.First().Count<=samples ? Count(g.First().Count) : null)).ToArray();
        }
        StallObservation? stalls=null;
        if(info?.Stalls is { } s && PositiveNumber(s.Seconds,3600) is { } duration
            && Count(s.Over4Ms) is { } over4 && Count(s.Over16Ms) is { } over16 && over16<=over4
            && Number(s.MaxMs,0,s.Seconds*1000+0.05) is { } max
            && (over4==0 ? s.MaxMs<4 : s.MaxMs>=4) && (over16==0 ? s.MaxMs<16 : s.MaxMs>=16))
            stalls=new(duration,over4,over16,max);
        DpcObservation? dpc=null;
        if(result.Dpc is { } d && PositiveNumber(d.DurationSec,3600) is { } dpcDuration)
        {
            var rows=d.Drivers;
            double? Max(Func<DriverLatency,double> select)
            {
                if(rows is not {Count:>0 and <=1024} || rows.Any(r=>r is null || Number(select(r),0,Math.Min(1_000_000,d.DurationSec*1_000_000)) is null)) return null;
                return Number(rows.Max(select),0,1_000_000);
            }
            dpc=new(dpcDuration,Count(rows?.Count,1024),Max(r=>r.MaxDpcUs),Max(r=>r.MaxIsrUs));
        }
        return new(samples,Count(info?.CoverageNotes?.Count),observations,stalls,dpc,false,false);
    }
}
