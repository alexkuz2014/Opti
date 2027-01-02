using System.Text.Json;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Analysis.Detectors;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

/// <summary>Invented local profiles/receipts only. No collector, settings page or Windows API is executed.</summary>
public sealed class BrainHardwareReviewTests
{
    private static readonly DateTimeOffset End=new(2031,3,4,0,0,0,TimeSpan.Zero);
    private static readonly DateTimeOffset Now=End.AddSeconds(40);
    private static MonitoringMetricSummary Row(MonitoringMetric m,double value,int valid=60)=>new(m,
        valid==60?MonitoringAvailability.Available:MonitoringAvailability.Partial,valid,0,60-valid,0,value,value,value,100d*valid/60);
    private static DiagnosticDecisionInput Input()
    {
        var w=new MonitoringResult(MonitoringDuration.Minutes5,End.AddMinutes(-5),End,TimeSpan.FromMinutes(5),TimeSpan.FromSeconds(5),60,60,0,false,
            Enum.GetValues<MonitoringMetric>().Select(m=>m==MonitoringMetric.GpuUtilizationPercent?
                new(m,MonitoringAvailability.Unavailable,0,60,0,0,null,null,null,0):Row(m,m switch
                {MonitoringMetric.CpuPercent=>70,MonitoringMetric.CommitUsedPercent=>92,MonitoringMetric.MemoryUsedPercent=>85,_=>0})).ToArray());
        var p=new SystemProfile {Label="PRIVATE-MACHINE",CollectedAt=End.AddSeconds(5),Os=new(){Build=22621},
            Device=new(){HasBattery=true,IsLaptop=true},Power=new(){OnAcPower=true,PowerModeOverlay="Balanced",ActiveSchemeGuid=PowerSchemes.Balanced},
            Gpus=[new(){Name="PRIVATE-INTEGRATED",Vendor=GpuVendor.Intel,IsIntegrated=true,Luid="0000000000000041",DrivesDisplay=true,DedicatedVramMb=128},
                new(){Name="PRIVATE-DISCRETE",Vendor=GpuVendor.Nvidia,Luid="0000000000000042",DedicatedVramMb=8192}],Hybrid=new(){IsHybrid=true},
            Memory=new(){Pressure=new(End.AddSeconds(6),16L<<30,2L<<30,30L<<30,32L<<30)},
            Games=[new(){Name="PRIVATE-GAME",Executables=[@"C:\private\game.exe"],ExeGpuPreferences=new(){[@"C:\private\game.exe"]=1}}],
            Obs=new(){Installed=true}};
        var a=new AnalysisResult {Profile=p,Findings=[],Timings=new[]{"Windows","Видеокарты и экраны","Игры","Температуры","Питание","Память","Устройство"}
            .Select(name=>new CollectorTiming(name,TimeSpan.FromSeconds(1),null)).ToList()};
        var plan=new StrategyEngine([]).Build(p,[],UserGoal.MaxFps);
        var events=new ReliabilityResult(End,w.StartedUtc,End,Enum.GetValues<ReliabilitySource>().Select(s=>new ReliabilitySourceSummary(s,ReliabilityQueryState.CompleteRetained,[])).ToArray());
        return new(w,events,p,Now,DiagnosticDecisionScope.CurrentLocalConfigurationReview,new(a,plan,End.AddSeconds(20)));
    }
    private static BrainHardwareReviewResult Review(DiagnosticDecisionInput i)=>BrainHardwareReview.Evaluate(i,DiagnosticDecisionEngine.Evaluate(i));
    private static void NoClaims(BrainHardwareReviewResult r)
    {
        Assert.False(r.CanAuthorizeAction||r.CanClaimPerformanceEffect||r.HasNativeTargetFrameEvidence||r.HasVerifiedRenderAdapter||r.HasVerifiedObsActivity);
        Assert.Null(r.TargetVramBudgetMiB);Assert.Null(r.TargetVramUsedMiB);
    }
    private static DiagnosticDecisionInput DisplayCue(bool laptop=false, string? manufacturer=null, bool partial=false)
    {
        var input=Input();
        var profile=input.CurrentProfile!;
        profile.Device.IsLaptop=laptop;
        profile.Device.Manufacturer=manufacturer;
        const string hardware=@"PCI\VEN_10DE&DEV_2206&SUBSYS_123410DE&REV_A1";
        profile.Gpus=[new(){Name="PRIVATE-DEVICE",Vendor=GpuVendor.Nvidia,DriverVersion="31.0.15.1234",
            PnpDeviceId=hardware+@"\PRIVATE-INSTANCE",Luid="0000000000000001"}];
        profile.Drivers=[new(){DeviceName="NVIDIA synthetic",Manufacturer="NVIDIA",Category=DriverCategory.Display,
            HardwareId=hardware,Version="31.0.15.1234",Provider="NVIDIA"}];
        input.Configuration!.ActualAnalysis.Timings.Add(new("Драйверы и реестр",TimeSpan.FromSeconds(1),null));
        var events=input.Reliability!;
        return input with {Reliability=events with {Sources=events.Sources.Select(r=>r.Source==ReliabilitySource.Display ?
            new ReliabilitySourceSummary(r.Source,partial?ReliabilityQueryState.PartialLimit:r.State,
                [new(4101,2,2,1,End.AddSeconds(-1))]):r).ToArray()}};
    }

    [Theory]
    [InlineData("temporary", true)]
    [InlineData("high-usage", true)]
    [InlineData("quiet-pagefile", false)]
    [InlineData("no-runtime", false)]
    [InlineData("stale", false)]
    [InlineData("future", false)]
    [InlineData("post-commit-quiet", false)]
    [InlineData("missing-timing", false)]
    [InlineData("fake-decision", false)]
    [InlineData("earlier-evidence", false)]
    [InlineData("stability", false)]
    [InlineData("no-brain", false)]
    [InlineData("multi-missing", false)]
    [InlineData("multi-exact", true)]
    [InlineData("multi-partial", true)]
    [InlineData("multi-mismatch", false)]
    [InlineData("multi-earlier", false)]
    public void PageFileReviewRequiresCurrentCoveredCommitAndQualifiedLateSnapshot(string scenario, bool expected)
    {
        var input = Input(); var p = input.CurrentProfile!;
        input.Configuration!.ActualAnalysis.Timings.Add(new("Драйверы и настройки ввода", TimeSpan.FromSeconds(1), null));
        var runtime = new PageFileRuntimeSnapshot(1, 8192, scenario == "high-usage" ? 7800 : 1024, 8000,
            scenario == "temporary" ? 1 : 0);
        p.Memory.PageFile = new(End.AddSeconds(8), End.AddSeconds(9), false, runtime,
            new PageFileSettingsSnapshot(1, 4096, 8192, 0));
        var decision = DiagnosticDecisionEngine.Evaluate(input);
        switch (scenario)
        {
            case "no-runtime": p.Memory.PageFile = p.Memory.PageFile with { Runtime = null }; break;
            case "stale": p.Memory.PageFile = p.Memory.PageFile with { StartedUtc = End.AddMinutes(-3), EndedUtc = End.AddMinutes(-3) }; break;
            case "future": p.Memory.PageFile = p.Memory.PageFile with { EndedUtc = Now.AddSeconds(1) }; break;
            case "post-commit-quiet": p.Memory.Pressure = new(End.AddSeconds(6), 16L<<30, 2L<<30, 12L<<30, 32L<<30); break;
            case "missing-timing": input.Configuration.ActualAnalysis.Timings.RemoveAll(t=>t.Name=="Драйверы и настройки ввода"); break;
            case "fake-decision": decision = decision with { NextSteps = decision.NextSteps.Where(s=>s.Step!=DiagnosticDecisionStep.CheckMemoryAndCommit).ToArray() }; break;
            case "earlier-evidence": decision = decision with { NextSteps = decision.NextSteps.Select(s=>s with { Evidence=s.Evidence.Select(e=> e.Reason==DiagnosticDecisionReason.NearCommitLimit ? e with { FromUtc=e.FromUtc!.Value.AddMinutes(-10), ToUtc=e.ToUtc!.Value.AddMinutes(-10) } : e).ToArray() }).ToArray() }; break;
            case "stability": decision = decision with { StabilityStop = true }; break;
        }
        // Negative timing/decision cases must have a qualifying runtime otherwise, not trivially quiet.
        if (scenario is not ("temporary" or "high-usage" or "quiet-pagefile" or "no-runtime"))
            p.Memory.PageFile = p.Memory.PageFile! with { Runtime = runtime with { CurrentMb = 7800 } };
        var last = input.Observation!;
        BrainObservationResult? brain = new(BrainObservationReason.QualifiedSystemEvidence, 1, TimeSpan.FromMinutes(5),
            last, [], false, last.StartedUtc, last.EndedUtc);
        BrainReliabilitySummary? overall = null;
        if (scenario == "no-brain") brain = null;
        if (scenario.StartsWith("multi-", StringComparison.Ordinal))
        {
            var start = last.StartedUtc.AddMinutes(-5);
            brain = new(BrainObservationReason.TrendNotRepeated, 2, TimeSpan.FromMinutes(10), last, [], true, start, End);
            if (scenario != "multi-missing")
            {
                var final = input.Reliability!;
                if (scenario == "multi-partial") final = final with { Sources=final.Sources.Select(r=>r.Source==ReliabilitySource.Display ? r with {State=ReliabilityQueryState.PartialLimit} : r).ToArray() };
                if (scenario == "multi-earlier") final = final with { Sources=final.Sources.Select(r=>r.Source==ReliabilitySource.Hardware ? r with { Events=[new(17,1,1,0,last.StartedUtc.AddSeconds(-1))] } : r).ToArray() };
                var full = final with { MonitoringStartedUtc=start };
                if (scenario == "multi-earlier") full = full with { Sources=full.Sources.Select(r=>r.Source==ReliabilitySource.Hardware ? r with { Events=[new(17,1,1,1,last.StartedUtc.AddSeconds(-1))] } : r).ToArray() };
                overall = BrainReliabilitySummary.Project(brain, new(final,full), Now);
                input = input with { Reliability = scenario == "multi-mismatch" ? final with { } : final };
                decision = DiagnosticDecisionEngine.Evaluate(input);
            }
        }
        var result = BrainHardwareReview.Evaluate(input, decision, brain, overall);
        Assert.Equal(expected, result.PageFilePressure is not null);
        if (expected)
        {
            var review = result.PageFilePressure!;
            Assert.False(review.CanAuthorizeAction || result.CanAuthorizeAction);
            Assert.True(review.MatchesWindow(input.Observation!));
            Assert.False(review.MatchesWindow(input.Observation! with { }));
            Assert.True(review.IsFreshAt(Now));
            Assert.False(review.IsFreshAt(p.Memory.PageFile!.EndedUtc.AddMinutes(2).AddSeconds(1)));
            Assert.Contains("После окна", review.Observation);
            Assert.Contains("отдельные снимки", review.Observation);
            Assert.Contains("Opti", review.Instruction);
            Assert.DoesNotContain("PRIVATE-", JsonSerializer.Serialize(review));
            var existing = new Opti.Workflow.Reports.PracticalResolutionCard("existing", "original observation", "original choice", "compare", "boundary")
                { CompactNextStep="short", BriefObserved="brief" };
            var enriched = review.Enrich(existing);
            Assert.Equal(existing.Title, enriched.Title);
            Assert.Equal(existing.CompactNextStep, enriched.CompactNextStep);
            Assert.Equal(existing.BriefObserved, enriched.BriefObserved);
            Assert.Contains(existing.NextTest, enriched.NextTest);
            Assert.Contains(review.Observation, enriched.Observed);
        }
    }

    [Fact]
    public void DisplayCueMatchesOnlySingleFullHardwareIdentityAndInstalledVersion()
    {
        var driver=Assert.IsType<BrainDriverSupportReview>(Review(DisplayCue()).DriverSupport);
        Assert.Equal(GpuVendor.Nvidia,driver.Vendor);Assert.Equal("31.0.15.1234",driver.InstalledVersion);
        Assert.Equal(Opti.Core.Findings.Sources.NvidiaDrivers,driver.OfficialUrl);
        Assert.Equal(1,driver.RetainedRecords);Assert.False(driver.CauseEstablished||driver.CanAuthorizeAction);
        Assert.Contains("не привязка",driver.Instruction);
        var json=JsonSerializer.Serialize(driver);Assert.DoesNotContain("PRIVATE-",json);Assert.DoesNotContain("VEN_",json);
        Assert.Null(Review(Input()).DriverSupport);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    public void EarlierDisplayCueRequiresExactPairedScopeAndRemainsSeparateFromLastWindow(int finalCount, bool partial)
    {
        var input = DisplayCue();
        var last = input.Observation!;
        var start = last.StartedUtc.AddMinutes(-5);
        var latest = finalCount > 0 ? last.EndedUtc.AddSeconds(-1) : last.StartedUtc.AddSeconds(-1);
        var state = partial ? ReliabilityQueryState.PartialLimit : ReliabilityQueryState.CompleteRetained;
        var count = finalCount + 1;
        ReliabilityResult Scope(DateTimeOffset from, int during) => new(End, from, End,
            input.Reliability!.Sources.Select(r => r.Source == ReliabilitySource.Display
                ? new ReliabilitySourceSummary(r.Source, state, [new(4101, count, count, during, latest)]) : r).ToArray());
        var final = Scope(last.StartedUtc, finalCount);
        var pair = new BrainReliabilityResult(final, Scope(start, count));
        input = input with { Reliability = final };
        var observation = new BrainObservationResult(BrainObservationReason.TrendNotRepeated, 2,
            TimeSpan.FromMinutes(10), last, [], true, start, End);
        var overall = BrainReliabilitySummary.Project(observation, pair, Now);
        Assert.Equal(partial ? BrainReliabilityCoverage.Partial : BrainReliabilityCoverage.CompleteRetained, overall.Coverage);
        var decision = DiagnosticDecisionEngine.Evaluate(input);
        var driver = Assert.IsType<BrainDriverSupportReview>(BrainHardwareReview.Evaluate(input, decision, observation, overall).DriverSupport);
        Assert.Equal(finalCount, driver.RetainedRecords);
        Assert.Equal(1, driver.EarlierRetainedRecords);
        Assert.Contains("До последнего окна в общем интервале — 1", driver.Observation);
        Assert.Equal(partial, driver.Observation.Contains("неполное"));
        Assert.Equal(Opti.Core.Findings.Sources.NvidiaDrivers, driver.OfficialUrl);
        Assert.False(driver.CauseEstablished || driver.CanAuthorizeAction);
        Assert.Equal(finalCount > 0, decision.NextSteps.SelectMany(s => s.Evidence)
            .Any(e => e.Reason == DiagnosticDecisionReason.DisplayResetClue));
        // Same-value different source receipt does not authorize an earlier route.
        var copy = input with { Reliability = final with { } };
        var mismatched = BrainHardwareReview.Evaluate(copy, DiagnosticDecisionEngine.Evaluate(copy), observation, overall).DriverSupport;
        Assert.Equal(finalCount > 0, mismatched is not null);
        Assert.Null(mismatched?.EarlierRetainedRecords);
        var staleObservation = new BrainObservationResult(BrainObservationReason.TrendNotRepeated, 2,
            TimeSpan.FromMinutes(10), last, [], true, start, End);
        var stale = BrainHardwareReview.Evaluate(input, decision, staleObservation, overall).DriverSupport;
        Assert.Equal(finalCount > 0, stale is not null);
        Assert.Null(stale?.EarlierRetainedRecords);
        // Existing final-only pathway unchanged; no invented earlier count from older events.
        Assert.Null(Review(input).DriverSupport?.EarlierRetainedRecords);
        Assert.Equal(finalCount > 0, Review(input).DriverSupport is not null);
    }

    [Theory]
    [InlineData("multiple-gpus")]
    [InlineData("wrong-device")]
    [InlineData("wrong-vendor")]
    [InlineData("wrong-version")]
    [InlineData("generic-provider")]
    [InlineData("driver-error")]
    [InlineData("ambiguous-driver")]
    [InlineData("basic-driver")]
    [InlineData("short-hardware-id")]
    [InlineData("unverified-luid")]
    [InlineData("unverified-inventory")]
    public void DriverMatchFailsClosedToMicrosoftSupport(string conflict)
    {
        var input=DisplayCue();var p=input.CurrentProfile!;
        switch(conflict)
        {
            case "multiple-gpus":p.Gpus.Add(new(){Vendor=GpuVendor.Intel});break;
            case "wrong-device":p.Drivers[0].HardwareId=p.Drivers[0].HardwareId!.Replace("2206","2207");break;
            case "wrong-vendor":p.Gpus[0].Vendor=GpuVendor.Intel;break;
            case "wrong-version":p.Drivers[0].Version="31.0.15.9999";break;
            case "generic-provider":p.Drivers[0].Provider="Microsoft";break;
            case "driver-error":p.CollectorErrors.Add("Драйверы: PRIVATE-ERROR");break;
            case "ambiguous-driver":p.Drivers.Add(p.Drivers[0]);break;
            case "basic-driver":p.Gpus[0].UsingBasicDriver=true;break;
            case "unverified-luid":p.Gpus[0].Luid="0000000000000000";break;
            case "short-hardware-id":p.Drivers[0].HardwareId=@"PCI\VEN_10DE&DEV_2206";break;
            case "unverified-inventory":input.Configuration!.ActualAnalysis.Timings.RemoveAll(t=>t.Name=="Драйверы и реестр");break;
        }
        var driver=Assert.IsType<BrainDriverSupportReview>(Review(input).DriverSupport);
        Assert.Equal(GpuVendor.Unknown,driver.Vendor);Assert.Null(driver.InstalledVersion);
        Assert.Equal(BrainDriverSupport.MicrosoftSupport,driver.OfficialUrl);
    }

    [Fact]
    public void LaptopUsesExactOemAndPartialCoverageRemainsVisible()
    {
        var driver=Assert.IsType<BrainDriverSupportReview>(Review(DisplayCue(true,"LENOVO",true)).DriverSupport);
        Assert.Equal("https://pcsupport.lenovo.com/",driver.OfficialUrl);
        Assert.Contains("неполное",driver.Observation);
        driver=Assert.IsType<BrainDriverSupportReview>(Review(DisplayCue(true,"Unverified LENOVO brand")).DriverSupport);
        Assert.Equal(BrainDriverSupport.MicrosoftSupport,driver.OfficialUrl);
    }

    [Fact]
    public void HybridInventoryAndExactStoredPreferencesLeadToInspectionNotWrongGpuClaim()
    {
        var r=Review(Input());
        Assert.True(r.AcceptedCurrentContext);Assert.Equal(BrainGraphicsInventory.ReportedHybridPair,r.Context.Graphics);
        Assert.Equal(2,r.Context.ReportedHardwareAdapters);Assert.Equal(8192,r.Context.DiscreteCapacityMiB);
        Assert.Equal(BrainGraphicsControl.RecordedPerAppPreferences,r.Context.GraphicsControl);
        Assert.Equal(1,r.Context.ObservedPowerSavingPreferences);Assert.Equal(BrainHardwareNextStep.InspectPerAppGraphicsPreference,r.NextStep);
        Assert.Equal("ms-settings:display",r.SettingsUri);Assert.Contains("не означает",r.Instruction);
        Assert.Equal(2048,r.Context.CommitHeadroomMiB);Assert.Equal(2048,r.Context.AvailablePhysicalMiB);
        Assert.Equal(92,r.Context.ObservedMeanCommitPercent);Assert.Equal(93.75,r.Context.SnapshotCommitUsedPercent);
        NoClaims(r);var json=JsonSerializer.Serialize(r); Assert.DoesNotContain("PRIVATE-",json);Assert.DoesNotContain("private",json);Assert.DoesNotContain("0000000000000042",json);
    }
    [Fact]
    public void AbsenceOfExactRecordedPreferenceAndOldOsDoNotProveControlAvailable()
    {
        var i=Input();i.CurrentProfile!.Games[0].ExeGpuPreferences=new(){[@"C:\different\game.exe"]=1};i.CurrentProfile.Os.Build=19045;
        var r=Review(i);Assert.Equal(BrainGraphicsControl.Unknown,r.Context.GraphicsControl);Assert.Null(r.Context.ObservedGamePreferences);
        Assert.Null(r.SettingsUri);Assert.Equal(BrainHardwareNextStep.InspectPerAppGraphicsPreference,r.NextStep);NoClaims(r);
    }
    [Fact]
    public void KnownAcPreferenceGetsPowerNavigationButUnknownOrConflictingPowerIsNotAnAction()
    {
        var i=Input();i.CurrentProfile!.Power.PowerModeOverlay="BetterBattery";
        var r=Review(i);Assert.Equal(BrainHardwareNextStep.ReviewAcPowerConfiguration,r.NextStep);Assert.Equal("ms-settings:powersleep",r.SettingsUri);
        Assert.Equal(BrainPowerMode.BetterBattery,r.Context.PowerMode);Assert.Equal(BrainPowerControl.ObservedWindowsPowerMode,r.Context.PowerControl);NoClaims(r);
        i.CurrentProfile.Power.ActiveSchemeGuid=PowerSchemes.PowerSaver;
        r=Review(i);Assert.Equal(BrainHardwareNextStep.ReviewAcPowerConfiguration,r.NextStep);Assert.Null(r.SettingsUri);
        i.CurrentProfile.Power.OnAcPower=false;
        r=Review(i);Assert.Equal(BrainHardwareNextStep.CompareWithKnownPowerSource,r.NextStep);Assert.Null(r.SettingsUri);
        i.CurrentProfile.Power.OnAcPower=null;
        r=Review(i);Assert.NotEqual(BrainHardwareNextStep.ReviewAcPowerConfiguration,r.NextStep);Assert.Null(r.Context.AcProcessorMaximumPercent);
    }
    [Fact]
    public void AcceptedPowerWindowIsDistinctFromDisagreeingPostScanSnapshot()
    {
        var i=Input(); // the current snapshot reports AC; the actual accepted window reports battery
        i=i with{Observation=i.Observation! with{PowerSourceSlots=new(0,60,0,0,59,0,0)}};
        var r=Review(i);Assert.True(r.AcceptedCurrentContext);Assert.True(r.Context.OnAcPower);
        Assert.Equal(BrainPowerWindowSource.AllSampledBattery,r.Context.PowerWindow);
        Assert.Equal(BrainHardwareNextStep.CompareWithKnownPowerSource,r.NextStep);Assert.Null(r.SettingsUri);
        Assert.Contains("во всех запланированных точках",r.Instruction);Assert.Contains("Прирост FPS не подтверждён",r.Instruction);NoClaims(r);
        // Both sources observed, with a large gap: no exact transition inferred, still unlike-for-like context.
        i=i with{Observation=i.Observation! with{PowerSourceSlots=new(1,1,58,0,0,0,0)}};
        r=Review(i);Assert.Equal(BrainPowerWindowSource.MixedObservedSources,r.Context.PowerWindow);
        Assert.Equal(BrainHardwareNextStep.CompareWithKnownPowerSource,r.NextStep);Assert.Null(r.SettingsUri);
        Assert.Contains("не точное время переключения",r.Instruction);NoClaims(r);
        // Only a few battery observations or unknown readings cannot establish a full battery window.
        foreach(var counts in new[]{new PowerSourceSlotSummary(0,2,58,0,1,0,0),new(0,0,60,4,0,0,0)})
        {
            i=i with{Observation=i.Observation! with{PowerSourceSlots=counts}};
            r=Review(i);Assert.Equal(BrainPowerWindowSource.Partial,r.Context.PowerWindow);
            Assert.NotEqual(BrainHardwareNextStep.CompareWithKnownPowerSource,r.NextStep);NoClaims(r);
        }
        i.CurrentProfile!.Power.OnAcPower=false;
        i=i with{Observation=i.Observation! with{PowerSourceSlots=new(60,0,0,0,59,0,0)}};
        r=Review(i);Assert.Equal(BrainPowerWindowSource.AllSampledAc,r.Context.PowerWindow);
        Assert.Equal(BrainHardwareNextStep.CompareWithKnownPowerSource,r.NextStep);
        Assert.Contains("в снимке после опроса сеть отмечена отключённой",r.Instruction);
        Assert.Contains("фактический источник питания после опроса не подтверждён",r.Instruction);NoClaims(r);
    }

    [Fact]
    public void SnapshotOfflineAndLegacyReportedBatteryDoesNotEstablishBatterySupply()
    {
        var i=Input();i.CurrentProfile!.Power.OnAcPower=false;i.CurrentProfile.Device.HasBattery=true;
        var r=Review(i);Assert.Equal(BrainPowerWindowSource.Unconfirmed,r.Context.PowerWindow);
        Assert.Equal(BrainHardwareNextStep.CompareWithKnownPowerSource,r.NextStep);Assert.Null(r.SettingsUri);
        Assert.Contains("сеть отмечена отключённой",r.Instruction);
        Assert.Contains("сведения о батарее не доказывают работу от неё",r.Instruction);NoClaims(r);
    }

    [Fact]
    public void ThermalAndRetainedStabilityOverridePowerReview()
    {
        var i=Input();i.CurrentProfile!.Power.PowerModeOverlay="BetterBattery";
        i=i with{Observation=i.Observation! with{PowerSourceSlots=new(30,30,0,0,59,1,0)}};
        i.CurrentProfile.Thermals=new(){Source=ThermalInfo.AcpiSource,WarmestAcpiZoneC=95};
        var r=Review(i);Assert.Equal(BrainHardwareNextStep.ReviewCooling,r.NextStep);Assert.Equal(BrainThermalReading.HighSnapshotReading,r.Context.Thermal);Assert.Null(r.SettingsUri);
        i=i with{Reliability=i.Reliability! with{Sources=i.Reliability.Sources.Select(s=>s.Source==ReliabilitySource.Hardware?
            s with{Events=[new(17,1,1,1,End.AddSeconds(-1))]}:s).ToArray()}};
        r=Review(i);Assert.Equal(BrainHardwareNextStep.ReviewStability,r.NextStep);Assert.Null(r.SettingsUri);
        // Independent source checks also catch the positive record with a stale decision object.
        r=BrainHardwareReview.Evaluate(i,new(false,[],[]));Assert.Equal(BrainHardwareNextStep.ReviewStability,r.NextStep);
    }
    [Fact]
    public void LegacyGpuTemperatureAndThrottleFlagAreNotCurrentIdentifiedReading()
    {
        var i=Input();i.CurrentProfile!.Thermals=new(){Source="nvidia-smi",GpuTempC=99,ThrottleObserved=true};
        var r=Review(i);Assert.Equal(BrainThermalReading.Unknown,r.Context.Thermal);
        Assert.Null(r.Context.ReportedNvidiaTemperatureC);Assert.Null(r.Context.WarmestAcpiZoneC);
        Assert.NotEqual(BrainHardwareNextStep.ReviewCooling,r.NextStep);NoClaims(r);
    }

    [Fact]
    public void MissingTemperaturesAndRetainedCoverageAreNotSafeOrNoThrottle()
    {
        var i=Input();i.CurrentProfile!.Power.PowerModeOverlay="BetterBattery";i.CurrentProfile.Thermals=new(){ThrottleObserved=false,GpuTempC=double.NaN};
        i=i with{Reliability=null};var r=Review(i);Assert.Equal(BrainHardwareNextStep.CompleteRetainedStabilitySources,r.NextStep);
        Assert.Equal(BrainThermalReading.Unknown,r.Context.Thermal);Assert.Null(r.SettingsUri);NoClaims(r);
    }
    [Fact]
    public void AcpiSnapshotIsNotCpuThrottleAndMissingOrAmbiguousGpuIdentityIsUnknown()
    {
        var i=Input();i.CurrentProfile!.Thermals=new(){Source="ACPI thermal zone (приблизительно)",CpuTempC=97};
        i.CurrentProfile.Gpus[1].Luid=i.CurrentProfile.Gpus[0].Luid;
        var r=Review(i);Assert.Equal(BrainGraphicsInventory.Unknown,r.Context.Graphics);Assert.Null(r.Context.ReportedHardwareAdapters);
        Assert.Equal(BrainThermalReading.HighSnapshotReading,r.Context.Thermal);Assert.Equal(97,r.Context.WarmestAcpiZoneC);
        Assert.Equal(BrainHardwareNextStep.ReviewCooling,r.NextStep);Assert.Contains("ACPI",r.Instruction);NoClaims(r);
    }
    [Theory]
    [InlineData("import")][InlineData("stale")][InlineData("wrong-instance")][InlineData("cancelled")][InlineData("partial")][InlineData("malformed-core")]
    public void CurrentContextMustBeFreshAcceptedAndCovered(string scenario)
    {
        var i=Input();i=scenario switch
        {
            "import"=>i with{Scope=DiagnosticDecisionScope.ImportedReport},
            "stale"=>i with{EvaluatedAtUtc=Now.AddMinutes(6)},
            "wrong-instance"=>i with{CurrentProfile=new(){CollectedAt=i.CurrentProfile!.CollectedAt}},
            "cancelled"=>i with{Observation=i.Observation! with{Cancelled=true}},
            "partial"=>i with{Observation=i.Observation! with{Elapsed=TimeSpan.FromMinutes(4)}},
            _=>i with{Observation=i.Observation! with{Metrics=i.Observation.Metrics.Select(m=>m.Metric==MonitoringMetric.CommitUsedPercent?Row(m.Metric,95,20):m).ToArray()}},
        };
        var r=Review(i);Assert.False(r.AcceptedCurrentContext);Assert.Equal(BrainHardwareNextStep.RefreshAcceptedLocalObservation,r.NextStep);
        Assert.Null(r.SettingsUri);NoClaims(r);
    }
    [Fact]
    public void FailedSpecificCollectorDoesNotInvalidateOtherFactsOrExposeItsText()
    {
        var i=Input();i.CurrentProfile!.CollectorErrors.Add("Видеокарты и экраны: PRIVATE-ERROR");
        i.CurrentProfile.CollectorErrors.Add("Память: PRIVATE-ERROR");i.CurrentProfile.Power.AcMaxProcessorState=80;
        var r=Review(i);Assert.Null(r.Context.ReportedHardwareAdapters);Assert.Null(r.Context.CommitHeadroomMiB);
        Assert.Equal(92,r.Context.ObservedMeanCommitPercent);Assert.Equal(80,r.Context.AcProcessorMaximumPercent);
        Assert.Equal(BrainHardwareNextStep.ReviewAcPowerConfiguration,r.NextStep);Assert.DoesNotContain("PRIVATE",JsonSerializer.Serialize(r));
    }
}
