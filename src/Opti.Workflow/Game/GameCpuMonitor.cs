using Opti.Native;

namespace Opti.Workflow.Game;

/// <summary>Сводка для экрана. Ни PID, ни дескрипторы окон не попадают в отчёт.</summary>
public sealed record GameCpuEvidence(string GameName, string AppName, int Intervals,
    double MinimumTotalPercent, double MinimumAppPercent)
{
    public string Summary => $"{GameName}: интервалов подряд — {Intervals}. Общая загрузка ЦП от {MinimumTotalPercent:0.#} %, " +
        $"один экземпляр {AppName} — от {MinimumAppPercent:0.#} % всего ЦП.";
}

internal sealed record GamePressure(ForegroundGame Game, BackgroundFocusProcess Target, GameCpuEvidence Evidence);

/// <summary>Отдельные разности счётчиков одного экземпляра, не сумма одноимённых процессов.</summary>
internal sealed class GameCpuMonitor
{
    private GameCpuSnapshot? _last;
    private GamePressure? _run;
    internal const int RequiredIntervals = 3;

    internal static bool EligibleGame(string name, Func<string, bool> isGame) =>
        !string.IsNullOrWhiteSpace(name) && isGame(name) && (!GamePrep.Protected.Contains(name) ||
            BackgroundThrottler.KnownGames.Contains(name, StringComparer.OrdinalIgnoreCase));

    internal static bool IsSelectedGame(BackgroundFocusApp app, Func<string, bool> isGame) => app switch
    {
        BackgroundFocusApp.Paint => isGame("mspaint") || isGame("Paint"),
        BackgroundFocusApp.Photos => isGame("Microsoft.Photos") || isGame("Photos"),
        _ => true,
    };

    internal static GameCpuSnapshot? Sample(IProcessControl procs, Func<string, bool> isGame, bool includeTargets)
    {
        bool Recognized(string name) => EligibleGame(name, isGame);
        try
        {
            var sample = procs.ReadGameCpu(Recognized, includeTargets);
            if (sample is not { Game: var game } || !Recognized(game.Name) || game.ProcessId <= 0 ||
                game.ProcessId == Environment.ProcessId || game.CreatedFileTime <= 0 || game.Window == 0 ||
                game.SessionId == 0 || sample.At < TimeSpan.Zero || sample.IdleTicks < 0 ||
                sample.TotalTicks <= sample.IdleTicks || sample.GameTicks < 0 || sample.Background is null) return null;
            var pids = new HashSet<int> { game.ProcessId };
            var windows = new HashSet<nint> { game.Window };
            foreach (var (target, ticks) in sample.Background)
                if (ticks < 0 || !target.IsValid || !windows.Add(target.Window) ||
                    game.SessionId != target.SessionId || !pids.Add(target.ProcessId)) return null;
            return sample;
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException
            or System.Security.SecurityException or System.ComponentModel.Win32Exception or ArgumentException
            or NotSupportedException or EntryPointNotFoundException or DllNotFoundException or OverflowException)
        { return null; }
    }

    internal void Reset() { _last = null; _run = null; }

    internal GamePressure? Observe(GameCpuSnapshot? sample, Func<string, bool> isGame)
    {
        var before = _last;
        _last = sample;
        var previous = _run;
        _run = null;
        if (sample is null || before is null || sample.Game != before.Game) return null;
        var duration = sample.At - before.At;
        if (duration.TotalSeconds is < 0.5 or > 8) return null;
        long total = sample.TotalTicks - before.TotalTicks, idle = sample.IdleTicks - before.IdleTicks;
        long game = sample.GameTicks - before.GameTicks;
        // Single processor group: clock quantization aside, elapsed capacity is 1–64 logical CPUs.
        if (total < duration.Ticks / 2 || total > duration.Ticks * 65 ||
            idle < 0 || idle > total || game <= 0 || game > total - idle) return null;
        double busy = 100d * (total - idle) / total;
        if (busy < 95 || 100d * game / total < 1) return null;

        // Не выбираем наугад, если одновременно мешать могут несколько подходящих окон.
        if (sample.Background.Count != before.Background.Count) return null;
        long remaining = total - idle - game;
        BackgroundFocusProcess? winner = null;
        double share = 0;
        foreach (var (target, ticks) in sample.Background)
        {
            var old = before.Background.FirstOrDefault(b => b.Identity == target);
            if (old.Identity != target || ticks < old.CpuTicks) return null;
            long delta = ticks - old.CpuTicks;
            if (delta > remaining) return null;
            remaining -= delta;
            if (IsSelectedGame(target.App, isGame)) continue;
            double percent = 100d * delta / total;
            if (percent < 10) continue;
            if (winner is not null) return null;
            winner = target;
            share = percent;
        }
        if (winner is not { } identity) return null;
        var prior = previous?.Game == sample.Game && previous.Target == identity ? previous.Evidence : null;
        var evidence = new GameCpuEvidence(sample.Game.Name, BackgroundFocusChoice.DisplayName(identity.App),
            (prior?.Intervals ?? 0) + 1, Math.Min(prior?.MinimumTotalPercent ?? 100, busy),
            Math.Min(prior?.MinimumAppPercent ?? 100, share));
        _run = new(sample.Game, identity, evidence);
        return evidence.Intervals >= RequiredIntervals ? _run : null;
    }
}
