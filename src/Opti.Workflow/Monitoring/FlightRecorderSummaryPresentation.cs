namespace Opti.Workflow.Monitoring;

/// <summary>Compact historical display. No settings/causal/FPS claims; only validated aggregates.</summary>
public static class FlightRecorderSummaryPresentation
{
    public static string? Format(FlightRecorderSummary history, DateTimeOffset openedAt,
        FlightRecorderWindowSummary? recent)
    {
        if (history.Windows.LastOrDefault() is not { } last) return null;
        var age = openedAt - last.EndedUtc;
        bool fresh = ReferenceEquals(last, recent) && history.State == PassiveFlightRecorderState.Observing &&
            age >= TimeSpan.Zero && age <= PassiveFlightRecorder.BrainFreshness;
        var quality = last.Coverage switch
        {
            FlightRecorderCoverage.Complete => "ЦП/ОЗУ/выделенная память — полный охват",
            FlightRecorderCoverage.Partial => "показания частичные",
            _ => "нет пригодных показаний",
        };
        string TimeAge() => age < TimeSpan.Zero ? "время не подтверждено" : age.TotalMinutes < 1
            ? $"{(int)age.TotalSeconds} с назад" : $"{(int)age.TotalMinutes} мин назад";
        var gap = history.UnobservedHandoffTime > TimeSpan.Zero
            ? $"; между окнами без наблюдения {(int)Math.Ceiling(history.UnobservedHandoffTime.TotalSeconds)} с" : "";
        // A maximum is a recorded sample, not the cause of lag or an extrapolation to unsampled slots.
        var choices = new (MonitoringMetric Metric, string Label, string Unit)[]
        {
            (MonitoringMetric.CpuPercent, "ЦП", "%"),
            (MonitoringMetric.MemoryUsedPercent, "ОЗУ", "%"),
            (MonitoringMetric.CommitUsedPercent, "выделенная память", "%"),
            (MonitoringMetric.DiskAverageReadLatencyMilliseconds, "задержка чтения диска", " мс"),
            (MonitoringMetric.DiskAverageWriteLatencyMilliseconds, "задержка записи диска", " мс"),
        };
        var facts = new List<string>(3);
        foreach (var choice in choices)
        {
            var row = last.Metrics.FirstOrDefault(r => r.Metric == choice.Metric && r.ValidSamples > 0);
            if (row?.Maximum is not double maximum || !double.IsFinite(maximum)) continue;
            facts.Add($"{choice.Label} {maximum:0.#}{choice.Unit} ({row.ValidSamples}/{last.PlannedSlots})");
            if (facts.Count == 3) break;
        }
        string measured = facts.Count > 0 ? " Пики последнего окна: " + string.Join(" · ", facts) + "." : "";
        return $"История фона: {history.Windows.Count} окн. · {history.AttemptedSlots}/{history.PlannedSlots} опросов, пропущено {history.SkippedSlots}{gap}. " +
            $"Последнее {last.EndedUtc.ToLocalTime():HH:mm}, {TimeAge()} на момент открытия ({(fresh ? "свежее" : "историческое")}, {quality})." + measured + " Без кадров игры.";
    }
}
