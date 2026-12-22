using Opti.Analysis.Detectors;
using Opti.Core.Findings;
using Opti.Core.Profile;
using Opti.Core.Stutter;

namespace Opti.Workflow.Game;

public sealed record StutterResult(StutterInfo Info, DpcLatencyInfo? Dpc, IReadOnlyList<Finding> Findings)
{
    [System.Text.Json.Serialization.JsonIgnore] public GameCpuEvidence? GameCpu { get; init; }
}

/// <summary>
/// Проверка фризов: минуту наблюдает за системой (процессор, прерывания драйверов, диск, память, главные потребители) и, если есть права
/// администратора, параллельно пишет DPC/ISR драйверов через ETW. Пользователь в это время играет или работает как обычно.
/// Ничего не меняет: только находки с понятными шагами.
/// </summary>
public static class StutterCheck
{
    // Сбой входит в число попыток для порога 5 %, но не считается успешным замером с нулевой нагрузкой.
    private static readonly StutterSample Unavailable = new(
        CpuPercent: null, DpcPercent: null, InterruptPercent: null,
        DiskBusyPercent: null, DiskQueue: null, PagesPerSec: null, AvailableMb: null,
        TopCpuProcess: null, TopCpuProcessPercent: null, TopDiskProcess: null, TopDiskMBs: null);

    public static async Task<StutterResult> RunAsync(IStutterSampler sampler, Func<TimeSpan, CancellationToken, Task<DpcLatencyInfo?>>? captureDpc,
        int seconds, Func<string, bool> isGame, double totalRamMb, IProgress<int>? elapsed, CancellationToken ct,
        TimeSpan? tick = null, IStallProbe? stallProbe = null, TimeProvider? clock = null, IProcessControl? gameProcesses = null)
    {
        var step = tick ?? TimeSpan.FromSeconds(1);
        clock ??= TimeProvider.System; // те же монотонные часы, что у SpinStallProbe
        Task<DpcLatencyInfo?> dpcTask;
        try { dpcTask = captureDpc?.Invoke(TimeSpan.FromTicks(step.Ticks * seconds), ct) ?? Task.FromResult<DpcLatencyInfo?>(null); }
        catch { dpcTask = Task.FromResult<DpcLatencyInfo?>(null); }   // нет прав или ETW недоступен
        // Микрозамирания ловим отдельным потоком: секундные счётчики их не видят
        var stallTask = stallProbe is null ? Task.FromResult<StallSummary?>(null)
            : Task.Factory.StartNew(() => (StallSummary?)stallProbe.Run(TimeSpan.FromTicks(step.Ticks * seconds), ct), TaskCreationOptions.LongRunning);
        var samples = new List<StutterSample>();
        var monitor = new GameCpuMonitor();
        GameCpuEvidence? evidence = null;
        for (int i = 0; i < seconds && !ct.IsCancellationRequested; i++)
        {
            var started = clock.GetTimestamp();
            StutterSample? sample;
            Opti.Native.GameCpuSnapshot? game = null;
            try
            {
                sample = await Task.Run(() =>
                {
                    var metrics = sampler.Sample();
                    if (gameProcesses is not null && !ct.IsCancellationRequested)
                        game = GameCpuMonitor.Sample(gameProcesses, isGame, includeTargets: true);
                    return metrics;
                }, CancellationToken.None);
            }
            catch { sample = null; }
            var finished = clock.GetTimestamp();
            if (monitor.Observe(game, isGame) is { } overlap &&
                overlap.Evidence.Intervals > (evidence?.Intervals ?? 0)) evidence = overlap.Evidence;
            sample ??= Unavailable;
            samples.Add(stallProbe is null ? sample : sample with { Poll = (started, finished, clock.TimestampFrequency) });
            elapsed?.Report(i + 1);
            var rest = step - clock.GetElapsedTime(started, finished);
            if (rest > TimeSpan.Zero) { try { await Task.Delay(rest, ct); } catch (OperationCanceledException) { break; } }
        }
        DpcLatencyInfo? dpc = null;
        try { dpc = await dpcTask; } catch { /* нет прав или ETW недоступен — остальная проверка остаётся в силе */ }
        StallSummary? stalls = null;
        try { stalls = await stallTask; } catch { /* наблюдение за замираниями не удалось — остальное остаётся */ }
        // Сопоставление имени с паузами потока остаётся отдельной подсказкой, не правом на изменение.
        // Экземпляры подтверждает только независимый счётчик gameProcesses.
        bool CanReview(string name) => !ct.IsCancellationRequested && BackgroundThrottler.AdvisoryNames.Contains(name)
            && !GamePrep.Protected.Contains(name) && !BackgroundThrottler.KnownGames.Contains(name, StringComparer.OrdinalIgnoreCase);
        var info = StutterAnalyzer.Analyze(samples, isGame, totalRamMb, stalls, CanReview);
        var profile = new SystemProfile { Dpc = dpc, Stutter = info };
        var findings = DetectorCatalog.RunAll(profile, new IDetector[] { new DpcLatencyDetector(), new StutterCauseDetector() });
        return new StutterResult(info, dpc, findings) { GameCpu = ct.IsCancellationRequested ? null : evidence };
    }
}
