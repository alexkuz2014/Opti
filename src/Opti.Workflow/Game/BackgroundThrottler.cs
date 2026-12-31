using Opti.Native;

namespace Opti.Workflow.Game;

public sealed record ThrottleStatus(string? GameName, GameCpuEvidence? Evidence = null,
    BackgroundFocusReceipt? Receipt = null, bool Available = true)
{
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

    public ThrottleStatus Tick(bool allowStart = true)
    {
        if (_closed) return Status(null);
        _focus ??= _procs.CreateBackgroundFocus();
        if (_focus is null) return new(null, Available: false);

        if (_receipt?.Outcome == BackgroundFocusOutcome.RestoreUnconfirmed)
        {
            _relief.Reset();
            _receipt = _focus.Poll(); // наблюдение не повторяет запись
            return Status(null);
        }
        if (_receipt is { Outcome: BackgroundFocusOutcome.ApplyUnconfirmed, CanStop: false })
            return Status(null); // неизвестный результат записи не даёт разрешения пробовать снова

        if (!allowStart && _receipt?.CanStop != true)
        {
            _cpu.Reset();
            _relief.Reset();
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
            if (allowStart && activeReceipt.Outcome == BackgroundFocusOutcome.Active)
                releaseForLowPressure = _relief.Observe(sample);
            else _relief.Reset();
            _receipt = _focus.Poll(releaseForLowPressure);
            if (_receipt.Outcome != BackgroundFocusOutcome.Active) _relief.Reset();
            return Status(sample.Game.Name);
        }
        _relief.Reset();
        if (sample is null)
        {
            _cpu.Reset();
            return Status(null);
        }
        // Смена окна у того же экземпляра игры не продлевает заявку.
        if (_attempt is { } last && last.Game.ProcessId == sample.Game.ProcessId &&
            last.Game.CreatedFileTime == sample.Game.CreatedFileTime &&
            _receipt?.Outcome is not (BackgroundFocusOutcome.NotStarted or BackgroundFocusOutcome.LeaseInUse))
            return Status(sample.Game.Name);
        _attempt = null;
        _receipt = null;
        if (_cpu.Observe(sample, _games.Contains) is not { } pressure) return Status(sample.Game.Name);
        _cpu.Reset();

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
        _receipt = _focus.Start(choice, StillPlaying);
        return Status(sample.Game.Name);
    }

    public ThrottleStatus Restore()
    {
        _cpu.Reset();
        _relief.Reset();
        if (!_closed && _receipt?.CanStop == true) _receipt = _focus!.Stop();
        return Status(null);
    }

    public void Shutdown()
    {
        if (_closed) return;
        _closed = true;
        _cpu.Reset();
        _relief.Reset();
        if (_focus is not null) _receipt = _focus.Shutdown();
    }
}
