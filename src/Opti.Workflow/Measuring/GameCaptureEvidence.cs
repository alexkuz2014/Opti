using System.Runtime.CompilerServices;
using Opti.Measure.Capture;
using Opti.Measure.Stats;

[assembly: InternalsVisibleTo("Opti.Tests")]

namespace Opti.Workflow.Measuring;

/// <summary>Общая проверка записей реальной игры. Наличие 300 кадров ещё не означает, что записан весь прогон.</summary>
internal static class GameCaptureEvidence
{
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
        { "dwm", "explorer", "obs64", "discord", "steamwebhelper", "msedgewebview2", "chrome", "msedge", "firefox", "Opti", "Opti.Dev" };

    internal static int TotalSeconds(MeasureRequest request)
    {
        if (request.DurationSec <= 0 || request.WarmupSec < 0 || request.DurationSec > int.MaxValue - request.WarmupSec)
            throw new ArgumentException("Укажите положительную длительность замера и неотрицательное время прогрева.");
        return request.DurationSec + request.WarmupSec;
    }

    // Сеанс хранит имя без .exe; нельзя отбрасывать часть имени после произвольной точки.
    private static string Name(string path)
    {
        var file = Path.GetFileName(path.Trim().Replace('\\', '/'));
        return file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file;
    }

    internal static string? RequestedExe(MeasureRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ProcessName)) return null;
        var name = Name(request.ProcessName);
        if (name.Length == 0 || name.Contains('?') || name.Contains('*') || name.Contains('"'))
            throw new ArgumentException("Укажите имя исполняемого файла игры.");
        return name + ".exe";
    }

    internal static MeasurementRun FromEtw(MeasureRequest request, PresentProcessStats process,
        IReadOnlyList<double> timestamps, Func<string, string, RunConditions> capture, bool multipleStreams = false,
        bool traceDrained = true)
    {
        if (RequestedExe(request) is { } target && !target.Equals(process.Name + ".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"ETW не записал кадры процесса «{target}».");
        var frames = MeasurementRun.FromTimestamps(timestamps);
        var run = Create(request, "ETW", frames, capture(process.Name, request.Scenario));
        if (!traceDrained)
            run.Warnings.Add("ETW: не удалось подтвердить полное завершение записи. Доступные интервалы только для справки.");
        if (multipleStreams)
            run.Warnings.Add("ETW: для одного имени игры найдено несколько процессов или источников Present. Показана одна последовательность кадров, только для справки.");
        if (process.Presents != timestamps.Count || frames.Count != timestamps.Count - 1)
            run.Warnings.Add("ETW: обнаружены пропуски, повторы или нарушения порядка меток времени.");
        if (string.IsNullOrWhiteSpace(process.Name) || process.Name == $"pid {process.Pid}")
            run.Warnings.Add("ETW: не удалось подтвердить имя процесса игры.");
        return run;
    }

    internal static MeasurementRun FromPresentMon(MeasureRequest request, IReadOnlyList<PresentMonProcessData> data,
        Func<string, string, RunConditions> capture)
    {
        var target = RequestedExe(request);
        var game = data.FirstOrDefault(row =>
        {
            var name = Name(row.Application);
            return name.Length > 0 && name != "?" && row.FrameTimesMs.Count > 0 &&
                (target is null ? !Ignored.Contains(name) : target.Equals(name + ".exe", StringComparison.OrdinalIgnoreCase));
        }) ?? throw new InvalidOperationException(target is null
            ? "PresentMon не увидел кадров игры."
            : $"PresentMon не записал кадры процесса «{target}». Проверьте имя игры и повторите замер.");

        var gameName = Name(game.Application);
        var run = Create(request, "PresentMon", game.FrameTimesMs, capture(gameName, request.Scenario));
        if (game.ProcessId <= 0) run.Warnings.Add("PresentMon: не удалось проверить идентификатор процесса игры.");
        if (game.HasGapInTail(run.FrameTimesMs.Count))
            run.Warnings.Add("PresentMon: внутри записи после прогрева есть строки без корректного интервала между кадрами (MsBetweenPresents). Доступные значения только для справки.");
        if (data.Any(row => row != game && row.FrameTimesMs.Count > 0 &&
            gameName.Equals(Name(row.Application), StringComparison.OrdinalIgnoreCase)))
            run.Warnings.Add("PresentMon: для одного имени игры найдено несколько процессов или цепочек вывода. Показана одна последовательность кадров, только для справки.");
        (run.PresentModes, run.IndependentFlipShare, run.AvgPcLatencyMs,
            run.AvgFrameStartToDisplayMs, run.AvgPresentCallToDisplayMs) = game.MetadataFor(run.FrameTimesMs);
        run.PresentMonDisplayColumns = game.DisplayColumns;
        return run;
    }

    private static MeasurementRun Create(MeasureRequest request, string source, List<double> frames, RunConditions conditions)
    {
        bool invalid = frames.Any(ms => !double.IsFinite(ms) || ms <= 0);
        if (invalid) frames = frames.Where(ms => double.IsFinite(ms) && ms > 0).ToList();
        var run = new MeasurementRun
        {
            Label = request.Label, Source = source,
            Conditions = conditions with { RequestedDurationSec = request.DurationSec, WarmupSec = request.WarmupSec },
            FrameTimesMs = MeasurementRun.TrimWarmup(frames, request.WarmupSec),
        };
        var seconds = run.DurationSec;
        if (run.FrameTimesMs.Count == 0 || !double.IsFinite(seconds))
            throw new InvalidOperationException($"{source}: нет пригодных кадров после прогрева. Повторите замер в игре.");
        if (invalid) run.Warnings.Add($"{source}: отброшены некорректные интервалы между кадрами.");

        // Время работы сборщика и время, покрытое кадрами игры, могут различаться.
        // Допускаем 10 % на границы записи; короткий фрагмент или лишние потоки не доказывают эффект.
        if (Math.Abs(seconds - request.DurationSec) > request.DurationSec * 0.10)
            run.Warnings.Add($"{source}: после прогрева записано {seconds:0.##} с вместо {request.DurationSec} с. Повторите замер на том же отрезке игры.");
        return run;
    }
}
