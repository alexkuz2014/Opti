using System.Globalization;
using Opti.Workflow.Monitoring;

namespace Opti.Workflow.Reports;

/// <summary>Detached bounded comparison of the last two accepted windows of one Brain run.
/// No prior result object, raw samples, identifiers, cause, continuous coverage or action authority.</summary>
internal sealed class BrainPersistentPressure
{
    private sealed record Pair(DiagnosticDecisionStep Step, MonitoringMetric Metric,
        double EarlierMean, double LastMean, int EarlierCoverage, int LastCoverage);
    private readonly Pair[] _pairs;
    private BrainPersistentPressure(Pair[] pairs) => _pairs = pairs;

    internal static BrainPersistentPressure? Capture(BrainObservationResult observation, MonitoringResult final, DateTimeOffset now)
    {
        if (!ReferenceEquals(observation.LastWindow, final) || !observation.ExtensionApproved ||
            observation.CompletedWindows < 2 || observation.PriorWindows is not { Count: >= 1 and <= 3 } prior ||
            observation.Reason is not (BrainObservationReason.QualifiedSystemEvidence or BrainObservationReason.RepeatedTrendObserved or
                BrainObservationReason.TrendNotRepeated or BrainObservationReason.BudgetReached or BrainObservationReason.OwnResourceBudgetReached)) return null;
        var previous = prior[^1];
        if (previous is null || previous.Cancelled || final.Cancelled || previous.Duration != MonitoringDuration.Minutes5 ||
            final.Duration != MonitoringDuration.Minutes5 || previous.EndedUtc > final.StartedUtc ||
            final.StartedUtc - previous.EndedUtc > TimeSpan.FromSeconds(5)) return null;
        // Reuse the qualified DEC threshold/coverage policy; only two adjacent windows from the exact
        // accepted Brain result are supplied, not the independent history list or an imported report.
        var decision = DiagnosticDecisionEngine.Evaluate(new(final, null, null, now,
            DiagnosticDecisionScope.SystemMonitorAll, IndependentPriorWindows: [previous]));
        var pairs = new List<Pair>(6);
        foreach (var step in decision.NextSteps)
        {
            var rows = step.Evidence.Where(e => e.Source == DiagnosticEvidenceSource.PassiveMonitoring &&
                e.Strength == DiagnosticEvidenceStrength.RepeatedIndependentWindows && e.CoverageKind == DiagnosticCoverageKind.MonitoringSlots &&
                e.Reason is DiagnosticDecisionReason.HighMeanCpu or DiagnosticDecisionReason.HighMeanMemoryUsed or
                    DiagnosticDecisionReason.NearCommitLimit or DiagnosticDecisionReason.ActiveDiskLatency or DiagnosticDecisionReason.ActiveDiskQueue);
            foreach (var group in rows.GroupBy(e => e.Metric))
            {
                if (group.Key is not { } metric || group.Count() != 2) continue;
                var earlier = group.FirstOrDefault(e => e.FromUtc == previous.StartedUtc && e.ToUtc == previous.EndedUtc);
                var last = group.FirstOrDefault(e => e.FromUtc == final.StartedUtc && e.ToUtc == final.EndedUtc);
                if (earlier is not { WindowAverage: double a, Covered: >=48 and <=60, Expected: 60 } ||
                    last is not { WindowAverage: double b, Covered: >=48 and <=60, Expected: 60 } ||
                    !double.IsFinite(a) || !double.IsFinite(b)) continue;
                pairs.Add(new(step.Step, metric, a, b, earlier.Covered.Value, last.Covered.Value));
            }
        }
        return pairs.Count == 0 ? null : new(pairs.OrderBy(p => p.Metric).ToArray());
    }

    internal PracticalResolutionCard Enrich(DiagnosticDecisionStep step, PracticalResolutionCard card)
    {
        var selected = _pairs.Where(p => p.Step == step).Take(2).ToArray();
        if (selected.Length == 0) return card;
        static string Num(double n) => n.ToString("0.##", CultureInfo.GetCultureInfo("ru-RU"));
        static (string Name, string Unit) Label(MonitoringMetric metric) => metric switch
        {
            MonitoringMetric.CpuPercent => ("CPU", "%"),
            MonitoringMetric.MemoryUsedPercent => ("RAM", "%"),
            MonitoringMetric.CommitUsedPercent => ("Commit", "%"),
            MonitoringMetric.DiskQueueLength => ("Очередь диска", "операций"),
            MonitoringMetric.DiskAverageReadLatencyMilliseconds => ("Чтение", "мс"),
            MonitoringMetric.DiskAverageWriteLatencyMilliseconds => ("Запись", "мс"),
            _ => ("", ""),
        };
        string Reading(Pair p)
        {
            var (name, unit) = Label(p.Metric);
            return $"{name}: {Num(p.EarlierMean)} → {Num(p.LastMean)} {unit}, охват {p.EarlierCoverage}/60 и {p.LastCoverage}/60";
        }
        return card with
        {
            Observed = card.Observed + " Повышенное среднее повторилось в двух соседних пятиминутных окнах одного наблюдения: " +
                string.Join("; ", selected.Select(Reading)) + ". Это отдельные окна, не непрерывная нагрузка или доказанная деградация при одинаковой работе.",
            BriefObserved = $"{Label(selected[0].Metric).Name}: повышено в обоих окнах",
        };
    }
}
