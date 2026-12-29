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
