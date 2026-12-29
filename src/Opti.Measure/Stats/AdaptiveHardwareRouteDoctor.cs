using System.Globalization;
using System.Text.Json.Serialization;
using Opti.Core.Profile;
using Opti.Core.Stutter;

namespace Opti.Measure.Stats;

public enum AdaptiveRouteSignal { Unknown, IndependentlyCheckedNotObserved, IndependentlyObserved }
public enum AdaptiveGpuPreference { Unknown, Unassigned, LetWindowsDecide, PowerSaving, HighPerformance }
public enum AdaptiveRouteAction
{
    CollectExactRouteEvidence, CollectProtectedWorkloadBaseline, ReviewThermalCondition,
    ReviewWindowsPerAppHighPerformance, ReviewWindowsPowerMode, ReviewInGameTextureQuality,
    ReviewInGameQualityUpscaler, ReviewObsHardwareEncoder, ReviewChromeInactiveTabMemorySaver,
}
[Flags]
public enum AdaptiveRouteTradeoff
{
    None=0, MorePowerHeat=1, GameRestart=2, GraphicsQualityChanged=4, SeparateDisplayLatencyEvidence=8,
    ObsOutputQualityOrGpuContention=16, InactiveTabsReload=32, ProtectedWorkloadMustStayComparable=64
}
[Flags]
public enum AdaptiveRouteIssue
{
    None=0, InvalidSeries=1, TargetOrClock=2, InventoryUnknown=4, RenderNotVerified=8, ConditionsUnknown=16,
    ThermalObserved=32, CompetingOrUnknownSignal=64, ProtectedWorkloadUnknown=128,
    OfficialControlUnverified=256, NoQualifiedRoute=512
}

/// <summary>Actual adapter/target-scoped budget and aligned completed residency evidence must come from an
/// independently qualified owner, never a self-query, static VRAM capacity, offline replay or imported label.</summary>
public sealed record AdaptiveTargetLocalMemory(
    GpuReplayScope Scope, [property:JsonIgnore] ReplayProcessIdentity Process,
    [property:JsonIgnore] GpuReplayAdapterNode Adapter, GpuReplayArchitecture Architecture, GpuReplaySegment Segment,
    GpuReplayBudgetOrigin Origin, [property:JsonIgnore] FramePacingRange Range, ulong UsageBytes, ulong BudgetBytes,
    int CompletedAlignedResidencyOperations, bool IndependentlyBudgetBracketed, FramePacingQualification Qualification);

public sealed record AdaptiveRouteWindow
{
    [JsonIgnore] public Guid CaptureId { get; init; }
    [JsonIgnore] public ReplayStreamIdentity Target { get; init; }
    [JsonIgnore] public FramePacingRange Range { get; init; }
    [JsonIgnore] public GpuReplayAdapterNode RenderAdapter { get; init; }
    public GpuReplayArchitecture RenderArchitecture { get; init; }
    public GpuReplayAdapterRole RenderRole { get; init; }
    public FramePacingQualification Qualification { get; init; }
    public bool ContinuousExactRenderBinding { get; init; }
    public AdaptiveRouteSignal ThermalLimit { get; init; }
    public AdaptiveRouteSignal PowerLimit { get; init; }
    public AdaptiveRouteSignal GpuPipelineLimited { get; init; }
    public AdaptiveRouteSignal CpuCompeting { get; init; }
    public AdaptiveRouteSignal SystemMemoryPressure { get; init; }
    public AdaptiveRouteSignal DiskOrIoPressure { get; init; }
    public AdaptiveRouteSignal ShaderOrLoading { get; init; }
    public AdaptiveRouteSignal ObsSoftwareEncodingContention { get; init; }
    public AdaptiveRouteSignal EligibleInactiveBrowserMemoryPressure { get; init; }
    public AdaptiveRouteSignal TargetLocalResidencyPressure { get; init; }
    [JsonIgnore] public AdaptiveTargetLocalMemory? LocalMemory { get; init; }
}

/// <summary>Official UI availability bound to this exact app/hardware/session, not guessed from a GPU brand or game name.</summary>
public sealed record AdaptiveOfficialControls
{
    public AdaptiveGpuPreference GpuPreference { get; init; }
    public bool WindowsPerAppGraphicsVerified { get; init; }
    [JsonIgnore] public GpuReplayAdapterNode? VerifiedHighPerformanceAdapter { get; init; }
    public bool WindowsPowerModeVerified { get; init; }
    public bool GameTextureControlVerified { get; init; }
    public bool GameQualityUpscalerVerified { get; init; }
    public bool UserAllowsQualityTradeoffReview { get; init; }
    public bool ObsSoftwareEncoderVerified { get; init; }
    public bool ObsHardwareEncoderAndOutputCompatibilityVerified { get; init; }
    public bool ChromeMemorySaverAvailable { get; init; }
    public bool EligibleInactiveTabsAndActiveExclusionsReviewed { get; init; }
}
public sealed record AdaptiveHardwareRouteRequest(
    [property:JsonIgnore] Guid SessionId, [property:JsonIgnore] SystemProfile? Inventory,
    [property:JsonIgnore] FramePacingRange InventoryCoverage, FramePacingQualification InventoryQualification,
    [property:JsonIgnore] IReadOnlyList<AdaptiveFrameWindow>? Baseline,
    [property:JsonIgnore] IReadOnlyList<AdaptiveRouteWindow>? Routes,
    AdaptiveOfficialControls? Controls, AdaptiveProtectedWorkload? ExpectedProtectedWorkloads=null,
    [property:JsonIgnore] Guid? ProtectedGroupId=null);

public sealed record AdaptiveRouteOption(AdaptiveRouteAction Action, AdaptiveRouteTradeoff Tradeoffs,
    bool NeedsNewComparableSession, bool NeedsSeparateQualityReview);
public sealed class AdaptiveHardwareRouteResult
{
    internal AdaptiveHardwareRouteResult(AdaptiveRouteAction next,AdaptiveRouteIssue issues,int matched,
        IReadOnlyList<AdaptiveRouteOption> options)
    {
        (NextAction,Issues,MatchedWindows)=(next,issues,matched);
        Options=Array.AsReadOnly(options.ToArray());
    }
    public AdaptiveRouteAction NextAction { get; }
    public AdaptiveRouteIssue Issues { get; }
    public int MatchedWindows { get; }
    public IReadOnlyList<AdaptiveRouteOption> Options { get; }
    public bool CanAuthorizeAction=>false;
    public bool GainPredicted=>false;
    public bool IsNativeCaptureAuthenticated=>false;
}

/// <summary>One evidence-ranked official UI next step, not an automatic setting or generic optimizer profile.
/// Requires an actually verified render adapter and one exact protected-workload baseline. No DLL, game, registry,
/// driver, shader-cache, anticheat, process-priority, suspend, page-out or encoder operations.</summary>
public static class AdaptiveHardwareRouteDoctor
{
    public static AdaptiveHardwareRouteResult Evaluate(AdaptiveHardwareRouteRequest? request)
    {
        if(request is null||request.SessionId==Guid.Empty||request.Controls is not { } controls||
            request.Baseline is not {Count:>=AdaptiveFrameAcceptance.MinimumPairs and <=AdaptiveFrameAcceptance.MaximumPairs} baseline||
            request.Routes is not { } routes||routes.Count!=baseline.Count)
            return Refuse(AdaptiveRouteIssue.InvalidSeries);
        if(request.Inventory is not { Gpus:{Count:>0 and <=8} } inventory ||
            request.InventoryQualification!=FramePacingQualification.QualifiedByIndependentSource ||
            !AdaptiveFrameAcceptance.ValidRange(request.InventoryCoverage)||
            AdaptiveFrameAcceptance.Seconds(request.InventoryCoverage)>1800||inventory.Device is not {IsVirtualMachine:false} ||
            inventory.Os is not {Build:>=22000} || inventory.Power is null)
            return Refuse(AdaptiveRouteIssue.InventoryUnknown);
        int count=baseline.Count;
        if(count is <AdaptiveFrameAcceptance.MinimumPairs or >AdaptiveFrameAcceptance.MaximumPairs || routes.Count!=count)
            return Refuse(AdaptiveRouteIssue.InvalidSeries);
        var frozen=new AdaptiveFrameAcceptance.Frozen[count];
        var seen=new HashSet<Guid>();var seenRuns=new HashSet<MeasurementRun>(ReferenceEqualityComparer.Instance);
        var routeRows=new AdaptiveRouteWindow[count];
        for(int i=0;i<count;i++)
        {
            var window=baseline[i];var r=routes[i];
            if(window?.Run is not { } run || !seenRuns.Add(run)|| r is null) return Refuse(AdaptiveRouteIssue.InvalidSeries);
            if(!AdaptiveFrameAcceptance.TryFreeze(request.SessionId,window,null,out var f,out var issue))
                // An observed thermal flag in an otherwise unqualified run is a reason to stop/review, not an FPS result.
                return issue==AdaptiveFrameIssue.ThermalConcern
                    ? new(AdaptiveRouteAction.ReviewThermalCondition,AdaptiveRouteIssue.ThermalObserved,0,[])
                    : Refuse(AdaptiveRouteIssue.InvalidSeries);
            frozen[i]=f!;routeRows[i]=r;
            var e=f!.Evidence;
            if(!seen.Add(e.CaptureId)||r.CaptureId!=e.CaptureId||r.Target!=e.Target||r.Range!=e.MeasuredRange||
                request.InventoryCoverage.Clock!=e.MeasuredRange.Clock||request.InventoryCoverage.StartTick>e.WarmupStartTick||
                request.InventoryCoverage.EndTick<e.MeasuredRange.EndTick)
                return Refuse(AdaptiveRouteIssue.TargetOrClock);
            if(r.Qualification!=FramePacingQualification.QualifiedByIndependentSource||r.RenderRole!=GpuReplayAdapterRole.VerifiedRender||
                !r.ContinuousExactRenderBinding||!r.RenderAdapter.IsValid||r.RenderAdapter.PhysicalNode!=0||
                r.RenderArchitecture is not (GpuReplayArchitecture.Uma or GpuReplayArchitecture.Discrete))
                return Refuse(AdaptiveRouteIssue.RenderNotVerified);
            if(!Signals(r).All(x=>Enum.IsDefined(x))) return Refuse(AdaptiveRouteIssue.ConditionsUnknown);
        }
        if(AdaptiveFrameAcceptance.CheckComparable(frozen)!=AdaptiveFrameIssue.None||
            routeRows.Any(r=>r.RenderAdapter!=routeRows[0].RenderAdapter||r.RenderArchitecture!=routeRows[0].RenderArchitecture))
            return Refuse(AdaptiveRouteIssue.TargetOrClock);
        var adapters=new Dictionary<ulong,GpuInfo>();
        foreach(var gpu in inventory.Gpus)
        {
            // Exact DXGI collector format (HighPart:X8 + LowPart:X8), not display adapter ordinal/name.
            if(gpu?.Luid is not {Length:16} luid||!ulong.TryParse(luid,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out ulong token)||
                token==0||!adapters.TryAdd(token,gpu)) return Refuse(AdaptiveRouteIssue.InventoryUnknown);
        }
        var actual=routeRows[0].RenderAdapter;
        if(!adapters.TryGetValue(actual.Luid,out var render)||!Usable(render)||
            render.IsIntegrated!=(routeRows[0].RenderArchitecture==GpuReplayArchitecture.Uma))
            return Refuse(AdaptiveRouteIssue.RenderNotVerified);
        if(!Guid.TryParse(inventory.Power.ActiveSchemeGuid,out var profileScheme)||
            !Guid.TryParse(frozen[0].Conditions.PowerScheme,out var runScheme)||profileScheme!=runScheme||
            inventory.Power.OnAcPower!=true)
            return Refuse(AdaptiveRouteIssue.ConditionsUnknown);

        bool All(Func<AdaptiveRouteWindow,AdaptiveRouteSignal> select,AdaptiveRouteSignal state)
            =>routeRows.All(r=>select(r)==state);
        bool Clear(params Func<AdaptiveRouteWindow,AdaptiveRouteSignal>[] selectors)
            =>selectors.All(s=>All(s,AdaptiveRouteSignal.IndependentlyCheckedNotObserved));
        bool Repeated(Func<AdaptiveRouteWindow,AdaptiveRouteSignal> s)=>All(s,AdaptiveRouteSignal.IndependentlyObserved);
        if(routeRows.Any(r=>r.ThermalLimit==AdaptiveRouteSignal.IndependentlyObserved)||
            frozen.Any(w=>w.Evidence.ThermalState==AdaptiveThermalState.ThrottleObserved))
            return new(AdaptiveRouteAction.ReviewThermalCondition,AdaptiveRouteIssue.ThermalObserved,count,
                [new(AdaptiveRouteAction.ReviewThermalCondition,AdaptiveRouteTradeoff.ProtectedWorkloadMustStayComparable,false,false)]);
        if(!Clear(r=>r.ThermalLimit)||frozen.Any(w=>w.Evidence.ThermalState!=AdaptiveThermalState.IndependentlyCheckedNoThrottle||
            w.Evidence.AcPowerContinuous!=true))
            return Refuse(AdaptiveRouteIssue.ConditionsUnknown,count);

        bool protectedKnown=AdaptiveFrameAcceptance.ProtectedCoverageKnown(request.ExpectedProtectedWorkloads,request.ProtectedGroupId,frozen)
            && AdaptiveFrameAcceptance.ProtectedMetricsCovered(request.ExpectedProtectedWorkloads!.Value,
                metric=>frozen.All(w=>w.Aux.ContainsKey(metric))) &&
            frozen.All(w=>!w.AuxiliaryIssues.HasFlag(AdaptiveFrameIssue.AuxiliaryMismatch));
        var options=new List<AdaptiveRouteOption>();
        void Offer(AdaptiveRouteAction action,AdaptiveRouteTradeoff tradeoff,bool restart=false,bool quality=false)
            =>options.Add(new(action,tradeoff|AdaptiveRouteTradeoff.ProtectedWorkloadMustStayComparable,restart,quality));
        // Highest-upside candidacy is verified render-route mismatch, not monitor connection or presence of a discrete card.
        // Windows preference may require restart; never compare old/new numeric PID as one same-lifetime session.
        if(render.IsIntegrated && controls.WindowsPerAppGraphicsVerified &&
            controls.GpuPreference is (AdaptiveGpuPreference.Unassigned or AdaptiveGpuPreference.LetWindowsDecide or AdaptiveGpuPreference.PowerSaving) &&
            controls.VerifiedHighPerformanceAdapter is {IsValid:true,PhysicalNode:0} alternative && alternative!=actual &&
            adapters.TryGetValue(alternative.Luid,out var discrete)&&Usable(discrete)&&!discrete.IsIntegrated &&
            Clear(r=>r.PowerLimit,r=>r.ShaderOrLoading,r=>r.DiskOrIoPressure))
            Offer(AdaptiveRouteAction.ReviewWindowsPerAppHighPerformance,AdaptiveRouteTradeoff.MorePowerHeat|AdaptiveRouteTradeoff.GameRestart,restart:true);

        if(Repeated(r=>r.PowerLimit)&&controls.WindowsPowerModeVerified&&
            inventory.Power.PowerModeOverlay is ("BetterBattery" or "Balanced") &&
            Clear(r=>r.CpuCompeting,r=>r.SystemMemoryPressure,r=>r.DiskOrIoPressure,r=>r.ShaderOrLoading))
            Offer(AdaptiveRouteAction.ReviewWindowsPowerMode,AdaptiveRouteTradeoff.MorePowerHeat);

        // Independent local target budget and completed aligned residency evidence, not static adapter capacity.
        if(Repeated(r=>r.TargetLocalResidencyPressure)&&!render.IsIntegrated&&routeRows.All(HasExactPressure) &&
            controls.GameTextureControlVerified&&controls.UserAllowsQualityTradeoffReview &&
            Clear(r=>r.CpuCompeting,r=>r.SystemMemoryPressure,r=>r.DiskOrIoPressure,r=>r.ShaderOrLoading,r=>r.PowerLimit))
            Offer(AdaptiveRouteAction.ReviewInGameTextureQuality,AdaptiveRouteTradeoff.GraphicsQualityChanged|
                AdaptiveRouteTradeoff.SeparateDisplayLatencyEvidence,quality:true);
        if(Repeated(r=>r.GpuPipelineLimited)&&controls.GameQualityUpscalerVerified&&controls.UserAllowsQualityTradeoffReview &&
            Clear(r=>r.CpuCompeting,r=>r.SystemMemoryPressure,r=>r.DiskOrIoPressure,r=>r.ShaderOrLoading,
                r=>r.PowerLimit,r=>r.TargetLocalResidencyPressure))
            Offer(AdaptiveRouteAction.ReviewInGameQualityUpscaler,AdaptiveRouteTradeoff.GraphicsQualityChanged|
                AdaptiveRouteTradeoff.SeparateDisplayLatencyEvidence,quality:true);

        var tasks=request.ExpectedProtectedWorkloads??AdaptiveProtectedWorkload.None;
        // Never close/deprioritize active recording, streaming, remote control or audio. A hardware encoder is
        // a separate user-visible compatibility and output quality review, not a promise of free GPU resources.
        if((tasks&(AdaptiveProtectedWorkload.Recording|AdaptiveProtectedWorkload.Streaming))!=0 &&
            controls.ObsSoftwareEncoderVerified&&controls.ObsHardwareEncoderAndOutputCompatibilityVerified &&
            Repeated(r=>r.ObsSoftwareEncodingContention)&&Repeated(r=>r.CpuCompeting) &&
            Clear(r=>r.GpuPipelineLimited,r=>r.TargetLocalResidencyPressure,r=>r.PowerLimit,r=>r.DiskOrIoPressure,r=>r.ShaderOrLoading))
            Offer(AdaptiveRouteAction.ReviewObsHardwareEncoder,AdaptiveRouteTradeoff.ObsOutputQualityOrGpuContention|
                AdaptiveRouteTradeoff.SeparateDisplayLatencyEvidence,quality:true);

        if(tasks.HasFlag(AdaptiveProtectedWorkload.ActiveBrowser)&&controls.ChromeMemorySaverAvailable&&
            controls.EligibleInactiveTabsAndActiveExclusionsReviewed&&Repeated(r=>r.EligibleInactiveBrowserMemoryPressure)&&
            Repeated(r=>r.SystemMemoryPressure)&&Clear(r=>r.ThermalLimit,r=>r.ShaderOrLoading))
            Offer(AdaptiveRouteAction.ReviewChromeInactiveTabMemorySaver,AdaptiveRouteTradeoff.InactiveTabsReload);

        // Recommendation is a single next review, with at most two alternatives; do not combine actions.
        var ranked=options.Take(3).ToArray();
        if(!protectedKnown)
            return new(AdaptiveRouteAction.CollectProtectedWorkloadBaseline,AdaptiveRouteIssue.ProtectedWorkloadUnknown,count,ranked);
        if(ranked.Length==0)
            return new(AdaptiveRouteAction.CollectExactRouteEvidence,
                AdaptiveRouteIssue.NoQualifiedRoute|AdaptiveRouteIssue.CompetingOrUnknownSignal|AdaptiveRouteIssue.OfficialControlUnverified,count,[]);
        return new(ranked[0].Action,AdaptiveRouteIssue.None,count,ranked);
    }

    private static bool Usable(GpuInfo gpu)=>!gpu.IsSoftware&&!gpu.UsingBasicDriver&&
        gpu.Vendor is (GpuVendor.Intel or GpuVendor.Nvidia or GpuVendor.Amd);
    private static bool HasExactPressure(AdaptiveRouteWindow r)
        =>r.LocalMemory is { } m && m.Qualification==FramePacingQualification.QualifiedByIndependentSource &&
        m.Scope==GpuReplayScope.TargetProcess&&m.Process==r.Target.Process&&m.Adapter==r.RenderAdapter&&
        m.Architecture==GpuReplayArchitecture.Discrete&&m.Segment==GpuReplaySegment.Local&&
        m.Origin==GpuReplayBudgetOrigin.TargetProcessBudgetQuery&&m.Range==r.Range&&m.BudgetBytes>0&&
        m.UsageBytes>m.BudgetBytes&&m.UsageBytes<=(1UL<<50)&&m.CompletedAlignedResidencyOperations is >0 and <=10_000&&
        m.IndependentlyBudgetBracketed;
    private static AdaptiveRouteSignal[] Signals(AdaptiveRouteWindow window)=>[
        window.ThermalLimit,window.PowerLimit,window.GpuPipelineLimited,window.CpuCompeting,window.SystemMemoryPressure,
        window.DiskOrIoPressure,window.ShaderOrLoading,window.ObsSoftwareEncodingContention,
        window.EligibleInactiveBrowserMemoryPressure,window.TargetLocalResidencyPressure];
    private static AdaptiveHardwareRouteResult Refuse(AdaptiveRouteIssue issue,int count=0)
        =>new(AdaptiveRouteAction.CollectExactRouteEvidence,issue,count,[]);
}
