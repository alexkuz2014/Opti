using System.Diagnostics;
using System.Runtime.InteropServices;
using Opti.Measure.Stats;

namespace Opti.Measure.Capture;

public sealed record TimerAccuracyResult(int Samples, double MeanMs, double P99Ms, double MaxMs, double? CurrentResolutionMs);

/// <summary>Фактическое время ожидания потока при Sleep(1), не задержка игры или ввода.</summary>
public static class TimerAccuracyTest
{
    [DllImport("ntdll.dll")] private static extern int NtQueryTimerResolution(out uint min, out uint max, out uint current);

    public static TimerAccuracyResult Run(int samples = 1000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(samples);
        var list = new double[samples];
        var sw = new Stopwatch();
        for (int i = 0; i < samples; i++)
        {
            sw.Restart();
            Thread.Sleep(1);
            list[i] = sw.Elapsed.TotalMilliseconds;
        }
        double? res = null;
        if (OperatingSystem.IsWindows())
        {
            try { if (NtQueryTimerResolution(out _, out _, out var cur) == 0) res = cur / 10000.0; } catch { /* нет ntdll */ }
        }
        return Summarize(list, res);
    }

    // p99 по тем же правилам линейной интерполяции, что и у интервалов между кадрами.
    internal static TimerAccuracyResult Summarize(ReadOnlySpan<double> elapsedMs, double? resolutionMs)
    {
        var sorted = elapsedMs.ToArray();
        if (sorted.Length == 0 || sorted.Any(ms => !double.IsFinite(ms) || ms <= 0))
            throw new InvalidOperationException("Не удалось измерить время ожидания для всех вызовов Sleep(1).");

        Array.Sort(sorted);
        double mean = sorted.Average();
        if (!double.IsFinite(mean))
            throw new InvalidOperationException("Не удалось вычислить среднее время ожидания Sleep(1).");
        return new TimerAccuracyResult(sorted.Length, mean, Metrics.PercentileSorted(sorted, 99), sorted[^1],
            resolutionMs is > 0 and < double.PositiveInfinity ? resolutionMs : null);
    }
}
