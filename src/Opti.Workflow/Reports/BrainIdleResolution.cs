using Opti.Workflow.Monitoring;

namespace Opti.Workflow.Reports;

/// <summary>Facts from accepted synchronized system polls. Input-idle is not user presence, a process attribution, or malware evidence.</summary>
public static class BrainIdleResolution
{
    public static IReadOnlyList<PracticalResolutionCard> Project(IdleHardwareTrendAssessment assessment)
    {
        if (assessment is not { Coverage: IdleHardwareTrendCoverage.Covered, Summary: { } trend }) return [];
        var cards = new List<PracticalResolutionCard>(3);
        if (assessment.HasSustainedIdleCommitPressure)
        {
            var available = Weighted(trend, MonitoringMetric.MemoryAvailableMiB);
            string headroom = available is { } a ? $" Среднее доступное ОЗУ в учтённом простое: {a.Value:0} МиБ ({a.Count}/{trend.IdleSlots})." : " Доступное ОЗУ: данных нет.";
            cards.Add(new("Давление памяти в простое", $"Commit ≥90% в {trend.LongestIdleCommitPressureRun} соседних опросах.{headroom}",
                "В «Диспетчере задач» проверьте приложения с большим commit и частной памятью.",
                "Commit — обязательства по памяти, не объём занятой ОЗУ. Сравните с чтением страниц.", "Файл подкачки и приложения не менялись."));
        }
        if (assessment.HasSustainedIdleDiskPressure)
            cards.Add(new("Задержка накопителей в простое", $"В {trend.LongestIdleDiskPressureRun} соседних опросах: очередь ≥1, задержка активного чтения или записи ≥20 мс.",
                "Проверьте активные загрузки, запись OBS и обслуживание дисков в «Мониторе ресурсов».",
                "Это общесистемные счётчики; конкретный SSD и процесс ещё не установлены.", "Не отключайте нужные приложения по одному замеру."));
        if (assessment.HasSustainedIdleHighCpu)
            cards.Add(new("Фоновая загрузка процессора", $"ЦП ≥40% в {trend.LongestIdleHighCpuRun} соседних опросах при отсутствии недавнего локального ввода Windows.",
                "В «Диспетчере задач» отсортируйте процессы по ЦП. Проверьте обновления, запись и удалённую работу.",
                "Это сигнал проверить фоновую активность, не доказательство вируса.", "Ни один процесс не остановлен."));
        return cards.AsReadOnly();
    }

    public static string? CompactSummary(IdleHardwareTrendAssessment assessment) => Project(assessment).FirstOrDefault() is { } card
        ? card.Observed : null;

    public static string CoverageText(IdleHardwareTrendAssessment assessment) => assessment.Summary is { } s
        ? $"Ввод Windows: простой {s.IdleSlots}, активность {s.ActiveSlots}, неизвестно {s.UnknownSlots} опросов. Опросы не означают непрерывную нагрузку."
        : "Сопоставление нагрузки с локальным вводом Windows: данных нет.";

    private static (double Value, int Count)? Weighted(IdleHardwareTrendSummary trend, MonitoringMetric metric)
    {
        double sum=0; int count=0;
        foreach (var m in trend.Minutes)
            if (m.Idle.Counters.FirstOrDefault(c=>c.Metric==metric) is { CoveredSlots:>0, Average:double value } row)
            { sum+=value*row.CoveredSlots; count+=row.CoveredSlots; }
        return count>0&&double.IsFinite(sum)?(sum/count,count):null;
    }
}
