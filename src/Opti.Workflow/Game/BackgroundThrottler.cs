using Opti.Native;

namespace Opti.Workflow.Game;

public enum ThrottleSuppression { None, AlreadyTriedGameLifetime, ExternalTargetPolicy, HistoryFull }

public sealed record ThrottleStatus(string? GameName, GameCpuEvidence? Evidence = null,
    BackgroundFocusReceipt? Receipt = null, bool Available = true)
{
    public ThrottleSuppression Suppression { get; init; }
    public bool GameRunning => GameName is not null;
    public int Throttled => Receipt?.Outcome == BackgroundFocusOutcome.Active ? 1 : 0;
}

/// <summary>
/// Только после отдельного включения режима. Один проверенный экземпляр после серии измерений.
/// Смена игры, потеря фокуса или прерывание наблюдения заканчивают заявку; таймер не повторяет запись.
/// </summary>
public sealed class BackgroundThrottler
{
    private readonly IProcessControl _procs;
    private readonly GameCpuMonitor _cpu = new();
    private readonly GameCpuReliefMonitor _relief = new();
    private BackgroundFocus? _focus;
    private GamePressure? _attempt;
    private BackgroundFocusReceipt? _receipt;
    private bool _closed;
    private HashSet<string> _games = new(StringComparer.OrdinalIgnoreCase);

    // Per Opti lifetime only. Window handles and display names are not process-lifetime keys.
    // Never evict or time-out these entries: a still-running game could otherwise reacquire
    // a lease after an intervening game, and an external policy override could be overwritten.
    internal const int MaximumConsumedGameLifetimes = 64;
    private readonly HashSet<ProcessLifetime> _consumedGames = [];
    private readonly HashSet<ProcessLifetime> _externallyChangedTargets = [];
    private readonly record struct ProcessLifetime(int Pid, long Born, uint Session)
    {
        internal static ProcessLifetime Of(ForegroundGame game) => new(game.ProcessId, game.CreatedFileTime, game.SessionId);
        internal static ProcessLifetime Of(BackgroundFocusProcess target) => new(target.ProcessId, target.CreatedFileTime, target.SessionId);
    }

    public BackgroundThrottler(IProcessControl procs) => _procs = procs;

    // Только подсказка для ручной проверки источника нагрузки во «Фризах».
    // Ни имя, ни эта таблица не являются разрешением на изменение процесса.
    internal static readonly HashSet<string> AdvisoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "opera", "opera_gx", "brave", "vivaldi",
        "OneDrive", "Dropbox", "GoogleDriveFS", "YandexDisk2", "MEGAsync", "qbittorrent", "utorrent",
        "mspaint", "Microsoft.Photos", "Photos",
    };

    /// <summary>Известные игры, которые определяются без анализа; процессы найденных игр добавляются через <see cref="SetGames"/>.</summary>
    public static readonly string[] KnownGames =
        { "GTA5", "GTAV", "altv", "Majestic", "cs2", "csgo", "VALORANT-Win64-Shipping", "FortniteClient-Win64-Shipping", "r5apex", "dota2", "RainbowSix", "eldenring", "cyberpunk2077", "witcher3" };

    public void SetGames(IEnumerable<string> processNames) =>
        _games = KnownGames.Concat(processNames.Select(ExeName)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Имя процесса из пути к exe: «D:\\Games\\Game.exe» → «Game» (разделители любые, чтобы работало и в тестах).</summary>
    public static string ExeName(string path)
    {
        var file = path.Split('\\', '/')[^1];
        return file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file;
    }

    private ThrottleStatus Status(string? game) => new(game, _attempt?.Evidence, _receipt);

    private void AcceptReceipt(BackgroundFocusReceipt receipt)
    {
        _receipt = receipt;
        // Exact held choice readback only: a name, changed PID, unknown state or
        // a new arbitrary process is never treated as proof of external policy.
        if (receipt.Outcome == BackgroundFocusOutcome.ExternalPolicyLeftAlone &&
            _attempt is { } attempt && receipt.Choice?.Identity == attempt.Target)
            _externallyChangedTargets.Add(ProcessLifetime.Of(attempt.Target));
    }

    private ThrottleStatus Suppress(string game, ThrottleSuppression reason, GameCpuEvidence? evidence = null) =>
        new(game, evidence) { Suppression = reason };

    public ThrottleStatus Tick(bool allowStart = true)
    {
        if (_closed) return Status(null);
        _focus ??= _procs.CreateBackgroundFocus();
        if (_focus is null) return new(null, Available: false);

        if (_receipt?.Outcome == BackgroundFocusOutcome.RestoreUnconfirmed)
        {
            _relief.Reset();
            AcceptReceipt(_focus.Poll()); // наблюдение не повторяет запись
            return Status(null);
        }
        if (_receipt is { Outcome: BackgroundFocusOutcome.ApplyUnconfirmed, CanStop: false })
            return Status(null); // неизвестный результат записи не даёт разрешения пробовать снова

        if (!allowStart)
        {
            _cpu.Reset();
            _relief.Reset();
            // No new CPU sample or target review while the exclusive operation is active.
            // A lease we already own may be restored only through its existing held handle.
            if (_receipt?.CanStop == true) AcceptReceipt(_focus.YieldToOtherOptiWork());
            return Status(null);
        }
        var sample = GameCpuMonitor.Sample(_procs, _games.Contains, includeTargets: _receipt?.CanStop != true);
        if (_receipt is { CanStop: true } activeReceipt)
        {
            if (_attempt is null || sample is null || sample.Game != _attempt.Game ||
                GameCpuMonitor.IsSelectedGame(_attempt.Target.App, _games.Contains)) return Restore();
            // No extra process measurement. Only the already active confirmed lease can
            // use consecutive valid post-apply intervals to shorten its own lifetime.
            bool releaseForLowPressure = false;
            if (activeReceipt.Outcome == BackgroundFocusOutcome.Active)
                releaseForLowPressure = _relief.Observe(sample);
            else _relief.Reset();
            AcceptReceipt(_focus.Poll(releaseForLowPressure));
            if (_receipt.Outcome != BackgroundFocusOutcome.Active) _relief.Reset();
            return Status(sample.Game.Name);
        }
        _relief.Reset();
        if (sample is null)
        {
            _cpu.Reset();
            return Status(null);
        }
        var gameLifetime = ProcessLifetime.Of(sample.Game);
        // Returning to A after playing B cannot renew A. Keep the receipt on
        // the same lifetime; never attribute B's receipt to A.
        if (_consumedGames.Contains(gameLifetime))
        {
            _cpu.Reset();
            if (_attempt is { } last && ProcessLifetime.Of(last.Game) == gameLifetime)
                return Status(sample.Game.Name);
            _attempt = null;
            _receipt = null;
            return Suppress(sample.Game.Name, ThrottleSuppression.AlreadyTriedGameLifetime);
        }
        _attempt = null;
        _receipt = null;
        if (_consumedGames.Count >= MaximumConsumedGameLifetimes)
        {
            _cpu.Reset();
            return Suppress(sample.Game.Name, ThrottleSuppression.HistoryFull);
        }
        if (_cpu.Observe(sample, _games.Contains) is not { } pressure) return Status(sample.Game.Name);
        _cpu.Reset();
        if (_externallyChangedTargets.Contains(ProcessLifetime.Of(pressure.Target)))
            return Suppress(sample.Game.Name, ThrottleSuppression.ExternalTargetPolicy, pressure.Evidence);

        // Обзор не берёт прав записи. Сверяем тип пакета, PID, время рождения, сессию и окно.
        var review = _focus.Review();
        var choice = review.Choices.SingleOrDefault(c => c.Identity == pressure.Target);
        if (choice is null)
        {
            _focus.ClearReview();
            return new(sample.Game.Name, pressure.Evidence, new(review.Outcome == BackgroundFocusReviewOutcome.LeaseInUse
                ? BackgroundFocusOutcome.LeaseInUse : BackgroundFocusOutcome.NotStarted));
        }

        bool StillPlaying() => GameCpuMonitor.Sample(_procs, _games.Contains, includeTargets: false) is { } current &&
            current.Game == pressure.Game && current.At >= sample.At && current.At - sample.At < TimeSpan.FromSeconds(1);
        _attempt = pressure;
        bool mutationMayHaveStarted = false;
        try { AcceptReceipt(_focus.Start(choice, StillPlaying, out mutationMayHaveStarted)); }
        catch
        {
            // Even if target or lease disposal interrupted the return, do not
            // allow B to start while A's possible write is unresolved.
            if (mutationMayHaveStarted) AcceptReceipt(_focus.InterruptedStart(choice));
            throw;
        }
        finally
        {
            // Capture the real narrow write boundary, not a review receipt or
            // mere candidate. The fixed cap is checked before any acquisition.
            if (mutationMayHaveStarted) _consumedGames.Add(gameLifetime);
        }
        return Status(sample.Game.Name);
    }

    public ThrottleStatus Restore()
    {
        _cpu.Reset();
        _relief.Reset();
        if (!_closed && _receipt?.CanStop == true) AcceptReceipt(_focus!.Stop());
        return Status(null);
    }

    public void Shutdown()
    {
        if (_closed) return;
        _closed = true;
        _cpu.Reset();
        _relief.Reset();
        if (_focus is not null) AcceptReceipt(_focus.Shutdown());
    }
}
