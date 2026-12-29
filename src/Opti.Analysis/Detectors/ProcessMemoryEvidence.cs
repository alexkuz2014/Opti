using Opti.Core.Profile;

namespace Opti.Analysis.Detectors;

/// <summary>One read-only presentation of measured subsets, without arbitrary process names or causal conclusions.</summary>
public static class ProcessMemoryEvidence
{
    public const string ChromeReviewHint = "Chrome: Shift+Esc → Диспетчер задач, сортировка по памяти; проверьте вкладки и расширения вручную.";
    public static bool HasMeasuredChrome(ProcessMemorySnapshot? snapshot) => snapshot is { IsValid: true } &&
        snapshot.Browsers.Any(g => g.Kind == BrowserMemoryKind.Chrome && g.StableProcesses > 0);

    public static IEnumerable<string> Describe(ProcessMemorySnapshot? snapshot)
    {
        if (snapshot is null) yield break; // legacy profiles have no new process evidence
        if (!snapshot.IsValid || !snapshot.EnumerationSucceeded || snapshot.ClockUncertain)
        {
            yield return "Память процессов: нет надёжного снимка.";
            yield break;
        }
        yield return $"Память процессов (последовательный снимок): измерено {snapshot.StableProcesses} из {snapshot.EnumeratedProcesses} перечисленных, " +
            $"не удалось {snapshot.FailedProcesses}, не проверено {snapshot.EnumeratedProcesses - snapshot.AttemptedProcesses}." +
            (!snapshot.EnumerationComplete || snapshot.BudgetReached ? " Перечень или опрос ограничен." : "");
        yield return $"Охват счётчиков: частная ОЗУ {snapshot.PrivateResidentCovered}, private commit {snapshot.PrivateCommitCovered}, рабочие наборы {snapshot.WorkingSetCovered} процессов.";

        foreach (var group in snapshot.Browsers)
        {
            string label = BrowserMemoryLabels.ImageName(group.Kind)!;
            int n = group.EnumeratedProcesses;
            yield return $"{label} (группа по имени, издатель не проверен): {group.StableProcesses} из {n} измерено. " +
                $"Частная ОЗУ: {Metric(group.PrivateResident, n)}; private commit: {Metric(group.PrivateCommit, n)}; " +
                $"сумма рабочих наборов: {Metric(group.SharedInclusiveWorkingSet, n)}.";
        }
        if (snapshot.LargestPrivateResidentBytes.Count > 0)
            yield return "Крупнейшие анонимные записи по частной ОЗУ: " +
                string.Join("; ", snapshot.LargestPrivateResidentBytes.Select(Gib)) + ".";
        if (snapshot.LargestPrivateCommitBytes.Count > 0)
            yield return "Крупнейшие анонимные записи по private commit: " +
                string.Join("; ", snapshot.LargestPrivateCommitBytes.Select(Gib)) + ".";
        yield return "Частная ОЗУ — резидентные частные страницы. Private commit — выделенная память, не физическая ОЗУ. " +
            "Сумма рабочих наборов может повторно учитывать общие страницы; это не объём освобождаемой ОЗУ.";
        yield return "Измерены только доступные процессы последовательно. Ранги двух анонимных списков независимы. " +
            "Роли процессов, вкладки и расширения не определялись; один снимок не доказывает причину фризов.";
    }

    private static string Metric(ProcessMemoryMetric metric, int enumerated) =>
        (metric.SumBytes is long bytes ? Gib(bytes) : "нет данных") + $" ({metric.CoveredProcesses}/{enumerated} процессов)";

    private static string Gib(long bytes)
    {
        double g = bytes / (1024d * 1024 * 1024);
        return (g is > 0 and < 0.1 ? "< " + 0.1.ToString("0.#") : g.ToString("0.#")) + " ГиБ";
    }

    internal static string LegacyLabel(string? name, int ordinal)
    {
        // Old snapshots may contain arbitrary user-provided process names. Never repeat those names or paths.
        foreach (var kind in Enum.GetValues<BrowserMemoryKind>())
            if (BrowserMemoryLabels.ImageName(kind) is { } known &&
                (string.Equals(name, known, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(name, known[..^4], StringComparison.OrdinalIgnoreCase)))
                return known;
        return $"Анонимная запись {ordinal}";
    }
}
