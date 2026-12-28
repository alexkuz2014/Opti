using System.Diagnostics;
using System.Runtime.Versioning;
using Opti.Measure.Capture;
using Opti.Measure.Stats;

namespace Opti.Workflow.Measuring;

/// <summary>Замер реальной игры: ETW-события Present (как MsBetweenPresents в PresentMon).</summary>
[SupportedOSPlatform("windows")]
public sealed class EtwGameRunner : IMeasureRunner
{
    public string Name => "Реальная игра (ETW)";

    public async Task<MeasurementRun> RunAsync(MeasureRequest req, IProgress<MeasureProgress>? progress = null, CancellationToken ct = default)
    {
        LegacyEtwPolicy.RequirePresentAllowed();
        ct.ThrowIfCancellationRequested();
        var total = GameCaptureEvidence.TotalSeconds(req);
        var target = GameCaptureEvidence.RequestedExe(req);
        using var cap = new EtwPresentCapture();
        cap.Start();
        var probe = new ThrottleProbe();
        var clock = Stopwatch.StartNew();
        try
        {
            int tick = 0;
            while (clock.Elapsed.TotalSeconds < total)
            {
                await Task.Delay(500, ct);
                var elapsed = clock.Elapsed.TotalSeconds;
                if (++tick % 10 == 0) probe.SampleInBackground();
                if (progress is not null)
                {
                    var guess = cap.GuessGameProcess(target);
                    var recent = guess is null ? new List<double>() : MeasurementRun.FromTimestamps(cap.GetTimestamps(guess.Pid).TakeLast(600).ToList());
                    progress.Report(new MeasureProgress(elapsed, total, recent, guess?.Name, elapsed < req.WarmupSec));
                }
            }
        }
        finally { cap.Stop(); }

        ct.ThrowIfCancellationRequested();
        var proc = cap.GuessGameProcess(target, out bool multipleStreams)
                   ?? throw new InvalidOperationException("Не найдено ни одного процесса, выводящего кадры. Игра запущена и находится на экране?");
        var run = GameCaptureEvidence.FromEtw(req, proc, cap.GetTimestamps(proc.Pid), MeasureConditions.Capture,
            multipleStreams, traceDrained: cap.DrainedAfterStop);
        ct.ThrowIfCancellationRequested();
        run.ThermalThrottled = probe.Throttled;
        if (probe.Reason is not null) run.Warnings.Add(probe.Reason);
        return run;
    }
}
