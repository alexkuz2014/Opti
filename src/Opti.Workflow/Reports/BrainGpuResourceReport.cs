using System.Globalization;
using Opti.Native;
using Opti.Workflow.Monitoring;

namespace Opti.Workflow.Reports;

/// <summary>Copy-only receipt for one explicitly approved adapter-wide memory read after the exact
/// final system window. Neither GPU occupancy, a game's render adapter, allocatable memory/budget, causal
/// attribution nor performance effect is established. Ordinals exist only within this snapshot.</summary>
public sealed class BrainGpuResourceReport
{
    public enum Quality { CompleteCompatibleList, Partial, Unavailable, Unknown, Failed, Busy, BudgetExceeded, ClockUncertain, Rejected }
    public sealed record CoverageSummary(int EnumeratedLogical, int ConfirmedHardwareLogical, int ExcludedSoftwareLogical,
        int UnresolvedLogical, int EnumeratedPhysical, int ValidDedicated, int ValidShared);
    public sealed record Segment(GpuResourceAvailability Availability, long? CommittedBytes, long? ResidentBytes);
    public sealed record Adapter(int LogicalOrdinal, int PhysicalOrdinal, GpuResourceVendor LogicalVendor, bool? LogicalIntegrated,
        Segment Dedicated, Segment Shared)
    {
        public GpuMemoryCapacityReading? Capacity { get; init; }
        public GpuDedicatedMemoryPair? DedicatedPair { get; init; }
        public GpuMemoryClockReading? MemoryClock { get; init; }
        // A purely nominal arithmetic difference, NOT free/allocatable/reclaimable memory or budget.
        public long? NominalDedicatedDifferenceBytes => LogicalIntegrated == false &&
            Capacity is { DedicatedAdapterBytes: > 0 and <= MaxBytes, DedicatedSystemBytes: 0 } c &&
            Dedicated is { Availability: GpuResourceAvailability.Available, ResidentBytes: >= 0 } &&
            Dedicated.ResidentBytes <= c.DedicatedAdapterBytes
                ? c.DedicatedAdapterBytes - Dedicated.ResidentBytes : null;
    }
    private const int MaxLogical = 8, MaxPhysical = 16, MaxPhysicalPerLogical = 8;
    private const long MaxBytes = 16L * 1024 * 1024 * 1024 * 1024;
    private static readonly TimeSpan Freshness = TimeSpan.FromMinutes(2), Budget = TimeSpan.FromSeconds(4);
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    private readonly MonitoringResult _exactFinal;
    private BrainGpuResourceReport(MonitoringResult final, Quality state, GpuResourceReason? reason = null,
        DateTimeOffset? capturedUtc = null, CoverageSummary? coverage = null, IReadOnlyList<Adapter>? adapters = null)
        => (_exactFinal, State, Reason, CapturedUtc, Coverage, Adapters) = (final, state, reason, capturedUtc, coverage, adapters);
    public Quality State { get; }
    public GpuResourceReason? Reason { get; }
    public DateTimeOffset? CapturedUtc { get; }
    public CoverageSummary? Coverage { get; }
    public IReadOnlyList<Adapter>? Adapters { get; }
    public bool SeparateFromMonitoringWindow => true;
    public bool HasTargetAssociation => false;
    public bool HasNativeFrameEvidence => false;
    public double? GpuUtilizationPercent => null;
    internal bool Matches(MonitoringResult final) => ReferenceEquals(_exactFinal, final);

    private static bool SafeDate(DateTimeOffset t) => t.UtcDateTime.Year is >= 2000 and <= 2100;
    private static bool CompletedWindow(MonitoringResult w, DateTimeOffset now) =>
        SafeDate(w.EndedUtc) && SafeDate(now) && now >= w.EndedUtc && now - w.EndedUtc <= Freshness &&
        w is { Cancelled: false, Duration: MonitoringDuration.Minutes5 } &&
        w.Elapsed >= TimeSpan.FromMinutes(5) && w.Elapsed <= TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(5));

    /// <summary>A relevant coverage-gap review, not a GPU load diagnosis. Only an already accepted
    /// fresh hardware review with a covered window and no stability/cooling/recovery priority qualifies.</summary>
    public static bool NeedsFollowup(DiagnosticDecisionResult? decision, BrainHardwareReviewResult? hardware,
        MonitoringResult final, ReliabilityResult? reliability, DateTimeOffset now)
    {
        if (decision is not { StabilityStop: false, NextSteps.Count: <= 64 } ||
            decision.NextSteps.Any(s => s is null || s.Priority == DiagnosticStepPriority.StabilityFirst) ||
            hardware is not { AcceptedCurrentContext: true, Context.ReportedHardwareAdapters: >= 1 and <= MaxLogical } ||
            hardware.NextStep is BrainHardwareNextStep.ReviewStability or BrainHardwareNextStep.ReviewCooling or
                BrainHardwareNextStep.CompleteRetainedStabilitySources or BrainHardwareNextStep.RefreshAcceptedLocalObservation ||
            !CompletedWindow(final, now)) return false;
        var details = DiagnosticDecisionEngine.ValidatedDetails(final, reliability, now);
        if (!details.LedgerValid || !details.ClockAligned) return false;
        MonitoringMetricSummary? Covered(MonitoringMetric metric) => details.Metrics.SingleOrDefault(r =>
            r.Metric == metric && r.ValidSamples >= 12 && r.CoveragePercent >= 80);
        var cpu = Covered(MonitoringMetric.CpuPercent);
        var ram = Covered(MonitoringMetric.MemoryUsedPercent);
        var commit = Covered(MonitoringMetric.CommitUsedPercent);
        if (cpu is null || ram is null || commit is null) return false;
        // Positive validated retained records take precedence; incomplete stability sources never clear the safety gate.
        ReliabilitySource[] stability = [ReliabilitySource.Hardware, ReliabilitySource.Disk, ReliabilitySource.StorageController, ReliabilitySource.FileSystem];
        if (!stability.All(s => details.Sources.Any(r => r.Source == s && r.State == ReliabilityQueryState.CompleteRetained &&
            r.Events.All(e => e.Count24h == 0)))) return false;
        bool displayClue = details.Sources.Any(r => r.Source == ReliabilitySource.Display && r.Events.Any(e => e.CountDuring > 0));
        if (displayClue) return true;
        var gpu = details.Metrics.SingleOrDefault(r => r.Metric == MonitoringMetric.GpuUtilizationPercent);
        bool coverageGap = final.AttemptedSamples >= 12 && final.AttemptedSamples * 100 >= final.ExpectedSamples * 80 &&
            gpu is { Availability: MonitoringAvailability.Unavailable, ValidSamples: 0, UnknownSamples: 0, FailedSamples: 0 } &&
            gpu.UnavailableSamples == final.AttemptedSamples;
        bool relevant = hardware.Context.Graphics is BrainGraphicsInventory.ReportedHybridPair or BrainGraphicsInventory.MultipleReportedHardwareAdapters ||
            cpu.Average >= 85 || ram.Average >= MemoryReadEvidence.PhysicalUsedReviewPercent || commit.Average >= MemoryReadEvidence.CommitUsedReviewPercent;
        return coverageGap && relevant;
    }

    public static BrainGpuResourceReport Capture(GpuAdapterMemoryObservation? source, MonitoringResult exactFinal,
        DateTimeOffset requestedUtc, DateTimeOffset completedUtc, bool timedOut = false, bool clockUncertain = false)
    {
        BrainGpuResourceReport Empty(Quality q, GpuResourceReason? reason = null) => new(exactFinal, q, reason);
        if (!CompletedWindow(exactFinal, requestedUtc) || !SafeDate(completedUtc) || completedUtc < requestedUtc)
            return Empty(Quality.Rejected);
        var details = DiagnosticDecisionEngine.ValidatedDetails(exactFinal, null, requestedUtc);
        if (!details.LedgerValid || !details.ClockAligned) return Empty(Quality.Rejected);
        if (clockUncertain) return Empty(Quality.ClockUncertain);
        if (timedOut) return Empty(Quality.BudgetExceeded, GpuResourceReason.BudgetElapsed);
        if (completedUtc - requestedUtc > Budget) return Empty(Quality.Rejected);
        if (source is null) return Empty(Quality.Unavailable);
        if (source.Coverage is not { } c)
        {
            if (source.Rows is not { Count: 0 } || source.CapturedAtUtc is not null) return Empty(Quality.Rejected);
            return (source.Availability, source.Reason) switch
            {
                (GpuResourceAvailability.Unavailable, GpuResourceReason.Busy) => Empty(Quality.Busy, source.Reason),
                (GpuResourceAvailability.Unavailable, GpuResourceReason.PlatformUnavailable or GpuResourceReason.ApiUnavailable) => Empty(Quality.Unavailable, source.Reason),
                (GpuResourceAvailability.Unknown, GpuResourceReason.BudgetElapsed) => Empty(Quality.BudgetExceeded, source.Reason),
                (GpuResourceAvailability.Unknown, GpuResourceReason.TopologyChanged or GpuResourceReason.BoundsExceeded) => Empty(Quality.Unknown, source.Reason),
                (GpuResourceAvailability.Failed, GpuResourceReason.EnumerationFailed) => Empty(Quality.Failed, source.Reason),
                _ => Empty(Quality.Rejected),
            };
        }
        if (source.CapturedAtUtc is not DateTimeOffset captured || !SafeDate(captured) || captured < requestedUtc || captured > completedUtc ||
            c.EnumeratedLogical is < 0 or > MaxLogical || c.ConfirmedHardwareLogical < 0 || c.ExcludedSoftwareLogical < 0 || c.UnresolvedLogical < 0 ||
            c.ConfirmedHardwareLogical > c.EnumeratedLogical || c.ExcludedSoftwareLogical > c.EnumeratedLogical - c.ConfirmedHardwareLogical ||
            c.UnresolvedLogical > c.EnumeratedLogical - c.ExcludedSoftwareLogical || c.EnumeratedPhysical is < 0 or > MaxPhysical ||
            c.ValidDedicated < 0 || c.ValidShared < 0 || c.ValidDedicated > c.EnumeratedPhysical || c.ValidShared > c.EnumeratedPhysical ||
            source.Rows is not { Count: <= MaxPhysical } rows || rows.Count != c.EnumeratedPhysical)
            return Empty(Quality.Rejected);
        int resolved = c.EnumeratedLogical - c.ExcludedSoftwareLogical - c.UnresolvedLogical;
        if (resolved > c.ConfirmedHardwareLogical || resolved > c.EnumeratedPhysical ||
            c.EnumeratedPhysical > resolved * MaxPhysicalPerLogical) return Empty(Quality.Rejected);
        var mapped = new List<Adapter>(MaxPhysical);
        var seen = new HashSet<(int, int)>();
        int vd = 0, vs = 0;
        foreach (var row in rows)
        {
            if (row is null || row.LogicalOrdinal < 1 || row.LogicalOrdinal > c.EnumeratedLogical ||
                row.PhysicalOrdinal is < 1 or > MaxPhysicalPerLogical || !seen.Add((row.LogicalOrdinal, row.PhysicalOrdinal)) ||
                !Enum.IsDefined(row.LogicalVendor) || !TrySegment(row.Dedicated, out var dedicated) || !TrySegment(row.Shared, out var shared))
                return Empty(Quality.Rejected);
            if (dedicated!.Availability == GpuResourceAvailability.Available) vd++;
            if (shared!.Availability == GpuResourceAvailability.Available) vs++;
            if (row.Capacity is { } capacity && new[] { capacity.DedicatedAdapterBytes, capacity.DedicatedSystemBytes,
                capacity.SharedSystemLimitBytes }.Any(v => v is < 0 or > MaxBytes)) return Empty(Quality.Rejected);
            if (row.DedicatedPair is { } pair && !ValidPair(pair, row, c, requestedUtc, captured))
                return Empty(Quality.Rejected);
            mapped.Add(new Adapter(row.LogicalOrdinal, row.PhysicalOrdinal, row.LogicalVendor, row.LogicalIntegrated, dedicated, shared)
                { Capacity = row.Capacity is { } cap ? cap with { } : null,
                    DedicatedPair = row.DedicatedPair is { } acceptedPair ? acceptedPair with { } : null,
                    MemoryClock = ValidMemoryClock(row, captured) ? row.MemoryClock! with { } : null });
        }
        var groups = mapped.GroupBy(r => r.LogicalOrdinal).ToArray();
        if (groups.Length != resolved || vd != c.ValidDedicated || vs != c.ValidShared || groups.Any(g =>
            !g.Select(r => r.PhysicalOrdinal).Order().SequenceEqual(Enumerable.Range(1, g.Count())) ||
            g.Select(r => (r.LogicalVendor, r.LogicalIntegrated)).Distinct().Count() != 1 ||
            g.Count() != 1 && g.Any(r => r.Capacity is not null))) return Empty(Quality.Rejected);
        int valid = vd + vs;
        Quality quality;
        GpuResourceAvailability expectedAvailability;
        GpuResourceReason expectedReason;
        if (valid > 0)
        {
            bool complete = c.UnresolvedLogical == 0 && valid == c.EnumeratedPhysical * 2;
            (quality, expectedAvailability, expectedReason) = complete
                ? (Quality.CompleteCompatibleList, GpuResourceAvailability.Available, GpuResourceReason.None)
                : (Quality.Partial, GpuResourceAvailability.Partial, c.UnresolvedLogical > 0
                    ? GpuResourceReason.IncompleteAdapterEnumeration : GpuResourceReason.SegmentQueriesUnavailable);
        }
        else if (c.ConfirmedHardwareLogical == 0 && c.UnresolvedLogical == 0)
            (quality, expectedAvailability, expectedReason) = (Quality.Unavailable, GpuResourceAvailability.Unavailable, GpuResourceReason.NoCompatibleHardware);
        else if (c.UnresolvedLogical > 0)
            (quality, expectedAvailability, expectedReason) = (Quality.Unknown, GpuResourceAvailability.Unknown, GpuResourceReason.IncompleteAdapterEnumeration);
        else
        {
            var states = mapped.SelectMany(r => new[] { r.Dedicated.Availability, r.Shared.Availability });
            (quality, expectedAvailability) = states.Contains(GpuResourceAvailability.Failed) ? (Quality.Failed, GpuResourceAvailability.Failed) :
                states.Contains(GpuResourceAvailability.Unknown) ? (Quality.Unknown, GpuResourceAvailability.Unknown) :
                    (Quality.Unavailable, GpuResourceAvailability.Unavailable);
            expectedReason = GpuResourceReason.SegmentQueriesUnavailable;
        }
        if (source.Availability != expectedAvailability || source.Reason != expectedReason) return Empty(Quality.Rejected);
        return new(exactFinal, quality, expectedReason, captured.ToUniversalTime(), new(c.EnumeratedLogical, c.ConfirmedHardwareLogical,
            c.ExcludedSoftwareLogical, c.UnresolvedLogical, c.EnumeratedPhysical, vd, vs),
            Array.AsReadOnly(mapped.OrderBy(r => r.LogicalOrdinal).ThenBy(r => r.PhysicalOrdinal).ToArray()));
    }

    private static bool ValidPair(GpuDedicatedMemoryPair pair, GpuAdapterMemoryRow row, GpuAdapterMemoryCoverage c,
        DateTimeOffset requested, DateTimeOffset captured)
    {
        if (c is not { EnumeratedLogical: 1, ConfirmedHardwareLogical: 1, ExcludedSoftwareLogical: 0,
                UnresolvedLogical: 0, EnumeratedPhysical: 1, ValidDedicated: 1, ValidShared: 1 } ||
            row is not { LogicalOrdinal: 1, PhysicalOrdinal: 1, LogicalIntegrated: false,
                Capacity: { DedicatedAdapterBytes: > 0 and <= MaxBytes, DedicatedSystemBytes: 0 },
                Dedicated: { Availability: GpuResourceAvailability.Available }, Shared: { Availability: GpuResourceAvailability.Available } } ||
            row.Dedicated.ResidentBytes > row.Capacity.DedicatedAdapterBytes ||
            pair.SecondCommittedBytes is < 0 or > MaxBytes || pair.SecondResidentBytes < 0 ||
            pair.SecondResidentBytes > row.Capacity.DedicatedAdapterBytes ||
            !SafeDate(pair.FirstUtc) || !SafeDate(pair.SecondUtc) || pair.FirstUtc.Offset != TimeSpan.Zero || pair.SecondUtc.Offset != TimeSpan.Zero ||
            pair.FirstUtc < requested || pair.SecondUtc > captured ||
            !double.IsFinite(pair.ElapsedMilliseconds) || pair.ElapsedMilliseconds is < 200 or > 2000) return false;
        var utcElapsed = (pair.SecondUtc - pair.FirstUtc).TotalMilliseconds;
        return utcElapsed is >= 200 and <= 2000 && Math.Abs(utcElapsed - pair.ElapsedMilliseconds) <= 100;
    }

    // An unqualified optional clock point is omitted; it never invalidates memory coverage.
    private static bool ValidMemoryClock(GpuAdapterMemoryRow row, DateTimeOffset captured) =>
        row.DedicatedPair is { } pair && row.MemoryClock is { } clock &&
        clock.FrequencyHz is > 0 and <= GpuMemoryClockReading.MaximumPlausibleHz && SafeDate(clock.CapturedUtc) && clock.CapturedUtc.Offset == TimeSpan.Zero &&
        clock.CapturedUtc >= pair.SecondUtc && clock.CapturedUtc <= captured &&
        clock.CapturedUtc - pair.FirstUtc <= TimeSpan.FromSeconds(2);

    internal static string MemoryClockText(GpuMemoryClockReading reading) =>
        $"DXCore: частота памяти адаптера {reading.FrequencyHz.ToString(Ru)} Гц, {reading.CapturedUtc:HH:mm:ss.fff} UTC (отдельная точка после окна; не частота ядра, эффективная скорость памяти или признак троттлинга).";

    private static bool TrySegment(GpuMemorySegmentReading? source, out Segment? segment)
    {
        segment = null;
        if (source is null || !Enum.IsDefined(source.Availability) || source.Availability == GpuResourceAvailability.Partial) return false;
        bool valid = source.Availability == GpuResourceAvailability.Available;
        if (valid ? source.CommittedBytes is not (>= 0 and <= MaxBytes) || source.ResidentBytes is not (>= 0 and <= MaxBytes)
            : source.CommittedBytes is not null || source.ResidentBytes is not null) return false;
        segment = new(source.Availability, source.CommittedBytes, source.ResidentBytes);
        return true;
    }

    private string Status => State switch
    {
        Quality.CompleteCompatibleList => "Покрытие полное только для перечисленного совместимого списка DXCore, не для всех GPU.",
        Quality.Partial => "Покрытие неполное; недоступные значения не заменены нулями.",
        Quality.Busy => "Источник занят; повтор не запущен.",
        Quality.BudgetExceeded => "Время отдельного чтения истекло; повтор не запущен.",
        Quality.ClockUncertain => "Время отдельного снимка не подтверждено.",
        Quality.Rejected => "Снимок памяти адаптеров не подтверждён.",
        Quality.Failed => "Чтение памяти адаптеров завершилось без подтверждённых значений.",
        Quality.Unknown => "Покрытие или состояние адаптеров не подтверждено.",
        _ when Reason == GpuResourceReason.NoCompatibleHardware => "DXCore не подтвердил совместимые аппаратные адаптеры в своём списке.",
        _ => "Чтение памяти адаптеров недоступно: источник или запрос DXCore не поддержан либо значения не получены.",
    };
    private static string Bytes(long bytes) => bytes >= 1024L * 1024 * 1024
        ? (bytes / (1024d * 1024 * 1024)).ToString("0.##", Ru) + " ГиБ"
        : bytes >= 1024L * 1024 ? (bytes / (1024d * 1024)).ToString("0.##", Ru) + " МиБ"
        : bytes >= 1024 ? (bytes / 1024d).ToString("0.##", Ru) + " КиБ" : bytes.ToString(Ru) + " Б";
    private static string Vendor(GpuResourceVendor v) => v switch
    {
        GpuResourceVendor.Amd => "AMD", GpuResourceVendor.Nvidia => "NVIDIA", GpuResourceVendor.Intel => "Intel",
        GpuResourceVendor.Other => "другой производитель", _ => "производитель неизвестен",
    };
    private static string SegmentText(Segment s) => s.Availability == GpuResourceAvailability.Available
        ? $"commit {Bytes(s.CommittedBytes!.Value)}, резидентно {Bytes(s.ResidentBytes!.Value)}" : "нет подтверждённых данных";
    private static string RowText(Adapter row) => $"Адаптер {row.LogicalOrdinal}.{row.PhysicalOrdinal} ({Vendor(row.LogicalVendor)}): " +
        $"выделенная память — {SegmentText(row.Dedicated)}; общая — {SegmentText(row.Shared)}." +
        (row.Capacity?.DedicatedAdapterBytes is long bytes ? $" Заявленная ёмкость адаптера {Bytes(bytes)}." : "");
    private static string CapacityText(Adapter row)
    {
        string Value(long? bytes) => bytes is long n ? Bytes(n) : "не подтверждено";
        return row.Capacity is { } c
            ? $"Ёмкость адаптера: выделенная {Value(c.DedicatedAdapterBytes)}; выделенная системная {Value(c.DedicatedSystemBytes)}; предел общей системной {Value(c.SharedSystemLimitBytes)}."
              + (row.NominalDedicatedDifferenceBytes is long difference ? $" Номинальная разница ёмкость − резидентно: {Bytes(difference)} (не свободная или доступная для выделения память)." : "")
            : "Ёмкость для этой физической строки не подтверждена; логическую ёмкость связанных адаптеров не делим.";
    }
    private const string Limits = "Это отдельные замеры памяти адаптера, не бюджет или VRAM игры. Ёмкость и резидентность не показывают доступную для выделения память. GPU % и кадры не измерены; активный адаптер и причина рывка не установлены. Настройки и приложения не менялись.";
    private static string PairText(Adapter row) => row.DedicatedPair is { } pair
        ? $"Два чтения выделенной памяти одного удерживаемого адаптера (время завершения чтений): {pair.FirstUtc:HH:mm:ss.fff} UTC — commit {Bytes(row.Dedicated.CommittedBytes!.Value)}, резидентно {Bytes(row.Dedicated.ResidentBytes!.Value)}; {pair.SecondUtc:HH:mm:ss.fff} UTC — commit {Bytes(pair.SecondCommittedBytes)}, резидентно {Bytes(pair.SecondResidentBytes)}. Две точки после окна, не длительная нагрузка или освобождённая память."
        : "";

    public IEnumerable<string> DetailLines()
    {
        yield return "Память видеоадаптеров: отдельный снимок после системного окна.";
        yield return Status;
        if (CapturedUtc is { } time && Coverage is { } c && Adapters is { } rows)
        {
            yield return $"Снимок {time:dd.MM.yyyy HH:mm:ss.fff} UTC. Логических в списке: {c.EnumeratedLogical}, подтверждено аппаратных: {c.ConfirmedHardwareLogical}, не удалось подтвердить: {c.UnresolvedLogical}; физических строк: {c.EnumeratedPhysical}; выделенная память {c.ValidDedicated}/{c.EnumeratedPhysical}, общая {c.ValidShared}/{c.EnumeratedPhysical}.";
            foreach (var row in rows) { yield return RowText(row); yield return CapacityText(row); if (row.DedicatedPair is not null) { yield return PairText(row); yield return row.MemoryClock is { } clock ? MemoryClockText(clock) : "Частота памяти адаптера DXCore не подтверждена."; } }
            yield return "Номера действуют только в этом снимке; производитель относится к логическому адаптеру. Строки и виды памяти не складываются.";
        }
        yield return Limits;
    }

    // One concise factual Home row only when the compatible list has exactly one
    // resolved physical hardware adapter. Never select one of several or imply the game's GPU.
    private string? BriefObservation()
    {
        if (Coverage is not { ConfirmedHardwareLogical: 1, UnresolvedLogical: 0, EnumeratedPhysical: 1 } ||
            Adapters is not [var row]) return null;
        if (row.Dedicated is { Availability: GpuResourceAvailability.Available, ResidentBytes: long resident })
        {
            // Reuse the already qualified discrete single-physical arithmetic boundary.
            // If capacity cannot be compared, show only the observed resident quantity.
            return row.NominalDedicatedDifferenceBytes is not null && row.Capacity?.DedicatedAdapterBytes is long capacity
                ? $"Выделенная: {Bytes(resident)} из {Bytes(capacity)} резидентно"
                : $"Выделенная: {Bytes(resident)} резидентно";
        }
        if (row.Shared is { Availability: GpuResourceAvailability.Available, ResidentBytes: long shared })
            return $"Общая: {Bytes(shared)} резидентно";
        return null;
    }

    public PracticalResolutionCard CompactCard()
    {
        var measured = Adapters?.Where(a => a.Dedicated.Availability == GpuResourceAvailability.Available ||
            a.Shared.Availability == GpuResourceAvailability.Available).ToArray() ?? [];
        string observed = measured.Length == 0 ? Status :
            string.Join(" ", measured.Take(2).Select(RowText)) + (measured.Length > 2 ? " Другие строки в подробностях." : "") +
            (State == Quality.Partial ? " Покрытие неполное." : "") + $" Снимок после окна, {CapturedUtc:HH:mm:ss} UTC.";
        var paired = measured.SingleOrDefault(r => r.DedicatedPair is not null);
        if (paired is not null)
        {
            observed += " " + PairText(paired);
            if (paired.MemoryClock is { } clock) observed += " " + MemoryClockText(clock);
        }
        const string verify = "В той же сцене проверьте в Диспетчере задач выбранную игру, GPU и ядро GPU процесса; отдельно сверяйте память адаптеров.";
        // High residency in both points is descriptive only. User must first verify the game's adapter;
        // never characterize a second sample as sustained pressure or promise a benefit from a setting.
        bool nearInBoth = paired is { DedicatedPair: { } p, Capacity: { DedicatedAdapterBytes: long cap } } &&
            paired.Dedicated.ResidentBytes!.Value * 100 >= cap * 90 && p.SecondResidentBytes * 100 >= cap * 90;
        return new("Память видеоадаптеров: отдельный снимок", observed,
            nearInBoth ? verify + " Если это адаптер игры, отдельно попробуйте одну ступень качества текстур в самой игре и сравните ту же сцену. Не прерывайте запись или удалённую работу." : verify,
            "Номера адаптеров действуют только в этом снимке. Повторите тот же участок и сверяйте выбранное устройство в Windows; Opti не подтверждает совпадение адаптера между снимками. Память разных адаптеров не складывайте.", Limits)
        {
            BriefObserved = BriefObservation(),
            CompactNextStep = "Сверьте память игры в Диспетчере задач.",
        };
    }
}
