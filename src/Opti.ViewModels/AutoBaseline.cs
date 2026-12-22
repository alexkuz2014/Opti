using Opti.Measure.Stats;

namespace Opti.ViewModels;

internal static class AutoBaseline
{
    internal const string RetryNotice = "Исходный замер непригоден для автоматического применения. Повторите замер или явно выберите «Без теста» в настройке автоцикла.";

    internal static bool IsUsable(MeasurementRun run) => BaselineEvidence.IsUsable(run);

    internal static bool CanUse(IReadOnlyCollection<MeasurementRun> runs) => BaselineEvidence.CanUse(runs);
}
