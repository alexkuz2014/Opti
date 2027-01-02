using System.Globalization;
using System.Net;
using System.Text;
using Opti.Core.Profile;
using Opti.Native;
using Opti.Workflow.Monitoring;

namespace Opti.Workflow.Reports;

/// <summary>Copy-only passport of accepted historical system polls and separately bound
/// hardware snapshots. Never opens a provider, starts a benchmark, or infers an individual
/// physical disk, game's GPU, clocks under load, causality or improvement.</summary>
internal sealed class TechnicalPassportMeasurements
{
    internal sealed record Metric(MonitoringMetric Kind, MonitoringAvailability? Availability,
        double? Average, int? ValidSlots, int? PlannedSlots);
    internal sealed record CpuClock(int Ordinal, int? CurrentReportedMhz, int? MaximumReportedMhz);
    internal sealed record DiskHealth(int Ordinal, DiskMediaType Media, HardwareDiskBus Bus,
        HardwareDiskHealth? Health, IReadOnlyList<HardwareDiskOperation> Operations, HardwareSnapshotCoverage Coverage,
        int? TemperatureC, int? ReportedLimitC, int? WearPercent, HardwareDiskUncorrectedErrors? UncorrectedErrors, HardwareDiskLatencyMaxima? LatencyMaxima);
    internal sealed record HardwarePoint(BrainHardwareBehaviorResolution.Quality State,
        DateTimeOffset? StartedUtc, DateTimeOffset? EndedUtc,
        HardwareSnapshotCoverage? CpuCoverage, IReadOnlyList<CpuClock> CpuClocks,
        HardwareSnapshotCoverage? DiskCoverage, IReadOnlyList<DiskHealth> Disks,
        HardwareSnapshotCoverage? MemoryCoverage, HardwareMemoryBehavior? Memory,
        HardwareSnapshotCoverage? PowerCoverage, HardwarePowerBehavior? Power,
        HardwareSnapshotCoverage? AcpiCoverage, double? WarmestAcpiZoneC);
    internal sealed record GpuSegment(GpuResourceAvailability Availability, long? CommittedBytes, long? ResidentBytes);
    internal sealed record GpuAdapter(int LogicalOrdinal, int PhysicalOrdinal, GpuSegment Dedicated, GpuSegment Shared,
        GpuMemoryCapacityReading? Capacity, long? NominalDedicatedDifferenceBytes, GpuDedicatedMemoryPair? DedicatedPair, GpuMemoryClockReading? MemoryClock);
    internal sealed record GpuPoint(BrainGpuResourceReport.Quality State, DateTimeOffset? CapturedUtc,
        BrainGpuResourceReport.CoverageSummary? Coverage, IReadOnlyList<GpuAdapter> Adapters);

    private static readonly MonitoringMetric[] Kinds =
    [
        MonitoringMetric.CpuPercent, MonitoringMetric.CpuUtilityPercentOfNominalCapacity,
        MonitoringMetric.MemoryUsedPercent, MonitoringMetric.MemoryAvailableMiB, MonitoringMetric.CommitUsedPercent,
        MonitoringMetric.MemoryPagesInputPerSecond,
        MonitoringMetric.DiskReadBytesPerSecond, MonitoringMetric.DiskWriteBytesPerSecond,
        MonitoringMetric.DiskReadOperationsPerSecond, MonitoringMetric.DiskWriteOperationsPerSecond,
        MonitoringMetric.DiskAverageReadLatencyMilliseconds, MonitoringMetric.DiskAverageWriteLatencyMilliseconds,
        MonitoringMetric.DiskQueueLength, MonitoringMetric.NetworkReceivedBytesPerSecond,
        MonitoringMetric.NetworkSentBytesPerSecond, MonitoringMetric.GpuUtilizationPercent,
    ];

    private TechnicalPassportMeasurements(bool valid, DateTimeOffset? start, DateTimeOffset? end, bool? cancelled,
        IReadOnlyList<Metric> metrics, PowerSourceAssessment? power, HardwarePoint? hardware, GpuPoint? gpu)
        => (WindowValid, StartedUtc, EndedUtc, Cancelled, Metrics, Power, Hardware, Gpu) =
            (valid, start, end, cancelled, metrics, power, hardware, gpu);
    internal bool WindowValid { get; }
    internal DateTimeOffset? StartedUtc { get; }
    internal DateTimeOffset? EndedUtc { get; }
    internal bool? Cancelled { get; }
    internal IReadOnlyList<Metric> Metrics { get; }
    internal PowerSourceAssessment? Power { get; }
    internal HardwarePoint? Hardware { get; }
    internal GpuPoint? Gpu { get; }

    internal static TechnicalPassportMeasurements Capture(MonitoringResult result, ReliabilityResult? reliability,
        BrainMonitoringReport? brain)
    {
        ArgumentNullException.ThrowIfNull(result);
        var details = DiagnosticDecisionEngine.ValidatedDetails(result, reliability, result.EndedUtc);
        bool valid = details.LedgerValid && details.ClockAligned;
        var rows = new List<Metric>(Kinds.Length);
        foreach (var kind in Kinds)
        {
            var row = valid ? details.Metrics.SingleOrDefault(r => r.Metric == kind) : null;
            // This released system poll has no qualified aggregate GPU provider. Even a future
            // malformed supplied numeric row must not become an observed GPU utilization here.
            if (kind == MonitoringMetric.GpuUtilizationPercent && row?.ValidSamples > 0) row = null;
            rows.Add(new(kind, row?.Availability, row?.Average, row?.ValidSamples, row is null ? null : result.ExpectedSamples));
        }
        var power = valid ? PowerSourceEvidence.Assess(result) : null;
        HardwarePoint? hardware = null;
        GpuPoint? gpu = null;
        if (valid && brain is { Quality: BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds } &&
            brain.Matches(result, reliability))
        {
            if (brain.HardwareBehavior is { } h && h.Matches(result)) hardware = CopyHardware(h);
            if (brain.GpuResources is { } g && g.Matches(result)) gpu = CopyGpu(g);
        }
        return new(valid, valid ? result.StartedUtc.ToUniversalTime() : null,
            valid ? result.EndedUtc.ToUniversalTime() : null, valid ? result.Cancelled : null,
            rows.AsReadOnly(), power, hardware, gpu);
    }

    private static HardwarePoint CopyHardware(BrainHardwareBehaviorResolution receipt)
    {
        // The accepted receipt already copied/validated coverage and all field bounds.
        // Do not turn another quality state (including budget expiry) into numeric facts.
        if (receipt.State is not (BrainHardwareBehaviorResolution.Quality.Accepted or BrainHardwareBehaviorResolution.Quality.Partial)
            || receipt.Snapshot is not { } s)
            return new(receipt.State, null, null, null, [], null, [], null, null, null, null, null, null);
        return new(receipt.State, s.StartedUtc.ToUniversalTime(), s.EndedUtc.ToUniversalTime(),
            s.CpuCoverage, Array.AsReadOnly((s.CpuClocks ?? []).Select(c =>
                new CpuClock(c.Ordinal, c.ReportedCurrentMhz, c.ReportedMaximumMhz)).ToArray()),
            s.DiskCoverage, Array.AsReadOnly((s.Disks ?? []).Select(d =>
                new DiskHealth(d.Ordinal, d.MediaType, d.Bus, d.Health,
                    Array.AsReadOnly((d.OperationalStatus ?? []).Distinct().ToArray()),
                    d.ReliabilityCoverage, d.TemperatureC, d.ReportedTemperatureLimitC, d.WearPercent,
                    d.UncorrectedErrors is { } errors ? errors with { } : null,
                    d.LatencyMaxima is { } maxima ? maxima with { } : null)).ToArray()),
            s.MemoryCoverage, s.Memory is { } m ? m with { } : null,
            s.PowerCoverage, s.Power is { } p ? p with { } : null, s.AcpiCoverage, s.WarmestAcpiZoneC);
    }

    private static GpuPoint CopyGpu(BrainGpuResourceReport receipt)
    {
        // Keep only accepted point-in-time rows of the compatible DXCore list.
        // No associations with a game, physical inventory or other distinct snapshot.
        if (receipt.State is not (BrainGpuResourceReport.Quality.CompleteCompatibleList or BrainGpuResourceReport.Quality.Partial)
            || receipt.CapturedUtc is not { } captured || receipt.Coverage is not { } coverage || receipt.Adapters is not { } adapters)
            return new(receipt.State, null, null, []);
        static GpuSegment Copy(BrainGpuResourceReport.Segment s) =>
            new(s.Availability, s.CommittedBytes, s.ResidentBytes);
        return new(receipt.State, captured.ToUniversalTime(), coverage with { },
            Array.AsReadOnly(adapters.Select(a => new GpuAdapter(a.LogicalOrdinal, a.PhysicalOrdinal,
                Copy(a.Dedicated), Copy(a.Shared), a.Capacity is { } cap ? cap with { } : null,
                a.NominalDedicatedDifferenceBytes, a.DedicatedPair is { } pair ? pair with { } : null,
                a.MemoryClock is { } clock ? clock with { } : null)).ToArray()));
    }
}

/// <summary>Bounded static-label HTML summary. Existing detailed metric table retains the full
/// min/mean/max and status counts. This passport has no free-text or identifier input.</summary>
internal static class TechnicalPassportMeasurementsHtml
{
    internal const int MaximumUtf8Bytes = 24 * 1024;
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    private const string Unknown = "нет подтверждённых данных";
    private const string Start = "<section aria-labelledby=\"passport-measured-title\"><h2 id=\"passport-measured-title\">Технический паспорт: измерения и покрытие</h2>";
    private static string N(double? v) => v is double n ? n.ToString("G9", Ru) : "—";
    private static string I(int? v) => v is int n ? n.ToString(Ru) : "—";
    private static string Counter(ulong? v) => v is ulong n ? n.ToString("0", Ru) : "—";
    private static string LatencyCoverage(HardwareSnapshotCoverage c) => c switch
    {
        HardwareSnapshotCoverage.Available => "полно", HardwareSnapshotCoverage.Partial => "часть",
        HardwareSnapshotCoverage.Unavailable => "нет", HardwareSnapshotCoverage.Failed => "ошибка",
        HardwareSnapshotCoverage.LimitReached => "лимит", HardwareSnapshotCoverage.BudgetElapsed => "тайм-аут",
        HardwareSnapshotCoverage.Busy => "занят", _ => "неизв."
    };
    private static string IntValue(int? v, string unit) => v is int n ? I(n) + " " + unit : "—";
    private static string Bytes(long? b) => b is long n ? n.ToString(Ru) + " Б" : "—";
    private static string Utc(DateTimeOffset v) => v.ToUniversalTime().ToString("dd.MM.yyyy HH:mm:ss.fff 'UTC'", Ru);
    private static void T(StringBuilder b, string s) => b.Append(WebUtility.HtmlEncode(s));
    private static void P(StringBuilder b, string s) { b.Append("<p>"); T(b, s); b.Append("</p>"); }
    private static void H(StringBuilder b, string s) { b.Append("<h3>"); T(b, s); b.Append("</h3>"); }
    private static void Item(StringBuilder b, string s) { b.Append("<li>"); T(b, s); b.Append("</li>"); }

    private static (string Label, string Unit) Label(MonitoringMetric metric) => metric switch
    {
        MonitoringMetric.CpuPercent => ("Занятое время CPU", "%"),
        MonitoringMetric.CpuUtilityPercentOfNominalCapacity => ("CPU: полезная работа (не частота)", "% номинала"),
        MonitoringMetric.MemoryUsedPercent => ("Физическая ОЗУ занята", "%"),
        MonitoringMetric.MemoryAvailableMiB => ("Физическая ОЗУ доступна", "МиБ"),
        MonitoringMetric.CommitUsedPercent => ("Обязательства по памяти / лимит commit", "%"),
        MonitoringMetric.MemoryPagesInputPerSecond => ("Прочитано страниц памяти (не число ошибок)", "страниц/с"),
        MonitoringMetric.DiskReadBytesPerSecond => ("Все физические диски: чтение", "Б/с"),
        MonitoringMetric.DiskWriteBytesPerSecond => ("Все физические диски: запись", "Б/с"),
        MonitoringMetric.DiskReadOperationsPerSecond => ("Все физические диски: операции чтения", "операций/с"),
        MonitoringMetric.DiskWriteOperationsPerSecond => ("Все физические диски: операции записи", "операций/с"),
        MonitoringMetric.DiskAverageReadLatencyMilliseconds => ("Все физические диски: средняя задержка при операциях чтения", "мс"),
        MonitoringMetric.DiskAverageWriteLatencyMilliseconds => ("Все физические диски: средняя задержка при операциях записи", "мс"),
        MonitoringMetric.DiskQueueLength => ("Все физические диски: средняя очередь", "запросов"),
        MonitoringMetric.NetworkReceivedBytesPerSecond => ("Активные интерфейсы: получено", "Б/с"),
        MonitoringMetric.NetworkSentBytesPerSecond => ("Активные интерфейсы: отправлено", "Б/с"),
        MonitoringMetric.GpuUtilizationPercent => ("GPU: общий счётчик загрузки не подтверждён", "%"),
        _ => ("Неизвестный показатель", "—"),
    };
    private static string Availability(MonitoringAvailability? status) => status switch
    {
        MonitoringAvailability.Available => "полное покрытие",
        MonitoringAvailability.Partial => "частичное покрытие",
        MonitoringAvailability.Unavailable => "недоступно",
        MonitoringAvailability.Failed => "ошибка чтения",
        MonitoringAvailability.Unknown => "неизвестно",
        _ => "нет корректной строки",
    };
    private static string Availability(HardwareSnapshotCoverage? status) => status switch
    {
        HardwareSnapshotCoverage.Available => "прочитано",
        HardwareSnapshotCoverage.Partial => "частично",
        HardwareSnapshotCoverage.Failed => "ошибка чтения",
        HardwareSnapshotCoverage.LimitReached => "ограничение объёма",
        HardwareSnapshotCoverage.BudgetElapsed => "истёк бюджет чтения",
        HardwareSnapshotCoverage.Busy => "источник занят",
        _ => Unknown,
    };
    private static string HardwareState(BrainHardwareBehaviorResolution.Quality state) => state switch
    {
        BrainHardwareBehaviorResolution.Quality.Accepted => "принят",
        BrainHardwareBehaviorResolution.Quality.Partial => "частичный",
        BrainHardwareBehaviorResolution.Quality.BudgetExceeded => "истёк бюджет",
        BrainHardwareBehaviorResolution.Quality.ClockUncertain => "время не подтверждено",
        BrainHardwareBehaviorResolution.Quality.Rejected => "не подтверждён",
        _ => "недоступен",
    };
    private static string GpuState(BrainGpuResourceReport.Quality state) => state switch
    {
        BrainGpuResourceReport.Quality.CompleteCompatibleList => "полный только для совместимого списка DXCore",
        BrainGpuResourceReport.Quality.Partial => "частичный",
        BrainGpuResourceReport.Quality.Busy => "источник занят",
        BrainGpuResourceReport.Quality.BudgetExceeded => "истёк бюджет",
        BrainGpuResourceReport.Quality.ClockUncertain => "время не подтверждено",
        BrainGpuResourceReport.Quality.Rejected => "не подтверждён",
        BrainGpuResourceReport.Quality.Failed => "ошибка чтения",
        BrainGpuResourceReport.Quality.Unknown => "покрытие неизвестно",
        _ => "недоступен",
    };
    private static string DiskType(DiskMediaType media) => media switch
    {
        DiskMediaType.Hdd => "HDD", DiskMediaType.Ssd => "SSD", _ => "тип неизвестен",
    };
    private static string Bus(HardwareDiskBus bus) => bus switch
    {
        HardwareDiskBus.Sata => "SATA", HardwareDiskBus.Sas => "SAS", HardwareDiskBus.Nvme => "NVMe",
        HardwareDiskBus.Usb => "USB", HardwareDiskBus.Virtual => "виртуальная", _ => "шина неизвестна",
    };
    private static string Health(HardwareDiskHealth? health) => health switch
    {
        HardwareDiskHealth.Healthy => "нормальное", HardwareDiskHealth.Warning => "предупреждение",
        HardwareDiskHealth.Unhealthy => "нештатное", _ => "неизвестно",
    };
    private static string Operation(HardwareDiskOperation operation) => operation switch
    {
        HardwareDiskOperation.Ok => "OK", HardwareDiskOperation.Degraded => "снижение функций",
        HardwareDiskOperation.PredictiveFailure => "прогноз отказа", HardwareDiskOperation.Error => "ошибка",
        HardwareDiskOperation.NonRecoverableError => "неустранимая ошибка",
        HardwareDiskOperation.NoContact => "нет связи", HardwareDiskOperation.LostCommunication => "связь потеряна",
        HardwareDiskOperation.FailedMedia => "отказ носителя",
        _ => "неизвестно",
    };
    private static string Segment(TechnicalPassportMeasurements.GpuSegment s) =>
        s.Availability == GpuResourceAvailability.Available
            ? "commit " + Bytes(s.CommittedBytes) + ", резидентно " + Bytes(s.ResidentBytes) : Unknown;

    internal static void Append(StringBuilder html, TechnicalPassportMeasurements evidence)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(evidence);
        var b = new StringBuilder(8000);
        b.Append(Start);
        if (!evidence.WindowValid || evidence.StartedUtc is not { } started || evidence.EndedUtc is not { } ended)
            P(b, "Время или план опросов не подтверждены. Значения и связанные аппаратные снимки не выводятся.");
        else
        {
            P(b, "Системные опросы: " + Utc(started) + " — " + Utc(ended) +
                (evidence.Cancelled == true ? ". Остановлено; только полученная часть." : ". Только действительные точки; не непрерывная трасса."));
            b.Append("<table><caption>Среднее по действительным опросам; подробные минимум/максимум и пропуски — в таблице системных показателей</caption><thead><tr><th>Показатель</th><th>Среднее</th><th>Покрытие</th></tr></thead><tbody>");
            foreach (var row in evidence.Metrics)
            {
                var (label, unit) = Label(row.Kind);
                b.Append("<tr><th scope=\"row\">"); T(b, label); b.Append("</th><td>");
                T(b, row.Average is null ? "—" : N(row.Average) + " " + unit);
                b.Append("</td><td>"); T(b, I(row.ValidSlots) + " / " + I(row.PlannedSlots) + "; " + Availability(row.Availability));
                b.Append("</td></tr>");
            }
            b.Append("</tbody></table>");
            P(b, "Дисковые счётчики — системная сумма и средние, не отдельный SSD, не задержка приложения и не тест пиковой скорости. Задержка усреднена по действительным опросам с операциями, не по всем операциям.");
            P(b, "Сетевые байтовые счётчики — не скорость Интернета, пинг или потери; виртуальные интерфейсы могут учитывать один трафик повторно. Заявленная/согласованная скорость интерфейса не является сетевым бенчмарком.");
            if (evidence.Power is { Counts: { } counts } power)
                P(b, "Источник питания подтверждён в " + I(power.KnownSamples) + " / " + I(power.PlannedSlots) +
                    " точках: сеть " + I(counts.AcSamples) + ", батарея " + I(counts.BatterySamples) + ", неизвестно в выполненных опросах " + I(counts.UnknownSamples) +
                    ". Не длительность работы от источника и не мощность.");
            else P(b, "Источник питания в опросах: " + Unknown + ".");
            AppendHardware(b, evidence.Hardware);
            AppendGpu(b, evidence.Gpu);
        }
        P(b, "Не подтверждены измерения реальной частоты/турбочастоты и мощности CPU, температуры пакета CPU, частоты ядра/температуры/мощности GPU, оборотов вентиляторов, троттлинга, скорости отдельного диска или сети в бенчмарке и времени кадров игры.");
        P(b, "Технический паспорт не доказывает причину фризов, прирост FPS или выполнение изменений; новых опросов и бенчмарков для него не запускается.");
        b.Append("</section>");
        string fragment = b.ToString();
        if (Encoding.UTF8.GetByteCount(fragment) <= MaximumUtf8Bytes) html.Append(fragment);
        else html.Append(Start + "<p>Превышено ограничение объёма; сводка измерений не включена.</p></section>");
    }

    private static void AppendHardware(StringBuilder b, TechnicalPassportMeasurements.HardwarePoint? h)
    {
        H(b, "Аппаратный снимок после окна, не одновременно с игрой");
        if (h is null) { P(b, Unknown + "."); return; }
        P(b, "Снимок: " + HardwareState(h.State) + ".");
        if (h.StartedUtc is not { } start || h.EndedUtc is not { } end) return;
        P(b, Utc(start) + " — " + Utc(end) + ". Последовательное чтение; номера только внутри этого снимка.");
        b.Append("<ul>");
        Item(b, "CPU: " + Availability(h.CpuCoverage) + ". SMBIOS/WMI сообщает скорости, не измеряет частоту во время игры.");
        foreach (var c in h.CpuClocks)
            Item(b, "CPU №" + I(c.Ordinal) + ": сообщённые текущая " + IntValue(c.CurrentReportedMhz, "МГц") +
                ", максимальная " + IntValue(c.MaximumReportedMhz, "МГц") + ".");
        Item(b, "Физические накопители: " + Availability(h.DiskCoverage) + ". Состояние/износ не отражают скорость чтения или записи.");
        foreach (var d in h.Disks)
        {
            Item(b, "Накопитель №" + I(d.Ordinal) + ": " + DiskType(d.Media) + ", " + Bus(d.Bus) +
                "; состояние Windows " + Health(d.Health) + "; рабочие состояния " +
                (d.Operations.Count > 0 ? string.Join(", ", d.Operations.Select(Operation)) : Unknown) +
                "; счётчики надёжности " + Availability(d.Coverage) + ": температура " + IntValue(d.TemperatureC, "°C") + ", сообщённая граница " + IntValue(d.ReportedLimitC, "°C") + ", износ " + IntValue(d.WearPercent, "%") + ".");
            if (d.UncorrectedErrors is { } errors)
                Item(b, "Накопитель №" + I(d.Ordinal) + ": накопленные неисправленные ошибки, сообщённые устройством (" +
                    Availability(errors.Coverage) + "); чтение " + Counter(errors.Reads) + ", запись " + Counter(errors.Writes) +
                    ". Не новые ошибки за окно. Между снимками устройство не сопоставлено; это не прогноз отказа.");
        }
        var latencyRows=h.Disks.Where(d=>d.LatencyMaxima is not null).Select(d=>
        {
            var l=d.LatencyMaxima!;
            return "№"+I(d.Ordinal)+": "+Counter(l.ReadMs)+"/"+Counter(l.WriteMs)+"/"+Counter(l.FlushMs)+" ("+LatencyCoverage(l.Coverage)+")";
        }).ToArray();
        if(latencyRows.Length>0)
            Item(b,"Максимумы задержек (мс): чтение/запись/сброс буфера; — нет данных. "+
                string.Join("; ",latencyRows)+". Сбрасываемая история без времени события; не задержки текущего окна.");
        Item(b, "ОЗУ/commit: " + Availability(h.MemoryCoverage) + (h.Memory is { } m ?
            "; физическая доступно " + Bytes(m.PhysicalAvailableBytes) + " из " + Bytes(m.PhysicalTotalBytes) +
            "; commit " + Bytes(m.CommitTotalBytes) + " из " + Bytes(m.CommitLimitBytes) : "") + ".");
        Item(b, "Питание: " + Availability(h.PowerCoverage) + (h.Power is { } p ?
            "; сеть " + (p.OnAcPower is true ? "подключена" : p.OnAcPower is false ? "не подключена" : "неизвестно") +
            ", батарея " + (p.BatteryPresentReported is true ? "подтверждена" : p.BatteryPresentReported is false ? "отсутствие подтверждено" : "неизвестно") +
            ", заряд " + IntValue(p.BatteryChargePercent, "%") + " (не износ)" : "") + ".");
        Item(b, "Максимальная прочитанная зона ACPI: " + Availability(h.AcpiCoverage) +
            (h.WarmestAcpiZoneC is double zone ? "; " + N(zone) + " °C, компонент неизвестен" : "") + ".");
        b.Append("</ul>");
    }

    private static void AppendGpu(StringBuilder b, TechnicalPassportMeasurements.GpuPoint? g)
    {
        H(b, "Память GPU: отдельный снимок после окна");
        if (g is null) { P(b, Unknown + "."); return; }
        P(b, "Снимок: " + GpuState(g.State) + ".");
        if (g.CapturedUtc is not { } captured || g.Coverage is not { } c) return;
        P(b, Utc(captured) + ". DXCore: логических в списке " + I(c.EnumeratedLogical) + ", аппаратных подтверждено " +
            I(c.ConfirmedHardwareLogical) + ", не подтверждено " + I(c.UnresolvedLogical) + "; выделенная память " +
            I(c.ValidDedicated) + " / " + I(c.EnumeratedPhysical) + ", общая " + I(c.ValidShared) + " / " + I(c.EnumeratedPhysical) + ".");
        b.Append("<ul>");
        foreach (var a in g.Adapters)
            Item(b, "Адаптер " + I(a.LogicalOrdinal) + "." + I(a.PhysicalOrdinal) + ": выделенная — " + Segment(a.Dedicated) +
                "; общая — " + Segment(a.Shared) + "." +
                (a.Capacity is { } cap ? " Ёмкость адаптера: выделенная " + Bytes(cap.DedicatedAdapterBytes) +
                    "; выделенная системная " + Bytes(cap.DedicatedSystemBytes) + "; предел общей системной " + Bytes(cap.SharedSystemLimitBytes) + "." : "") +
                (a.NominalDedicatedDifferenceBytes is long d ? " Номинальная разница ёмкость − резидентно: " + Bytes(d) + "; не свободная память." : "") +
                (a.DedicatedPair is { } pair ? " Две точки на одном удерживаемом адаптере (время завершения чтений): " + Utc(pair.FirstUtc) +
                    " — " + Segment(a.Dedicated) + "; " + Utc(pair.SecondUtc) + " — commit " + Bytes(pair.SecondCommittedBytes) +
                    ", резидентно " + Bytes(pair.SecondResidentBytes) + ". Не длительная нагрузка и не освобождённая память." : "") +
                (a.MemoryClock is { } clock ? " " + BrainGpuResourceReport.MemoryClockText(clock) :
                    a.DedicatedPair is not null ? " Частота памяти адаптера DXCore не подтверждена." : ""));
        b.Append("</ul>");
        P(b, "Это отдельные замеры памяти адаптера; ёмкость указана отдельно только для однозначной физической строки. Это не бюджет или VRAM игры. Строки и виды памяти не складываются; номера не связываются с другими снимками.");
    }
}
