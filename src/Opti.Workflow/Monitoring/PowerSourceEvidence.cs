namespace Opti.Workflow.Monitoring;

// A source, not a power plan, voltage, charge estimate, CPU frequency or thermal observation.
internal enum PowerSourceReading { Unknown, Ac, Battery, AcOfflineBatteryUnconfirmed }

/// <summary>Fixed-size aggregate of the same accepted system polling slots. No battery percent,
/// estimated lifetime, identifiers, per-slot timestamps or raw samples are retained.</summary>
public sealed record PowerSourceSlotSummary(int AcSamples, int BatterySamples, int UnknownSamples,
    int OfflineBatteryUnconfirmedSamples, int AdjacentKnownPairs, int AcToBatteryObservations, int BatteryToAcObservations);

public enum PowerSourceCoverage { NotRecorded, Invalid, Partial, Complete }
public enum PowerSourceComparisonContext { Unconfirmed, SameObservedSource, DifferentOrMixedObservedSources }

/// <summary>Validated sampling coverage, never a duration estimate or proof of continuous power.</summary>
public sealed record PowerSourceAssessment(PowerSourceCoverage Coverage, int? PlannedSlots, int? AttemptedSlots,
    int? SkippedSlots, int? UnscheduledSlots, bool? Cancelled, PowerSourceSlotSummary? Counts)
{
    public int? KnownSamples => Counts is { } c ? c.AcSamples + c.BatterySamples : null;
    // Zero changes is an observation only when at least one adjacent known pair exists.
    public int? ObservedChanges => Counts is { AdjacentKnownPairs: > 0 } c
        ? c.AcToBatteryObservations + c.BatteryToAcObservations : null;
}

/// <summary>Compares only the final and at most three retained prior windows, not the entire session.
/// Same source at the sampled points does not establish comparable performance or continuity.</summary>
public sealed record PowerSourceWindowComparison(int RetainedPriorWindows, PowerSourceComparisonContext Context);

internal sealed class PowerSourceAccumulator
{
    private int _ac, _battery, _unknown, _offlineUnconfirmed, _pairs, _acToBattery, _batteryToAc;
    private int _previousSlot = -2;
    private PowerSourceReading _previous;

    private static bool Known(PowerSourceReading source) => source is PowerSourceReading.Ac or PowerSourceReading.Battery;

    internal void Record(int slot, PowerSourceReading reading)
    {
        switch (reading)
        {
            case PowerSourceReading.Ac: _ac++; break;
            case PowerSourceReading.Battery: _battery++; break;
            case PowerSourceReading.AcOfflineBatteryUnconfirmed: _offlineUnconfirmed++; _unknown++; break;
            default: _unknown++; break;
        }
        // Missing/busy/timed-out/cancelled/unknown read or a skipped scheduled slot breaks adjacency.
        // Report only a differing adjacent pair, not when/how often the cord was actually disconnected.
        if (slot == _previousSlot + 1 && Known(_previous) && Known(reading))
        {
            _pairs++;
            if (_previous == PowerSourceReading.Ac && reading == PowerSourceReading.Battery) _acToBattery++;
            else if (_previous == PowerSourceReading.Battery && reading == PowerSourceReading.Ac) _batteryToAc++;
        }
        _previousSlot = slot;
        _previous = reading;
    }

    internal PowerSourceSlotSummary Snapshot() => new(_ac, _battery, _unknown, _offlineUnconfirmed,
        _pairs, _acToBattery, _batteryToAc);
}

public static class PowerSourceEvidence
{
    public static PowerSourceAssessment Assess(MonitoringResult observation, DateTimeOffset? checkedThroughUtc = null)
    {
        ArgumentNullException.ThrowIfNull(observation);
        static PowerSourceAssessment Missing(PowerSourceCoverage state) => new(state, null, null, null, null, null, null);
        if (observation.PowerSourceSlots is not { } counts) return Missing(PowerSourceCoverage.NotRecorded);
        // This receipt uses the same slot/clock ledger, not the numeric metric rows. Do not enumerate
        // or trust unrelated report collections (including a future imported collection).
        var through = checkedThroughUtc ?? observation.EndedUtc;
        if (through.Year is < 2000 or > 2100) return Missing(PowerSourceCoverage.Invalid);
        var validated = DiagnosticDecisionEngine.ValidatedDetails(observation with { Metrics = [] }, null, through);
        if (!validated.LedgerValid || !validated.ClockAligned) return Missing(PowerSourceCoverage.Invalid);
        int attempted = observation.AttemptedSamples, planned = observation.ExpectedSamples, skipped = observation.SkippedSamples;
        if (new[] { counts.AcSamples, counts.BatterySamples, counts.UnknownSamples, counts.OfflineBatteryUnconfirmedSamples,
                    counts.AdjacentKnownPairs, counts.AcToBatteryObservations, counts.BatteryToAcObservations }
                .Any(n => n < 0 || n > attempted) ||
            counts.AcSamples + counts.BatterySamples + counts.UnknownSamples != attempted ||
            counts.OfflineBatteryUnconfirmedSamples > counts.UnknownSamples)
            return Missing(PowerSourceCoverage.Invalid);
        int known = counts.AcSamples + counts.BatterySamples;
        int changes = counts.AcToBatteryObservations + counts.BatteryToAcObservations;
        int runs = known - counts.AdjacentKnownPairs;
        // The known slots occupy one or more adjacent runs. A gap (unknown or skipped) can split a run;
        // directions alternate within each uninterrupted run. Validate the combinatorial count bounds.
        if (counts.AdjacentKnownPairs > Math.Max(0, known - 1) ||
            counts.AdjacentKnownPairs < Math.Max(0, known - 1 - counts.UnknownSamples - skipped) ||
            changes > counts.AdjacentKnownPairs || counts.AcToBatteryObservations > Math.Min(counts.AcSamples, counts.BatterySamples) ||
            counts.BatteryToAcObservations > Math.Min(counts.AcSamples, counts.BatterySamples) ||
            Math.Abs(counts.AcToBatteryObservations - counts.BatteryToAcObservations) > runs ||
            (runs == 1 && counts.AcSamples > 0 && counts.BatterySamples > 0 && changes == 0))
            return Missing(PowerSourceCoverage.Invalid);
        // Full *sampling* coverage, not an assertion that the source remained uninterrupted.
        var requested = TimeSpan.FromMinutes((int)observation.Duration);
        bool complete = !observation.Cancelled && known == planned && observation.Elapsed >= requested &&
            observation.Elapsed <= requested.Add(TimeSpan.FromSeconds(5));
        return new(complete ? PowerSourceCoverage.Complete : PowerSourceCoverage.Partial,
            planned, attempted, skipped, planned - attempted - skipped, observation.Cancelled, counts);
    }

    public static PowerSourceWindowComparison? CompareRetained(IReadOnlyList<MonitoringResult> prior,
        MonitoringResult final, DateTimeOffset checkedThroughUtc)
    {
        ArgumentNullException.ThrowIfNull(prior);
        ArgumentNullException.ThrowIfNull(final);
        if (prior.Count is < 1 or > 3 || final.Duration != MonitoringDuration.Minutes5) return null;
        var last = Assess(final, checkedThroughUtc);
        bool ac = last.Counts?.AcSamples > 0, battery = last.Counts?.BatterySamples > 0;
        bool allComplete = last.Coverage == PowerSourceCoverage.Complete;
        var nextStart = final.StartedUtc;
        for (int i = prior.Count - 1; i >= 0; i--)
        {
            var window = prior[i];
            if (window is null || window.Duration != MonitoringDuration.Minutes5 || window.EndedUtc > nextStart) return null;
            var assessed = Assess(window, checkedThroughUtc);
            nextStart = window.StartedUtc;
            ac |= assessed.Counts?.AcSamples > 0;
            battery |= assessed.Counts?.BatterySamples > 0;
            allComplete &= assessed.Coverage == PowerSourceCoverage.Complete;
        }
        return new(prior.Count, ac && battery ? PowerSourceComparisonContext.DifferentOrMixedObservedSources :
            allComplete && (ac || battery) ? PowerSourceComparisonContext.SameObservedSource : PowerSourceComparisonContext.Unconfirmed);
    }

    public static string ComparisonText(PowerSourceWindowComparison comparison)
    {
        var prefix = $"Источник питания: последнее окно и {comparison.RetainedPriorWindows} сохранённых предыдущих окон. ";
        return prefix + (comparison.Context switch
        {
            PowerSourceComparisonContext.DifferentOrMixedObservedSources => "В выборках наблюдались и сеть, и батарея; одинаковые условия сравнения не подтверждены.",
            PowerSourceComparisonContext.SameObservedSource => "Во всех запланированных точках наблюдался один источник; это не подтверждает непрерывность питания или сопоставимость производительности.",
            _ => "Одинаковый источник питания в сравниваемых окнах не подтверждён.",
        });
    }

    public static IEnumerable<string> DetailLines(PowerSourceAssessment result, bool allowNextCheck = false)
    {
        if (result.Counts is not { } c)
        {
            yield return result.Coverage == PowerSourceCoverage.NotRecorded
                ? "Источник питания во время опроса не записан; снимок после проверки не заменяет эти данные."
                : "Данные источника питания не подтверждены.";
            yield break;
        }
        yield return $"Источник подтверждён в {result.KnownSamples} из {result.PlannedSlots} запланированных опросов: сеть — {c.AcSamples}, батарея — {c.BatterySamples}. " +
            (result.Coverage == PowerSourceCoverage.Complete ? "Все точки опроса покрыты." : "Покрытие неполное.");
        yield return $"Источник неизвестен в {c.UnknownSamples} выполненных опросах; пропущено {result.SkippedSlots}, не начато после остановки {result.UnscheduledSlots}." +
            (result.Cancelled == true ? " Наблюдение остановлено." : "");
        if (c.OfflineBatteryUnconfirmedSamples > 0)
            yield return $"Из неизвестных: {c.OfflineBatteryUnconfirmedSamples} опросов с отключённым сетевым питанием, но без подтверждённой батареи.";
        if (result.ObservedChanges is int observed)
            yield return $"Смен источника между соседними пригодными опросами: {observed} из {c.AdjacentKnownPairs} пар (сеть → батарея: {c.AcToBatteryObservations}, батарея → сеть: {c.BatteryToAcObservations}).";
        else yield return "Нет пригодных соседних пар для оценки смены источника.";
        yield return "Это отдельные точки внутри тех же опросов, не длительность работы от источника, не точное время переключения и не причина рывков.";
        if (!allowNextCheck || result.Cancelled == true) yield break;
        if (c.AcSamples > 0 && c.BatterySamples > 0)
            yield return "Для сравнения повторите тот же сценарий при одном известном источнике питания, без изменения плана питания.";
        else if (result.Coverage == PowerSourceCoverage.Complete && c.BatterySamples > 0)
            yield return "Если обычно играете от сети, отдельно повторите тот же сценарий с подключённым штатным адаптером; это новая проверка, не обещание прироста FPS.";
    }
}
