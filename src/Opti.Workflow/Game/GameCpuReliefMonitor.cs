using Opti.Native;

namespace Opti.Workflow.Game;

/// <summary>Hysteresis for ending an already-confirmed optional background lease earlier.
/// No authority to acquire another lease or evidence that EcoQoS caused lower CPU load.</summary>
internal sealed class GameCpuReliefMonitor
{
    private const int RequiredIntervals = 3;
    private const double MaxBusyPercent = 70, MinGamePercent = 1, MaxCapacityVariation = .15;
    private GameCpuSnapshot? _last;
    private int _lowIntervals;
    private double? _capacity;

    internal void Reset() { _last = null; _lowIntervals = 0; _capacity = null; }

    internal bool Observe(GameCpuSnapshot sample)
    {
        var before = _last;
        _last = sample;
        // The first post-apply sample is a baseline, never a measured interval.
        if (before is null) return false;
        if (before.Game != sample.Game || sample.At < before.At ||
            sample.TotalTicks < before.TotalTicks || sample.IdleTicks < before.IdleTicks ||
            sample.GameTicks < before.GameTicks)
        {
            Reset();
            return false;
        }

        // The existing source only accepts a single active processor group. Counter
        // deltas are 100ns ticks; the apparent capacity is bounded as in the admission
        // monitor, and must remain stable within the three-interval observation.
        // https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-getsystemtimes
        var duration = sample.At - before.At;
        long total = sample.TotalTicks - before.TotalTicks, idle = sample.IdleTicks - before.IdleTicks;
        long game = sample.GameTicks - before.GameTicks;
        if (duration.TotalSeconds is < 3 or > 8 || total < duration.Ticks / 2 || total > duration.Ticks * 65 ||
            idle < 0 || idle > total || game <= 0 || game > total - idle)
        {
            Reset();
            return false;
        }
        double capacity = (double)total / duration.Ticks;
        if (_capacity is double previous && Math.Abs(capacity - previous) > previous * MaxCapacityVariation)
        {
            Reset();
            return false;
        }
        double busy = 100d * (total - idle) / total;
        double gameShare = 100d * game / total;
        if (busy > MaxBusyPercent || gameShare < MinGamePercent)
        {
            _lowIntervals = 0;
            _capacity = null;
            return false;
        }
        _capacity ??= capacity;
        if (++_lowIntervals < RequiredIntervals) return false;
        Reset();
        return true;
    }
}
