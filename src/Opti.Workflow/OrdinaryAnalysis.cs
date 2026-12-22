using Opti.Analysis;
using Opti.Analysis.Collectors;

namespace Opti.Workflow;

/// <summary>Общий выбор сборщиков обычного анализа для GUI и CLI, без отдельных проб DEV.</summary>
public static class OrdinaryAnalysis
{
    public static IReadOnlyList<ICollector> CreateCollectors(OptiSettings settings) =>
        CreateCollectors(settings, SystemAnalyzer.DefaultCollectors);

    internal static IReadOnlyList<ICollector> CreateCollectors(OptiSettings settings,
        Func<string?, string?, IReadOnlyList<ICollector>> buildPlan) =>
        buildPlan(settings.ObsConfigDir, settings.NetworkCheckInAnalysis ? settings.NetworkTarget : null);
}
