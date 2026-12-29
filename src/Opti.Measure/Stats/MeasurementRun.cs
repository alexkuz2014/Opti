namespace Opti.Measure.Stats;

/// <summary>Условия замера: при их различии «до» и «после» сравнение помечается как ненадёжное.</summary>
public sealed record RunConditions
{
    public string? ProcessName { get; init; }
    public string? Scenario { get; init; }
    /// <summary>Заданная длительность без прогрева, не фактическая сумма интервалов. В старых записях неизвестна.</summary>
    public double? RequestedDurationSec { get; init; }
    /// <summary>Заданный прогрев в секундах. Ноль означает отсутствие прогрева, null — нет данных.</summary>
    public double? WarmupSec { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public int? RefreshHz { get; init; }
    public string? DisplayDevice { get; init; }
    public bool? OnAcPower { get; init; }
    public string? PowerScheme { get; init; }
}

/// <summary>Однозначные столбцы CSV; не версия PresentMon и не подтверждение полноты значений.</summary>
public sealed record PresentMonDisplayTimingColumns(bool DisplayLatency, bool MsUntilDisplayed);

public sealed class MeasurementRun
{
    public required string Label { get; init; }            // «до #1», «после #2»
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.Now;
    public RunConditions Conditions { get; init; } = new();
    /// <summary>Интервалы между кадрами, мс (MsBetweenPresents), без прогрева.</summary>
    public List<double> FrameTimesMs { get; init; } = new();
    /// <summary>Источник данных: ETW, PresentMon или Opti.Bench.</summary>
    public string? Source { get; set; }
    /// <summary>Доля кадров в режиме Independent Flip (0..1), если известна.</summary>
    public double? IndependentFlipShare { get; set; }
    /// <summary>Режим вывода → число кадров (из PresentMon).</summary>
    public Dictionary<string, int> PresentModes { get; set; } = new();
    /// <summary>Средняя оценка задержки ПК (PC latency), мс — если PresentMon/Reflex её отдают.</summary>
    public double? AvgPcLatencyMs { get; set; }
    /// <summary>Среднее время от начала кадра на ЦП до показа по PresentMon, мс (DisplayLatency).</summary>
    public double? AvgFrameStartToDisplayMs { get; set; }
    /// <summary>Среднее время от вызова Present() до показа по PresentMon, мс (MsUntilDisplayed).</summary>
    public double? AvgPresentCallToDisplayMs { get; set; }
    public PresentMonDisplayTimingColumns? PresentMonDisplayColumns { get; set; }
    /// <summary>Только совместимость со старым JSON. Точка отсчёта неизвестна; новым замером не записывается.</summary>
    public double? AvgDisplayLatencyMs { get; set; }
    /// <summary>Retained positive thermal observation. False does not establish thermal telemetry coverage or absence of throttling.</summary>
    public bool ThermalThrottled { get; set; }
    public List<string> Warnings { get; init; } = new();

    public bool IsReliable => !ThermalThrottled && Warnings.Count == 0 && FrameTimesMs.Count >= 300
        && FrameTimesMs.All(ms => double.IsFinite(ms) && ms > 0);
    public double DurationSec => FrameTimesMs.Sum() / 1000.0;

    /// <summary>Отбрасывает первые warmupSec секунд (компиляция шейдеров, подгрузка).</summary>
    public static List<double> TrimWarmup(IReadOnlyList<double> frameTimesMs, double warmupSec)
    {
        // Обычная сумма 60 интервалов по 1000/60 мс чуть меньше 1000 мс.
        // Из-за этого в прогрев попадал и первый кадр замера, даже если это длинная пауза.
        // Суммируем с компенсацией ошибки. На округление самих интервалов оставляем
        // один шаг double у границы, а кадр, реально пересекающий её, по-прежнему исключаем целиком.
        double cutoff = Math.BitDecrement(warmupSec * 1000);
        double elapsed = 0, correction = 0;
        int i = 0;
        while (i < frameTimesMs.Count && elapsed < cutoff)
        {
            double interval = frameTimesMs[i++] - correction;
            double next = elapsed + interval;
            correction = (next - elapsed) - interval;
            elapsed = next;
        }
        return frameTimesMs.Skip(i).ToList();
    }

    public static List<double> FromTimestamps(IReadOnlyList<double> presentTimestampsMs)
    {
        var list = new List<double>(Math.Max(0, presentTimestampsMs.Count - 1));
        for (int i = 1; i < presentTimestampsMs.Count; i++)
        {
            var dt = presentTimestampsMs[i] - presentTimestampsMs[i - 1];
            if (double.IsFinite(dt) && dt > 0) list.Add(dt);
        }
        return list;
    }
}
