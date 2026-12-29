namespace Opti.Workflow.Monitoring;

/// <summary>Provisional review categories, not diagnostic thresholds or a statement that RAM is healthy.</summary>
public enum MemoryPagePattern { PressureAndInput, PressureWithoutInput, InputWithoutPressure, NeitherAboveReviewThreshold }

/// <summary>Each row partitions accepted polling slots with all three required memory/page counters valid.
/// A no-read slot is not a measured zero latency. Unknown and unavailable remain separate from zero.</summary>
public sealed record MemoryReadSlotRow(MemoryPagePattern Pattern, int ReadActivityUnknownSlots, int NoReadSlots,
    int ActiveReadLatencyUnknownSlots, int ActiveReadBelowReviewSlots, int ActiveReadElevatedSlots)
{
    public int Slots => ReadActivityUnknownSlots + NoReadSlots + ActiveReadLatencyUnknownSlots +
        ActiveReadBelowReviewSlots + ActiveReadElevatedSlots;
    public int ReadContextSlots => NoReadSlots + ActiveReadBelowReviewSlots + ActiveReadElevatedSlots;
    public int ActiveReadSlots => ActiveReadLatencyUnknownSlots + ActiveReadBelowReviewSlots + ActiveReadElevatedSlots;
    public int ActiveReadLatencySlots => ActiveReadBelowReviewSlots + ActiveReadElevatedSlots;
}

/// <summary>Fixed, bounded aggregate from the same runner poll. Windows memory levels are snapshots,
/// PDH operation and page-input counters cover their preceding provider interval. The reads are sequential,
/// not an event trace, exact time alignment or evidence that a specific process caused the disk activity.</summary>
public sealed record MemoryReadSlotSummary(IReadOnlyList<MemoryReadSlotRow> Rows);

public enum MemoryReadCoverageState { NotRecorded, Invalid, Partial, MemoryPageCovered, MemoryAndReadContextCovered }

/// <summary>Validated aggregate; null rows mean unavailable/invalid, not observed zero.
/// Coverage denominators are planned polling slots. Active latency has its own known-active denominator.</summary>
public sealed record MemoryReadAssessment(MemoryReadCoverageState State, int? PlannedSlots,
    IReadOnlyList<MemoryReadSlotRow>? Rows)
{
    public int? MemoryPageCoveredSlots => Rows?.Sum(r => r.Slots);
    public int? ReadContextCoveredSlots => Rows?.Sum(r => r.ReadContextSlots);
    public int? KnownActiveReadSlots => Rows?.Sum(r => r.ActiveReadSlots);
    public int? ActiveReadLatencyCoveredSlots => Rows?.Sum(r => r.ActiveReadLatencySlots);
    public bool HasMemoryCoverage => State is MemoryReadCoverageState.MemoryPageCovered or MemoryReadCoverageState.MemoryAndReadContextCovered;
    public bool HasReadCoverage => State == MemoryReadCoverageState.MemoryAndReadContextCovered;
    public bool CanAttributeCause => false;
    public bool CanClaimComparableEffect => false;
}

/// <summary>Source qualification and bounded count validation. This policy surfaces windows worth
/// investigating, not universal hardware limits, calibrated confidence or safe-change eligibility.</summary>
public static class MemoryReadEvidence
{
    public const double PhysicalUsedReviewPercent = 85;
    public const double CommitUsedReviewPercent = 90;
    public const double ReadLatencyReviewMilliseconds = 20;
    public const int MinimumPatternSlots = 3;
    private const int MinimumCoveredSlots = 12;

    private static bool Covered(int count, int planned) => count >= MinimumCoveredSlots &&
        (long)count * 100 >= (long)planned * 80;

    internal static bool Pressure(double ram, double commit) =>
        ram >= PhysicalUsedReviewPercent || commit >= CommitUsedReviewPercent;

    public static MemoryReadAssessment Assess(MonitoringResult observation, DateTimeOffset? checkedThroughUtc = null)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (observation.MemoryReadSlots is null) return new(MemoryReadCoverageState.NotRecorded, null, null);
        var validated = DiagnosticDecisionEngine.ValidatedDetails(observation, null, checkedThroughUtc ?? observation.EndedUtc);
        if (!validated.LedgerValid || !validated.ClockAligned ||
            observation.MemoryReadSlots.Rows is not { Count: 4 } rows)
            return new(MemoryReadCoverageState.Invalid, null, null);

        int attempted = observation.AttemptedSamples, planned = observation.ExpectedSamples;
        var seen = new HashSet<MemoryPagePattern>();
        foreach (var row in rows)
        {
            if (row is null || !Enum.IsDefined(row.Pattern) || !seen.Add(row.Pattern) ||
                new[] { row.ReadActivityUnknownSlots, row.NoReadSlots, row.ActiveReadLatencyUnknownSlots,
                    row.ActiveReadBelowReviewSlots, row.ActiveReadElevatedSlots }.Any(n => n < 0 || n > attempted) ||
                row.Slots > attempted)
                return new(MemoryReadCoverageState.Invalid, null, null);
        }

        // Match the exact independently validated source counter ledgers. Joint slots cannot exceed
        // their intersection bounds or contradict known all-zero/all-positive/min/max observations.
        var metrics = validated.Metrics.ToDictionary(m => m.Metric);
        if (!metrics.TryGetValue(MonitoringMetric.MemoryUsedPercent, out var ram) ||
            !metrics.TryGetValue(MonitoringMetric.CommitUsedPercent, out var commit) ||
            !metrics.TryGetValue(MonitoringMetric.MemoryPagesInputPerSecond, out var pages) ||
            !metrics.TryGetValue(MonitoringMetric.DiskReadOperationsPerSecond, out var ops) ||
            !metrics.TryGetValue(MonitoringMetric.DiskAverageReadLatencyMilliseconds, out var latency))
            return new(MemoryReadCoverageState.Invalid, null, null);

        int joint = rows.Sum(r => r.Slots);
        int pressure = rows.Where(r => r.Pattern is MemoryPagePattern.PressureAndInput or MemoryPagePattern.PressureWithoutInput).Sum(r => r.Slots);
        int input = rows.Where(r => r.Pattern is MemoryPagePattern.PressureAndInput or MemoryPagePattern.InputWithoutPressure).Sum(r => r.Slots);
        int readKnown = joint - rows.Sum(r => r.ReadActivityUnknownSlots);
        int idle = rows.Sum(r => r.NoReadSlots), active = rows.Sum(r => r.ActiveReadSlots);
        int measured = rows.Sum(r => r.ActiveReadLatencySlots), elevated = rows.Sum(r => r.ActiveReadElevatedSlots);
        int MinIntersection(int a, int b) => Math.Max(0, a + b - attempted);
        if (joint > attempted || joint > Math.Min(ram.ValidSamples, Math.Min(commit.ValidSamples, pages.ValidSamples)) ||
            joint < Math.Max(0, ram.ValidSamples + commit.ValidSamples + pages.ValidSamples - 2 * attempted) ||
            (ram.Maximum < PhysicalUsedReviewPercent && commit.Maximum < CommitUsedReviewPercent && pressure != 0) ||
            ((ram.Minimum >= PhysicalUsedReviewPercent || commit.Minimum >= CommitUsedReviewPercent) && pressure != joint) ||
            (pages.Maximum == 0 && input != 0) || (pages.Minimum > 0 && input != joint) ||
            readKnown > Math.Min(joint, ops.ValidSamples) || readKnown < MinIntersection(joint, ops.ValidSamples) ||
            (ops.Maximum == 0 && active != 0) || (ops.Minimum > 0 && idle != 0) ||
            measured > Math.Min(active, latency.ValidSamples) || measured < MinIntersection(active, latency.ValidSamples) ||
            latency.ValidSamples > ops.ValidSamples || (ops.Maximum == 0 && latency.ValidSamples > 0) ||
            (latency.Maximum < ReadLatencyReviewMilliseconds && elevated != 0) ||
            (latency.Minimum >= ReadLatencyReviewMilliseconds && elevated != measured))
            return new(MemoryReadCoverageState.Invalid, null, null);

        // A truncated or clock-discontinuous window can show measured counts but cannot promote
        // a recommendation. Unobserved planned slots remain in the denominator.
        var complete = !observation.Cancelled &&
            observation.Elapsed >= TimeSpan.FromMinutes((int)observation.Duration) &&
            observation.Elapsed <= TimeSpan.FromMinutes((int)observation.Duration).Add(TimeSpan.FromSeconds(5));
        var state = !complete || !Covered(joint, planned) ? MemoryReadCoverageState.Partial
            : Covered(idle + measured, planned) && (active == 0 || (long)measured * 100 >= (long)active * 80)
                ? MemoryReadCoverageState.MemoryAndReadContextCovered
                : MemoryReadCoverageState.MemoryPageCovered;
        return new(state, planned, Array.AsReadOnly(rows.OrderBy(r => r.Pattern).ToArray()));
    }

    public static string PatternLabel(MemoryPagePattern pattern) => pattern switch
    {
        MemoryPagePattern.PressureAndInput => "Высокая занятость RAM/commit и чтение страниц",
        MemoryPagePattern.PressureWithoutInput => "Высокая занятость RAM/commit без зарегистрированного чтения страниц",
        MemoryPagePattern.InputWithoutPressure => "Чтение страниц при RAM/commit ниже порогов проверки",
        MemoryPagePattern.NeitherAboveReviewThreshold => "RAM/commit ниже порогов, чтение страниц не зарегистрировано",
        _ => "Не подтверждено",
    };

    public static string CoverageLabel(MemoryReadCoverageState state) => state switch
    {
        MemoryReadCoverageState.NotRecorded => "Совместные опросы не записаны; отдельные средние значения не показывают совпадение.",
        MemoryReadCoverageState.Invalid => "Сводка совместных опросов не подтверждена.",
        MemoryReadCoverageState.Partial => "Покрытия совместных опросов недостаточно для выбора направления.",
        MemoryReadCoverageState.MemoryPageCovered => "Покрытие RAM/commit и чтения страниц достаточно; контекст активного чтения диска неполный.",
        MemoryReadCoverageState.MemoryAndReadContextCovered => "Покрытие RAM/commit, чтения страниц и контекста чтения диска достаточно для проверки гипотез.",
        _ => "Покрытие неизвестно.",
    };

    public const string BoundsText = "Пороги выбора следующего замера: RAM ≥85%, commit ≥90%, активное чтение с измеренной задержкой ≥20 мс. Это рабочие критерии проверки, не пороги неисправности.";
    public const string LimitsText = "Счётчики читаются последовательно в одном опросе; скоростные счётчики PDH отражают предыдущий интервал. Это не точное совпадение отдельных операций, не непрерывная трасса и не доказательство причины. Pages Input/sec включает чтение файловых страниц, не только файла подкачки. Простой диска не является измеренной нулевой задержкой. Эффект «до/после» не подтверждён.";

    public static IEnumerable<string> DetailLines(MemoryReadAssessment assessment)
    {
        yield return CoverageLabel(assessment.State);
        if (assessment.Rows is not { } rows || assessment.PlannedSlots is not int planned) yield break;
        yield return BoundsText;
        yield return $"RAM/commit и страницы: {assessment.MemoryPageCoveredSlots} из {planned} опросов; контекст чтения диска: {assessment.ReadContextCoveredSlots} из {planned}.";
        yield return $"Задержка измерена в {assessment.ActiveReadLatencyCoveredSlots} из {assessment.KnownActiveReadSlots} совместных опросов с активным чтением (0 опросов не означает 0 мс).";
        foreach (var row in rows)
            yield return $"{PatternLabel(row.Pattern)}: {row.Slots}; неизвестна активность чтения {row.ReadActivityUnknownSlots}; нет чтения {row.NoReadSlots}; " +
                $"активное чтение, задержка не измерена {row.ActiveReadLatencyUnknownSlots}; измеренная задержка ниже порога {row.ActiveReadBelowReviewSlots}; не ниже порога {row.ActiveReadElevatedSlots}.";
        yield return LimitsText;
    }
}

internal sealed class MemoryReadSlotAccumulator
{
    // Five mutually exclusive read conditions for each of four fixed memory/page states.
    private readonly int[,] _counts = new int[4, 5];

    internal void Record(MonitoringSample sample)
    {
        bool Read(MonitoringMetric metric, out double value)
        {
            var reading = sample[metric];
            value = reading.Value.GetValueOrDefault();
            return reading.Availability == MonitoringAvailability.Available && reading.Value.HasValue &&
                MetricAccumulator.IsValidValue(metric, value) && value <= 1e15;
        }

        if (!Read(MonitoringMetric.MemoryUsedPercent, out var ram) ||
            !Read(MonitoringMetric.CommitUsedPercent, out var commit) ||
            !Read(MonitoringMetric.MemoryPagesInputPerSecond, out var pages))
            return;

        var pressure = MemoryReadEvidence.Pressure(ram, commit);
        var pattern = (pressure, pages > 0) switch
        {
            (true, true) => MemoryPagePattern.PressureAndInput,
            (true, false) => MemoryPagePattern.PressureWithoutInput,
            (false, true) => MemoryPagePattern.InputWithoutPressure,
            _ => MemoryPagePattern.NeitherAboveReviewThreshold,
        };
        int readState = !Read(MonitoringMetric.DiskReadOperationsPerSecond, out var ops) ? 0
            : ops == 0 ? 1
            : !Read(MonitoringMetric.DiskAverageReadLatencyMilliseconds, out var latency) ? 2
            : latency < MemoryReadEvidence.ReadLatencyReviewMilliseconds ? 3 : 4;
        _counts[(int)pattern, readState]++;
    }

    internal MemoryReadSlotSummary Snapshot() => new(Array.AsReadOnly(Enum.GetValues<MemoryPagePattern>().Select(p =>
    {
        int i = (int)p;
        return new MemoryReadSlotRow(p, _counts[i, 0], _counts[i, 1], _counts[i, 2], _counts[i, 3], _counts[i, 4]);
    }).ToArray()));
}
