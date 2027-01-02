namespace Opti.Workflow.Monitoring;

internal readonly record struct InterfaceBytes(long Received, long Sent);

/// <summary>In-memory per-interface continuity only. Reports local sum-of-active-interface rates, not internet speed.</summary>
internal sealed class NetworkRateTracker
{
    public const int MaxInterfaces = 512;
    private Dictionary<string, InterfaceBytes>? _previous;
    private long _timestamp;

    internal (MetricReading Received, MetricReading Sent) Observe(Dictionary<string, InterfaceBytes> snapshot,
        long timestamp, long frequency, TimeSpan maximumGap)
    {
        if (frequency <= 0 || snapshot.Count > MaxInterfaces)
        { Reset(); return (MetricReading.Unknown, MetricReading.Unknown); }
        foreach (var value in snapshot.Values)
            if (value.Received < 0 || value.Sent < 0)
            { Reset(); return (MetricReading.Unknown, MetricReading.Unknown); }
        if (snapshot.Count == 0)
        { Reset(); return (MetricReading.Unavailable, MetricReading.Unavailable); }
        var previous = _previous;
        var previousTime = _timestamp;
        _previous = snapshot;
        _timestamp = timestamp;
        // A newly-up/down/replaced adapter or elapsed interval with missing data is not zero traffic.
        if (previous is null || previous.Count != snapshot.Count ||
            timestamp <= previousTime) return (MetricReading.Unknown, MetricReading.Unknown);
        double seconds = (double)(((decimal)timestamp - previousTime) / frequency);
        if (!double.IsFinite(seconds) || seconds < 1 || seconds > maximumGap.TotalSeconds)
            return (MetricReading.Unknown, MetricReading.Unknown);
        double received = 0, sent = 0;
        bool receivedKnown = true, sentKnown = true;
        foreach (var (key, current) in snapshot)
        {
            if (!previous.TryGetValue(key, out var old))
                return (MetricReading.Unknown, MetricReading.Unknown);
            if (current.Received < old.Received) receivedKnown = false;
            else received += current.Received - old.Received;
            if (current.Sent < old.Sent) sentKnown = false;
            else sent += current.Sent - old.Sent;
        }
        // Multiple adapters (including virtual/VPN) may count the same traffic more than once. Rates are NOT measured bandwidth,
        // throughput capacity, latency, or packet loss; no packets have been sent to measure them.
        return (receivedKnown ? MetricReading.Valid(received / seconds) : MetricReading.Unknown,
            sentKnown ? MetricReading.Valid(sent / seconds) : MetricReading.Unknown);
    }

    internal void Reset() { _previous?.Clear(); _previous = null; _timestamp = 0; }
}
