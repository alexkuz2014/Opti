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
            $"Последнее {last.EndedUtc.ToLocalTime():HH:mm}, {TimeAge()} на момент открытия ({(fresh ? "свежее" : "историческое")}, {quality})." + measured +
            SummarizeHistoricalPressure(history, last) + SummarizeHistoricalInterruptTime(history) + " Без кадров игры.";
    }

    private static string SummarizeHistoricalInterruptTime(FlightRecorderSummary history)
    {
        // Latest qualified historical cue; never turn an earlier observation into
        // a current one when a later window is calm, partial or lacks exact reads.
        var window = history.Windows.LastOrDefault(w => w.InterruptTimeSignals.Count > 0);
        if (window is null) return "";
        var signal = window.InterruptTimeSignals.OrderByDescending(s => s.ElevatedSamples).ThenBy(s => s.Metric).First();
        return $"\nПовторная нагрузка {InterruptTimeEvidence.Label(signal.Metric)} (история всего ПК, {window.EndedUtc.ToLocalTime():HH:mm}): " +
            $"≥10% CPU в {signal.ElevatedSamples}/{signal.CoveredSamples} подтверждённых опросах, " +
            $"охват {signal.CoveredSamples}/{signal.PlannedSamples}. Отметьте время сбоя звука/ввода; это не длительность прерывания или виновный драйвер.";
    }

    private static string SummarizeHistoricalPressure(FlightRecorderSummary history, FlightRecorderWindowSummary last)
    {
        // Choose the latest qualified *historical* window; a later calm, partial or missing
        // observation must neither hide a prior recorded event nor make it current again.
        var eventWindow = history.Windows.LastOrDefault(w => w.Congestion is { Coverage: CongestionCoverage.Covered, Signals.Count: > 0 });
        string latestCoverage = last.Congestion?.Coverage switch
        {
            CongestionCoverage.Covered when last.Congestion.Signals.Count == 0 => " В последних покрытых минутах новые признаки по этим порогам не подтверждены.",
            CongestionCoverage.Partial => " В последнем окне недостаточно совместных опросов.",
            CongestionCoverage.Invalid => " Сводка совместных опросов последнего окна не подтверждена.",
            CongestionCoverage.NotRecorded or null => " Совместные опросы последнего окна не записаны.",
            _ => "",
        };
        if (eventWindow?.Congestion is not { } congestion) return latestCoverage;
        // Prefer the most specific supported joint observation when several were recorded
        // together. The labels describe the system polls, never a game or a culprit.
        var signal = congestion.Signals.MaxBy(s => (s.LastMinuteIndex, s.Kind))!;
        string label = signal.Kind switch
        {
            CongestionSignalKind.RepeatedReadMemoryPressure => "высокая занятость ОЗУ или выделенной памяти, чтение страниц и задержка активного чтения с диска",
            CongestionSignalKind.RepeatedCpuMemoryPressure => "высокая нагрузка ЦП и высокая занятость ОЗУ или выделенной памяти",
            CongestionSignalKind.RepeatedMemoryPressure => "повторилась высокая занятость ОЗУ или выделенной памяти",
            CongestionSignalKind.RisingCommit => "рост занятости выделенной памяти",
            _ => "рост занятости ОЗУ",
        };
        string observed = signal.FirstPatternSlots is int firstSlots && signal.LastPatternSlots is int lastSlots
            ? $"; подходящие опросы {firstSlots} и {lastSlots}"
            : signal.FirstAverage is double first && signal.LastAverage is double lastAverage
                ? $"; средние {first:0.#}% → {lastAverage:0.#}%" : "";
        return $"\nПоследний признак нагрузки в фоне (история всего ПК): {eventWindow.StartedUtc.ToLocalTime():HH:mm}–{eventWindow.EndedUtc.ToLocalTime():HH:mm}, " +
            $"мин. {signal.FirstMinuteIndex + 1}–{signal.LastMinuteIndex + 1}: {label}; совместное покрытие {signal.FirstCoveredSlots}/12 и {signal.LastCoveredSlots}/12" +
            observed + ". Причина рывков не доказана." + latestCoverage;
    }
}
