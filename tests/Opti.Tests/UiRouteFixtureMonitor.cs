using Opti.Workflow.Monitoring;

namespace Opti.Tests;

/// <summary>One local synthetic clock. Only the test can advance its wall and monotonic
/// values together; this never reads counters or modifies the host's clock.</summary>
internal sealed class UiRouteFixtureClock(DateTimeOffset epoch) : TimeProvider
{
    private readonly DateTimeOffset _epoch = epoch.ToUniversalTime();
    private long _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);
    public override DateTimeOffset GetUtcNow() => _epoch.AddTicks(Interlocked.Read(ref _ticks));

    internal void Advance(TimeSpan by)
    {
        if (by <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(by));
        Interlocked.Add(ref _ticks, by.Ticks);
    }
}

/// <summary>The gated fake used by the standalone WPF route fixture and portable VM
/// regression. Its five-minute observation is simulated, never native capture.</summary>
internal sealed class UiRouteFixtureMonitor(UiRouteFixtureClock clock) : IMonitoringService
{
    internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _calls;
    internal int Calls => Volatile.Read(ref _calls);
    internal DateTimeOffset CapturedStart { get; private set; }
    internal MonitoringResult? Receipt { get; private set; }

    public async Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        if (duration != MonitoringDuration.Minutes5) throw new InvalidOperationException("Unexpected synthetic duration.");
        CapturedStart = clock.GetUtcNow();
        Entered.TrySetResult();
        await Release.Task.WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        // Brain independently validates the provider start and elapsed time.
        // Advance only the shared test clock once, then return the exact interval.
        clock.Advance(TimeSpan.FromMinutes((int)duration));
        Receipt = BuildReceipt(duration, CapturedStart, clock.GetUtcNow());
        return Receipt;
    }

    internal static MonitoringResult BuildReceipt(MonitoringDuration duration, DateTimeOffset start, DateTimeOffset end)
    {
        if (duration != MonitoringDuration.Minutes5) throw new ArgumentOutOfRangeException(nameof(duration));
        int samples = (int)duration * 12;
        var rows = Enum.GetValues<MonitoringMetric>().Select(m =>
        {
            if (m == MonitoringMetric.GpuUtilizationPercent)
                return new MonitoringMetricSummary(m, MonitoringAvailability.Unavailable, 0, samples, 0, 0, null,null,null,0);
            if (m is MonitoringMetric.DiskAverageReadLatencyMilliseconds or MonitoringMetric.DiskAverageWriteLatencyMilliseconds)
                return new MonitoringMetricSummary(m, MonitoringAvailability.Unknown, 0, 0, samples, 0, null,null,null,0);
            double number = m switch
            {
                MonitoringMetric.CpuPercent or MonitoringMetric.CpuUtilityPercentOfNominalCapacity => 25,
                MonitoringMetric.MemoryUsedPercent => 40,
                MonitoringMetric.CommitUsedPercent => 35,
                MonitoringMetric.MemoryAvailableMiB => 8192,
                _ => 0
            };
            return new MonitoringMetricSummary(m, MonitoringAvailability.Available,
                samples, 0, 0, 0, number, number, number, 100);
        }).ToArray();
        return new(duration, start, end, TimeSpan.FromMinutes((int)duration),
            TimeSpan.FromSeconds(5), samples, samples, 0, false, rows);
    }
}
