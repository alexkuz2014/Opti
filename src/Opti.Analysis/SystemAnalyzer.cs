using System.Diagnostics;
using Opti.Analysis.Collectors;
using Opti.Analysis.Detectors;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Analysis;

public sealed class AnalysisResult
{
    public required SystemProfile Profile { get; init; }
    public required List<Finding> Findings { get; init; }
    public List<CollectorTiming> Timings { get; init; } = new();
}

/// <summary>Анализ системы: сбор профиля всеми коллекторами + запуск детекторов.</summary>
public static class SystemAnalyzer
{
    public static IReadOnlyList<ICollector> DefaultCollectors(string? obsConfigDir = null, string? networkTarget = "1.1.1.1")
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Сбор профиля работает только в Windows. Для тестов используйте сохранённые профили (--profile).");
        var list = new List<ICollector>
        {
            new DeviceCollector(), new OsCollector(), new CpuCollector(), new GpuDisplayCollector(), new MemoryCollector(),
            new DiskCollector(), new PowerCollector(), new ThermalCollector(), new TimersAndSecurityCollector(),
            new GraphicsSettingsCollector(), new BackgroundCollector(), new ObsCollector(obsConfigDir), new NetworkCollector(), new GamesCollector(), new ExtrasCollector(), new DriversCollector(), new ResizableBarCollector(), new DiskActivityCollector(),
        };
        // Быстрый пинг до роутера и интернета; networkTarget = null — проверка сети выключена в настройках
        if (networkTarget is not null) { list.Add(new NetworkQualityCollector(networkTarget)); list.Add(new ServiceReachabilityCollector()); }
        return list;
    }

    public static AnalysisResult Collect(IEnumerable<ICollector>? collectors = null, Action<string>? progress = null) =>
        Collect(collectors, progress, CancellationToken.None);

    public static AnalysisResult Collect(IEnumerable<ICollector>? collectors, Action<string>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var profile = new SystemProfile { CollectedAt = DateTimeOffset.Now, Label = Environment.MachineName };
        var timings = new List<CollectorTiming>();
        foreach (var c in collectors ?? DefaultCollectors())
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke(c.Name);
            var sw = Stopwatch.StartNew();
            string? error = null;
            try { c.Collect(profile, ct); }
            catch (Exception ex)
            {
                // Отмена пользователя не является ошибкой диагностики.
                ct.ThrowIfCancellationRequested();
                error = ex.Message;
                profile.CollectorErrors.Add($"{c.Name}: {ex.GetType().Name}: {ex.Message}");
            }
            timings.Add(new CollectorTiming(c.Name, sw.Elapsed, error));
        }
        ct.ThrowIfCancellationRequested();
        var findings = DetectorCatalog.RunAll(profile);
        ct.ThrowIfCancellationRequested();
        return new AnalysisResult { Profile = profile, Findings = findings, Timings = timings };
    }

    public static AnalysisResult FromProfile(SystemProfile profile) =>
        new() { Profile = profile, Findings = DetectorCatalog.RunAll(profile) };
}
