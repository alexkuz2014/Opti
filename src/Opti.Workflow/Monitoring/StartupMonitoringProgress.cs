namespace Opti.Workflow.Monitoring;

// Internal opt-in: the producer can omit interim metric projections only when
// its exact consumer contract needs progress counters rather than evidence.
internal interface ICounterOnlyMonitoringProgress : IProgress<MonitoringProgress> { }

/// <summary>Progress-only presentation for the passive startup observer. All actual samples and
/// completed-window evidence still belong to MonitoringRunner; this sink never provides evidence.</summary>
public sealed class StartupMonitoringProgress : ICounterOnlyMonitoringProgress, IDisposable
{
    private readonly LatestProgressDispatcher<MonitoringProgress> _dispatcher;
    public StartupMonitoringProgress(Action<MonitoringProgress> callback)
        : this(callback, SynchronizationContext.Current ?? new SynchronizationContext()) { }

    internal StartupMonitoringProgress(Action<MonitoringProgress> callback, SynchronizationContext context)
        => _dispatcher = new(callback, context);

    public void Report(MonitoringProgress value) => _dispatcher.Report(CounterProjection(value));
    public void Dispose() => _dispatcher.Dispose();

    internal static MonitoringProgress CounterProjection(MonitoringProgress value) =>
        value.Metrics is { Count: 0 } ? value : value with { Metrics = Array.Empty<MonitoringMetricSummary>() };
}

/// <summary>Ordinary foreground monitor UI needs only elapsed/counter progress. The final
/// result is still produced and validated independently; arbitrary consumer results are not changed.</summary>
public sealed class ForegroundMonitoringProgress : ICounterOnlyMonitoringProgress, IDisposable
{
    private readonly MonitoringDuration _duration;
    private readonly LatestProgressDispatcher<MonitoringProgress> _dispatcher;
    public ForegroundMonitoringProgress(MonitoringDuration duration, Action<MonitoringProgress> callback)
        : this(duration, callback, SynchronizationContext.Current ?? new SynchronizationContext()) { }

    internal ForegroundMonitoringProgress(MonitoringDuration duration, Action<MonitoringProgress> callback, SynchronizationContext context)
    {
        _duration = duration;
        _dispatcher = new(callback, context, static (old, next) => next.Elapsed >= old.Elapsed);
    }

    public void Report(MonitoringProgress value)
    {
        if (value.Duration == _duration) _dispatcher.Report(StartupMonitoringProgress.CounterProjection(value));
    }
    public void Dispose() => _dispatcher.Dispose();
}

/// <summary>Brain UI consumes phase and elapsed/counter progress, not the interim metric projection.
/// Keep only the most recent valid phase and latest point in that phase while its dispatcher is busy.</summary>
public sealed class BrainMonitoringUiProgress : IProgress<BrainObservationProgress>, IDisposable
{
    private readonly int _maximumWindows;
    private readonly LatestProgressDispatcher<BrainObservationProgress> _dispatcher;
    public BrainMonitoringUiProgress(int maximumWindows, Action<BrainObservationProgress> callback)
        : this(maximumWindows, callback, SynchronizationContext.Current ?? new SynchronizationContext()) { }

    internal BrainMonitoringUiProgress(int maximumWindows, Action<BrainObservationProgress> callback, SynchronizationContext context)
    {
        _maximumWindows = maximumWindows;
        _dispatcher = new(callback, context, static (old, next) =>
            next.WindowIndex > old.WindowIndex || next.WindowIndex == old.WindowIndex &&
            (old.WindowProgress is null || next.WindowProgress is { } p && p.Elapsed >= old.WindowProgress.Elapsed));
    }

    public void Report(BrainObservationProgress value)
    {
        if (value.WindowIndex < 1 || value.WindowIndex > _maximumWindows ||
            value.WindowProgress is { Duration: not MonitoringDuration.Minutes5 }) return;
        if (value.WindowProgress is { } p && p.Metrics is not { Count: 0 })
            value = value with { WindowProgress = StartupMonitoringProgress.CounterProjection(p) };
        _dispatcher.Report(value);
    }
    public void Dispose() => _dispatcher.Dispose();
}

/// <summary>At most one queued callback, never block producers on UI work, and retire delivery
/// before the caller resets terminal progress. A rejected/obsolete projection never owns evidence.</summary>
internal sealed class LatestProgressDispatcher<T>(Action<T> callback, SynchronizationContext context,
    Func<T, T, bool>? replaces = null) : IDisposable where T : class
{
    private readonly object _gate = new();
    // Only callback delivery and retirement use this gate; producers never wait for UI work.
    private readonly object _deliveryGate = new();
    private readonly SynchronizationContext _context = context ?? throw new ArgumentNullException(nameof(context));
    private readonly Action<T> _callback = callback ?? throw new ArgumentNullException(nameof(callback));
    private T? _latest;
    private bool _pending, _closed;

    internal void Report(T value)
    {
        lock (_gate)
        {
            if (_closed) return;
            if (_latest is { } prior && replaces is not null && !replaces(prior, value)) return;
            _latest = value;
            if (_pending) return;
            _pending = true;
        }
        PostDrain();
    }

    private void PostDrain()
    {
        try { _context.Post(static state => ((LatestProgressDispatcher<T>)state!).Drain(), this); }
        catch (Exception)
        {
            // A shutting-down dispatcher is not a counter/provider failure. No retry loop.
            lock (_gate) { _closed = true; _pending = false; _latest = null; }
        }
    }

    private void Drain()
    {
        bool again;
        lock (_deliveryGate)
        {
            T? value;
            lock (_gate)
            {
                if (_closed) { _pending = false; return; }
                value = _latest;
                _latest = null;
            }
            // Keep _pending true throughout delivery, including a reentrant producer report.
            try { if (value is not null) _callback(value); }
            catch (Exception) { /* presentation cannot terminate or restart a monitoring provider */ }
            lock (_gate)
            {
                again = !_closed && _latest is not null;
                if (!again) _pending = false;
            }
        }
        // Posting is outside both gates; a synchronous or reentrant context cannot deadlock.
        if (again) PostDrain();
    }

    public void Dispose()
    {
        // A fallback context can already be delivering; retirement is serialized with it,
        // so a caller can reset terminal progress without an old callback racing that reset.
        lock (_deliveryGate)
            lock (_gate) { _closed = true; _latest = null; }
    }
}
