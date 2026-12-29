using System.Diagnostics;
using System.Runtime.Versioning;
using Opti.Measure.Capture;
using Opti.Measure.Stats;

namespace Opti.Workflow.Measuring;

/// <summary>
/// Замер через PresentMon (MIT, Intel/GameTechDev) как вспомогательную программу:
/// дополнительно даёт режим вывода (Independent Flip / Composed) и оценку задержки.
/// Ищется по пути из настроек или рядом с Opti (PresentMon*.exe, tools\PresentMon*.exe).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PresentMonRunner : IMeasureRunner
{
    private readonly string _exe;
    private readonly Func<string, string, RunConditions> _capture;
    public PresentMonRunner(string exe) : this(exe, MeasureConditions.Capture) { }
    internal PresentMonRunner(string exe, Func<string, string, RunConditions> capture) => (_exe, _capture) = (exe, capture);
    public string Name => "PresentMon";

    public static string? Locate(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        var baseDir = AppContext.BaseDirectory;
        foreach (var dir in new[] { baseDir, Path.Combine(baseDir, "tools") })
        {
            if (!Directory.Exists(dir)) continue;
            var found = Directory.EnumerateFiles(dir, "PresentMon*.exe").OrderByDescending(f => f).FirstOrDefault();
            if (found is not null) return found;
        }
        return null;
    }

    public async Task<MeasurementRun> RunAsync(MeasureRequest req, IProgress<MeasureProgress>? progress = null, CancellationToken ct = default)
    {
        LegacyEtwPolicy.RequirePresentMonAllowed();
        ct.ThrowIfCancellationRequested();
        int total = GameCaptureEvidence.TotalSeconds(req);
        var target = GameCaptureEvidence.RequestedExe(req);
        var csv = Path.Combine(Path.GetTempPath(), $"opti-pm-{Guid.NewGuid():N}.csv");
        var probe = new ThrottleProbe();
        try
        {
            // Повтор с синтаксисом 1.x допустим только до начала записи. Частичный файл не доказывает успех.
            int exit = await RunPm(false);
            if (exit != 0 && !File.Exists(csv)) exit = await RunPm(true);
            ct.ThrowIfCancellationRequested();
            if (exit != 0) throw new InvalidOperationException($"PresentMon завершился с ошибкой (код {exit}). Повторите замер.");
            if (!File.Exists(csv)) throw new InvalidOperationException("PresentMon не создал файл замера. Запущена ли игра и есть ли права администратора?");

            List<PresentMonProcessData> data;
            using (var reader = new StreamReader(csv)) data = PresentMonCsv.Parse(reader);
            ct.ThrowIfCancellationRequested();
            var run = GameCaptureEvidence.FromPresentMon(req, data, _capture);
            ct.ThrowIfCancellationRequested();
            run.ThermalThrottled = probe.Throttled;
            if (probe.Reason is not null) run.Warnings.Add(probe.Reason);
            return run;
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidOperationException("Не удалось прочитать замер PresentMon: " + ex.Message, ex);
        }
        finally
        {
            try { File.Delete(csv); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        async Task<int> RunPm(bool legacy)
        {
            ct.ThrowIfCancellationRequested();
            var psi = new ProcessStartInfo(_exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            var prefix = legacy ? "-" : "--";
            var args = psi.ArgumentList;
            if (target is not null) { args.Add(prefix + "process_name"); args.Add(target); }
            args.Add(prefix + "output_file"); args.Add(csv);
            args.Add(prefix + "timed"); args.Add(total.ToString(System.Globalization.CultureInfo.InvariantCulture));
            args.Add(prefix + "terminate_after_timed");
            args.Add(legacy ? "-no_top" : "--no_console_stats");
            args.Add(prefix + "stop_existing_session");
            args.Add(prefix + "session_name"); args.Add("Opti_PM");

            using var p = Process.Start(psi) ?? throw new InvalidOperationException("Не удалось запустить PresentMon.");
            try
            {
                var output = p.StandardOutput.BaseStream.CopyToAsync(Stream.Null, ct);
                var error = p.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
                var sw = Stopwatch.StartNew();
                int tick = 0;
                while (!p.HasExited)
                {
                    if (sw.Elapsed.TotalSeconds > total + 30.0) throw new TimeoutException("PresentMon не завершил замер вовремя.");
                    await Task.Delay(500, ct).ConfigureAwait(false);
                    if (p.HasExited) break;
                    if (++tick % 10 == 0) probe.SampleInBackground();
                    progress?.Report(new MeasureProgress(Math.Min(sw.Elapsed.TotalSeconds, total), total, Array.Empty<double>(), req.ProcessName, sw.Elapsed.TotalSeconds < req.WarmupSec));
                }
                await Task.WhenAll(output, error).WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return p.ExitCode;
            }
            catch (Exception failure)
            {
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
                        throw new InvalidOperationException("Не удалось подтвердить остановку PresentMon.", new AggregateException(failure, stopError));
                }
                throw;
            }
        }
    }
}
