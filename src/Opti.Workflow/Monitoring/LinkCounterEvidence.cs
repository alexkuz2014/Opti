namespace Opti.Workflow.Monitoring;

public enum LinkCounterCoverage { NotRecorded, Invalid, Partial, Complete }
public sealed record LinkCounterAssessment(LinkCounterCoverage Coverage, int? PlannedSamples,
    int? AttemptedSamples, LinkCounterSlotSummary? Counts, bool ExactTimingLedgerConsistent = false);

public static class LinkCounterEvidence
{
    public static LinkCounterAssessment Assess(MonitoringResult observation, DateTimeOffset? checkedThroughUtc = null)
    {
        ArgumentNullException.ThrowIfNull(observation);
        static LinkCounterAssessment Missing(LinkCounterCoverage coverage) => new(coverage, null, null, null);
        if (observation.LinkCounters is not { } counts) return Missing(LinkCounterCoverage.NotRecorded);
        var through = checkedThroughUtc ?? observation.EndedUtc;
        if (through.Year is < 2000 or > 2100) return Missing(LinkCounterCoverage.Invalid);
        var validated = DiagnosticDecisionEngine.ValidatedDetails(observation with { Metrics = [] }, null, through);
        if (!validated.LedgerValid || !validated.ClockAligned) return Missing(LinkCounterCoverage.Invalid);
        int planned = observation.ExpectedSamples, attempted = observation.AttemptedSamples;
        if (new[] { counts.CapturedSamples, counts.UnknownSamples, counts.UnavailableSamples, counts.FailedSamples,
            counts.ComparablePairs, counts.ErrorIncreasePairs, counts.DiscardIncreasePairs }.Any(n => n < 0 || n > attempted) ||
            (long)counts.CapturedSamples + counts.UnknownSamples + counts.UnavailableSamples + counts.FailedSamples != attempted ||
            counts.ComparablePairs > Math.Max(0, counts.CapturedSamples - 1) ||
            counts.ErrorIncreasePairs > counts.ComparablePairs || counts.DiscardIncreasePairs > counts.ComparablePairs)
            return Missing(LinkCounterCoverage.Invalid);
        var maxima = new[] { counts.LargestInErrors, counts.LargestOutErrors, counts.LargestInDiscards, counts.LargestOutDiscards };
        if (counts.ComparablePairs == 0 ? maxima.Any(x => x.HasValue) : maxima.Any(x => !x.HasValue || x < 0))
            return Missing(LinkCounterCoverage.Invalid);
        if ((counts.ErrorIncreasePairs > 0) != (counts.LargestInErrors > 0 || counts.LargestOutErrors > 0) ||
            (counts.DiscardIncreasePairs > 0) != (counts.LargestInDiscards > 0 || counts.LargestOutDiscards > 0))
            return Missing(LinkCounterCoverage.Invalid);
        // A structural aggregate can exist in an old/imported/cloned result. Only the exact
        // original in-memory timing sidecar permits a second slot-state consistency check.
        bool timingConsistent = false;
        if (MonitoringTimingLedger.ForExactResult(observation) is { } ledger)
        {
            int completed = ledger.Slots.Count(slot => slot.State == MonitoringSlotState.Completed);
            int adjacentCompleted = ledger.Slots.Zip(ledger.Slots.Skip(1)).Count(pair =>
                pair.First.Slot + 1 == pair.Second.Slot && pair.First.State == MonitoringSlotState.Completed &&
                pair.Second.State == MonitoringSlotState.Completed);
            if (ledger.Slots.Count != planned || counts.CapturedSamples > completed || counts.ComparablePairs > adjacentCompleted)
                return Missing(LinkCounterCoverage.Invalid);
            timingConsistent = true;
        }
        var requested = TimeSpan.FromMinutes((int)observation.Duration);
        bool complete = !observation.Cancelled && counts.CapturedSamples == planned && counts.ComparablePairs == planned - 1 &&
            observation.Elapsed >= requested && observation.Elapsed <= requested.Add(TimeSpan.FromSeconds(5));
        return new(complete ? LinkCounterCoverage.Complete : LinkCounterCoverage.Partial, planned, attempted, counts, timingConsistent);
    }

    public static IEnumerable<string> DetailLines(LinkCounterAssessment result)
    {
        if (result.Counts is not { } c)
        {
            yield return result.Coverage == LinkCounterCoverage.NotRecorded
                ? "Счётчики ошибок и отбрасываний интерфейсов не записаны."
                : "Сводка счётчиков интерфейсов не подтверждена.";
            yield break;
        }
        yield return $"Снимки счётчиков локальных интерфейсов: {c.CapturedSamples} из {result.PlannedSamples}; " +
            $"неизвестно {c.UnknownSamples}, недоступно {c.UnavailableSamples}, ошибки чтения {c.FailedSamples}.";
        yield return result.ExactTimingLedgerConsistent
            ? "Сводка согласуется с состояниями опросов в точной локальной ведомости времени; это не независимая проверка самих счётчиков."
            : "Проверена только структура сводки; точная локальная ведомость времени недоступна, происхождение измерений не подтверждено.";
        if (c.ComparablePairs == 0)
            yield return "Нет сопоставимых соседних опросов; значения ошибок и отбрасываний неизвестны, а не равны нулю.";
        else
        {
            yield return $"Сопоставимых соседних пар: {c.ComparablePairs} из {result.PlannedSamples - 1}. " +
                $"Рост ошибок в {c.ErrorIncreasePairs} парах; рост счётчиков отбрасываний в {c.DiscardIncreasePairs} парах.";
            yield return $"Наибольший прирост отдельного интерфейса за пару — ошибки вход/выход: {c.LargestInErrors}/{c.LargestOutErrors}, " +
                $"отбрасывания вход/выход: {c.LargestInDiscards}/{c.LargestOutDiscards}. Максимумы могут относиться к разным интерфейсам.";
            if (c.ErrorIncreasePairs > 0 || c.DiscardIncreasePairs > 0)
                yield return "Если во время игры есть задержки, сравните эти счётчики при том же подключении и после проверки кабеля или Wi-Fi. " +
                    "Не меняйте маршрут или параметры адаптера по этому наблюдению.";
        }
        yield return "Это локальные счётчики, не потери пакетов до игрового сервера, RTT, пропускная способность, загрузка линии, причина фризов или замер FPS.";
    }
}
