using System.Runtime.Versioning;
using Opti.Measure.Stats;
using Opti.Native;

namespace Opti.Workflow.Measuring;

public sealed record MeasureRequest(string Label, int DurationSec, int WarmupSec, string? ProcessName = null, string Scenario = "игра");

/// <summary>Ход замера: для живого графика фреймтайма.</summary>
public sealed record MeasureProgress(double ElapsedSec, double TotalSec, IReadOnlyList<double> RecentFrameTimesMs, string? Process, bool Warmup);

public interface IMeasureRunner
{
    string Name { get; }
    Task<MeasurementRun> RunAsync(MeasureRequest request, IProgress<MeasureProgress>? progress = null, CancellationToken ct = default);
}

[SupportedOSPlatform("windows")]
public static class MeasureConditions
{
    public static RunConditions Capture(string? process, string scenario)
    {
        var primary = DisplayNative.GetDisplays().FirstOrDefault(d => d.IsPrimary);
        var mode = primary is null ? null : DisplayNative.GetCurrentMode(primary.DeviceName);
        string? scheme = null;
        try
        {
            var r = ProcessRunner.Instance.RunConsoleUtf8("powercfg /getactivescheme");
            var m = System.Text.RegularExpressions.Regex.Match(r.StdOut, "[0-9a-fA-F-]{36}");
            if (m.Success) scheme = m.Value.ToLowerInvariant();
        }
        catch { /* необязательно */ }
        return new RunConditions
        {
            ProcessName = process, Scenario = scenario,
            Width = mode?.Width, Height = mode?.Height, RefreshHz = mode?.Hz, DisplayDevice = primary?.DeviceName,
            OnAcPower = PowerNative.GetStatus().OnAc, PowerScheme = scheme,
        };
    }
}

/// <summary>Тепловой флаг GPU и отдельное предупреждение о низком показателе производительности ЦП.</summary>
[SupportedOSPlatform("windows")]
public sealed class ThrottleProbe
{
    // 0 = unavailable/unknown, 1 = a negative fixture observation, 2 = positive retained observation.
    private int _gpuThermalEvidence;
    private volatile bool _cpuLowObserved;
    private bool _previousCpuLow;
    private int _busy;

    /// <summary>Неблокирующий вызов: проверка идёт в фоне, чтобы не мешать замеру и интерфейсу.</summary>
    public void SampleInBackground()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        _ = Task.Run(() => { try { Sample(); } finally { Volatile.Write(ref _busy, 0); } });
    }

    /// <summary>True only for a retained positive observation; false alone does not establish absence.</summary>
    public bool Throttled => Volatile.Read(ref _gpuThermalEvidence) == 2;
    public bool? GpuThermalObserved => Volatile.Read(ref _gpuThermalEvidence) switch
    {
        1 => false, 2 => true, _ => null,
    };
    public string? Reason => Throttled ? "тепловой троттлинг GPU (nvidia-smi)"
        : _cpuLowObserved ? "Windows: в двух замерах подряд производительность ЦП ниже 60 % номинала, полезная работа ЦП выше 70 % номинальной мощности (% Processor Utility, не доля занятого времени). Причина не установлена"
        : null;

    public void Sample() => SampleCpuOnly(CpuReadings);

    // Production has no verified GPU helper or adapter association. The CPU reader remains independent.
    internal void SampleCpuOnly(Func<IEnumerable<(object? Performance, object? Utility)>> cpu) =>
        Sample(() => null, cpu);

    private static IEnumerable<(object? Performance, object? Utility)> CpuReadings()
    {
        using var s = new System.Management.ManagementObjectSearcher(
            "SELECT PercentProcessorPerformance, PercentProcessorUtility FROM Win32_PerfFormattedData_Counters_ProcessorInformation WHERE Name='_Total'");
        using var rows = s.Get();
        foreach (var o in rows)
            using (o) yield return (o["PercentProcessorPerformance"], o["PercentProcessorUtility"]);
    }

    internal void Sample(Func<bool?> gpu, Func<IEnumerable<(object? Performance, object? Utility)>> cpu)
    {
        try
        {
            if (gpu() is { } observed)
            {
                if (observed) Volatile.Write(ref _gpuThermalEvidence, 2);
                else Interlocked.CompareExchange(ref _gpuThermalEvidence, 1, 0);
            }
        }
        catch { /* GPU evidence unavailable */ }

        static double? Counter(object? raw) => raw is null or DBNull or bool ? null : Convert.ToDouble(raw);

        // Один опрос должен вернуть одну строку _Total. Пропуск или неоднозначность
        // прерывают серию; даже две низкие оценки ЦП не доказывают перегрев.
        bool low = false;
        try
        {
            var (perf, util) = cpu().SingleOrDefault();
            low = Counter(perf) is > 0 and < 60 && Counter(util) is > 70 and < double.PositiveInfinity;
        }
        catch { /* нет подтверждённой пары показаний */ }
        if (low && _previousCpuLow) _cpuLowObserved = true;
        _previousCpuLow = low;
    }
}
