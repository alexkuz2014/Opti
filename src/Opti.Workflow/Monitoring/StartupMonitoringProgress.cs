namespace Opti.Workflow.Monitoring;

/// <summary>Progress-only presentation for the passive startup observer. All actual samples and
/// completed-window evidence still belong to MonitoringRunner; this sink never provides evidence.
/// The foreground/UI receives the latest completed progress counters, with at most one dispatch
/// outstanding, rather than a backlog of obsolete callbacks after it has been busy.</summary>
public sealed class StartupMonitoringProgress : IProgress<MonitoringProgress>, IDisposable
{
    private readonly object _gate = new();
    // Only callback delivery and retirement use this gate; producers never wait for UI work.
    private readonly object _deliveryGate = new();
    private readonly SynchronizationContext _context;
    private readonly Action<MonitoringProgress> _callback;
    private MonitoringProgress? _latest;
    private bool _pending, _closed;

    public StartupMonitoringProgress(Action<MonitoringProgress> callback)
        : this(callback, SynchronizationContext.Current ?? new SynchronizationContext()) { }

    internal StartupMonitoringProgress(Action<MonitoringProgress> callback, SynchronizationContext context)
        => (_callback, _context) = (callback ?? throw new ArgumentNullException(nameof(callback)),
            context ?? throw new ArgumentNullException(nameof(context)));

    public void Report(MonitoringProgress value)
    {
        lock (_gate)
        {
            if (_closed) return;
            // Startup displays only elapsed/counter progress. In particular don't retain a large
            // metrics projection if a compatible external monitoring service sent one.
            _latest = value.Metrics is { Count: 0 } ? value : value with { Metrics = Array.Empty<MonitoringMetricSummary>() };
            if (_pending) return;
            _pending = true;
        }
        PostDrain();
    }

    private void PostDrain()
    {
        try { _context.Post(static state => ((StartupMonitoringProgress)state!).Drain(), this); }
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
            MonitoringProgress? value;
            lock (_gate)
            {
                if (_closed) { _pending = false; return; }
                value = _latest;
                _latest = null;
            }
            // Keep _pending true throughout delivery, including a reentrant producer report.
            // The actual startup owner/lease/cancellation guard is still in the callback.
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
        // WPF normally retires on the same dispatcher. On a fallback context a callback
        // may already be running: serialize retirement with its completion, so the caller
        // can reset terminal progress after Dispose without an old callback racing that reset.
        lock (_deliveryGate)
            lock (_gate) { _closed = true; _latest = null; }
    }
}
