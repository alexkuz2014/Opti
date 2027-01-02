using System.Text.Json;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Analysis.Detectors;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Native;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Tests;

/// <summary>Invented profiles and native receipts only. No platform GPU source is executed.</summary>
public sealed class BrainGpuResourceReportTests
{
    private static readonly DateTimeOffset End = new(2031, 3, 5, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Requested = End.AddSeconds(35), Captured = Requested.AddSeconds(1), Completed = Requested.AddSeconds(2);
    private const long GiB = 1L << 30;
    private static MonitoringMetricSummary Row(MonitoringMetric m, double value, int valid = 60) => new(m,
        valid == 60 ? MonitoringAvailability.Available : MonitoringAvailability.Partial, valid, 0, 60 - valid, 0, value, value, value, 100d * valid / 60);
    private static MonitoringResult Window(bool pressure = false) => new(MonitoringDuration.Minutes5, End.AddMinutes(-5), End,
        TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5), 60, 60, 0, false,
        Enum.GetValues<MonitoringMetric>().Select(m => m == MonitoringMetric.GpuUtilizationPercent
            ? new(m, MonitoringAvailability.Unavailable, 0, 60, 0, 0, null, null, null, 0)
            : Row(m, m switch { MonitoringMetric.CpuPercent => pressure ? 94 : 40, MonitoringMetric.MemoryUsedPercent => pressure ? 90 : 60,
                MonitoringMetric.CommitUsedPercent => pressure ? 92 : 50, _ => 0 })).ToArray());
    private static DiagnosticDecisionInput Input(bool hybrid = true, bool pressure = false)
    {
        var w = Window(pressure);
        var p = new SystemProfile { Label = "PRIVATE-LOCAL-MACHINE", CollectedAt = End.AddSeconds(5), Os = new() { Build=22621, Ubr=2361 },
            Gpus = [new(){ Name="PRIVATE-AMD", Vendor=GpuVendor.Amd, IsIntegrated=true, Luid="0000000000000041", DedicatedVramMb=128 }],
            Hybrid = new(){ IsHybrid=hybrid }, Power = new(){ OnAcPower=true, PowerModeOverlay="Balanced", ActiveSchemeGuid=PowerSchemes.Balanced } };
        if(hybrid) p.Gpus.Add(new(){ Name="PRIVATE-NVIDIA", Vendor=GpuVendor.Nvidia, Luid="0000000000000042", DedicatedVramMb=8192 });
        var a = new AnalysisResult { Profile=p, Findings=[], Timings=new[]{"Windows","Видеокарты и экраны","Питание","Температуры","Устройство"}
            .Select(name => new CollectorTiming(name, TimeSpan.FromSeconds(1), null)).ToList() };
        var events = new ReliabilityResult(End, w.StartedUtc, End,
            Enum.GetValues<ReliabilitySource>().Select(s => new ReliabilitySourceSummary(s,ReliabilityQueryState.CompleteRetained,[])).ToArray());
        return new(w, events, p, Requested, DiagnosticDecisionScope.CurrentLocalConfigurationReview,
            new(a, new StrategyEngine([]).Build(p, [], UserGoal.MaxFps), End.AddSeconds(20)));
    }
    private static bool Gate(DiagnosticDecisionInput i)
    {
        var d = DiagnosticDecisionEngine.Evaluate(i);
        var h = BrainHardwareReview.Evaluate(i,d);
        return BrainGpuResourceReport.NeedsFollowup(d,h,i.Observation!,i.Reliability,i.EvaluatedAtUtc);
    }
    [Theory]
    [InlineData(true,false,true)] [InlineData(false,true,true)] [InlineData(true,true,true)] [InlineData(false,false,false)]
    public void ActualAcceptedHybridOrPressureAndExplicitGpuGapQualifyButQuietSingleAdapterDoesNot(bool hybrid,bool pressure,bool expected) =>
        Assert.Equal(expected, Gate(Input(hybrid,pressure)));

    [Fact]
    public void PositiveCurrentDisplayCueQualifiesButOldEventAndUnknownGpuCannotMintContext()
    {
        var i=Input(hybrid:false);
        i=i with{Reliability=i.Reliability! with{Sources=i.Reliability.Sources.Select(s=>s.Source==ReliabilitySource.Display
            ? s with{Events=[new(4101,1,1,1,End.AddSeconds(-1))]}:s).ToArray()}};
        Assert.True(Gate(i));
        i=i with{Reliability=i.Reliability! with{Sources=i.Reliability.Sources.Select(s=>s.Source==ReliabilitySource.Display
            ? s with{Events=[new(4101,1,1,0,End.AddMinutes(-6))]}:s).ToArray()}};
        Assert.False(Gate(i));
    }
    [Theory]
    [InlineData("cancelled")][InlineData("stale")][InlineData("missing-gpu-row")][InlineData("low-coverage")]
    [InlineData("invalid-window")][InlineData("unavailable-stability")][InlineData("earlier-stability")][InlineData("current-stability")]
    [InlineData("cooling")][InlineData("pending-reboot")][InlineData("failed-gpu-inventory")][InlineData("ambiguous-hardware")]
    [InlineData("imported")][InlineData("replaced-profile")]
    public void CannotUseMissingMalformedStaleOrUnsafeContext(string scenario)
    {
        var i=Input(); var w=i.Observation!;
        switch(scenario)
        {
            case "cancelled": i=i with{Observation=w with{Cancelled=true}}; break;
            case "stale": i=i with{EvaluatedAtUtc=Requested.AddMinutes(3)}; break;
            case "missing-gpu-row": i=i with{Observation=w with{Metrics=w.Metrics.Where(r=>r.Metric!=MonitoringMetric.GpuUtilizationPercent).ToArray()}}; break;
            case "low-coverage": i=i with{Observation=w with{Metrics=w.Metrics.Select(r=>r.Metric==MonitoringMetric.CpuPercent?Row(r.Metric,94,12):r).ToArray()}}; break;
            case "invalid-window": i=i with{Observation=w with{Elapsed=TimeSpan.FromMinutes(4)}}; break;
            case "unavailable-stability": i=i with{Reliability=i.Reliability! with{Sources=i.Reliability.Sources.Where(r=>r.Source!=ReliabilitySource.Disk).ToArray()}}; break;
            case "earlier-stability": case "current-stability":
                i=i with{Reliability=i.Reliability! with{Sources=i.Reliability.Sources.Select(s=>s.Source==ReliabilitySource.Hardware
                    ? s with{Events=[new(17,1,1,scenario=="earlier-stability"?0:1,End.AddMinutes(scenario=="earlier-stability"?-6:-1))]}:s).ToArray()}}; break;
            case "cooling": i.CurrentProfile!.Thermals=new(){Source=ThermalInfo.AcpiSource,WarmestAcpiZoneC=95}; break;
            case "pending-reboot": i.CurrentProfile!.Os.PendingReboot=true; break;
            case "failed-gpu-inventory": i.CurrentProfile!.CollectorErrors.Add("Видеокарты и экраны: PRIVATE-ERROR"); break;
            case "ambiguous-hardware": i.CurrentProfile!.Gpus[1].Luid=i.CurrentProfile.Gpus[0].Luid; break;
            case "imported": i=i with{Scope=DiagnosticDecisionScope.ImportedReport};break;
            case "replaced-profile": i=i with{CurrentProfile=new(){CollectedAt=i.CurrentProfile!.CollectedAt}};break;
        }
        Assert.False(Gate(i));
    }

    private static GpuMemorySegmentReading Value(long committed,long resident)=>new(GpuResourceAvailability.Available,committed,resident);
    private static GpuMemorySegmentReading Missing(GpuResourceAvailability kind=GpuResourceAvailability.Unavailable)=>new(kind);
    private static GpuAdapterMemoryRow[] Rows()=>[new(1,1,GpuResourceVendor.Amd,true,Value(GiB,0),Value(2*GiB,GiB)),
        new(2,1,GpuResourceVendor.Nvidia,false,Value(4*GiB,3*GiB),Value(2*GiB,GiB))];
    private static GpuAdapterMemoryObservation Complete(GpuAdapterMemoryRow[]? rows=null,GpuAdapterMemoryCoverage? coverage=null,DateTimeOffset? captured=null)=>
        new(GpuResourceAvailability.Available,GpuResourceReason.None,captured??Captured,coverage??new(2,2,0,0,2,2,2),rows??Rows());
    private static BrainGpuResourceReport Project(GpuAdapterMemoryObservation? raw)=>BrainGpuResourceReport.Capture(raw,Window(),Requested,Completed);
    [Theory]
    [InlineData("valid")][InlineData("non-utc")][InlineData("late")][InlineData("bad-time")][InlineData("over-capacity")]
    [InlineData("multi")][InlineData("integrated")][InlineData("missing-capacity")][InlineData("incomplete")]
    public void OnlyQualifiedSameSingleAdapterPairProjectsWithTwoSeparateFacts(string scenario)
    {
        var pair = new GpuDedicatedMemoryPair(Requested.AddMilliseconds(200),Requested.AddMilliseconds(500),300,9*GiB,7*GiB);
        var row = new GpuAdapterMemoryRow(1,1,GpuResourceVendor.Nvidia,scenario=="integrated",Value(9*GiB,8*GiB),Value(2*GiB,GiB))
        {
            Capacity = scenario=="missing-capacity" ? null : new(8*GiB,0,16*GiB),
            DedicatedPair = scenario switch
            {
                "late" => pair with { SecondUtc=Completed.AddSeconds(1) },
                "non-utc" => pair with { FirstUtc=pair.FirstUtc.ToOffset(TimeSpan.FromHours(1)) },
                "bad-time" => pair with { ElapsedMilliseconds=1000 },
                "over-capacity" => pair with { SecondResidentBytes=9*GiB },
                _ => pair,
            }
        };
        var rows = scenario=="multi"?new[]{row,Rows()[1]}:new[]{row};
        var coverage = scenario=="multi"?new GpuAdapterMemoryCoverage(2,2,0,0,2,2,2):
            new GpuAdapterMemoryCoverage(1,1,0,scenario=="incomplete"?1:0,1,1,1);
        var report=Project(Complete(rows,coverage));
        if(scenario!="valid") { Assert.Equal(BrainGpuResourceReport.Quality.Rejected,report.State);return; }
        Assert.Equal(BrainGpuResourceReport.Quality.CompleteCompatibleList,report.State);
        Assert.Equal(pair,report.Adapters![0].DedicatedPair);Assert.NotSame(pair,report.Adapters[0].DedicatedPair);
        var detail = string.Join(" ",report.DetailLines());
        Assert.Contains("резидентно 8 ГиБ",detail);Assert.Contains("резидентно 7 ГиБ",detail);
        Assert.Contains("не длительная нагрузка или освобождённая память",detail);
        Assert.False(report.HasTargetAssociation||report.HasNativeFrameEvidence);
        Assert.Null(report.GpuUtilizationPercent);
        Assert.DoesNotContain("ступень качества текстур",report.CompactCard().NextTest); // second point below 90%
        var high=Project(Complete([row with{DedicatedPair=pair with{SecondResidentBytes=8*GiB}}],coverage));
        Assert.Contains("Если это адаптер игры",high.CompactCard().NextTest);
        Assert.Contains("Не прерывайте запись или удалённую работу",high.CompactCard().NextTest);
    }

    [Theory]
    [InlineData("valid")][InlineData("no-pair")][InlineData("early")][InlineData("late")][InlineData("non-utc")]
    [InlineData("zero")][InlineData("range")]
    public void OptionalClockIsIndependentBoundedFactAndNeverChangesMemoryCoverage(string scenario)
    {
        var pair=new GpuDedicatedMemoryPair(Requested.AddMilliseconds(200),Requested.AddMilliseconds(500),300,7*GiB,6*GiB);
        var clockAt=scenario switch { "early"=>pair.FirstUtc, "late"=>Captured.AddMilliseconds(1),
            "non-utc"=>pair.SecondUtc.ToOffset(TimeSpan.FromHours(1)), _=>pair.SecondUtc.AddMilliseconds(20) };
        var clock=new GpuMemoryClockReading(clockAt,scenario switch { "zero"=>0,"range"=>GpuMemoryClockReading.MaximumPlausibleHz+1,_=>2_000_000_000L });
        var row=new GpuAdapterMemoryRow(1,1,GpuResourceVendor.Nvidia,false,Value(7*GiB,6*GiB),Value(GiB,0))
            { Capacity=new(8*GiB,0,16*GiB), DedicatedPair=scenario=="no-pair"?null:pair,MemoryClock=clock };
        var report=Project(Complete([row],new(1,1,0,0,1,1,1)));
        Assert.Equal(BrainGpuResourceReport.Quality.CompleteCompatibleList,report.State);
        var copy=Assert.Single(report.Adapters!);
        Assert.Equal(6*GiB,copy.Dedicated.ResidentBytes);
        Assert.False(report.HasTargetAssociation || report.HasNativeFrameEvidence);
        Assert.Null(report.GpuUtilizationPercent);
        var details=string.Join(" ",report.DetailLines());
        if (scenario=="valid")
        {
            Assert.Equal(clock,copy.MemoryClock); Assert.NotSame(clock,copy.MemoryClock);
            Assert.Contains("частота памяти адаптера 2000000000 Гц",details);
            Assert.Contains("не частота ядра",details);
            Assert.Contains("не частота ядра",report.CompactCard().Observed);
            Assert.DoesNotContain("частота",report.CompactCard().BriefObserved!);
        }
        else { Assert.Null(copy.MemoryClock); Assert.DoesNotContain("частота памяти адаптера",details); }
    }

    [Fact]
    public void SeparateHybridRowsAndActualZeroNeverSummedOrAttributed()
    {
        var final=Window(); var source=Complete();
        var report=BrainGpuResourceReport.Capture(source,final,Requested,Completed);
        Assert.Equal(BrainGpuResourceReport.Quality.CompleteCompatibleList,report.State);
        Assert.True(report.Matches(final)); Assert.False(report.Matches(final with{}));
        Assert.True(report.SeparateFromMonitoringWindow); Assert.False(report.HasTargetAssociation||report.HasNativeFrameEvidence);
        Assert.Null(report.GpuUtilizationPercent); Assert.Equal(Captured,report.CapturedUtc);
        Assert.Equal(2,report.Adapters!.Count); Assert.Equal(0L,report.Adapters[0].Dedicated.ResidentBytes);
        Assert.Equal(3*GiB,report.Adapters[1].Dedicated.ResidentBytes);
        Assert.NotSame(source.Rows[0],report.Adapters[0]); Assert.NotSame(source.Coverage,report.Coverage);
        var card=report.CompactCard(); Assert.Contains("AMD",card.Observed);Assert.Contains("NVIDIA",card.Observed);
        Assert.Contains("commit 1 ГиБ, резидентно 0 Б", card.Observed);Assert.Contains("GPU % и кадры не измерены",card.Tradeoff);
        Assert.Contains("не складываются",string.Join(" ",report.DetailLines()));
        string json=JsonSerializer.Serialize(report); Assert.DoesNotContain("Luid",json,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PRIVATE-",json); Assert.DoesNotContain("Lifetime",json,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ProcessId",json,StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("renderAdapter",json,StringComparison.OrdinalIgnoreCase);
    }
    [Fact]
    public void SameAdapterCapacityIsSeparateFromUsageAndNoFreeOrReclaimableMemoryClaim()
    {
        var rows=Rows();
        rows[0]=rows[0] with { Capacity=new(128L<<20,128L<<20,8*GiB) };
        rows[1]=rows[1] with { Capacity=new(8*GiB,0,16*GiB) };
        var projected=Project(Complete(rows));
        Assert.Null(projected.Adapters![0].NominalDedicatedDifferenceBytes);
        Assert.Equal(5*GiB,projected.Adapters[1].NominalDedicatedDifferenceBytes);
        Assert.NotSame(rows[1].Capacity,projected.Adapters[1].Capacity);
        Assert.Contains("не свободная или доступная для выделения память",string.Join(" ",projected.DetailLines()));
        Assert.Contains("Заявленная ёмкость адаптера 8 ГиБ",projected.CompactCard().Observed);
        foreach(var c in new[]{new GpuMemoryCapacityReading(2*GiB,0,16*GiB), new(8*GiB,null,16*GiB),new(8*GiB,GiB,16*GiB)})
        {
            rows[1]=rows[1] with { Capacity=c };
            Assert.Null(Project(Complete(rows)).Adapters![1].NominalDedicatedDifferenceBytes);
        }
        rows[1]=rows[1] with { Capacity=new(-1,0,16*GiB) };
        Assert.Equal(BrainGpuResourceReport.Quality.Rejected,Project(Complete(rows)).State);
        var linked=Rows();
        linked[0]=linked[1] with { LogicalOrdinal=1, PhysicalOrdinal=1, Capacity=new(8*GiB,0,16*GiB) };
        linked[1]=linked[1] with { LogicalOrdinal=1, PhysicalOrdinal=2 };
        Assert.Equal(BrainGpuResourceReport.Quality.Rejected,Project(Complete(linked,new(1,1,0,0,2,2,2))).State);
    }

    [Fact]
    public void CompactHomeFactUsesOnlyTheQualifiedSinglePhysicalRowAndNeverCallsCapacityFree()
    {
        var row = new GpuAdapterMemoryRow(1,1,GpuResourceVendor.Nvidia,false,Value(7*GiB,6*GiB),Value(2*GiB,GiB))
            { Capacity = new(8*GiB,0,16*GiB) };
        var report = Project(Complete([row],new(1,1,0,0,1,1,1)));
        var card = report.CompactCard();
        Assert.Equal("Выделенная: 6 ГиБ из 8 ГиБ резидентно",card.BriefObserved);
        Assert.Equal("Сверьте память игры в Диспетчере задач.",card.CompactNextStep);
        Assert.Contains("Opti не подтверждает совпадение адаптера между снимками",card.CheckResult);
        Assert.Contains("не бюджет или VRAM игры",card.Tradeoff);
        Assert.Contains("Номинальная разница ёмкость − резидентно: 2 ГиБ",string.Join(" ",report.DetailLines()));
        Assert.DoesNotContain("свобод",card.BriefObserved!);
        Assert.DoesNotContain("BriefObserved",JsonSerializer.Serialize(card));
        Assert.DoesNotContain("CompactNextStep",JsonSerializer.Serialize(card));
        Assert.Null(Project(Complete()).CompactCard().BriefObserved); // hybrid/multiple: no selected GPU inferred
    }

    [Fact]
    public void CompactFactPreservesZeroAndNeverDividesByUnknownIntegratedOrIncompatibleCapacity()
    {
        var row = new GpuAdapterMemoryRow(1,1,GpuResourceVendor.Nvidia,false,Value(7*GiB,0),Value(2*GiB,GiB))
            { Capacity = new(8*GiB,0,16*GiB) };
        PracticalResolutionCard Card(GpuAdapterMemoryRow a) => Project(Complete([a],new(1,1,0,0,1,1,1))).CompactCard();
        Assert.Equal("Выделенная: 0 Б из 8 ГиБ резидентно",Card(row).BriefObserved);
        foreach(var c in new GpuMemoryCapacityReading?[]{null,new(0,0,8*GiB),new(8*GiB,null,8*GiB),new(8*GiB,GiB,8*GiB)})
            Assert.Equal("Выделенная: 0 Б резидентно",Card(row with { Capacity=c }).BriefObserved);
        Assert.Equal("Выделенная: 0 Б резидентно",Card(row with { LogicalIntegrated=true }).BriefObserved);
        Assert.Equal("Выделенная: 9 ГиБ резидентно",Card(row with { Dedicated=Value(10*GiB,9*GiB) }).BriefObserved);
        var sharedOnly = Project(new(GpuResourceAvailability.Partial,GpuResourceReason.SegmentQueriesUnavailable,Captured,
            new(1,1,0,0,1,0,1),[row with { Dedicated=Missing() }]));
        Assert.Equal("Общая: 1 ГиБ резидентно",sharedOnly.CompactCard().BriefObserved);
        var unresolved = Project(new(GpuResourceAvailability.Partial,GpuResourceReason.IncompleteAdapterEnumeration,Captured,
            new(2,2,0,1,1,1,1),[row]));
        Assert.Null(unresolved.CompactCard().BriefObserved); // another adapter is unresolved, do not imply one GPU
        Assert.Null(Project(GpuAdapterMemoryObservation.Unavailable(GpuResourceReason.ApiUnavailable)).CompactCard().BriefObserved);
    }

    [Fact]
    public void PartialCoverageAndMissingSegmentNeverBecomeZero()
    {
        var rows=Rows(); rows[1]=rows[1] with{Shared=Missing()};
        var r=Project(new(GpuResourceAvailability.Partial,GpuResourceReason.SegmentQueriesUnavailable,Captured,new(2,2,0,0,2,2,1),rows));
        Assert.Equal(BrainGpuResourceReport.Quality.Partial,r.State); Assert.Null(r.Adapters![1].Shared.CommittedBytes);
        Assert.Contains("общая — нет подтверждённых данных",r.CompactCard().Observed); Assert.Contains("Покрытие неполное",r.CompactCard().Observed);
        var unavailable=Project(new(GpuResourceAvailability.Unavailable,GpuResourceReason.NoCompatibleHardware,Captured,new(1,0,1,0,0,0,0),[]));
        Assert.Equal(BrainGpuResourceReport.Quality.Unavailable,unavailable.State); Assert.Empty(unavailable.Adapters!);
        Assert.Contains("не подтвердил совместимые",unavailable.CompactCard().Observed);
        var unresolved=Project(new(GpuResourceAvailability.Unknown,GpuResourceReason.IncompleteAdapterEnumeration,Captured,new(1,1,0,1,0,0,0),[]));
        Assert.Equal(BrainGpuResourceReport.Quality.Unknown,unresolved.State); Assert.Empty(unresolved.Adapters!);
    }
    [Theory]
    [InlineData("duplicate")][InlineData("hole")][InlineData("bad-vendor")][InlineData("null-count")][InlineData("bad-count")]
    [InlineData("excess")][InlineData("invalid-segment")][InlineData("unknown-with-number")][InlineData("bad-availability")]
    [InlineData("wrong-clock")][InlineData("overlap")][InlineData("wrong-reason")][InlineData("mixed-logical")]
    public void InvalidReceiptsFailClosedWithoutNumberRows(string scenario)
    {
        var rows=Rows(); var coverage=new GpuAdapterMemoryCoverage(2,2,0,0,2,2,2); var captured=Captured;
        var state=GpuResourceAvailability.Available;var reason=GpuResourceReason.None;
        switch(scenario)
        {
            case "duplicate":rows[1]=rows[0];break;
            case "hole":rows[1]=rows[1] with {PhysicalOrdinal=2};break;
            case "bad-vendor":rows[1]=rows[1] with {LogicalVendor=(GpuResourceVendor)999};break;
            case "null-count":coverage=null!;break;
            case "bad-count":coverage=coverage with {ValidDedicated=1};break;
            case "excess":coverage=coverage with {EnumeratedLogical=9};break;
            case "invalid-segment":rows[1]=rows[1] with {Dedicated=Value(-1,0)};break;
            case "unknown-with-number":rows[1]=rows[1] with {Shared=new(GpuResourceAvailability.Unknown,0,0)};break;
            case "bad-availability":state=GpuResourceAvailability.Partial;break;
            case "wrong-clock":captured=Completed.AddSeconds(1);break;
            case "overlap":captured=End.AddSeconds(-1);break;
            case "wrong-reason":reason=GpuResourceReason.ApiUnavailable;break;
            case "mixed-logical":rows[1]=rows[1] with {LogicalOrdinal=1,PhysicalOrdinal=2};coverage=coverage with {EnumeratedLogical=1,ConfirmedHardwareLogical=1};break;
        }
        var r=Project(new(state,reason,captured,coverage,rows));
        Assert.Equal(BrainGpuResourceReport.Quality.Rejected,r.State);Assert.Null(r.Adapters);Assert.Null(r.Coverage);Assert.Null(r.CapturedUtc);
        Assert.DoesNotContain("ГиБ",r.CompactCard().Observed);
    }
    [Theory]
    [InlineData(GpuResourceReason.PlatformUnavailable,BrainGpuResourceReport.Quality.Unavailable)]
    [InlineData(GpuResourceReason.ApiUnavailable,BrainGpuResourceReport.Quality.Unavailable)]
    [InlineData(GpuResourceReason.Busy,BrainGpuResourceReport.Quality.Busy)]
    public void UnsupportedOrBusyStatesHaveExplicitUnavailableCard(GpuResourceReason reason,BrainGpuResourceReport.Quality expected)
    {
        var r=Project(GpuAdapterMemoryObservation.Unavailable(reason));
        Assert.Equal(expected,r.State);Assert.Null(r.Adapters);Assert.Null(r.CapturedUtc);Assert.Null(r.GpuUtilizationPercent);
        Assert.DoesNotContain("ГиБ",r.CompactCard().Observed); Assert.Contains("GPU % и кадры не измерены",r.CompactCard().Tradeoff);
    }
    [Fact]
    public void TimeoutClockReversalAndWrongWindowDoNotPromoteNativeReceipt()
    {
        var w=Window(); var raw=Complete();
        Assert.Equal(BrainGpuResourceReport.Quality.BudgetExceeded,BrainGpuResourceReport.Capture(raw,w,Requested,Completed,timedOut:true).State);
        Assert.Equal(BrainGpuResourceReport.Quality.ClockUncertain,BrainGpuResourceReport.Capture(raw,w,Requested,Completed,clockUncertain:true).State);
        Assert.Equal(BrainGpuResourceReport.Quality.Rejected,BrainGpuResourceReport.Capture(raw,w,Requested,Requested.AddSeconds(5)).State);
        Assert.Equal(BrainGpuResourceReport.Quality.Rejected,BrainGpuResourceReport.Capture(raw,w with{Cancelled=true},Requested,Completed).State);
        Assert.Equal(BrainGpuResourceReport.Quality.Rejected,BrainGpuResourceReport.Capture(raw,w with{Duration=MonitoringDuration.Minutes20},Requested,Completed).State);
        Assert.Equal(BrainGpuResourceReport.Quality.Rejected,BrainGpuResourceReport.Capture(raw,w,Requested.AddMinutes(2),Completed.AddMinutes(2)).State);
    }
}
