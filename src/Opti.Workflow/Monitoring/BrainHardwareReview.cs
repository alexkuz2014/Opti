using System.Globalization;
using Opti.Analysis.Detectors;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Workflow.Monitoring;

public enum BrainHardwareNextStep
{
    RefreshAcceptedLocalObservation, ReviewStability, CompleteRetainedStabilitySources,
    ReviewCooling, CompareWithKnownPowerSource, ReviewAcPowerConfiguration,
    InspectPerAppGraphicsPreference, CollectExactTargetGraphicsEvidence, RepeatSameScene,
}
public enum BrainGraphicsInventory { Unknown, OneReportedHardwareAdapter, MultipleReportedHardwareAdapters, ReportedHybridPair }
public enum BrainGraphicsControl { Unknown, RecordedPerAppPreferences, KnownWindowsDisplayOverview }
public enum BrainPowerControl { Unknown, ObservedWindowsPowerMode }
public enum BrainPowerWindowSource { Unconfirmed, Partial, AllSampledAc, AllSampledBattery, MixedObservedSources }
public enum BrainPowerMode { Unknown, BetterBattery, Balanced, BetterPerformance, BestPerformance }
public enum BrainPowerScheme { Unknown, Other, PowerSaver, Balanced, HighPerformance, UltimatePerformance }
public enum BrainThermalReading { Unknown, SnapshotOnly, HighSnapshotReading, NvidiaThermalLimitObserved }
public enum BrainHardwareSettingsPage { None, DisplayOverview, PowerOverview }

/// <summary>Fixed, bounded read-only context. Reported GPU classification and installed memory capacity are
/// inventory only. None of these observations identifies the active application's rendering or encoder.</summary>
public sealed record BrainHardwareContext(
    BrainGraphicsInventory Graphics = BrainGraphicsInventory.Unknown, int? ReportedHardwareAdapters = null,
    int? DiscreteCapacityMiB = null, BrainGraphicsControl GraphicsControl = BrainGraphicsControl.Unknown,
    int? ObservedGamePreferences = null, int? ObservedPowerSavingPreferences = null,
    BrainPowerControl PowerControl = BrainPowerControl.Unknown, bool? OnAcPower = null,
    BrainPowerMode PowerMode = BrainPowerMode.Unknown, BrainPowerScheme PowerScheme = BrainPowerScheme.Unknown,
    int? AcProcessorMaximumPercent = null, BrainThermalReading Thermal = BrainThermalReading.Unknown,
    double? WarmestAcpiZoneC = null, double? ReportedNvidiaTemperatureC = null,
    double? AvailablePhysicalMiB = null, double? CommitHeadroomMiB = null, double? SnapshotCommitUsedPercent = null,
    double? ObservedMeanCommitPercent = null, double? ObservedMeanCpuPercent = null,
    BrainPowerWindowSource PowerWindow = BrainPowerWindowSource.Unconfirmed,
    bool? BatteryPresentReported = null, int? BatteryChargePercent = null);

/// <summary>Only a next read-only review. A settings URI is a literal navigation descriptor for an explicit
/// existing local OpenPath action, not an apply command or proof the particular OEM exposes that control.</summary>
public sealed class BrainHardwareReviewResult
{
    internal BrainHardwareReviewResult(bool accepted, BrainHardwareNextStep step, BrainHardwareContext context,
        BrainHardwareSettingsPage page = BrainHardwareSettingsPage.None, BrainDriverSupportReview? driverSupport = null,
        BrainPageFilePressureReview? pageFilePressure = null)
        => (AcceptedCurrentContext, NextStep, Context, SettingsPage, DriverSupport, PageFilePressure) = (accepted, step, context, page, driverSupport, pageFilePressure);
    public BrainPageFilePressureReview? PageFilePressure { get; }
    public BrainDriverSupportReview? DriverSupport { get; }
    public bool AcceptedCurrentContext { get; }
    public BrainHardwareNextStep NextStep { get; }
    public BrainHardwareContext Context { get; }
    public BrainHardwareSettingsPage SettingsPage { get; }
    public string? SettingsUri => SettingsPage switch
    {
        BrainHardwareSettingsPage.DisplayOverview => Sources.DisplaySettings,
        BrainHardwareSettingsPage.PowerOverview => "ms-settings:powersleep",
        _ => null,
    };
    public bool CanAuthorizeAction => false;
    public bool CanClaimPerformanceEffect => false;
    public bool HasNativeTargetFrameEvidence => false;
    public bool HasVerifiedRenderAdapter => false;
    public double? TargetVramUsedMiB => null;
    public double? TargetVramBudgetMiB => null;
    public bool HasVerifiedObsActivity => false;
    public string Title => NextStep switch
    {
        BrainHardwareNextStep.RefreshAcceptedLocalObservation => "Нужны свежие локальные сведения",
        BrainHardwareNextStep.ReviewStability => "Сначала стабильность оборудования",
        BrainHardwareNextStep.CompleteRetainedStabilitySources => "Уточнить состояние оборудования",
        BrainHardwareNextStep.ReviewCooling => "Проверить охлаждение до смены режима",
        BrainHardwareNextStep.CompareWithKnownPowerSource => "Сравнить работу при одинаковом питании",
        BrainHardwareNextStep.ReviewAcPowerConfiguration => "Проверить текущий режим питания",
        BrainHardwareNextStep.InspectPerAppGraphicsPreference => "Проверить выбор видеокарты для игры",
        BrainHardwareNextStep.CollectExactTargetGraphicsEvidence => "Уточнить графическую нагрузку игры",
        _ => "Повторить ту же игровую сцену",
    };
    public string Instruction => NextStep switch
    {
        BrainHardwareNextStep.RefreshAcceptedLocalObservation => "Дождитесь полного наблюдения и свежей локальной проверки после него. Импортированный профиль, неполное окно и старые настройки не используются для выбора действий.",
        BrainHardwareNextStep.ReviewStability => "Сохраните работу и начните с уже отмеченной проверки стабильности. Не меняйте настройки графики и питания до проверки.",
        BrainHardwareNextStep.CompleteRetainedStabilitySources => "Проверьте доступность локальных системных событий оборудования и накопителей. Их неполный охват не означает отсутствие проблем; настройки пока не менять.",
        BrainHardwareNextStep.ReviewCooling when Context.Thermal == BrainThermalReading.NvidiaThermalLimitObserved =>
            "Датчик NVIDIA сообщил о тепловом ограничении одной видеокарты. Это не привязано к игре. Освободите вентиляцию, дайте ПК остыть и повторите ту же сцену; не повышайте режим питания. При повторении сверяйтесь с утилитой производителя и охлаждением.",
        BrainHardwareNextStep.ReviewCooling => "Получено высокое разовое показание датчика. Оно не подтверждает троттлинг; зона ACPI может не быть температурой CPU. Проверьте вентиляцию и повторите сцену при том же питании, прежде чем увеличивать производительность.",
        BrainHardwareNextStep.CompareWithKnownPowerSource when Context.PowerWindow == BrainPowerWindowSource.MixedObservedSources =>
            "В пригодных опросах наблюдались и сеть, и батарея. Это не точное время переключения и не причина рывков. Повторите тот же участок при одном известном источнике питания, сохранив активные программы и не меняя план питания.",
        BrainHardwareNextStep.CompareWithKnownPowerSource when Context.PowerWindow == BrainPowerWindowSource.AllSampledBattery =>
            "Батарея подтверждена во всех запланированных точках опроса; непрерывность питания не измерена. Если обычно играете от сети, отдельно повторите тот же участок со штатным адаптером и теми же активными программами. Прирост FPS не подтверждён.",
        BrainHardwareNextStep.CompareWithKnownPowerSource when Context.PowerWindow == BrainPowerWindowSource.AllSampledAc =>
            "Во всех запланированных точках опроса подтверждена сеть; в снимке после опроса сеть отмечена отключённой. Устройство сообщает о батарее, но фактический источник питания после опроса не подтверждён. Повторите тот же участок при одном известном источнике, не меняя план питания.",
        BrainHardwareNextStep.CompareWithKnownPowerSource => "В снимке после опроса сеть отмечена отключённой, а в сведениях об устройстве указана батарея. Фактический источник питания не подтверждён; сведения о батарее не доказывают работу от неё. Повторите тот же участок при одном известном источнике с теми же активными программами. Это не вывод о причине рывков.",
        BrainHardwareNextStep.ReviewAcPowerConfiguration => "В снимке после опроса при питании от сети прочитан режим экономии или значение максимума CPU ниже 100%. Проверьте, не выбран ли он ради тишины или нагрева; оставьте намеренную настройку. В «Параметры → Система → Питание» проверьте режим; максимум CPU относится к текущей схеме в дополнительных параметрах электропитания. Никаких изменений Opti не выполняет; сначала подтвердите температуру и повторите сцену. Настройка сама по себе не доказывает ограничение скорости игры.",
        BrainHardwareNextStep.InspectPerAppGraphicsPreference =>
            (Context.ObservedPowerSavingPreferences is > 0
                ? "У некоторых найденных исполняемых файлов игр записано предпочтение «Энергосбережение». Это не означает, что одна из них сейчас запущена. " :
                "Обнаружено несколько аппаратных видеоадаптеров, но их роли в текущей игре неизвестны. ") +
            "Откройте «Параметры → Система → Дисплей → Графика», если этот раздел доступен. Для точно выбранного игрового файла проверьте его текущий выбор GPU, а в Диспетчере задач во время той же сцены — GPU и ядро GPU процесса. Это подсказки, не доказательство точного рендера; меняйте предпочтение вручную только после проверки. Новый запуск потребует отдельного сопоставимого замера. Потребление и нагрев могут вырасти; не меняйте параметры активной записи и удалённой работы.",
        BrainHardwareNextStep.CollectExactTargetGraphicsEvidence => "Нужны точный игровой процесс с проверенной жизнью, его render-адаптер и независимый замер GPU/времени кадра в той же сцене. Диспетчер задач может подсказать GPU и загрузку, но не замерить целевой бюджет видеопамяти или доказать рендер. Не снижайте текстуры по установленному объёму VRAM и не меняйте качество OBS: таких измерений сейчас нет.",
        _ => "В принятом локальном профиле нет подтверждённого аппаратного основания менять настройки. Повторите одинаковую игровую сцену с теми же Chrome, удалённой работой, аудио и записью, уточните точный целевой процесс; его кадры, бюджет VRAM и защищённая нагрузка пока не проверены.",
    };
}

/// <summary>Read-only Opti Brain addendum, independent of the strict paired-trial acceptance gate.
/// The caller supplies the actual accepted local analysis/decision; topology/telemetry cannot mint target receipts.</summary>
public static class BrainHardwareReview
{
    private static readonly TimeSpan ProfileAge = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan WindowAge = TimeSpan.FromMinutes(5);
    private static readonly ReliabilitySource[] Stability = [ReliabilitySource.Hardware, ReliabilitySource.Disk,
        ReliabilitySource.StorageController, ReliabilitySource.FileSystem];

    public static BrainHardwareReviewResult Evaluate(DiagnosticDecisionInput? input, DiagnosticDecisionResult? acceptedDecision,
        BrainObservationResult? brain = null, BrainReliabilitySummary? overall = null)
    {
        static BrainHardwareReviewResult Missing() => new(false, BrainHardwareNextStep.RefreshAcceptedLocalObservation, new());
        if (input is null || input.Scope != DiagnosticDecisionScope.CurrentLocalConfigurationReview || input.ImportedSummary is not null ||
            input.Observation is not { Cancelled: false } window || input.CurrentProfile is not { SchemaVersion: 1 } p ||
            input.Configuration is not { ActualAnalysis: { } a } review || !ReferenceEquals(a.Profile,p) ||
            a.Timings is not { Count: > 0 and <= 64 } timings || p.CollectorErrors is not { Count: <= 256 } errors ||
            acceptedDecision?.NextSteps is not { Count: <= 64 } steps || steps.Any(s=>s is null)) return Missing();
        var now=input.EvaluatedAtUtc;
        if (!Fresh(window.EndedUtc,now,WindowAge) || !Fresh(p.CollectedAt,now,ProfileAge) ||
            !Fresh(review.ReviewedAtUtc,now,ProfileAge) || p.CollectedAt < window.EndedUtc || review.ReviewedAtUtc < p.CollectedAt)
            return Missing();
        var details=DiagnosticDecisionEngine.ValidatedDetails(window,input.Reliability,now);
        var duration=TimeSpan.FromMinutes((int)window.Duration);
        if(!details.LedgerValid||!details.ClockAligned||window.Elapsed<duration||window.Elapsed>duration.Add(TimeSpan.FromSeconds(5)))
            return Missing();
        MonitoringMetricSummary? Covered(MonitoringMetric m)=>details.Metrics.SingleOrDefault(r=>r.Metric==m&&r.ValidSamples>=12&&r.CoveragePercent>=80);
        if(new[]{MonitoringMetric.CpuPercent,MonitoringMetric.MemoryUsedPercent,MonitoringMetric.CommitUsedPercent}.Any(m=>Covered(m) is null))
            return Missing();
        bool CollectorOk(string name)
        {
            var matches=timings.Where(t=>t is not null&&string.Equals(t.Name,name,StringComparison.Ordinal)).Take(2).ToArray();
            return matches is [var match]&&match.Error is null&&match.Elapsed>=TimeSpan.Zero&&match.Elapsed<=ProfileAge&&
                !errors.Any(e=>e is null||e.StartsWith(name+":",StringComparison.Ordinal)||e.StartsWith(name+" ",StringComparison.Ordinal));
        }
        bool win11=CollectorOk("Windows")&&p.Os is {Build:>=22000 and <=100000};
        var powerEvidence = PowerSourceEvidence.Assess(window, now);
        var powerWindow = powerEvidence.Counts switch
        {
            { AcSamples: > 0, BatterySamples: > 0 } => BrainPowerWindowSource.MixedObservedSources,
            { AcSamples: > 0 } when powerEvidence.Coverage == PowerSourceCoverage.Complete => BrainPowerWindowSource.AllSampledAc,
            { BatterySamples: > 0 } when powerEvidence.Coverage == PowerSourceCoverage.Complete => BrainPowerWindowSource.AllSampledBattery,
            not null => BrainPowerWindowSource.Partial,
            _ => BrainPowerWindowSource.Unconfirmed,
        };
        var context = new BrainHardwareContext(ObservedMeanCpuPercent: Covered(MonitoringMetric.CpuPercent)?.Average,
            ObservedMeanCommitPercent: Covered(MonitoringMetric.CommitUsedPercent)?.Average, PowerWindow: powerWindow);
        if (CollectorOk("Видеокарты и экраны")&&p.Gpus is {Count:>0 and <=8} gpus)
        {
            // Require distinct, positive observed hardware adapter identities. The class flag is a heuristic,
            // not exact UMA classification nor render routing. Basic/software/unknown entries cannot qualify.
            var usable=gpus.Where(g=>g is not null&&!g.IsSoftware&&!g.UsingBasicDriver&&
                g.Vendor is GpuVendor.Nvidia or GpuVendor.Amd or GpuVendor.Intel).ToArray();
            if(usable.Length>0&&usable.All(g=>g.Luid is {Length:16} l&&ulong.TryParse(l,NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture,out ulong n)&&n!=0)&&usable.Select(g=>g.Luid).Distinct(StringComparer.OrdinalIgnoreCase).Count()==usable.Length)
            {
                bool hybrid=usable.Any(g=>g.IsIntegrated)&&usable.Any(g=>!g.IsIntegrated)&&p.Hybrid?.IsHybrid==true;
                var discrete=usable.Where(g=>!g.IsIntegrated).ToArray();
                context=context with {ReportedHardwareAdapters=usable.Length,
                    Graphics=hybrid?BrainGraphicsInventory.ReportedHybridPair:usable.Length>1?BrainGraphicsInventory.MultipleReportedHardwareAdapters:BrainGraphicsInventory.OneReportedHardwareAdapter,
                    DiscreteCapacityMiB=discrete is [var gpu]&&gpu.DedicatedVramMb is >0 and <=16_777_216?(int)gpu.DedicatedVramMb:null,
                    GraphicsControl=win11&&usable.Length>1?BrainGraphicsControl.KnownWindowsDisplayOverview:BrainGraphicsControl.Unknown};
                if(CollectorOk("Игры")&&ObservedPreferences(p.Games) is { } prefs)
                    context=context with {GraphicsControl=BrainGraphicsControl.RecordedPerAppPreferences,
                        ObservedGamePreferences=prefs.Total,ObservedPowerSavingPreferences=prefs.PowerSaving};
            }
        }
        if(CollectorOk("Питание")&&p.Power is { } power)
        {
            var mode=power.PowerModeOverlay switch {"BetterBattery"=>BrainPowerMode.BetterBattery,"Balanced"=>BrainPowerMode.Balanced,
                "BetterPerformance"=>BrainPowerMode.BetterPerformance,"BestPerformance"=>BrainPowerMode.BestPerformance,_=>BrainPowerMode.Unknown};
            var scheme=Guid.TryParse(power.ActiveSchemeGuid,out var id)&&id!=Guid.Empty? id==Guid.Parse(PowerSchemes.Balanced)?BrainPowerScheme.Balanced:
                id==Guid.Parse(PowerSchemes.PowerSaver)?BrainPowerScheme.PowerSaver:id==Guid.Parse(PowerSchemes.HighPerformance)?BrainPowerScheme.HighPerformance:
                id==Guid.Parse(PowerSchemes.UltimatePerformance)?BrainPowerScheme.UltimatePerformance:BrainPowerScheme.Other:BrainPowerScheme.Unknown;
            context=context with {OnAcPower=power.OnAcPower,PowerMode=mode,PowerScheme=scheme,
                BatteryPresentReported=power.BatteryPresentReported,
                BatteryChargePercent=power.BatteryPresentReported==true&&power.BatteryPercent is >=0 and <=100?power.BatteryPercent:null,
                PowerControl=mode!=BrainPowerMode.Unknown?BrainPowerControl.ObservedWindowsPowerMode:BrainPowerControl.Unknown,
                AcProcessorMaximumPercent=power.OnAcPower==true&&scheme!=BrainPowerScheme.Unknown&&power.AcMaxProcessorState is >=1 and <=100?power.AcMaxProcessorState:null};
        }
        if(CollectorOk("Температуры")&&p.Thermals is { } thermals)
        {
            var acpi=thermals.ReportedAcpiZoneC();
            context=context with {WarmestAcpiZoneC=acpi,ReportedNvidiaTemperatureC=null,
                Thermal=acpi>=ThermalInfo.AcpiReviewC?BrainThermalReading.HighSnapshotReading:
                    acpi is not null?BrainThermalReading.SnapshotOnly:BrainThermalReading.Unknown};
        }
        if(CollectorOk("Память")&&p.Memory?.Pressure is { } memory&&Fresh(memory.CapturedAt,now,ProfileAge)&&memory.CapturedAt>=p.CollectedAt&&memory.CapturedAt<=review.ReviewedAtUtc)
        {
            const long MaxBytes=16L*1024*1024*1024*1024;
            context=context with {AvailablePhysicalMiB=memory.PhysicalTotalBytes is >0 and <=MaxBytes&&memory.PhysicalAvailablePercent is not null? memory.PhysicalAvailableBytes/1048576d:null,
                CommitHeadroomMiB=memory.CommitLimitBytes is >0 and <=MaxBytes&&memory.CommitUsedPercent is not null?(memory.CommitLimitBytes-memory.CommitTotalBytes)/1048576d:null,
                SnapshotCommitUsedPercent=memory.CommitLimitBytes is >0 and <=MaxBytes?memory.CommitUsedPercent:null};
        }
        var driverSupport = BrainDriverSupport.Evaluate(p, details.Sources, CollectorOk("Видеокарты и экраны"),
            CollectorOk("Драйверы и реестр") && !errors.Any(e=>e is null || e.StartsWith("Драйверы:",StringComparison.Ordinal)),
            CollectorOk("Устройство"), input, brain, overall);
        BrainPageFilePressureReview? pagefile = null;
        BrainHardwareReviewResult Next(BrainHardwareNextStep step,BrainHardwareSettingsPage page=BrainHardwareSettingsPage.None)=>new(true,step,context,page,driverSupport,pagefile);
        if(acceptedDecision.StabilityStop||steps.Any(s=>s.Priority==DiagnosticStepPriority.StabilityFirst)||
            details.Sources.Any(r=>Stability.Contains(r.Source)&&r.Events.Any(e=>e.Count24h>0))||
            (CollectorOk("Windows")&&p.Os?.PendingReboot==true))
            return Next(BrainHardwareNextStep.ReviewStability);
        if(context.Thermal is BrainThermalReading.HighSnapshotReading)
            return Next(BrainHardwareNextStep.ReviewCooling);
        if(!Stability.All(s=>details.Sources.Any(r=>r.Source==s&&r.State==ReliabilityQueryState.CompleteRetained)))
            return Next(BrainHardwareNextStep.CompleteRetainedStabilitySources);
        // A read-only memory context enriches an already existing memory choice only. It must not
        // follow an earlier stability cue or unknown overall event coverage, nor choose a setter.
        if (brain is { AllowsCurrentConfigurationReview: true, CompletedWindows: >= 1 and <= 12 } &&
            ReferenceEquals(brain.LastWindow, window) &&
            (brain.CompletedWindows == 1
                ? overall is null or { Coverage: BrainReliabilityCoverage.NotRecorded }
                : overall is { Coverage: BrainReliabilityCoverage.CompleteRetained or BrainReliabilityCoverage.Partial,
                        HasEarlierStabilityCue: false } && overall.MatchesSource(brain, input.Reliability) &&
                    overall.OverallStartedUtc == brain.OverallStartedUtc && overall.LastWindowStartedUtc == window.StartedUtc &&
                    overall.EndedUtc == window.EndedUtc))
            pagefile = BrainPageFilePressureReview.Capture(window, Covered(MonitoringMetric.CommitUsedPercent), acceptedDecision,
                p, review.ReviewedAtUtc, now, CollectorOk("Память"), CollectorOk("Драйверы и настройки ввода"), context.SnapshotCommitUsedPercent);
        // The accepted window is independent of the current post-observation profile. Observed mixed
        // sources or a fully sampled battery window change only the next *read-only* comparison advice.
        if(context.PowerWindow is BrainPowerWindowSource.MixedObservedSources or BrainPowerWindowSource.AllSampledBattery)
            return Next(BrainHardwareNextStep.CompareWithKnownPowerSource);
        // A separate post-scan offline AC observation plus reported battery inventory is only
        // a reason to compare under a known source; legacy inventory does not prove battery supply.
        if(context.OnAcPower==false&&CollectorOk("Устройство")&&p.Device?.HasBattery==true)
            return Next(BrainHardwareNextStep.CompareWithKnownPowerSource);
        if(context.OnAcPower==true&&(context.PowerMode==BrainPowerMode.BetterBattery||context.PowerScheme==BrainPowerScheme.PowerSaver||
            context.AcProcessorMaximumPercent is >=1 and <100))
            return Next(BrainHardwareNextStep.ReviewAcPowerConfiguration,win11&&context.PowerControl==BrainPowerControl.ObservedWindowsPowerMode&&
                context.PowerScheme==BrainPowerScheme.Balanced?BrainHardwareSettingsPage.PowerOverview:BrainHardwareSettingsPage.None);
        if(context.ReportedHardwareAdapters is >1)
            return Next(BrainHardwareNextStep.InspectPerAppGraphicsPreference,win11?BrainHardwareSettingsPage.DisplayOverview:BrainHardwareSettingsPage.None);
        if(context.ReportedHardwareAdapters is >=1||steps.Any(s=>s.Step==DiagnosticDecisionStep.CaptureSelectedTargetFrames))
            return Next(BrainHardwareNextStep.CollectExactTargetGraphicsEvidence);
        return Next(BrainHardwareNextStep.RepeatSameScene);
    }

    private static bool Fresh(DateTimeOffset captured,DateTimeOffset now,TimeSpan age)=>captured.Year is >=2000 and <=2100&&
        now.Year is >=2000 and <=2100&&captured<=now&&now-captured<=age;
    private static (int Total,int PowerSaving)? ObservedPreferences(IReadOnlyList<GameInfo>? games)
    {
        if(games is not {Count:>0 and <=256})return null;
        var entries=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        foreach(var game in games)
        {
            if(game?.Executables is not {Count:<=128} executables||game.ExeGpuPreferences is not {Count:<=128} prefs)return null;
            var exact=executables.Where(ValidExe).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach(var pair in prefs)
            {
                if(!ValidExe(pair.Key)||!exact.Contains(pair.Key)||pair.Value is <0 or >2)continue;
                if(entries.TryGetValue(pair.Key,out int prior)&&prior!=pair.Value)return null;
                entries[pair.Key]=pair.Value;
                if(entries.Count>4096)return null;
            }
        }
        // Missing keys or empty enumeration do not prove a default setting or the current game.
        return entries.Count==0?null:(entries.Count,entries.Values.Count(v=>v==1));
    }
    private static bool ValidExe(string? s)=>s is {Length:>=8 and <=1024}&&char.IsAsciiLetter(s[0])&&s[1]==':'&&s[2]=='\\'&&
        s.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)&&s.IndexOfAny(['\0','\r','\n'])<0;
}
