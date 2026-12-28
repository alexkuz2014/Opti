using System.Runtime.Versioning;
using Opti.Core.Profile;
#if !OPTI_BLOCK_UNSAFE_LEGACY_ETW
using System.Diagnostics;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.Session;
#endif

namespace Opti.Measure.Capture;

/// <summary>Пики длительности DPC и ISR по модулям (ядерная сессия ETW).</summary>
[SupportedOSPlatform("windows")]
public static class EtwDpcCapture
{
    public static DpcLatencyInfo Run(TimeSpan duration, CancellationToken ct = default)
    {
        LegacyEtwPolicy.RequireDpcAllowed();
#if OPTI_BLOCK_UNSAFE_LEGACY_ETW
        // This artifact contains no TraceEvent acquisition code or TraceEvent package reference.
        throw new InvalidOperationException(LegacyEtwPolicy.DpcUnavailableReason);
#else
        ct.ThrowIfCancellationRequested();
        if (duration.TotalMilliseconds < 1 || duration.TotalMilliseconds > uint.MaxValue - 1) throw new ArgumentOutOfRangeException(nameof(duration));
        if (!(TraceEventSession.IsElevated() ?? false))
            throw new UnauthorizedAccessException("Для теста DPC/ISR нужны права администратора.");

        var events = new DpcEventLog();
        using var session = new TraceEventSession(KernelTraceEventParser.KernelSessionName) { StopOnDispose = true };
        session.EnableKernelProvider(
            KernelTraceEventParser.Keywords.DeferedProcedureCalls |
            KernelTraceEventParser.Keywords.Interrupt |
            KernelTraceEventParser.Keywords.ImageLoad);

        var kernel = session.Source.Kernel;
        void AddImage(ImageLoadTraceData d, bool initial)
        {
            if (d.ProcessID is 0 or 4) events.Image(d.ImageBase, d.ImageSize, d.FileName, initial);
        }
        kernel.ImageLoad += d => AddImage(d, initial: false);
        kernel.ImageDCStart += d => AddImage(d, initial: true);
        kernel.PerfInfoDPC += d => events.Record(d.Routine, d.ElapsedTimeMSec * 1000, isr: false);
        kernel.PerfInfoTimerDPC += d => events.Record(d.Routine, d.ElapsedTimeMSec * 1000, isr: false);
        kernel.PerfInfoThreadedDPC += d => events.Record(d.Routine, d.ElapsedTimeMSec * 1000, isr: false);
        kernel.PerfInfoISR += d => events.Record(d.Routine, d.ElapsedTimeMSec * 1000, isr: true);

        var clock = Stopwatch.StartNew();
        var pump = Task.Run(() => session.Source.Process());
        return events.Complete(Task.Delay(duration, ct), pump, () => session.EventsLost, () => session.Stop(),
            () => clock.Elapsed, TimeSpan.FromSeconds(10), ct);
#endif
    }
}

/// <summary>Приём событий отделён от Windows: итог строится только после завершения чтения.</summary>
internal sealed class DpcEventLog
{
    private const string Unknown = "Модуль не определён";
    private sealed record Module(ulong Start, ulong Size, string? Name, int FromIndex);
    private readonly List<Module> _images = new();
    private readonly Dictionary<ulong, (int FirstSeen, DriverLatency Peaks)> _routines = new();

    internal void Image(ulong start, long size, string? path, bool initial)
    {
        if (start == 0 || size <= 0) return;
        var name = Path.GetFileName(path?.Replace('\\', '/'));
        // DCStart описывает уже загруженные модули. Поздний ImageLoad не объясняет более ранний вызов.
        _images.Add(new Module(start, (ulong)size, name, initial ? 0 : _routines.Count));
    }

    internal void Record(ulong routine, double us, bool isr)
    {
        if (us is not (>= 0 and <= 1_000_000)) return;
        if (!_routines.TryGetValue(routine, out var entry))
            _routines[routine] = entry = (_routines.Count, new DriverLatency());
        var peaks = entry.Peaks;
        peaks.DpcCount++; // Историческое имя поля: общее число вызовов обоих типов.
        if (isr) peaks.MaxIsrUs = Math.Max(peaks.MaxIsrUs, us);
        else peaks.MaxDpcUs = Math.Max(peaks.MaxDpcUs, us);
    }

    private string Resolve(ulong routine, int firstSeen)
    {
        string? name = null;
        bool known = false;
        foreach (var img in _images)
        {
            if (routine < img.Start || routine - img.Start >= img.Size) continue;
            // Адрес мог использоваться повторно. Не приписываем пик первому попавшемуся модулю.
            if (string.IsNullOrWhiteSpace(img.Name) || name is not null && !name.Equals(img.Name, StringComparison.OrdinalIgnoreCase))
                return Unknown;
            name ??= img.Name;
            known |= img.FromIndex <= firstSeen;
        }
        return known && name is not null ? name : Unknown;
    }

    internal DpcLatencyInfo Complete(Task interval, Task<bool> pump, Func<int> lostEvents, Func<bool> stop,
        Func<TimeSpan> elapsed, TimeSpan drainTimeout, CancellationToken ct)
    {
        var first = Task.WhenAny(pump, interval).GetAwaiter().GetResult();
        var duration = elapsed();
        int lost;
        bool stopped;
        // Для живой сессии счётчик потерь доступен до Stop, а не в снимке session.Source.
        try { lost = first == interval && !ct.IsCancellationRequested ? lostEvents() : 0; }
        finally { stopped = stop(); }
        bool drained = pump.WaitAsync(drainTimeout, ct).GetAwaiter().GetResult();
        ct.ThrowIfCancellationRequested();
        if (first != interval || !interval.IsCompletedSuccessfully || !stopped || !drained || lost != 0 || duration <= TimeSpan.Zero)
            throw new InvalidDataException("Запись DPC/ISR неполная. Повторите проверку.");

        var drivers = new Dictionary<string, DriverLatency>(StringComparer.OrdinalIgnoreCase);
        foreach (var (routine, entry) in _routines)
        {
            var peaks = entry.Peaks;
            if (Math.Max(peaks.MaxDpcUs, peaks.MaxIsrUs) > duration.TotalMicroseconds) continue;
            var name = Resolve(routine, entry.FirstSeen);
            if (!drivers.TryGetValue(name, out var d)) drivers[name] = d = new DriverLatency { Driver = name };
            d.MaxDpcUs = Math.Max(d.MaxDpcUs, peaks.MaxDpcUs);
            d.MaxIsrUs = Math.Max(d.MaxIsrUs, peaks.MaxIsrUs);
            d.DpcCount += peaks.DpcCount;
        }
        return new DpcLatencyInfo
        {
            DurationSec = duration.TotalSeconds,
            Drivers = drivers.Values.OrderByDescending(d => Math.Max(d.MaxDpcUs, d.MaxIsrUs))
                .ThenBy(d => d.Driver, StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }
}
