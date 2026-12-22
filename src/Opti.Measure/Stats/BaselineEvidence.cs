namespace Opti.Measure.Stats;

/// <summary>Минимальное подтверждение исходной серии до автоматической записи или повтора замера.</summary>
public static class BaselineEvidence
{
    public static bool IsUsable(MeasurementRun? run)
    {
        if (run is not { FrameTimesMs: not null, Warnings: not null, Conditions: not null } || !run.IsReliable) return false;
        var duration = run.DurationSec;
        if (!double.IsFinite(duration) || duration <= 0) return false;
        // Даже 300 кадров могут быть лишь началом прогона. Сверяем время без прогрева
        // с тем же допуском ±10 %, что в Comparer.CheckConditions. Старым записям план не приписываем.
        if (run.Conditions.RequestedDurationSec is not { } planned) return true;
        return double.IsFinite(planned) && planned > 0 && Math.Abs(duration - planned) <= planned * 0.10;
    }

    public static bool CanUse(IReadOnlyCollection<MeasurementRun>? runs) => runs is { Count: > 0 } && runs.All(IsUsable);

    /// <summary>Помечает полученную часть серии, если пользователь отказался повторить неудачный прогон.</summary>
    public static string? MarkIncomplete(IReadOnlyCollection<MeasurementRun> completed, int requested)
    {
        if (completed.Count == 0 || completed.Count >= requested) return null;
        var warning = $"Серия не завершена. Записано прогонов: {completed.Count} из {requested}";
        // Признак относится ко всей серии. Если пометить лишь последний прогон, сравнение
        // отбросит его и посчитает справочные значения только по началу серии.
        foreach (var run in completed)
            if (!run.Warnings.Contains(warning)) run.Warnings.Add(warning);
        return warning;
    }
}
