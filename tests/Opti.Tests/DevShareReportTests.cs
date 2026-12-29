using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.Json;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Stutter;
using Opti.Core.Tweaks;
using Opti.Fixes.Services;
using Opti.Measure.Stats;
using Opti.Workflow.Dev;
using Opti.Workflow.Game;
using Opti.Workflow.Stutter;

namespace Opti.Tests;

public sealed class DevShareReportTests
{
    private static readonly DateTimeOffset Created = new(2026,12,28,12,34,0,TimeSpan.FromHours(1));
    private const string Secret = "PRIVATE_FIXTURE_SECRET_XYZ";
    private const string Sha = "dbf36b24409aeb519fd589c76e39f501615a8977";
    private static Assembly FixtureBuild(string version, params (string Key,string Value)[] attributes)
    {
        var a=AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("fixture_"+Guid.NewGuid().ToString("N")),AssemblyBuilderAccess.Run);
        a.SetCustomAttribute(new CustomAttributeBuilder(typeof(AssemblyInformationalVersionAttribute).GetConstructor([typeof(string)])!,[version]));
        foreach(var (key,value) in attributes)
            a.SetCustomAttribute(new CustomAttributeBuilder(typeof(AssemblyMetadataAttribute).GetConstructor([typeof(string),typeof(string)])!,[key,value]));
        return a;
    }
    private static DevShareBuildIdentity BuildIdentity() => DevShareBuildIdentity.FromAssembly(FixtureBuild("2.2.0-preview.7+"+Sha,
        ("OptiSourceRevisionId",Sha),("OptiDevBuild","true"),("OptiLegacyDevRawExportEnabled","false"),
        ("OptiLegacyEtwBlocked","true"),("OptiExperimentalNativeControlCompiledIn","true"),
        ("OptiIncludeExperimentalCapture","true"),("OptiNativeCaptureAvailable","false"),("OptiPublicUpdateChannel","false"),
        ("unrelated",Secret)));
    private static JsonDocument Read(DevShareReport report) => JsonDocument.Parse(report.ToJson());
    private static Finding Finding(string id,params string[] fixes) => new()
    {
        Id=id,Title=Secret,Explanation=Secret,Severity=Severity.Important,
        Evidence=[Secret],FixIds=[..fixes],ManualSteps=[Secret],Links=[Secret],
    };
    private static MeasurementRun Run(string source="PresentMon",int count=1000) => new()
    {
        Label=Secret,Source=source,StartedAt=Created,FrameTimesMs=Enumerable.Repeat(16d,count).ToList(),
        Conditions=new(){ProcessName=Secret,Scenario=Secret,DisplayDevice=Secret,PowerScheme=Secret,
            Width=1920,Height=1080,RefreshHz=240,RequestedDurationSec=16,WarmupSec=0,OnAcPower=true},
        PresentModes=new(){[Secret]=count}, IndependentFlipShare=0.25,AvgFrameStartToDisplayMs=20,
        AvgPresentCallToDisplayMs=10,AvgPcLatencyMs=30,AvgDisplayLatencyMs=9876,
        PresentMonDisplayColumns=new(true,true),
    };
    [Fact]
    public void Startup_is_an_immutable_metadata_only_local_snapshot()
    {
        var report=DevShareReport.Build(null,BuildIdentity(),Created,Created.AddMinutes(-1),stage:DevShareStage.Startup);
        using var parsed=Read(report);
        var root=parsed.RootElement;
        Assert.Equal("opti.dev.share.v1",root.GetProperty("schema").GetString());
        Assert.Equal(Created.ToUniversalTime(),root.GetProperty("createdAtUtc").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null,root.GetProperty("analysisCollectedAtUtc").ValueKind);
        Assert.Equal("startup",root.GetProperty("stage").GetString());
        foreach(var property in new[]{"hardware","collectorStatus","diagnostics","measurements","actions","syntheticDemo","systemObservation"})
            Assert.Equal(JsonValueKind.Null,root.GetProperty(property).ValueKind);
        var b=root.GetProperty("build");
        Assert.Equal("2.2.0-preview.7",b.GetProperty("appVersion").GetString());
        Assert.Equal(Sha,b.GetProperty("sourceRevisionId").GetString());
        Assert.True(b.GetProperty("devBuild").GetBoolean());
        Assert.False(b.GetProperty("legacyDevRawExportEnabled").GetBoolean());
        Assert.True(b.GetProperty("legacyEtwBlocked").GetBoolean());
        Assert.True(b.GetProperty("experimentalNativeControlCompiledIn").GetBoolean());
        Assert.True(b.GetProperty("includeExperimentalCapture").GetBoolean());
        Assert.False(b.GetProperty("nativeCaptureAvailable").GetBoolean());
        Assert.False(b.GetProperty("publicUpdateChannel").GetBoolean());
        Assert.DoesNotContain(Secret,report.ToJson());
    }

    [Fact]
    public void Real_in_memory_result_projection_omits_all_unlisted_text_and_keeps_safe_aggregates()
    {
        var p=new SystemProfile { Label=Secret,CollectedAt=Created,CollectorErrors=[Secret],
            Device=new(){Manufacturer=Secret,Model=Secret,BoardProduct=Secret},
            Os=new(){Build=26100,Ubr=101,ProductName=Secret,Edition=Secret,ModifiedBuild=Secret},
            Cpu=new(){Name="AMD Ryzen 7 "+Secret,Vendor=CpuVendor.Amd,Cores=8,Threads=16},
            Gpus=[new(){Name="NVIDIA GeForce RTX 4070 "+Secret,Vendor=GpuVendor.Nvidia,DedicatedVramMb=12288,
                DriverVersion="31.0.15.1234",Luid=Secret,PnpDeviceId=Secret}],
            Displays=[new(){DeviceName=Secret,FriendlyName=Secret,Width=1920,Height=1080,CurrentHz=60,
                MaxHzAtCurrentResolution=240, CompatibleRefreshModeBitsPerPixel = 32,AdapterName=Secret,IsPrimary=true}],
            Memory=new(){TotalMb=32768,AvailableMb=8192,Modules=[new(){PartNumber=Secret,Slot=Secret,ConfiguredSpeed=5600,RatedSpeed=6000}]},
            Disks=[new(){Model=Secret,DriveLetter=Secret,DriveLetters=[Secret],IsSystem=true,SizeGb=100,FreeGb=10,
                AvailableFreeBytes=10_000_000_000,MediaType=DiskMediaType.Nvme}],
            Network=[new(){Name=Secret,Description=Secret,InterfaceGuid=Secret,EnergySavingKeywords=[Secret],
                Kind=NetAdapterKind.WiFi,IsUp=true,WifiSignalPercent=70}],
            RegistryAudit=new(){[Secret]=Secret},Games=[new(){Name=Secret,InstallDir=Secret,Executables=[Secret]}],
            Power=new(){ActiveSchemeName=Secret,OnAcPower=true},
        };
        var a=new AnalysisResult { Profile=p,Findings=[Finding("DISP_LOW_HZ",FixIds.DisplayMaxHz,Secret),Finding(Secret)],
          Timings=[new("Устройство",TimeSpan.FromMilliseconds(10),null),new("Процессор",TimeSpan.FromMilliseconds(20),Secret),
            new("Windows",TimeSpan.FromMilliseconds(30),null),new("Windows",TimeSpan.FromMilliseconds(40),null),new(Secret,TimeSpan.Zero,null)] };
        var change=new ChangeRecord{Id=987654321,Type=ChangeType.Registry,Target=Secret,SessionId=Secret,FixId=Secret,
            Before=StateValue.Str(Secret),After=StateValue.Str(Secret)};
        var rollback=new RollbackReport(); rollback.Restored.Add(change); rollback.Errors.Add(Secret);
        var apply=new ApplyReport{SessionId=Secret,RestorePoint=Secret,RestorePointWarning=Secret};
        apply.Results.Add(new(FixIds.DisplayMaxHz,FixOutcome.Applied,[change],Secret));
        apply.Results.Add(new(Secret,FixOutcome.Unverified,[]){Unverified=[change],Compensation=rollback});
        var run=Run(); run.Warnings.Add(Secret);
        var observation=new StutterResult(new(){Seconds=12,CoverageNotes=[Secret],Causes=[new(){Kind="dpc",Seconds=4,Detail=Secret,Culprits=[Secret]},
            new(){Kind=Secret,Seconds=11,Detail=Secret}],Stalls=new(){Seconds=12,Over4Ms=4,Over16Ms=1,MaxMs=30,Worst=[(1,30)]}},
            new(){DurationSec=12,Drivers=[new(){Driver=Secret,MaxDpcUs=500,MaxIsrUs=10,DpcCount=12}]},[Finding(Secret)]);
        var report=DevShareReport.Build(a,BuildIdentity(),Created,Created.AddMinutes(-2),
            stage:DevShareStage.ActionCompleted,measurements:[run],applyReport:apply,rollbackReport:rollback,observation:observation);
        string json=report.ToJson();
        Assert.DoesNotContain(Secret,json);
        Assert.DoesNotContain("987654321",json);
        foreach(var name in new[]{"target","sessionId","pnpDeviceId","registryAudit","frameTimesMs","presentModes","processName",
            "deviceName","activeSchemeName","driver","avgDisplayLatencyMs","worst","evidence","exception"})
            Assert.DoesNotContain("\""+name+"\"",json,StringComparison.OrdinalIgnoreCase);
        using var doc=JsonDocument.Parse(json);
        var root=doc.RootElement;
        Assert.Equal(Created.AddMinutes(-2).ToUniversalTime(),root.GetProperty("analysisCollectedAtUtc").GetDateTimeOffset());
        var h=root.GetProperty("hardware");
        Assert.Equal("desktop",h.GetProperty("formFactor").GetString());
        Assert.Equal(26100,h.GetProperty("osBuild").GetInt32());
        Assert.Equal(8,h.GetProperty("cpu").GetProperty("cores").GetInt32());
        Assert.Equal("amdRyzen7",h.GetProperty("cpu").GetProperty("family").GetString());
        Assert.Equal("nvidiaGeForceRtx40",h.GetProperty("gpus")[0].GetProperty("family").GetString());
        Assert.Equal(240,h.GetProperty("displays")[0].GetProperty("maxRefreshAtResolutionHz").GetInt32());
        Assert.Equal(32,h.GetProperty("displays")[0].GetProperty("compatibleModeBitsPerPixel").GetInt32());
        Assert.False(h.GetProperty("displays")[0].GetProperty("localModeEnumerationObserved").GetBoolean());
        Assert.Equal(10,h.GetProperty("storage").GetProperty("reportedSystemVolumeAvailableGb").GetDouble());
        var collectors=root.GetProperty("collectorStatus");
        Assert.Equal(5,collectors.GetProperty("timingRows").GetInt32());
        Assert.Equal(1,collectors.GetProperty("reportedFailureRows").GetInt32());
        Assert.Equal(1,collectors.GetProperty("otherRows").GetInt32());
        Assert.Equal("ambiguous",collectors.GetProperty("rows").EnumerateArray().Single(r=>r.GetProperty("collector").GetString()=="operatingSystem").GetProperty("status").GetString());
        var findings=root.GetProperty("diagnostics");
        Assert.Equal(1,findings.GetProperty("omittedRows").GetInt32());
        Assert.Equal(FixIds.DisplayMaxHz,findings.GetProperty("rows")[0].GetProperty("catalogFixReferences")[0].GetString());
        var r=root.GetProperty("measurements").GetProperty("rows")[0];
        Assert.Equal(16,r.GetProperty("p999Ms").GetDouble());
        Assert.Equal(20,r.GetProperty("avgFrameStartToDisplayMs").GetDouble());
        Assert.Equal(10,r.GetProperty("avgPresentCallToDisplayMs").GetDouble());
        Assert.Equal(1,r.GetProperty("warningCount").GetInt32());
        var actions=root.GetProperty("actions");
        Assert.Equal(1,actions.GetProperty("apply").GetProperty("unknownFixRows").GetInt32());
        Assert.Equal(JsonValueKind.Null,actions.GetProperty("apply").GetProperty("rows")[1].GetProperty("catalogFixId").ValueKind);
        Assert.Equal(1,actions.GetProperty("rollback").GetProperty("errorRows").GetInt32());
        var o=root.GetProperty("systemObservation");
        Assert.Equal(12,o.GetProperty("samplesWithSystemCounters").GetInt32());
        Assert.Equal(4,o.GetProperty("reportedCounterObservations")[0].GetProperty("reportedMatchingSamples").GetInt32());
        Assert.Equal(500,o.GetProperty("dpcIsr").GetProperty("maxReportedDpcUs").GetDouble());
        Assert.False(o.GetProperty("targetFrameEvidence").GetBoolean());
        Assert.False(o.GetProperty("causeEstablished").GetBoolean());
        p.Cpu.Cores=321; a.Findings.Clear(); run.FrameTimesMs.Clear(); apply.Results.Clear();
        Assert.Equal(json,report.ToJson());
    }

    [Fact]
    public void BcdFailureSharesOnlyTypedCatalogEvidenceAndBoundedExitCode()
    {
        var apply = new ApplyReport { SessionId = Secret, RestorePointWarning = Secret };
        var known = new BcdFailureEvidence(BcdFailurePhase.Write, BcdFailureReason.NonzeroExit, 5);
        apply.Results.Add(new(FixIds.BcdTimersReset,FixOutcome.Failed,[],Secret) { BcdFailure = known });
        apply.Results.Add(new(FixIds.BcdBootLimitsReset,FixOutcome.Unverified,[],Secret)
            { BcdFailure = new(BcdFailurePhase.Readback,BcdFailureReason.OutputUnusable,65536) });
        apply.Results.Add(new(FixIds.DisplayMaxHz,FixOutcome.Failed,[],Secret) { BcdFailure = known });
        apply.Results.Add(new(FixIds.BcdTimersReset,FixOutcome.NothingToChange,[]) { BcdFailure = known });
        apply.Results.Add(new(FixIds.BcdTimersReset,FixOutcome.Failed,[],Secret)
            { BcdFailure = new((BcdFailurePhase)999,BcdFailureReason.Unknown) });
        var report = DevShareReport.Build(null,BuildIdentity(),Created,stage:DevShareStage.ActionCompleted,applyReport:apply);
        var json = report.ToJson();
        Assert.DoesNotContain(Secret,json);
        using var doc = JsonDocument.Parse(json);
        var action = doc.RootElement.GetProperty("actions").GetProperty("apply");
        Assert.True(action.GetProperty("restorePointWarningPresent").GetBoolean());
        var rows = action.GetProperty("rows");
        var observed = rows[0].GetProperty("bcdFailure");
        Assert.Equal("write",observed.GetProperty("phase").GetString());
        Assert.Equal("nonzeroExit",observed.GetProperty("reason").GetString());
        Assert.Equal(5,observed.GetProperty("processExitCode").GetInt32());
        Assert.Equal(JsonValueKind.Null,rows[1].GetProperty("bcdFailure").GetProperty("processExitCode").ValueKind);
        for (int i = 2; i < rows.GetArrayLength(); i++) Assert.False(rows[i].TryGetProperty("bcdFailure",out _));
    }

    [Fact]
    public void Missing_invalid_or_incompatible_measurement_values_are_not_relabelled_as_evidence()
    {
        var unknown=Run(Secret);
        var invalid=Run(); invalid.FrameTimesMs.Add(double.NaN);
        var legacy=Run(); legacy.PresentMonDisplayColumns=null;
        var small=Run("ETW",2);
        var a=new AnalysisResult{Profile=new(){Cpu=new(){Cores=-1,Threads=1,Vendor=(CpuVendor)777},
            Displays=[new(){CurrentHz=0,MaxHzAtCurrentResolution=-60}],Memory=new(){TotalMb=0,AvailableMb=0},
            Thermals=new(){CpuTempC=double.PositiveInfinity}},Findings=[]};
        using var d=Read(DevShareReport.Build(a,DevShareBuildIdentity.Unknown,Created,Created.AddMinutes(1),
            measurements:[unknown,invalid,legacy,small]));
        var root=d.RootElement; var rows=root.GetProperty("measurements").GetProperty("rows");
        Assert.Equal(JsonValueKind.Null,root.GetProperty("analysisCollectedAtUtc").ValueKind);
        Assert.Equal("unsupportedSource",rows[0].GetProperty("quality").GetString());
        Assert.Equal("invalidOrOverLimit",rows[1].GetProperty("quality").GetString());
        Assert.Equal(JsonValueKind.Null,rows[0].GetProperty("p95Ms").ValueKind);
        Assert.Equal(JsonValueKind.Null,rows[1].GetProperty("avgFrameStartToDisplayMs").ValueKind);
        Assert.Equal(JsonValueKind.Null,rows[2].GetProperty("avgFrameStartToDisplayMs").ValueKind);
        Assert.Equal(JsonValueKind.Null,rows[2].GetProperty("avgPresentCallToDisplayMs").ValueKind);
        Assert.Equal(JsonValueKind.Null,rows[3].GetProperty("p95Ms").ValueKind);
        var h=root.GetProperty("hardware");
        Assert.Equal("unknown",h.GetProperty("formFactor").GetString());
        Assert.Equal(JsonValueKind.Null,h.GetProperty("cpu").GetProperty("cores").ValueKind);
        var display = h.GetProperty("displays")[0];
        Assert.Equal(JsonValueKind.Null, display.GetProperty("refreshHz").ValueKind);
        Assert.Equal(JsonValueKind.Null, display.GetProperty("maxRefreshAtResolutionHz").ValueKind);
        Assert.Equal(JsonValueKind.Null, display.GetProperty("compatibleModeBitsPerPixel").ValueKind);
        Assert.False(display.GetProperty("localModeEnumerationObserved").GetBoolean());
        Assert.Equal(JsonValueKind.Null,h.GetProperty("memory").GetProperty("totalMiB").ValueKind);
        Assert.Equal(JsonValueKind.Null,h.GetProperty("capabilities").GetProperty("cpuTempC").ValueKind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThermalZoneIsExplicitAndLegacyUnmatchedGpuNeverProjected(bool modern)
    {
        var thermal = new ThermalInfo { Source = ThermalInfo.AcpiSource + ", nvidia-smi", GpuTempC = 99, ThrottleObserved = true };
        if (modern) thermal.WarmestAcpiZoneC=97; else thermal.CpuTempC=97;
        var a = new AnalysisResult { Profile = new() { Thermals = thermal }, Findings = [] };
        using var dto = Read(DevShareReport.Build(a,DevShareBuildIdentity.Unknown,Created,Created.AddMinutes(1)));
        var capabilities=dto.RootElement.GetProperty("hardware").GetProperty("capabilities");
        Assert.Equal(97,capabilities.GetProperty("warmestAcpiZoneC").GetDouble());
        foreach(var name in new[]{"cpuTempC","gpuTempC","throttleObserved"})
            Assert.Equal(JsonValueKind.Null,capabilities.GetProperty(name).ValueKind);
    }

    [Theory]
    [InlineData(true,0,0)]
    [InlineData(false,20,null)]
    [InlineData(null,20,null)]
    [InlineData(true,255,null)]
    public void DevBatteryChargeRequiresConfirmedPresence(bool? presence,int charge,int? expected)
    {
        var a=new AnalysisResult{Profile=new(){Power=new(){BatteryPresentReported=presence,BatteryPercent=charge}},Findings=[]};
        using var dto=Read(DevShareReport.Build(a,DevShareBuildIdentity.Unknown,Created,Created.AddMinutes(1)));
        var cap=dto.RootElement.GetProperty("hardware").GetProperty("capabilities");
        if(expected is int value) Assert.Equal(value,cap.GetProperty("batteryChargePercent").GetInt32());
        else Assert.Equal(JsonValueKind.Null,cap.GetProperty("batteryChargePercent").ValueKind);
    }

    [Fact]
    public void Explicit_section_exclusion_and_unverified_timestamps_do_not_leak_default_profile_values()
    {
        var a=new AnalysisResult { Profile=new(){Label=Secret,CollectedAt=Created},Findings=[Finding("DISP_LOW_HZ")] };
        using var d=Read(DevShareReport.Build(a,DevShareBuildIdentity.Unknown,default,sections:DevShareSections.None,
            stage:(DevShareStage)9999,measurements:[Run()]));
        var root=d.RootElement;
        Assert.Equal("none",root.GetProperty("includedSections").GetString());
        Assert.Equal("unknown",root.GetProperty("stage").GetString());
        Assert.Equal(JsonValueKind.Null,root.GetProperty("createdAtUtc").ValueKind);
        Assert.Equal(JsonValueKind.Null,root.GetProperty("analysisCollectedAtUtc").ValueKind);
        Assert.Equal(JsonValueKind.Null,root.GetProperty("hardware").ValueKind);
        Assert.Equal(JsonValueKind.Null,root.GetProperty("measurements").ValueKind);
        Assert.Equal(JsonValueKind.Null,root.GetProperty("diagnostics").ValueKind);
    }
    [Fact]
    public void Build_metadata_handles_duplicate_conflict_absence_and_arbitrary_suffix_fail_closed()
    {
        var b=DevShareBuildIdentity.FromAssembly(FixtureBuild("2.2.0-preview.1+"+Sha,
            ("OptiDevBuild","true"),("OptiDevBuild","true"),("OptiSourceRevisionId",new string('f',40)),
            ("OptiLegacyEtwBlocked",Secret)));
        Assert.Null(b.DevBuild); Assert.Null(b.SourceRevisionId); Assert.Null(b.LegacyEtwBlocked);
        Assert.Equal("2.2.0-preview.1",b.AppVersion);
        Assert.Null(DevShareBuildIdentity.FromAssembly(FixtureBuild("2.2.0-"+Secret)).AppVersion);
        Assert.Null(DevShareBuildIdentity.FromAssembly(FixtureBuild("2.2.0+"+Secret)).SourceRevisionId);
        Assert.Null(DevShareBuildIdentity.FromAssembly(null).SourceRevisionId);
    }
    [Fact]
    public void Bounded_rows_and_reference_budget_never_fall_back_to_raw_or_partial_data()
    {
        var a=new AnalysisResult{Profile=new(){Gpus=Enumerable.Range(0,17).Select(_=>new GpuInfo{Name=Secret}).ToList()},
            Findings=Enumerable.Range(0,128).Select(_=>Finding("DISP_LOW_HZ",Enumerable.Repeat(FixIds.DisplayMaxHz,128).ToArray())).ToList(),
            Timings=Enumerable.Range(0,257).Select(_=>new CollectorTiming(Secret,TimeSpan.Zero,Secret)).ToList()};
        var report=DevShareReport.Build(a,DevShareBuildIdentity.Unknown,Created,
            measurements:Enumerable.Range(0,25).Select(_=>Run(Secret,0)).ToArray());
        using var d=Read(report);
        var r=d.RootElement;
        Assert.True(r.GetProperty("hardware").GetProperty("inventoryLimitReached").GetBoolean());
        Assert.Null(r.GetProperty("hardware").GetProperty("gpus").GetString());
        Assert.True(r.GetProperty("collectorStatus").GetProperty("inputLimitReached").GetBoolean());
        Assert.True(r.GetProperty("diagnostics").GetProperty("inputLimitReached").GetBoolean());
        Assert.Equal(JsonValueKind.Null,r.GetProperty("diagnostics").GetProperty("rows")[4].GetProperty("catalogFixReferences").ValueKind);
        Assert.True(r.GetProperty("measurements").GetProperty("inputLimitReached").GetBoolean());
        Assert.InRange(Encoding.UTF8.GetByteCount(report.ToJson()),1,DevShareReport.MaximumUtf8Bytes);
        Assert.DoesNotContain(Secret,report.ToJson());
    }
    [Theory]
    [InlineData(AntiStutterLabMode.Game,true)]
    [InlineData(AntiStutterLabMode.Application,true)]
    [InlineData(AntiStutterLabMode.MonitorAll,false)]
    public void Synthetic_demo_is_always_distinguished_and_never_grants_comparison(AntiStutterLabMode mode,bool targeted)
    {
        // Already supplied fixture; never launch the lab, a recorder, or a new system collection.
        var fixture=new AntiStutterLabResult(mode,100,90,2,3,Secret,Secret,Secret);
        var report=DevShareReport.Build(null,DevShareBuildIdentity.Unknown,Created,stage:DevShareStage.SyntheticDemoCompleted,demo:fixture);
        using var d=Read(report);
        var demo=d.RootElement.GetProperty("syntheticDemo");
        Assert.True(demo.GetProperty("synthetic").GetBoolean());
        Assert.False(demo.GetProperty("hasNativeEvidence").GetBoolean());
        Assert.False(demo.GetProperty("isComparable").GetBoolean());
        if(targeted) Assert.Equal(90,demo.GetProperty("observedIntervals").GetInt32());
        else Assert.Equal(JsonValueKind.Null,demo.GetProperty("observedIntervals").ValueKind);
        Assert.DoesNotContain(Secret,report.ToJson());
    }

    [Fact]
    public void Maximum_supported_aggregate_shape_remains_bounded_without_truncating_the_json()
    {
        var ids=TweakCatalog.All.Select(t=>t.FixId).Distinct(StringComparer.Ordinal).Take(128).ToArray();
        var profile=new SystemProfile { Gpus=Enumerable.Range(0,16).Select(_=>new GpuInfo{
              Name="NVIDIA GeForce RTX 4070",Vendor=GpuVendor.Nvidia,DriverVersion="31.0.15.1234",DedicatedVramMb=12288}).ToList(),
            Displays=Enumerable.Range(0,16).Select(_=>new DisplayInfo{Width=1920,Height=1080,CurrentHz=240,MaxHzAtCurrentResolution=240, CompatibleRefreshModeBitsPerPixel = 32}).ToList(),
            Disks=Enumerable.Range(0,64).Select(_=>new DiskInfo{MediaType=DiskMediaType.Nvme,HealthStatus="Healthy",TrimEnabled=true,TemperatureC=30}).ToList(),
            Network=Enumerable.Range(0,32).Select(_=>new NetAdapterInfo{Kind=NetAdapterKind.WiFi,IsUp=true,WifiSignalPercent=70}).ToList() };
        var a=new AnalysisResult { Profile=profile,Findings=Enumerable.Range(0,128).Select(_=>Finding("DISP_LOW_HZ",ids)).ToList() };
        var rollback=new RollbackReport(); rollback.Errors.Add(Secret);
        var apply=new ApplyReport{SessionId=Secret};
        for(int i=0;i<128;i++) apply.Results.Add(new(FixIds.DisplayMaxHz,FixOutcome.Unverified,[],Secret){Compensation=rollback});
        var report=DevShareReport.Build(a,BuildIdentity(),Created,measurements:Enumerable.Range(0,24).Select(_=>Run()).ToArray(),applyReport:apply);
        using var d=Read(report);
        Assert.InRange(Encoding.UTF8.GetByteCount(report.ToJson()),1,DevShareReport.MaximumUtf8Bytes);
        Assert.Equal(128,d.RootElement.GetProperty("actions").GetProperty("apply").GetProperty("rows").GetArrayLength());
        Assert.Equal(128,d.RootElement.GetProperty("diagnostics").GetProperty("rows").GetArrayLength());
        Assert.Equal(24,d.RootElement.GetProperty("measurements").GetProperty("rows").GetArrayLength());
        Assert.DoesNotContain(Secret,report.ToJson());
    }

}
