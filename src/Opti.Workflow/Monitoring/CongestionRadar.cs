namespace Opti.Workflow.Monitoring;

/// <summary>One fixed minute's accepted polls. Means are calculated on the SAME valid CPU/RAM/commit/page-input subset.
/// Optional disk context is counted separately; no PID, process name, raw sample or native trace is retained.</summary>
public sealed record CongestionMinute(int MinuteIndex, int AttemptedSlots, int JointCoveredSlots,
    double? CpuAverage, double? RamAverage, double? CommitAverage, int MemoryPressureSlots, int PageInputSlots,
    int PressureAndPageInputSlots, int CpuAndMemoryPressureSlots, int ReadContextSlots, int ActiveReadSlots,
    int ActiveReadLatencySlots, int ElevatedReadWithPressureAndPagesSlots);

public sealed record CongestionRadarSummary(IReadOnlyList<CongestionMinute> Minutes);
public enum CongestionCoverage { NotRecorded, Invalid, Partial, Covered }
public enum CongestionSignalKind { RisingRam, RisingCommit, RepeatedMemoryPressure, RepeatedCpuMemoryPressure, RepeatedReadMemoryPressure }
public sealed record CongestionSignal(CongestionSignalKind Kind, int FirstMinuteIndex, int LastMinuteIndex,
    int FirstCoveredSlots, int LastCoveredSlots, double? FirstAverage = null, double? LastAverage = null,
    int? FirstPatternSlots = null, int? LastPatternSlots = null);

public sealed class CongestionRadarResult
{
    internal CongestionRadarResult(CongestionCoverage coverage, int? planned, int? jointlyCovered,
        IReadOnlyList<CongestionMinute>? minutes, IReadOnlyList<CongestionSignal> signals)
        => (Coverage, PlannedSlots, JointCoveredSlots, Minutes, Signals) = (coverage, planned, jointlyCovered, minutes, signals);
    public CongestionCoverage Coverage { get; }
    public int? PlannedSlots { get; }
    public int? JointCoveredSlots { get; }
    public IReadOnlyList<CongestionMinute>? Minutes { get; }
    public IReadOnlyList<CongestionSignal> Signals { get; }
    public bool EmergingOnly => Signals.Any(s => s.Kind is CongestionSignalKind.RisingRam or CongestionSignalKind.RisingCommit) &&
        !Signals.Any(s => s.Kind is CongestionSignalKind.RepeatedMemoryPressure or CongestionSignalKind.RepeatedCpuMemoryPressure or CongestionSignalKind.RepeatedReadMemoryPressure);
    public bool HasNativeTargetEvidence => false;
    public bool HasThermalWindowEvidence => false;
    public bool CanPredictFreeze => false;
    public bool CanClaimCause => false;
    public bool CanActAutomatically => false;
    public string Summary => Coverage switch
    {
        CongestionCoverage.NotRecorded => "Тенденция нагрузки не записана; отдельные средние не показывают её изменение.",
        CongestionCoverage.Invalid => "Сводка тенденций не подтверждена.",
        CongestionCoverage.Partial => "Совместных опросов или последних последовательных минут недостаточно. Неизвестное не означает отсутствие перегрузки.",
        _ => Signals.Count == 0 ? "В последних покрытых минутах не подтверждена устойчивая растущая или совместная нагрузка; причину рывков это не исключает."
            : EmergingOnly ? "В последовательных покрытых минутах растёт занятость RAM/commit. Это ранний повод проверить запас, не прогноз фриза."
            : "В последовательных покрытых минутах повторились системные признаки нагрузки; причина фризов не доказана.",
    };
}

/// <summary>Congestion Radar: relative changes across adjacent covered minute summaries from real polling.
/// The fixed thresholds choose next measurements, not calibrated failure probabilities or hardware limits.</summary>
public static class CongestionRadar
{
    public const int SlotsPerMinute = 12;
    private const int MinimumMinuteCoverage = 10; // at least 80% of 12 planned slots
    private const double CpuReviewPercent = 85;
    private const double RisingRamFloor = 75, RisingCommitFloor = 80, MinimumRise = 5, MinimumAdjacentRise = 1;

    public static CongestionRadarResult Evaluate(MonitoringResult observation, DateTimeOffset? checkedThroughUtc = null)
    {
        ArgumentNullException.ThrowIfNull(observation);
        CongestionRadarResult Empty(CongestionCoverage c) => new(c, null, null, null, []);
        if (observation.CongestionRadar is null) return Empty(CongestionCoverage.NotRecorded);
        var details = DiagnosticDecisionEngine.ValidatedDetails(observation, null, checkedThroughUtc ?? observation.EndedUtc);
        if (!details.LedgerValid || !details.ClockAligned || observation.CongestionRadar.Minutes is not { Count: > 0 and <= 60 } minutes ||
            minutes.Count != observation.ExpectedSamples / SlotsPerMinute)
            return Empty(CongestionCoverage.Invalid);
        var metrics = details.Metrics.ToDictionary(m => m.Metric);
        if (!metrics.TryGetValue(MonitoringMetric.CpuPercent, out var cpu) ||
            !metrics.TryGetValue(MonitoringMetric.MemoryUsedPercent, out var ram) ||
            !metrics.TryGetValue(MonitoringMetric.CommitUsedPercent, out var commit) ||
            !metrics.TryGetValue(MonitoringMetric.MemoryPagesInputPerSecond, out var pages) ||
            !metrics.TryGetValue(MonitoringMetric.DiskReadOperationsPerSecond, out var ops) ||
            !metrics.TryGetValue(MonitoringMetric.DiskAverageReadLatencyMilliseconds, out var latency))
            return Empty(CongestionCoverage.Invalid);

        static bool Mean(double? value, int n, MonitoringMetricSummary global) => n == 0 ? value is null
            : value is double d && double.IsFinite(d) && d >= 0 && d <= 100 &&
                global.Minimum is double min && global.Maximum is double max && d >= min - 1e-8 && d <= max + 1e-8;
        for (int i = 0; i < minutes.Count; i++)
        {
            var m = minutes[i];
            if (m is null || m.MinuteIndex != i || m.AttemptedSlots is < 0 or > SlotsPerMinute ||
                m.JointCoveredSlots < 0 || m.JointCoveredSlots > m.AttemptedSlots ||
                !Mean(m.CpuAverage, m.JointCoveredSlots, cpu) || !Mean(m.RamAverage, m.JointCoveredSlots, ram) ||
                !Mean(m.CommitAverage, m.JointCoveredSlots, commit) ||
                new[] { m.MemoryPressureSlots, m.PageInputSlots, m.PressureAndPageInputSlots, m.CpuAndMemoryPressureSlots,
                    m.ReadContextSlots, m.ActiveReadSlots, m.ActiveReadLatencySlots, m.ElevatedReadWithPressureAndPagesSlots }
                    .Any(n => n < 0 || n > m.JointCoveredSlots) ||
                m.PressureAndPageInputSlots > Math.Min(m.MemoryPressureSlots, m.PageInputSlots) ||
                m.PressureAndPageInputSlots < Math.Max(0, m.MemoryPressureSlots + m.PageInputSlots - m.JointCoveredSlots) ||
                m.CpuAndMemoryPressureSlots > m.MemoryPressureSlots ||
                m.ActiveReadLatencySlots > Math.Min(m.ActiveReadSlots, m.ReadContextSlots) ||
                m.ReadContextSlots > m.JointCoveredSlots - m.ActiveReadSlots + m.ActiveReadLatencySlots ||
                m.ElevatedReadWithPressureAndPagesSlots > Math.Min(m.ActiveReadLatencySlots, m.PressureAndPageInputSlots))
                return Empty(CongestionCoverage.Invalid);
        }

        int jointlyCovered = minutes.Sum(m => m.JointCoveredSlots), planned = observation.ExpectedSamples;
        int attempted = observation.AttemptedSamples;
        var validCounts = new[] { cpu.ValidSamples, ram.ValidSamples, commit.ValidSamples, pages.ValidSamples };
        var shared = MemoryReadEvidence.Assess(observation, checkedThroughUtc);
        if (minutes.Sum(m => m.AttemptedSlots) != attempted || jointlyCovered > validCounts.Min() ||
            jointlyCovered < Math.Max(0, validCounts.Sum() - 3 * attempted) ||
            minutes.Sum(m => m.ActiveReadSlots) > ops.ValidSamples ||
            minutes.Sum(m => m.ActiveReadLatencySlots) > latency.ValidSamples ||
            (cpu.Maximum < CpuReviewPercent && minutes.Any(m => m.CpuAndMemoryPressureSlots != 0)) ||
            (ram.Maximum < MemoryReadEvidence.PhysicalUsedReviewPercent && commit.Maximum < MemoryReadEvidence.CommitUsedReviewPercent &&
                minutes.Any(m => m.MemoryPressureSlots != 0)) ||
            (pages.Maximum == 0 && minutes.Any(m => m.PageInputSlots != 0)) ||
            (latency.Maximum < MemoryReadEvidence.ReadLatencyReviewMilliseconds && minutes.Any(m => m.ElevatedReadWithPressureAndPagesSlots != 0)) ||
            shared.Rows is not { } rows ||
            jointlyCovered > shared.MemoryPageCoveredSlots ||
            minutes.Sum(m => m.PressureAndPageInputSlots) > rows.Where(r => r.Pattern == MemoryPagePattern.PressureAndInput).Sum(r => r.Slots) ||
            minutes.Sum(m => m.ElevatedReadWithPressureAndPagesSlots) > rows.Where(r => r.Pattern == MemoryPagePattern.PressureAndInput).Sum(r => r.ActiveReadElevatedSlots))
            return Empty(CongestionCoverage.Invalid);

        var snapshot = Array.AsReadOnly(minutes.ToArray());
        bool Covered(CongestionMinute m) => m.JointCoveredSlots >= MinimumMinuteCoverage;
        bool ReadCovered(CongestionMinute m) => m.ReadContextSlots >= MinimumMinuteCoverage &&
            (m.ActiveReadSlots == 0 || m.ActiveReadLatencySlots * 100 >= m.ActiveReadSlots * 80);
        bool complete = !observation.Cancelled &&
            observation.Elapsed >= TimeSpan.FromMinutes((int)observation.Duration) &&
            observation.Elapsed <= TimeSpan.FromMinutes((int)observation.Duration).Add(TimeSpan.FromSeconds(5));
        if (!complete || jointlyCovered * 100 < planned * 80 || minutes.Count < 3 || !Covered(minutes[^1]) || !Covered(minutes[^2]))
            return new(CongestionCoverage.Partial, planned, jointlyCovered, snapshot, []);

        var signals = new List<CongestionSignal>(5);
        var previous = minutes[^2]; var last = minutes[^1]; var first = minutes[^3];
        void Rising(CongestionSignalKind kind, Func<CongestionMinute, double?> metric, double floor)
        {
            if (!Covered(first) || metric(first) is not double a || metric(previous) is not double b || metric(last) is not double c ||
                c < floor || b - a < MinimumAdjacentRise || c - b < MinimumAdjacentRise || c - a < MinimumRise) return;
            signals.Add(new(kind, first.MinuteIndex, last.MinuteIndex, first.JointCoveredSlots, last.JointCoveredSlots, a, c));
        }
        void Repeated(CongestionSignalKind kind, Func<CongestionMinute, int> count, bool requireRead = false)
        {
            if (requireRead && (!ReadCovered(previous) || !ReadCovered(last)) ||
                count(previous) < MemoryReadEvidence.MinimumPatternSlots || count(last) < MemoryReadEvidence.MinimumPatternSlots) return;
            signals.Add(new(kind, previous.MinuteIndex, last.MinuteIndex,
                previous.JointCoveredSlots, last.JointCoveredSlots, FirstPatternSlots: count(previous), LastPatternSlots: count(last)));
        }
        Rising(CongestionSignalKind.RisingRam, m => m.RamAverage, RisingRamFloor);
        Rising(CongestionSignalKind.RisingCommit, m => m.CommitAverage, RisingCommitFloor);
        Repeated(CongestionSignalKind.RepeatedMemoryPressure, m => m.MemoryPressureSlots);
        Repeated(CongestionSignalKind.RepeatedCpuMemoryPressure, m => m.CpuAndMemoryPressureSlots);
        Repeated(CongestionSignalKind.RepeatedReadMemoryPressure, m => m.ElevatedReadWithPressureAndPagesSlots, true);
        return new(CongestionCoverage.Covered, planned, jointlyCovered, snapshot, Array.AsReadOnly(signals.ToArray()));
    }

    public static IEnumerable<string> DetailLines(CongestionRadarResult result)
    {
        yield return result.Summary;
        if (result.JointCoveredSlots is int covered && result.PlannedSlots is int expected)
            yield return $"CPU, RAM, commit и ввод страниц совместно: {covered} из {expected} запланированных опросов.";
        foreach (var signal in result.Signals)
        {
            string label = signal.Kind switch
            {
                CongestionSignalKind.RisingRam => "Рост занятости RAM",
                CongestionSignalKind.RisingCommit => "Рост занятости commit",
                CongestionSignalKind.RepeatedMemoryPressure => "Повторилась высокая занятость RAM или commit",
                CongestionSignalKind.RepeatedCpuMemoryPressure => "Повторилась совместная высокая нагрузка CPU и RAM/commit",
                _ => "Повторилась высокая занятость RAM/commit, чтение страниц и задержка активного чтения",
            };
            yield return $"{label}: минуты {signal.FirstMinuteIndex + 1}–{signal.LastMinuteIndex + 1}; покрытие первого/последнего окна {signal.FirstCoveredSlots}/12 и {signal.LastCoveredSlots}/12." +
                (signal.FirstAverage is double first && signal.LastAverage is double last ? $" Средние {first:0.#}% → {last:0.#}%."
                    : $" Подходящие опросы {signal.FirstPatternSlots} и {signal.LastPatternSlots}.");
        }
        if (result.Signals.Any(s => s.Kind is CongestionSignalKind.RisingRam or CongestionSignalKind.RisingCommit or CongestionSignalKind.RepeatedMemoryPressure))
            yield return "Проверьте запас памяти и commit в том же сценарии. Сохраняйте активные рабочие приложения; для неиспользуемых вкладок можно добровольно проверить штатную экономию памяти, исключив рабочие сайты. Снимок процессов отдельно, не причина давления.";
        if (result.Signals.Any(s => s.Kind == CongestionSignalKind.RepeatedCpuMemoryPressure))
            yield return "Проверьте нагрузку и статистику активного кодирования, а не приоритеты всех процессов. Если запись/трансляция перегружена, отдельно сравните поддерживаемый аппаратный кодировщик или меньшие разрешение/частоту вывода с допустимым качеством. GPU здесь не измерен.";
        if (result.Signals.Any(s => s.Kind == CongestionSignalKind.RepeatedReadMemoryPressure))
            yield return "Сопоставьте активные операции диска с вводом страниц; проверьте свободное место и доступную запись. Не останавливайте активную запись, удалённое соединение или аудио, не меняйте подкачку автоматически.";
        yield return "Температуры, VRAM, задержка удалённого управления, звук и кадры игры в этих опросах не измеряются. Активные приложения не определяются по системной загрузке. Сравнение эффекта требует отдельного сопоставимого замера в тех же условиях.";
    }
}

internal sealed class CongestionRadarAccumulator(int planned)
{
    private sealed class Block
    {
        public int Attempted, Count, Pressure, Pages, PressurePages, CpuPressure, ReadContext, ActiveRead, Latency, ReadPressurePages;
        public double Cpu, Ram, Commit;
    }
    private readonly Block[] _blocks = Enumerable.Range(0, planned / CongestionRadar.SlotsPerMinute).Select(_ => new Block()).ToArray();

    internal void Record(int slot, MonitoringSample sample)
    {
        var b = _blocks[slot / CongestionRadar.SlotsPerMinute];
        b.Attempted++;
        bool Read(MonitoringMetric metric, out double value)
        {
            var r = sample[metric];
            value = r.Value.GetValueOrDefault();
            return r.Availability == MonitoringAvailability.Available && r.Value.HasValue &&
                MetricAccumulator.IsValidValue(metric, value) && value <= 1e15;
        }
        if (!Read(MonitoringMetric.CpuPercent, out var cpu) || !Read(MonitoringMetric.MemoryUsedPercent, out var ram) ||
            !Read(MonitoringMetric.CommitUsedPercent, out var commit) || !Read(MonitoringMetric.MemoryPagesInputPerSecond, out var pages)) return;
        b.Count++;
        b.Cpu += cpu; b.Ram += ram; b.Commit += commit;
        bool pressure = MemoryReadEvidence.Pressure(ram, commit), input = pages > 0;
        if (pressure) b.Pressure++;
        if (input) b.Pages++;
        if (pressure && input) b.PressurePages++;
        if (pressure && cpu >= 85) b.CpuPressure++;
        if (!Read(MonitoringMetric.DiskReadOperationsPerSecond, out var ops)) return;
        if (ops == 0) { b.ReadContext++; return; } // known idle, no latency datum
        b.ActiveRead++;
        if (!Read(MonitoringMetric.DiskAverageReadLatencyMilliseconds, out var latency)) return;
        b.Latency++; b.ReadContext++;
        if (pressure && input && latency >= MemoryReadEvidence.ReadLatencyReviewMilliseconds) b.ReadPressurePages++;
    }

    internal CongestionRadarSummary Snapshot() => new(Array.AsReadOnly(_blocks.Select((b, i) =>
        new CongestionMinute(i, b.Attempted, b.Count, b.Count > 0 ? b.Cpu / b.Count : null,
            b.Count > 0 ? b.Ram / b.Count : null, b.Count > 0 ? b.Commit / b.Count : null,
            b.Pressure, b.Pages, b.PressurePages, b.CpuPressure, b.ReadContext, b.ActiveRead, b.Latency, b.ReadPressurePages)).ToArray()));
}
