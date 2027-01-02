using System.Text;
using Opti.Core.Profile;
using Opti.Native;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;
using Xunit;

namespace Opti.Tests;

/// <summary>Invented accepted inputs exercised through the actual existing validation and
/// receipt classes. No native collector, game or external service is run.</summary>
public sealed class TechnicalPassportMeasurementsTests
{
    private static readonly DateTimeOffset End = new(2031, 4, 5, 6, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Request = End.AddSeconds(15), Capture = Request.AddSeconds(1), Done = Request.AddSeconds(3);
    private const long GiB = 1L << 30, MaxBytes = 16L << 40;

    private static double Value(MonitoringMetric m) => m switch
    {
        MonitoringMetric.CpuPercent => 75,
        MonitoringMetric.CpuUtilityPercentOfNominalCapacity => 120,
        MonitoringMetric.MemoryUsedPercent => 81,
        MonitoringMetric.MemoryAvailableMiB => 6100,
        MonitoringMetric.CommitUsedPercent => 72,
        MonitoringMetric.MemoryPagesInputPerSecond => 14,
        MonitoringMetric.DiskReadBytesPerSecond => 1200000,
        MonitoringMetric.DiskWriteBytesPerSecond => 600000,
        MonitoringMetric.DiskReadOperationsPerSecond => 12,
        MonitoringMetric.DiskWriteOperationsPerSecond => 3,
        MonitoringMetric.DiskAverageReadLatencyMilliseconds => 0.0001,
        MonitoringMetric.DiskAverageWriteLatencyMilliseconds => 8,
        MonitoringMetric.DiskQueueLength => 2,
        MonitoringMetric.NetworkReceivedBytesPerSecond => 2000,
        MonitoringMetric.NetworkSentBytesPerSecond => 0,
        _ => 0,
    };
    private static MonitoringResult Window(int attempted = 60, bool cancelled = false)
    {
        var elapsed = TimeSpan.FromSeconds(attempted*5);
        var rows = Enum.GetValues<MonitoringMetric>().Select(m => m == MonitoringMetric.GpuUtilizationPercent
            ? new MonitoringMetricSummary(m, MonitoringAvailability.Unavailable, 0, attempted, 0, 0, null,null,null,0)
            : new MonitoringMetricSummary(m, attempted == 60 ? MonitoringAvailability.Available : MonitoringAvailability.Partial,
                attempted, 0,0,0,Value(m),Value(m),Value(m),100d*attempted/60)).ToArray();
        return new(MonitoringDuration.Minutes5,End-elapsed,End,elapsed,TimeSpan.FromSeconds(5),60,attempted,0,cancelled,rows)
        {
            PowerSourceSlots = new(attempted,0,0,0,attempted-1,0,0),
        };
    }
    private static HardwareBehaviorSnapshot Hardware(bool fullest = false)
    {
        int cpus = fullest ? 8 : 1, disks = fullest ? 16 : 1;
        var ops = fullest ? Enum.GetValues<HardwareDiskOperation>().Where(o => o != HardwareDiskOperation.Unknown).ToArray() : [HardwareDiskOperation.Ok];
        return new(Capture, Done, HardwareSnapshotCoverage.Available,
            Enumerable.Range(1,cpus).Select(i=>new HardwareCpuClock(i,fullest?100000:4130,fullest?100000:3500)).ToArray(),
            HardwareSnapshotCoverage.Available,
            Enumerable.Range(1,disks).Select(i=>new HardwareDiskBehavior(i,DiskMediaType.Ssd,HardwareDiskBus.Nvme,
                HardwareDiskHealth.Warning,ops,HardwareSnapshotCoverage.Available,fullest?119:49,fullest?119:70,fullest?255:12)).ToArray(),
            HardwareSnapshotCoverage.Available,new(fullest?MaxBytes:32*GiB,0,20*GiB,fullest?MaxBytes:40*GiB),
            HardwareSnapshotCoverage.Available,new(true,true,0), HardwareSnapshotCoverage.Available,fullest?119:45);
    }
    private static GpuAdapterMemoryObservation Gpu(bool fullest = false, bool partial = false)
    {
        var val = new GpuMemorySegmentReading(GpuResourceAvailability.Available,fullest?MaxBytes:4*GiB,0);
        var shared = partial ? new GpuMemorySegmentReading(GpuResourceAvailability.Unavailable) :
            new GpuMemorySegmentReading(GpuResourceAvailability.Available,fullest?MaxBytes:2*GiB,GiB);
        int perLogical = fullest ? 8 : 1, logical = fullest ? 2 : 1;
        var rows = Enumerable.Range(1,logical).SelectMany(l=>Enumerable.Range(1,perLogical).Select(p=>
            new GpuAdapterMemoryRow(l,p,GpuResourceVendor.Nvidia,false,val,shared)
            { Capacity = fullest ? null : new(8*GiB,0,16*GiB) })).ToArray();
        return new(partial?GpuResourceAvailability.Partial:GpuResourceAvailability.Available,
            partial?GpuResourceReason.SegmentQueriesUnavailable:GpuResourceReason.None,Capture,
            new(logical,logical,0,0,rows.Length,rows.Length,partial?0:rows.Length),rows);
    }
    private static BrainMonitoringReport Brain(MonitoringResult final, HardwareBehaviorSnapshot? hardware, GpuAdapterMemoryObservation? gpu,
        ReliabilityResult? reliability = null)
    {
        var observation = new BrainObservationResult(BrainObservationReason.QualifiedSystemEvidence,1,
            TimeSpan.FromMinutes(5),final,[],false,final.StartedUtc,final.EndedUtc);
        var brain = BrainMonitoringReport.Capture(observation,null,final,reliability,End)!;
        Assert.Equal(BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds,brain.Quality);
        return brain.WithHardwareBehavior(BrainHardwareBehaviorResolution.Capture(hardware,final,Request,Done))
            .WithGpuResources(BrainGpuResourceReport.Capture(gpu,final,Request,Done));
    }
    private static TechnicalPassportMeasurements.Metric Row(TechnicalPassportMeasurements p, MonitoringMetric metric)
        => p.Metrics.Single(r=>r.Kind==metric);
    private static string Render(TechnicalPassportMeasurements evidence)
    {
        var b = new StringBuilder(); TechnicalPassportMeasurementsHtml.Append(b,evidence); return b.ToString();
    }

    [Fact]
    public void UncorrectedStorageCountsRenderExactCumulativeFactsIncludingUInt64AndUnknown()
    {
        var w=Window();
        var hardware=Hardware();
        hardware=hardware with {Disks=[hardware.Disks![0] with
        {OperationalStatus=[HardwareDiskOperation.FailedMedia], UncorrectedErrors=new(HardwareSnapshotCoverage.Partial,(ulong)long.MaxValue+1,null)}]};
        var report=TechnicalPassportMeasurements.Capture(w,null,Brain(w,hardware,null));
        var html=System.Net.WebUtility.HtmlDecode(Render(report));
        Assert.Contains("отказ носителя",html); Assert.Contains("9223372036854775808",html);
        Assert.Contains("запись —",html); Assert.Contains("Не новые ошибки за окно",html);
        Assert.Contains("Между снимками устройство не сопоставлено",html);
        Assert.DoesNotContain("private-",html);
    }

    [Fact]
    public void StorageLatencyMaximaHtmlPreservesZeroUnknownAndHistoryScope()
    {
        var w=Window();
        var hardware=Hardware();
        hardware=hardware with {Disks=[hardware.Disks![0] with
            {LatencyMaxima=new(HardwareSnapshotCoverage.Partial,10001,null,0)}]};
        var report=TechnicalPassportMeasurements.Capture(w,null,Brain(w,hardware,null));
        var html=System.Net.WebUtility.HtmlDecode(Render(report));
        Assert.Contains("Максимумы задержек (мс): чтение/запись/сброс буфера",html);
        Assert.Contains("№1: 10001/—/0 (часть)",html);
        Assert.Contains("Сбрасываемая история без времени события; не задержки текущего окна",html);
        Assert.DoesNotContain("private-",html);
    }
    [Fact]
    public void FullWindowReportsOnlyQualifiedSampleValuesAndScopes()
    {
        var w=Window(); var p=TechnicalPassportMeasurements.Capture(w,null,null);
        Assert.True(p.WindowValid);
        Assert.Equal(w.StartedUtc,p.StartedUtc);
        Assert.Equal(75,Row(p,MonitoringMetric.CpuPercent).Average);
        Assert.Equal(120,Row(p,MonitoringMetric.CpuUtilityPercentOfNominalCapacity).Average);
        Assert.Equal(6100,Row(p,MonitoringMetric.MemoryAvailableMiB).Average);
        Assert.Equal(0,Row(p,MonitoringMetric.NetworkSentBytesPerSecond).Average);
        Assert.Null(Row(p,MonitoringMetric.GpuUtilizationPercent).Average);
        Assert.Equal(MonitoringAvailability.Unavailable,Row(p,MonitoringMetric.GpuUtilizationPercent).Availability);
        Assert.Equal(60,p.Power!.KnownSamples);
        string html=Render(p);
        Assert.Contains("0,0001 мс",html); Assert.Contains("0 Б/с",html);
        Assert.Contains("60 / 60",html); Assert.Contains("Все физические диски",html);
        Assert.Contains("не отдельный SSD",html); Assert.Contains("не скорость Интернета",html);
        Assert.Contains("Заявленная/согласованная скорость интерфейса не является сетевым бенчмарком",html);
        Assert.Contains("GPU: общий счётчик загрузки не подтверждён",html);
        Assert.Null(p.Hardware); Assert.Null(p.Gpu);
    }

    [Fact]
    public void PartialCancelledIsNotCompleteAndRetainsPlannedCoverage()
    {
        var w=Window(30,true); var p=TechnicalPassportMeasurements.Capture(w,null,null);
        Assert.True(p.WindowValid); Assert.True(p.Cancelled);
        var cpu=Row(p,MonitoringMetric.CpuPercent);
        Assert.Equal(30,cpu.ValidSlots); Assert.Equal(60,cpu.PlannedSlots);
        Assert.Equal(MonitoringAvailability.Partial,cpu.Availability);
        Assert.Contains("30 / 60",Render(p)); Assert.Contains("Остановлено",Render(p));
    }

    [Fact]
    public void InvalidClockOrLedgerFailsClosed()
    {
        var w=Window();
        foreach(var invalid in new[]{w with { EndedUtc=End.AddMinutes(2) }, w with { ExpectedSamples=61 }})
        {
            var p=TechnicalPassportMeasurements.Capture(invalid,null,null);
            Assert.False(p.WindowValid); Assert.Null(p.StartedUtc);
            Assert.All(p.Metrics,r=>Assert.Null(r.Average)); Assert.Null(p.Power);
            Assert.Contains("не подтверждены",Render(p)); Assert.DoesNotContain("1200000",Render(p));
        }
    }

    [Fact]
    public void MalformedGpuAndDuplicateCounterDoNotBecomeValues()
    {
        var w=Window();
        var rows = w.Metrics.Where(m=>m.Metric!=MonitoringMetric.DpcPercent)
            .Select(m=>m.Metric==MonitoringMetric.GpuUtilizationPercent ? m with
            { Availability=MonitoringAvailability.Available,ValidSamples=60,UnavailableSamples=0,Average=88,Minimum=88,Maximum=88,CoveragePercent=100 } : m)
            .Append(w.Metrics.Single(m=>m.Metric==MonitoringMetric.CpuPercent)).ToArray();
        var p=TechnicalPassportMeasurements.Capture(w with { Metrics=rows },null,null);
        Assert.True(p.WindowValid);
        Assert.Null(Row(p,MonitoringMetric.CpuPercent).Average);
        Assert.Null(Row(p,MonitoringMetric.GpuUtilizationPercent).Average);
        Assert.Equal(6100,Row(p,MonitoringMetric.MemoryAvailableMiB).Average);
    }

    [Fact]
    public void ExactFollowupsPreserveZeroAndUnknownSeparateFromWindow()
    {
        var w=Window(); var brain=Brain(w,Hardware(),Gpu(partial:true));
        var p=TechnicalPassportMeasurements.Capture(w,null,brain);
        var h=Assert.IsType<TechnicalPassportMeasurements.HardwarePoint>(p.Hardware);
        var g=Assert.IsType<TechnicalPassportMeasurements.GpuPoint>(p.Gpu);
        Assert.Equal(Capture,h.StartedUtc);
        Assert.Equal(4130,Assert.Single(h.CpuClocks).CurrentReportedMhz);
        var disk=Assert.Single(h.Disks);
        Assert.Equal(HardwareDiskBus.Nvme,disk.Bus); Assert.Equal(HardwareDiskHealth.Warning,disk.Health);
        Assert.Equal(49,disk.TemperatureC); Assert.Equal(12,disk.WearPercent);
        Assert.Equal(0,h.Memory!.PhysicalAvailableBytes); Assert.Equal(0,h.Power!.BatteryChargePercent);
        Assert.Equal(45,h.WarmestAcpiZoneC);
        Assert.Equal(Capture,g.CapturedUtc);
        Assert.Equal(0,Assert.Single(g.Adapters).Dedicated.ResidentBytes);
        Assert.Null(Assert.Single(g.Adapters).Shared.ResidentBytes);
        string html=System.Net.WebUtility.HtmlDecode(Render(p));
        Assert.Contains("SMBIOS/WMI",html); Assert.Contains("не одновременно с игрой",html);
        Assert.Contains("4130 МГц",html); Assert.Contains("NVMe",html); Assert.Contains("предупреждение",html);
        Assert.Contains("0 Б",html); Assert.Contains("45 °C, компонент неизвестен",html);
        Assert.Contains("резидентно 0 Б",html); Assert.Contains("общая — нет подтверждённых данных",html);
        Assert.Contains("Это не бюджет или VRAM игры",html);
        Assert.Contains("Ёмкость адаптера: выделенная",html);
        Assert.Contains("Номинальная разница ёмкость − резидентно",html);
        Assert.Contains("не свободная память",html);
        Assert.Equal(8*GiB,Assert.Single(g.Adapters).Capacity!.DedicatedAdapterBytes);
        Assert.Contains("номера не связываются с другими снимками",html);
        Assert.Contains("Не подтверждены измерения реальной частоты",html);
    }

    [Fact]
    public void EqualTimeDifferentReferenceAndReliabilityDoNotCarryFollowups()
    {
        var w=Window(); var brain=Brain(w,Hardware(),Gpu());
        var wrong=TechnicalPassportMeasurements.Capture(w with {},null,brain);
        Assert.True(wrong.WindowValid); Assert.Null(wrong.Hardware); Assert.Null(wrong.Gpu);
        var reliability = new ReliabilityResult(End,w.StartedUtc,End,[]);
        wrong=TechnicalPassportMeasurements.Capture(w,reliability,brain);
        Assert.Null(wrong.Hardware); Assert.Null(wrong.Gpu);
        Assert.DoesNotContain("4130",Render(wrong));
    }

    [Fact]
    public void RejectedAndUnavailableFollowupsNeverBecomePointValues()
    {
        var w=Window();
        var source=Hardware() with { StartedUtc=End };
        var brain=Brain(w,source,null);
        var p=TechnicalPassportMeasurements.Capture(w,null,brain);
        Assert.Equal(BrainHardwareBehaviorResolution.Quality.Rejected,p.Hardware!.State);
        Assert.Empty(p.Hardware.CpuClocks); Assert.Null(p.Hardware.Memory);
        Assert.Null(p.Hardware.StartedUtc); Assert.Null(p.Gpu!.CapturedUtc);
        Assert.Empty(p.Gpu.Adapters); Assert.DoesNotContain("4130",Render(p));
    }

    [Fact]
    public void AcceptedMaximumReceiptFitsBoundedFragmentWithoutTruncation()
    {
        var w=Window();var p=TechnicalPassportMeasurements.Capture(w,null,Brain(w,Hardware(fullest:true),Gpu(fullest:true)));
        Assert.Equal(8,p.Hardware!.CpuClocks.Count); Assert.Equal(16,p.Hardware.Disks.Count);
        Assert.Equal(16,p.Gpu!.Adapters.Count); Assert.Equal(BrainGpuResourceReport.Quality.CompleteCompatibleList,p.Gpu.State);
        string html=Render(p); int bytes=Encoding.UTF8.GetByteCount(html);
        Assert.InRange(bytes,1,TechnicalPassportMeasurementsHtml.MaximumUtf8Bytes);
        Assert.DoesNotContain("Превышено ограничение",html);
        Assert.Contains("CPU №8",html); Assert.Contains("Накопитель №16",html); Assert.Contains("Адаптер 2.8",html);
        Assert.DoesNotContain("PRIVATE-",html); Assert.DoesNotContain("<script",html);
        Console.WriteLine("TECHNICAL_PASSPORT_MAX_FIXTURE_UTF8_BYTES="+bytes);
    }

    [Fact]
    public void MaximumAcceptedStorageCountersFitCombinedReportWithoutLosingRowsOrClaimingHistory()
    {
        var w=Window(); var h=Hardware(fullest:true);
        // Largest accepted status list and exact UInt64 counters; no native provider or identifiers.
        var disks=h.Disks!.Select(d=>d with {OperationalStatus=Enumerable.Repeat(HardwareDiskOperation.NonRecoverableError,16).ToArray(),
            UncorrectedErrors=new(HardwareSnapshotCoverage.Available,ulong.MaxValue-1,ulong.MaxValue-1),
            LatencyMaxima=new(HardwareSnapshotCoverage.Available,HardwareDiskLatencyMaxima.MaximumAcceptedMilliseconds,
                HardwareDiskLatencyMaxima.MaximumAcceptedMilliseconds,HardwareDiskLatencyMaxima.MaximumAcceptedMilliseconds)}).ToArray();
        var all=Enum.GetValues<ReliabilitySource>().Select(source=>new ReliabilitySourceSummary(source,ReliabilityQueryState.PartialLimit,
            Enumerable.Range(1,6008).Where(id=>WindowsReliabilityEvidence.IsAllowed(source,id))
                .Select(id=>new ReliabilityEventCount(id,20,10,5,w.EndedUtc)).ToArray())).ToArray();
        var reliability=new ReliabilityResult(w.EndedUtc,w.StartedUtc,w.EndedUtc,all);
        var brain=Brain(w,h with {Disks=disks},Gpu(fullest:true),reliability);
        Assert.Equal(16,brain.HardwareBehavior!.Snapshot!.Disks!.Count);
        Assert.False(brain.HardwareBehavior.CanEstablishCause||brain.HardwareBehavior.CanClaimPerformanceEffect);
        string html=MonitoringHtmlReport.Build(w,reliability,new(10000,10000,10000,10000),
            new(10000,10000,0,0,10000),brain:brain);
        string text=System.Net.WebUtility.HtmlDecode(html);
        Assert.InRange(Encoding.UTF8.GetByteCount(html),1,MonitoringHtmlReport.MaximumUtf8Bytes);
        for(int i=1;i<=16;i++)
        {
            Assert.Contains($"Накопитель №{i}, накопленные неисправленные ошибки",text);
            Assert.Contains($"№{i}: 604800000/604800000/604800000 (полно)",text);
        }
        Assert.Contains("Максимумы задержек (мс): чтение/запись/сброс буфера",text);
        Assert.Contains("18446744073709551614",text);
        Assert.Contains("Между снимками устройство не сопоставлено",text);
        Assert.Contains("CPU №8",text); Assert.Contains("Адаптер 2.8",text);
        Assert.DoesNotContain("Превышено ограничение",text);
        foreach(var forbidden in new[]{"<script","<iframe","href=","src=","PRIVATE-"})Assert.DoesNotContain(forbidden,html,StringComparison.OrdinalIgnoreCase);
        Console.WriteLine("STORAGE_COUNTER_MAX_COMBINED_FIXTURE_UTF8_BYTES="+Encoding.UTF8.GetByteCount(html));
    }

    [Fact]
    public void MaximumStorageAndGpuRowsRetainEveryLegacyFactWhenOptionalPressureDoesNotFit()
    {
        // Two separate accepted five-minute summaries of the SAME Brain run; no later
        // snapshot is interpreted as history or as the source of a pressure reading.
        static double Pressure(MonitoringMetric metric,double original) => metric switch
        {
            MonitoringMetric.CpuPercent=>95,
            MonitoringMetric.MemoryUsedPercent=>94,
            MonitoringMetric.CommitUsedPercent=>97,
            MonitoringMetric.DiskAverageReadLatencyMilliseconds=>40,
            MonitoringMetric.DiskAverageWriteLatencyMilliseconds=>50,
            MonitoringMetric.DiskQueueLength=>5,
            _=>original,
        };
        var w=Window();
        w=w with {Metrics=w.Metrics.Select(m=>m.Average is double a ? m with
            {Minimum=Pressure(m.Metric,a),Average=Pressure(m.Metric,a),Maximum=Pressure(m.Metric,a)}:m).ToArray()};
        var previous=w with {StartedUtc=w.StartedUtc.AddMinutes(-5),EndedUtc=w.StartedUtc};
        var observation=new BrainObservationResult(BrainObservationReason.QualifiedSystemEvidence,2,
            TimeSpan.FromMinutes(10),w,[previous],true,previous.StartedUtc,w.EndedUtc);
        var h=Hardware(fullest:true);
        var disks=h.Disks!.Select(d=>d with {OperationalStatus=Enumerable.Repeat(HardwareDiskOperation.NonRecoverableError,16).ToArray(),
            UncorrectedErrors=new(HardwareSnapshotCoverage.Available,ulong.MaxValue-1,ulong.MaxValue-1),
            LatencyMaxima=new(HardwareSnapshotCoverage.Available,HardwareDiskLatencyMaxima.MaximumAcceptedMilliseconds,
                HardwareDiskLatencyMaxima.MaximumAcceptedMilliseconds,HardwareDiskLatencyMaxima.MaximumAcceptedMilliseconds)}).ToArray();
        // Retain one fixed allowed event-ID row of every source. Earlier critical-source records are strictly
        // historical (>24h), not contemporaneous stability evidence that would correctly
        // suppress the three resource recommendations. Noncritical events remain positive.
        var critical=new[]{ReliabilitySource.Hardware,ReliabilitySource.Disk,ReliabilitySource.StorageController,ReliabilitySource.FileSystem};
        var all=Enum.GetValues<ReliabilitySource>().Select(source=>new ReliabilitySourceSummary(source,ReliabilityQueryState.PartialLimit,
            Enumerable.Range(1,6008).Where(id=>WindowsReliabilityEvidence.IsAllowed(source,id)).Take(1)
                .Select(id=>critical.Contains(source) ? new ReliabilityEventCount(id,20,0,0,w.EndedUtc.AddDays(-2))
                    : new ReliabilityEventCount(id,20,10,5,w.EndedUtc)).ToArray())).ToArray();
        var reliability=new ReliabilityResult(w.EndedUtc,w.StartedUtc,w.EndedUtc,all);
        var brain=BrainMonitoringReport.Capture(observation,null,w,reliability,End)!
            .WithHardwareBehavior(BrainHardwareBehaviorResolution.Capture(h with {Disks=disks},w,Request,Done))
            .WithGpuResources(BrainGpuResourceReport.Capture(Gpu(fullest:true),w,Request,Done));
        Assert.Equal(BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds,brain.Quality);
        var cards=PracticalMonitoringResolution.Project(w,reliability,brain:brain);
        const string repeated="Повышенное среднее повторилось в двух соседних пятиминутных окнах одного наблюдения";
        foreach(var title in new[]{"Игра и запись: нагрузка CPU","Память при работающем браузере","Активный ввод-вывод и запись"})
            Assert.Contains(repeated,Assert.Single(cards,c=>c.Title==title).Observed);
        Assert.Equal(16,brain.HardwareBehavior!.Snapshot!.Disks!.Count);
        string baseline=MonitoringHtmlReport.Build(w,reliability,new(10000,10000,10000,10000),new(10000,10000,0,0,10000),brain:brain.DiscardPersistentPressure());
        Console.WriteLine("STORAGE_AND_PRESSURE_LEGACY_BASELINE_UTF8_BYTES="+Encoding.UTF8.GetByteCount(baseline));
        string html=MonitoringHtmlReport.Build(w,reliability,new(10000,10000,10000,10000),
            new(10000,10000,0,0,10000),brain:brain);
        string text=System.Net.WebUtility.HtmlDecode(html);
        Assert.InRange(Encoding.UTF8.GetByteCount(html),1,MonitoringHtmlReport.MaximumUtf8Bytes);
        int eventsStart=html.IndexOf("<section aria-labelledby=\"events-title\">",StringComparison.Ordinal);
        Assert.True(eventsStart>=0);
        int eventsEnd=html.IndexOf("</section>",eventsStart,StringComparison.Ordinal);
        Assert.True(eventsEnd>eventsStart);
        Assert.Equal(all.Sum(source=>source.Events.Count),System.Text.RegularExpressions.Regex.Matches(
            html[eventsStart..eventsEnd],"<tr><th scope=\"row\">").Count);
        const string omitted = "<p class=\"note\">Сравнение окон осталось в Opti: предел HTML.</p>";
        // If the note itself fits, it is the ONLY difference from the exact baseline.
        // Otherwise preserve every original byte. The immutable accepted receipt remains
        // intact for the local Home card (and can still be exported in smaller reports).
        Assert.Equal(baseline,html.Replace(omitted,"",StringComparison.Ordinal));
        Assert.DoesNotContain(repeated,text);
        foreach(var card in cards.Where(c=>c.Observed.Contains(repeated)))
            Assert.Contains(PracticalMonitoringResolution.Project(w,reliability,brain:brain),c=>c==card);
        for(int i=1;i<=16;i++)
        {
            Assert.Contains($"Накопитель №{i}, накопленные неисправленные ошибки",text);
            Assert.Contains($"№{i}: 604800000/604800000/604800000 (полно)",text);
        }
        Assert.Contains("Максимумы задержек (мс): чтение/запись/сброс буфера",text);
        Assert.Contains("18446744073709551614",text);
        Assert.Contains("Между снимками устройство не сопоставлено",text);
        Assert.Contains("CPU №8",text); Assert.Contains("Адаптер 2.8",text);
        Assert.DoesNotContain("Превышено ограничение",text);
        foreach(var forbidden in new[]{"<script","<iframe","href=","src=","PRIVATE-"})Assert.DoesNotContain(forbidden,html,StringComparison.OrdinalIgnoreCase);
        Console.WriteLine("STORAGE_AND_PERSISTENT_PRESSURE_COMBINED_FIXTURE_UTF8_BYTES="+Encoding.UTF8.GetByteCount(html));
    }

}
