using System.Diagnostics;
using System.Runtime.Versioning;
#if !OPTI_BLOCK_UNSAFE_LEGACY_ETW
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
#endif

namespace Opti.Measure.Capture;

public sealed record PresentProcessStats(int Pid, string Name, int Presents);

/// <summary>
/// Сбор моментов Present через ETW (провайдеры DXGI и D3D9), как MsBetweenPresents в PresentMon.
/// Только чтение событий — в процесс игры ничего не внедряется (безопасно для античитов).
/// Требует прав администратора.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class EtwPresentCapture : IDisposable
{
    public static readonly Guid DxgiProvider = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    public static readonly Guid D3D9Provider = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");
    private readonly object _lock = new();
    private readonly PresentEventLog _presents = new();
#if !OPTI_BLOCK_UNSAFE_LEGACY_ETW
    private const int DxgiPresentStart = 42;
    private const int D3D9PresentStart = 1;
    private TraceEventSession? _session;
    private Task<bool>? _pump;
#endif

    /// <summary>Подтверждены остановка сессии и завершение чтения в пределах времени ожидания.</summary>
    public bool DrainedAfterStop { get; private set; }

    public string SessionName { get; } =
#if OPTI_BLOCK_UNSAFE_LEGACY_ETW
        string.Empty;
#else
        LegacyEtwPolicy.IsBlocked ? string.Empty : "Opti-Present-" + Environment.ProcessId;
#endif

    public void Start()
    {
        LegacyEtwPolicy.RequirePresentAllowed();
#if OPTI_BLOCK_UNSAFE_LEGACY_ETW
        // Never synthesize a capture result or acquire a native session in this artifact.
        throw new InvalidOperationException(LegacyEtwPolicy.PresentUnavailableReason);
#else
        if (!(TraceEventSession.IsElevated() ?? false))
            throw new UnauthorizedAccessException("Для замера кадров через ETW нужны права администратора.");
        DrainedAfterStop = false;
        _session = new TraceEventSession(SessionName) { StopOnDispose = true };
        _session.EnableProvider(DxgiProvider, TraceEventLevel.Informational);
        _session.EnableProvider(D3D9Provider, TraceEventLevel.Informational);
        var parser = new RegisteredTraceEventParser(_session.Source);
        parser.All += OnEvent;
        _pump = Task.Run(() => _session.Source.Process());
#endif
    }

#if !OPTI_BLOCK_UNSAFE_LEGACY_ETW
    private void OnEvent(TraceEvent e)
    {
        bool present = (e.ProviderGuid == DxgiProvider && (int)e.ID == DxgiPresentStart)
                       || (e.ProviderGuid == D3D9Provider && (int)e.ID == D3D9PresentStart);
        if (!present) return;
        lock (_lock) _presents.Record(e.ProcessID, e.ProviderGuid, e.TimeStampRelativeMSec);
    }
#endif

    public void Stop()
    {
#if OPTI_BLOCK_UNSAFE_LEGACY_ETW
        DrainedAfterStop = false; // no acquisition means no completed drain
#else
        DrainedAfterStop = _session is { } session &&
            PresentEventLog.StopAndDrain(_pump, () => session.Stop(), TimeSpan.FromSeconds(5));
#endif
    }

    /// <summary>Порядок — по активности процесса, Presents — число событий в его основной последовательности.</summary>
    public IReadOnlyList<PresentProcessStats> GetProcesses()
    {
        lock (_lock) return _presents.GetProcesses(ProcessName);
    }

    /// <summary>Процесс игры: больше всего кадров, исключая DWM, браузеры, OBS и т. п.</summary>
    public PresentProcessStats? GuessGameProcess(string? preferredName = null) => GuessGameProcess(preferredName, out _);

    /// <summary>Отмечает разные PID с одним именем и разные провайдеры Present в выбранном PID.</summary>
    public PresentProcessStats? GuessGameProcess(string? preferredName, out bool multipleStreams)
    {
        lock (_lock) return _presents.GuessGameProcess(preferredName, ProcessName, out multipleStreams);
    }

    public List<double> GetTimestamps(int pid)
    {
        lock (_lock) return _presents.GetTimestamps(pid);
    }

    private static string ProcessName(int pid)
    {
        try { return Process.GetProcessById(pid).ProcessName; } catch { return $"pid {pid}"; }
    }

    public void Dispose()
    {
#if !OPTI_BLOCK_UNSAFE_LEGACY_ETW
        _session?.Dispose();
#endif
    }
}

/// <summary>Разделяет известные источники. Несколько цепочек одного провайдера в одном PID здесь неразличимы.</summary>
internal sealed class PresentEventLog
{
    private static readonly HashSet<string> IgnoredProcesses = new(StringComparer.OrdinalIgnoreCase)
        { "dwm", "explorer", "obs64", "discord", "steamwebhelper", "msedgewebview2", "chrome", "msedge", "firefox", "Opti", "Opti.Dev", "opti" };

    private readonly Dictionary<int, Dictionary<Guid, List<double>>> _presents = new();
    // Только явно запрошенные имена этой записи: PID первого совпадения, null при неоднозначности.
    private readonly Dictionary<string, int?> _requestedPids = new(StringComparer.OrdinalIgnoreCase);

    internal static bool StopAndDrain(Task<bool>? pump, Func<bool> stop, TimeSpan timeout)
    {
        bool stopped = stop();
        // Даже если Stop не подтверждён, дожидаемся читателя как раньше.
        // Wait сообщает о завершении задачи, а её результат — об окончании чтения без прерывания.
        return pump is not null && pump.Wait(timeout) && pump.Result && stopped;
    }

    internal void Record(int pid, Guid provider, double timestampMs)
    {
        if (!_presents.TryGetValue(pid, out var streams)) _presents[pid] = streams = new();
        if (!streams.TryGetValue(provider, out var list)) streams[provider] = list = new List<double>(8192);
        list.Add(timestampMs);
    }

    private static List<double> Primary(Dictionary<Guid, List<double>> streams) => streams.Values.MaxBy(s => s.Count)!;

    // Сохраняем порядок автоматического выбора PID, не складывая кадры разных провайдеров для замера.
    internal IReadOnlyList<PresentProcessStats> GetProcesses(Func<int, string> processName) =>
        _presents.OrderByDescending(kv => kv.Value.Values.Sum(s => (long)s.Count))
            .Select(kv => new PresentProcessStats(kv.Key, processName(kv.Key), Primary(kv.Value).Count)).ToList();

    internal PresentProcessStats? GuessGameProcess(string? preferredName, Func<int, string> processName, out bool multipleStreams)
    {
        var procs = GetProcesses(processName);
        var name = Path.GetFileNameWithoutExtension(preferredName);
        var game = procs.FirstOrDefault(p => name is null ? !IgnoredProcesses.Contains(p.Name)
            : p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        multipleStreams = game is not null && (_presents[game.Pid].Count > 1 ||
            procs.Any(p => p.Pid != game.Pid && p.Name.Equals(game.Name, StringComparison.OrdinalIgnoreCase)));
        // Завершившийся процесс позже может отображаться как «pid …». Прежние наблюдения
        // не заменяют поиск по текущему имени, но уже замеченный конфликт остаётся до конца записи.
        if (name is not null && game is not null)
        {
            if (_requestedPids.TryGetValue(name, out var seen) && seen != game.Pid) multipleStreams = true;
            _requestedPids[name] = multipleStreams ? null : game.Pid;
        }
        return game;
    }

    internal List<double> GetTimestamps(int pid) =>
        _presents.TryGetValue(pid, out var streams) ? new List<double>(Primary(streams)) : new();
}
