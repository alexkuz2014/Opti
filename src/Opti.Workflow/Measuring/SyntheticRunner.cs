using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using Opti.Core.Json;
using Opti.Measure.Stats;
using Opti.Measure.Capture;

namespace Opti.Workflow.Measuring;

/// <summary>Синтетический тест Opti (D3D11, встроен в программу): одна и та же сцена и длительность — полная воспроизводимость.</summary>
[SupportedOSPlatform("windows")]
/// <summary>Замер, который умеет подбирать нагрузку под ПК и запоминать её на всю сессию.</summary>
public interface ILoadCalibrated
{
    /// <summary>Подбирать нагрузку перед первым прогоном, если она ещё не задана.</summary>
    bool AutoCalibrate { get; set; }
    double? CalibratedGpuLoad { get; set; }
}

public sealed class SyntheticRunner : IMeasureRunner, ILoadCalibrated
{
    private readonly string _exe;
    private readonly string _prefixArgs;
    /// <param name="exe">Программа, которая умеет запускать тест (Opti.exe или opti-cli.exe).</param>
    /// <param name="prefixArgs">Ключ запуска теста.</param>
    public SyntheticRunner(string exe, string prefixArgs = "--bench")
    {
        _exe = exe;
        _prefixArgs = prefixArgs;
    }
    public string Name => "Синтетический тест Opti";

    public int Instances { get; init; } = 8192;
    public double GpuLoad { get; init; } = 24;
    public double CpuLoadMs { get; init; } = 1.0;

    /// <summary>Тест встроен в сам Opti.exe / opti-cli.exe: запускаем текущую программу с ключом --bench.</summary>
    public static string? Locate() => Environment.ProcessPath is { } p && File.Exists(p) ? p : null;

    public bool AutoCalibrate { get; set; }
    public double? CalibratedGpuLoad { get; set; }
    /// <summary>К какой частоте кадров подбирать нагрузку: на 250+ FPS разница в 1–2 % тонет в шуме, около 80 каждый кадр «весит» больше.</summary>
    public const double TargetFps = 80;
    public const double MaxGpuLoad = 4000;

    /// <summary>Нагрузка шейдера растёт линейно, поэтому новую считаем пропорцией; слабым ПК (меньше 110 FPS) оставляем базовую.</summary>
    public static double ScaleLoad(double baseLoad, double measuredFps) =>
        measuredFps <= 110 || double.IsNaN(measuredFps) ? baseLoad : Math.Min(MaxGpuLoad, Math.Round(baseLoad * measuredFps / TargetFps));

    public async Task<MeasurementRun> RunAsync(MeasureRequest req, IProgress<MeasureProgress>? progress = null, CancellationToken ct = default)
    {
        if (AutoCalibrate && CalibratedGpuLoad is null)
        {
            // Короткая проба на базовой нагрузке, затем вторая — на подобранной: если видеокарта всё ещё слишком быстра, добавляем ещё
            double load = GpuLoad;
            for (int i = 0; i < 2; i++)
            {
                var probe = await RunBenchAsync(new MeasureRequest("подбор нагрузки", 4, 2, null, "синтетика"), load, null, ct);
                double fps = probe.FrameTimesMs.Count > 0 ? 1000.0 / probe.FrameTimesMs.Average() : double.NaN;
                var next = ScaleLoad(load, fps);
                if (next <= load) break;
                load = next;
            }
            ct.ThrowIfCancellationRequested();
            CalibratedGpuLoad = load;
        }
        return await RunBenchAsync(req, CalibratedGpuLoad ?? GpuLoad, progress, ct);
    }

    private async Task<MeasurementRun> RunBenchAsync(MeasureRequest req, double gpuLoad, IProgress<MeasureProgress>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var outFile = Path.Combine(Path.GetTempPath(), $"opti-bench-{Guid.NewGuid():N}.json");
        var errorFile = outFile + ".error.txt";
        var args = _prefixArgs + " " + string.Format(CultureInfo.InvariantCulture,
            "--out \"{0}\" --duration {1} --warmup {2} --instances {3} --gpu-load {4} --cpu-load {5} --label \"{6}\"",
            outFile, req.DurationSec, req.WarmupSec, Instances, gpuLoad, CpuLoadMs, req.Label.Replace("\"", "'"));
        var probe = OperatingSystem.IsWindows() ? new ThrottleProbe() : null;
        using var p = Process.Start(new ProcessStartInfo(_exe, args) { UseShellExecute = false })
                      ?? throw new InvalidOperationException("Не удалось запустить Opti.Bench");
        try
        {
            var sw = Stopwatch.StartNew();
            double total = req.DurationSec + req.WarmupSec;
            int tick = 0;
            while (!p.HasExited)
            {
                ct.ThrowIfCancellationRequested();
                if (sw.Elapsed.TotalSeconds > total + 60) throw new TimeoutException("Синтетический тест завис.");
                await Task.Delay(500, ct).ConfigureAwait(false);
                if (p.HasExited) break;
                if (++tick % 10 == 0 && OperatingSystem.IsWindows()) probe?.SampleInBackground();
                progress?.Report(new MeasureProgress(Math.Min(sw.Elapsed.TotalSeconds, total), total, Array.Empty<double>(), "Opti.Bench", sw.Elapsed.TotalSeconds < req.WarmupSec));
            }
            ct.ThrowIfCancellationRequested();
            if (p.ExitCode == 2) throw new OperationCanceledException("Синтетический тест прерван (Esc или закрытие окна).");
            if (p.ExitCode != 0 || !File.Exists(outFile))
            {
                var err = File.Exists(errorFile) ? await File.ReadAllTextAsync(errorFile, ct).ConfigureAwait(false) : $"код {p.ExitCode}";
                throw new InvalidOperationException("Синтетический тест завершился с ошибкой: " + err.Split('\n')[0]);
            }
            var run = OptiJson.Deserialize<MeasurementRun>(await File.ReadAllTextAsync(outFile, ct).ConfigureAwait(false));
            ct.ThrowIfCancellationRequested();
            if (OperatingSystem.IsWindows() && probe is not null)
            {
                run.ThermalThrottled |= probe.Throttled;
                if (probe.Reason is not null) run.Warnings.Add(probe.Reason);
            }
            return run;
        }
        catch (Exception failure)
        {
            // Dispose освобождает дескриптор, но не останавливает запущенный нами тест.
            // После отмены ждём завершения отдельно, не используя уже отменённый токен.
            try
            {
                if (!p.HasExited)
                {
                    p.Kill(entireProcessTree: true);
                    using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await p.WaitForExitAsync(grace.Token).ConfigureAwait(false);
                }
            }
            catch (Exception stopError)
            {
                if (!p.HasExited)
                    throw new InvalidOperationException("Не удалось подтвердить остановку синтетического теста.",
                        new AggregateException(failure, stopError));
            }
            throw;
        }
        finally
        {
            DeleteTemporaryFile(outFile);
            DeleteTemporaryFile(errorFile);
        }
    }

    private static void DeleteTemporaryFile(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { /* не скрываем исходную ошибку теста */ }
        catch (UnauthorizedAccessException) { }
    }
}

public static class MeasureRunnerFactory
{
    /// <summary>Подбирает исполнителя замера по режиму сессии.</summary>
    [SupportedOSPlatform("windows")]
    public static IMeasureRunner Create(Sessions.MeasureMode mode, OptiSettings settings) => mode switch
    {
        Sessions.MeasureMode.Synthetic => new SyntheticRunner(SyntheticRunner.Locate()
            ?? throw new FileNotFoundException("Не удалось определить путь к программе для запуска теста.")),
        Sessions.MeasureMode.PresentMon => CreatePresentMon(settings),
        _ => new EtwGameRunner(),
    };

    [SupportedOSPlatform("windows")]
    private static IMeasureRunner CreatePresentMon(OptiSettings settings)
    {
        LegacyEtwPolicy.RequirePresentMonAllowed();
        return new PresentMonRunner(PresentMonRunner.Locate(settings.PresentMonPath)
            ?? throw new FileNotFoundException("PresentMon не найден. Скачайте PresentMon (https://github.com/GameTechDev/PresentMon/releases), положите рядом с Opti или укажите путь в настройках."));
    }
}
