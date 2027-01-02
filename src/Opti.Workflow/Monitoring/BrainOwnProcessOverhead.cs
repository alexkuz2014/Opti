using Opti.Native;

namespace Opti.Workflow.Monitoring;

/// <summary>Descriptive aggregate of the entire current Opti process between two reads,
/// not an isolated cost of Brain, a CPU-capacity percentage, resident RAM or frame evidence.</summary>
public sealed class BrainOwnProcessOverhead
{
    public enum ReceiptState { MeasuredEndpoints, PartialObservation, Unavailable }
    internal BrainOwnProcessOverhead(ReceiptState state, bool observationInterrupted, int attemptedCheckpoints,
        int validCheckpoints, double? elapsedSeconds = null, double? cpuMilliseconds = null,
        double? cpuMillisecondsPerSecond = null, long? firstPrivateBytes = null, long? lastPrivateBytes = null,
        long? maximumObservedPrivateBytes = null, BrainOwnExtensionSkipReceipt? extensionSkip = null)
        => (State, ObservationInterrupted, AttemptedCheckpoints, ValidCheckpoints, ElapsedSeconds, CpuMilliseconds,
            CpuMillisecondsPerSecond, FirstPrivateBytes, LastPrivateBytes, MaximumObservedPrivateBytes, ExtensionSkip) =
           (state, observationInterrupted, attemptedCheckpoints, validCheckpoints, elapsedSeconds, cpuMilliseconds,
            cpuMillisecondsPerSecond, firstPrivateBytes, lastPrivateBytes, maximumObservedPrivateBytes, extensionSkip);
    public ReceiptState State { get; }
    public bool ObservationInterrupted { get; }
    public int AttemptedCheckpoints { get; }
    public int ValidCheckpoints { get; }
    public double? ElapsedSeconds { get; }
    public double? CpuMilliseconds { get; }
    public double? CpuMillisecondsPerSecond { get; }
    public long? FirstPrivateBytes { get; }
    public long? LastPrivateBytes { get; }
    public long? MaximumObservedPrivateBytes { get; }
    public BrainOwnExtensionSkipReceipt? ExtensionSkip { get; }

    internal BrainOwnProcessOverhead WithoutExtensionSkip() => ExtensionSkip is null ? this :
        new(State, ObservationInterrupted, AttemptedCheckpoints, ValidCheckpoints, ElapsedSeconds, CpuMilliseconds,
            CpuMillisecondsPerSecond, FirstPrivateBytes, LastPrivateBytes, MaximumObservedPrivateBytes);
}

// The identity token exists only within an accepted call. Neither it nor absolute process/clock
// counters are retained, logged or exported. The source has no externally selected PID.
internal readonly record struct OwnProcessCounterReading(object Identity, long CpuTicks, long PrivateBytes, long? ReadTransferBytes = null, long? WriteTransferBytes = null);
internal interface IOwnProcessCounterSource : IDisposable
{
    OwnProcessCounterReading Read();
}
internal sealed class CurrentOptiProcessCounterSource(bool includeIo = false) : IOwnProcessCounterSource
{
    private readonly object _identity = new();
    public OwnProcessCounterReading Read()
    {
        var counters = ProcessMemoryNative.ReadOwnProcessCounters()
            ?? throw new InvalidOperationException("Current process counters unavailable.");
        // This optional read shares an existing checkpoint bracket. Failure does not erase the CPU/commit pair.
        (long ReadBytes, long WriteBytes)? io = null;
        if (includeIo)
            try { io = ProcessMemoryNative.ReadOwnProcessIoTransfers(); } catch (Exception) { }
        return new(_identity, counters.CpuTicks, counters.PrivateBytes, io?.ReadBytes, io?.WriteBytes);
    }
    public void Dispose() { } // GetCurrentProcess returns a pseudo handle; no handle is opened or closed.
}

/// <summary>One read at the beginning, at most one per accepted existing window, one at the end.
/// Used only on the accepted passive call, never as an independent timer, worker or admission check.</summary>
internal sealed class BrainOwnProcessRecorder : IDisposable
{
    private readonly TimeProvider _clock;
    private readonly TimeSpan _maximumDuration;
    private readonly int _maximumIntermediate;
    private readonly IOwnProcessCounterSource? _source;
    private record Point(long Timestamp, long Frequency, OwnProcessCounterReading Reading);
    private Point? _first, _previous;
    private long? _previousTimestamp;
    private long _maxPrivate;
    private int _attempted, _valid, _intermediate;
    private bool _inconsistent, _finished;
    private BrainOwnExtensionSkipReceipt? _actualSkip;

    internal BrainOwnProcessRecorder(TimeProvider clock, BrainObservationBudget budget, Func<IOwnProcessCounterSource> source)
    {
        (_clock, _maximumDuration, _maximumIntermediate) = (clock, budget.MaximumDuration, budget.MaximumWindows);
        // Optional observation failure must never interfere with the normal monitor.
        try { _source = source(); } catch (Exception) { }
        _first = Read();
    }

    private Point? Read()
    {
        _attempted++;
        if (_source is null) return null;
        try
        {
            long frequency = _clock.TimestampFrequency;
            long before = _clock.GetTimestamp();
            var value = _source.Read();
            long after = _clock.GetTimestamp();
            if (frequency <= 0 || _clock.TimestampFrequency != frequency ||
                _previous is { } prior && prior.Frequency != frequency ||
                after < before || _previousTimestamp is long last && before < last)
            { _inconsistent = true; return null; }
            _previousTimestamp = after;
            if (value.Identity is null || _previous is { } p &&
                (!ReferenceEquals(p.Reading.Identity, value.Identity) || value.CpuTicks < p.Reading.CpuTicks))
            { _inconsistent = true; return null; }
            // Avoid reporting a long, ambiguous paired read as a checkpoint. This is a
            // validation bound, not a promise that a platform call cannot block.
            var readElapsed = _clock.GetElapsedTime(before, after);
            if (value.CpuTicks < 0 || value.PrivateBytes <= 0 || readElapsed < TimeSpan.Zero ||
                readElapsed > TimeSpan.FromSeconds(1)) return null;
            var point = new Point(after, frequency, value);
            _previous = point;
            _maxPrivate = Math.Max(_maxPrivate, value.PrivateBytes);
            _valid++;
            return point;
        }
        catch (Exception) { return null; } // no raw exception, process identity or other data
    }

    internal BrainOwnWindowCpu? Checkpoint()
    {
        if (_finished || _intermediate >= _maximumIntermediate) return null;
        _intermediate++;
        var previous = _previous;
        var current = Read();
        if (_inconsistent || previous is not { } first || current is not { } last) return null;
        try
        {
            var elapsed = _clock.GetElapsedTime(first.Timestamp, last.Timestamp);
            if (elapsed < TimeSpan.FromMinutes(5) || elapsed > TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(10))) return null;
            var rate = TimeSpan.FromTicks(last.Reading.CpuTicks - first.Reading.CpuTicks).TotalMilliseconds / elapsed.TotalSeconds;
            if (!double.IsFinite(rate) || rate < 0) return null;
            if (first.Frequency != last.Frequency || _clock.TimestampFrequency != last.Frequency) return null;
            // Both counters must belong to a monotonic same-process pair. Unknown/reset never becomes zero.
            long? read = null, write = null;
            if (first.Reading.ReadTransferBytes is long fr && fr >= 0 && last.Reading.ReadTransferBytes is long lr && lr >= fr &&
                first.Reading.WriteTransferBytes is long fw && fw >= 0 && last.Reading.WriteTransferBytes is long lw && lw >= fw)
            { read = lr - fr; write = lw - fw; }
            return new(first.Timestamp, last.Timestamp, last.Frequency, rate, first.Reading.PrivateBytes, last.Reading.PrivateBytes, read, write);
        }
        catch (Exception) { return null; }
    }

    internal void RecordActualExtensionSkip(BrainOwnExtensionSkipReceipt receipt)
    {
        if (!_finished && _actualSkip is null) _actualSkip = receipt;
    }

    internal BrainOwnProcessOverhead Complete(BrainObservationResult run, bool cancelled)
    {
        // Only one terminal read; no retry or backfilling missing checkpoints.
        if (_finished) throw new InvalidOperationException("The own-process receipt is already closed.");
        _finished = true;
        var last = Read();
        bool interrupted = cancelled || run.CompletedWindows == 0 || run.Reason is
            BrainObservationReason.Cancelled or BrainObservationReason.TimedOut or
            BrainObservationReason.InvalidWindow or BrainObservationReason.ProviderUnavailable;
        // This is an independently accepted preceding-window decision, not a terminal
        // whole-process measurement. Retain even when the terminal read is unavailable,
        // but never after observation cancellation, inconsistent identity or owner drift.
        var skip = !interrupted && !_inconsistent && run.ExtensionApproved &&
            run.Reason == BrainObservationReason.OwnResourceBudgetReached && _actualSkip is { } accepted &&
            accepted.Matches(run.LastWindow) ? accepted : null;
        BrainOwnProcessOverhead Unavailable() =>
            new(BrainOwnProcessOverhead.ReceiptState.Unavailable, interrupted, _attempted, _valid, extensionSkip: skip);
        if (_inconsistent || _first is not { } first || last is null) return Unavailable();
        try
        {
            var elapsed = _clock.GetElapsedTime(first.Timestamp, last.Timestamp);
            if (elapsed < TimeSpan.FromMilliseconds(1) ||
                elapsed > _maximumDuration + TimeSpan.FromSeconds(5)) return Unavailable();
            var cpuMilliseconds = TimeSpan.FromTicks(last.Reading.CpuTicks - first.Reading.CpuTicks).TotalMilliseconds;
            var rate = cpuMilliseconds / elapsed.TotalSeconds;
            if (!double.IsFinite(rate) || rate < 0) return Unavailable();
            return new(interrupted ? BrainOwnProcessOverhead.ReceiptState.PartialObservation :
                BrainOwnProcessOverhead.ReceiptState.MeasuredEndpoints, interrupted, _attempted, _valid,
                Math.Round(elapsed.TotalSeconds, 3), Math.Round(cpuMilliseconds, 3), Math.Round(rate, 3),
                first.Reading.PrivateBytes, last.Reading.PrivateBytes, _maxPrivate, skip);
        }
        catch (Exception) { return Unavailable(); }
    }

    public void Dispose()
    {
        // No other process is opened; disposal is local housekeeping, not evidence that
        // a separate underlying passive probe has finished draining after cancellation.
        try { _source?.Dispose(); } catch (Exception) { }
    }
}
