using System.Globalization;
using Opti.Workflow.Monitoring;

namespace Opti.Workflow.Reports;

/// <summary>Validate the fixed historical foreground eligibility aggregate against the exact final
/// passive window. No process identity, consent, action capability or frame evidence is retained.</summary>
public static class BrainGameEligibilityEvidence
{
    public static bool HasMeasuredCounts(BrainGameEligibilityReceipt receipt) => receipt.State is
        BrainGameEligibilityState.Unavailable or BrainGameEligibilityState.NoCandidate or BrainGameEligibilityState.CandidateObserved;

    internal static BrainGameEligibilityReceipt? Assess(BrainGameEligibilityReceipt? r, MonitoringResult final, bool qualifiedWindow)
    {
        if (r is null || !Enum.IsDefined(r.State) || r.PlannedSlots != BrainGameEligibilityObserver.PlannedSlots) return null;
        bool noCandidateFields = r.CandidateRole is null && r.ConsecutivePressureIntervals is null &&
            r.MinimumTotalCpuPercent is null && r.MinimumBackgroundShareOfTotalCpuPercent is null;
        var counts = new[] { r.ObservedPassiveSlots, r.CpuCoveredPassiveSlots, r.AttemptedNativeReads,
            r.ValidNativeSnapshots, r.UnavailableNativeReads, r.DiscardedNativeReads, r.OverlapSkippedSlots };
        if (!HasMeasuredCounts(r)) return noCandidateFields && counts.All(n => n == 0) ? r : null;
        if (!qualifiedWindow || final.Cancelled || final.ExpectedSamples != r.PlannedSlots ||
            final.AttemptedSamples != r.ObservedPassiveSlots || counts.Any(n => n < 0 || n > r.PlannedSlots) ||
            r.CpuCoveredPassiveSlots > r.ObservedPassiveSlots ||
            r.AttemptedNativeReads + r.OverlapSkippedSlots > r.CpuCoveredPassiveSlots ||
            r.ValidNativeSnapshots + r.UnavailableNativeReads + r.DiscardedNativeReads != r.AttemptedNativeReads)
            return null;
        if (final.Metrics is null || final.Metrics.Count > Enum.GetValues<MonitoringMetric>().Length) return null;
        var cpu = final.Metrics.Where(row => row is not null && row.Metric == MonitoringMetric.CpuPercent).Take(2).ToArray();
        if (cpu.Length != 1 || r.CpuCoveredPassiveSlots > cpu[0].ValidSamples) return null;
        if (r.State != BrainGameEligibilityState.CandidateObserved)
            return noCandidateFields && (r.State == BrainGameEligibilityState.Unavailable) == (r.ValidNativeSnapshots == 0) ? r : null;
        return r.CandidateRole is { } role && Enum.IsDefined(role) && r.ConsecutivePressureIntervals is int intervals &&
            intervals is >= 3 and <= 59 && r.ValidNativeSnapshots >= intervals + 1 &&
            r.MinimumTotalCpuPercent is double total && double.IsFinite(total) && total is >= 95 and <= 100 &&
            r.MinimumBackgroundShareOfTotalCpuPercent is double background && double.IsFinite(background) && background is >= 10 and <= 100 ? r : null;
    }

    public static IEnumerable<string> DetailLines(BrainGameEligibilityReceipt receipt)
    {
        if (!HasMeasuredCounts(receipt))
        {
            yield return receipt.State == BrainGameEligibilityState.Cancelled
                ? "Дополнительная проверка игрового контекста отменена; её показатели не подтверждены."
                : "Дополнительная проверка игрового контекста не подтверждена; показатели не сохранены.";
            yield break;
        }
        yield return $"Игровой контекст в последнем окне: {receipt.ValidNativeSnapshots} валидных дополнительных снимков из {receipt.AttemptedNativeReads} попыток; недоступных — {receipt.UnavailableNativeReads}, отброшенных — {receipt.DiscardedNativeReads}, пропущено из-за занятого источника — {receipt.OverlapSkippedSlots}. Это отдельные чтения ЦП около принятых системных опросов.";
        if (receipt.State == BrainGameEligibilityState.CandidateObserved && receipt.CandidateRole is { } role &&
            receipt.ConsecutivePressureIntervals is int intervals && receipt.MinimumTotalCpuPercent is double total &&
            receipt.MinimumBackgroundShareOfTotalCpuPercent is double share)
        {
            string app = role == BrainGameEligibilityRole.Paint ? "Paint" : "Фотографии Windows";
            yield return $"При распознанной игре на переднем плане: {intervals} последовательных интервалов, общий ЦП не менее {total.ToString("0.#", CultureInfo.CurrentCulture)}%, один допустимый фоновый экземпляр {app} — не менее {share.ToString("0.#", CultureInfo.CurrentCulture)}% всего ЦП. Это наблюдение, не доказанный выигрыш или разрешение изменить приложение.";
        }
        else if (receipt.State == BrainGameEligibilityState.Unavailable)
            yield return "Валидные снимки игрового контекста не получены. Это не означает, что фризов или перегрузки нет.";
        else yield return "В доступных снимках не подтверждён один допустимый фоновый кандидат.";
        yield return "Рабочие приложения не изменялись. Кадры, FPS и качество параллельной работы этим источником не подтверждены.";
    }
}
