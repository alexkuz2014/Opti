using Opti.Analysis;
using Opti.Analysis.Collectors;

namespace Opti.Workflow;

/// <summary>Общий выбор сборщиков обычного анализа для GUI и CLI, без отдельных проб DEV.</summary>
public static class OrdinaryAnalysis
{
    public static IReadOnlyList<ICollector> CreateCollectors(OptiSettings settings) =>
        CreateCollectors(settings, SystemAnalyzer.DefaultCollectors);

    /// <summary>Explicit local monitoring follow-up, not the broader manual analysis. Wi-Fi neighbor discovery,
    /// internet reachability, configured OBS/launcher folders and redirected startup-folder enumeration are omitted.</summary>
    public static IReadOnlyList<ICollector> CreateMonitoringCollectors()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return BuildMonitoringCollectors(new WindowsConnectivityCollector());
    }

    // Construction only; enables a portable route test with an injected local reader.
    internal static IReadOnlyList<ICollector> BuildMonitoringCollectors(WindowsConnectivityCollector connectivity) =>
        [new DeviceCollector(), new OsCollector(), new CpuCollector(), new GpuDisplayCollector(),
            new MemoryCollector(), new DiskCollector(), new PowerCollector(), new ThermalCollector(),
            new TimersAndSecurityCollector(), new GraphicsSettingsCollector(), BackgroundCollector.CreateMonitoringOnly(),
            connectivity, new ExtrasCollector(), new DriversCollector(), new ResizableBarCollector(), new DiskActivityCollector()];

    internal static IReadOnlyList<ICollector> CreateCollectors(OptiSettings settings,
        Func<string?, string?, IReadOnlyList<ICollector>> buildPlan) =>
        buildPlan(settings.ObsConfigDir, settings.NetworkCheckInAnalysis ? settings.NetworkTarget : null);
}
