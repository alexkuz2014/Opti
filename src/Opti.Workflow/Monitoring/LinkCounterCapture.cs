using System.Net.NetworkInformation;

namespace Opti.Workflow.Monitoring;

// The same local managed Windows interface read used by the existing byte counters.
// No packets, addresses, routes, names or hardware identifiers are queried for this source.
internal enum LinkCounterState { Unknown, Unavailable, Failed, Captured }
internal readonly record struct LinkCounters(long InErrors, long OutErrors, long InDiscards, long OutDiscards)
{
    internal bool Valid => InErrors >= 0 && OutErrors >= 0 && InDiscards >= 0 && OutDiscards >= 0;
    internal bool MonotoneSince(LinkCounters previous) => InErrors >= previous.InErrors && OutErrors >= previous.OutErrors &&
        InDiscards >= previous.InDiscards && OutDiscards >= previous.OutDiscards;
    internal LinkCounters Delta(LinkCounters previous) => new(InErrors - previous.InErrors, OutErrors - previous.OutErrors,
        InDiscards - previous.InDiscards, OutDiscards - previous.OutDiscards);
    internal LinkCounters Maximum(LinkCounters other) => new(Math.Max(InErrors, other.InErrors), Math.Max(OutErrors, other.OutErrors),
        Math.Max(InDiscards, other.InDiscards), Math.Max(OutDiscards, other.OutDiscards));
}

// This class never leaves an internal sample or the accumulator. The ephemeral managed ID
// is a continuity approximation, not a native interface GUID/lifetime proof.
internal sealed class LinkCounterSample
{
    internal const int MaximumInterfaces = 512;
    internal LinkCounterState State { get; }
    internal long Started { get; }
    internal long Ended { get; }
    internal long Frequency { get; }
    private readonly Dictionary<string, LinkCounters> _rows;

    private LinkCounterSample(LinkCounterState state, long started = 0, long ended = 0, long frequency = 0,
        Dictionary<string, LinkCounters>? rows = null)
    {
        State = state; Started = started; Ended = ended; Frequency = frequency;
        _rows = rows ?? new(StringComparer.OrdinalIgnoreCase);
    }

    internal static LinkCounterSample Unknown { get; } = new(LinkCounterState.Unknown);
    internal static LinkCounterSample Unavailable { get; } = new(LinkCounterState.Unavailable);
    internal static LinkCounterSample Failed { get; } = new(LinkCounterState.Failed);

    private static bool ValidReadWindow(long started, long ended, long frequency) =>
        frequency > 0 && started >= 0 && ended >= started && ((decimal)ended - started) / frequency <= 1;

    private static bool ValidRow(string key, LinkCounters counter) =>
        !string.IsNullOrEmpty(key) && key.Length <= 512 && counter.Valid;

    // Used by the live, single-owner enumeration. No mutable dictionary is exposed to
    // the caller, so ownership can move into the immutable sample instead of cloning
    // all ephemeral interface rows at every poll. Invalid input poisons this capture.
    internal sealed class OwnedCapture
    {
        private Dictionary<string, LinkCounters>? _rows = new(StringComparer.OrdinalIgnoreCase);
        private bool _invalid;

        internal void Add(string key, LinkCounters counter)
        {
            if (_rows is not { } rows || _invalid) return;
            if (rows.Count >= MaximumInterfaces || !ValidRow(key, counter) || !rows.TryAdd(key, counter))
            {
                _invalid = true;
                rows.Clear();
            }
        }

        internal LinkCounterSample Complete(long started, long ended, long frequency)
        {
            var rows = _rows;
            _rows = null; // one transfer; no subsequent Add can alter an accepted sample
            if (rows is null || _invalid || !ValidReadWindow(started, ended, frequency)) return Unknown;
            if (rows.Count == 0) return Unavailable;
            return new(LinkCounterState.Captured, started, ended, frequency, rows);
        }
    }

    // Defensive copy remains for caller-owned input (fixtures/import-independent helpers).
    internal static LinkCounterSample Capture(Dictionary<string, LinkCounters> rows, long started, long ended, long frequency)
    {
        // The same bounded read window as the existing byte-counter enumeration.
        if (!ValidReadWindow(started, ended, frequency) || rows.Count > MaximumInterfaces)
            return Unknown;
        if (rows.Count == 0) return Unavailable;
        var copy = new Dictionary<string, LinkCounters>(rows.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, counter) in rows)
            if (!ValidRow(key, counter) || !copy.TryAdd(key, counter))
                return Unknown;
        return new(LinkCounterState.Captured, started, ended, frequency, copy);
    }

    internal bool TryCompare(LinkCounterSample previous, out LinkCounters largest)
    {
        largest = default;
        if (State != LinkCounterState.Captured || previous.State != LinkCounterState.Captured ||
            Frequency != previous.Frequency || Started <= previous.Ended || _rows.Count != previous._rows.Count)
            return false;
        decimal seconds = ((decimal)Ended - previous.Ended) / Frequency;
        if (seconds < 1 || seconds > 10) return false;
        // Never compare across an adapter-set change, reset, invalid data or time gap. Even
        // equal IDs/counters cannot eliminate ABA or prove a continuous physical path.
        foreach (var (key, current) in _rows)
        {
            if (!previous._rows.TryGetValue(key, out var old) || !current.MonotoneSince(old))
            { largest = default; return false; }
            largest = largest.Maximum(current.Delta(old));
        }
        // Per-field largest single-interface increment, not a sum (virtual/physical overlap).
        return true;
    }

    internal static (LinkCounterState State, LinkCounters Counters) Read(Func<LinkCounters> read) =>
        Read(read, static callback => callback());

    private static (LinkCounterState State, LinkCounters Counters) Read<T>(T state, Func<T, LinkCounters> read)
    {
        try
        {
            var counters = read(state);
            return counters.Valid ? (LinkCounterState.Captured, counters) : (LinkCounterState.Unknown, default);
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException or
            NotImplementedException or EntryPointNotFoundException or DllNotFoundException)
        { return (LinkCounterState.Unavailable, default); }
        catch (Exception) { return (LinkCounterState.Failed, default); }
    }

    internal static (LinkCounterState State, LinkCounters Counters) Read(IPInterfaceStatistics statistics) =>
        Read(statistics, static stats => new(stats.IncomingPacketsWithErrors, stats.OutgoingPacketsWithErrors,
            stats.IncomingPacketsDiscarded, stats.OutgoingPacketsDiscarded));
}

/// <summary>Fixed-size aggregate of local interface counter increments, no adapter identity or raw rows.</summary>
public sealed record LinkCounterSlotSummary(int CapturedSamples, int UnknownSamples, int UnavailableSamples,
    int FailedSamples, int ComparablePairs, int ErrorIncreasePairs, int DiscardIncreasePairs,
    long? LargestInErrors, long? LargestOutErrors, long? LargestInDiscards, long? LargestOutDiscards);

internal sealed class LinkCounterAccumulator
{
    private bool _recorded;
    private int _captured, _unknown, _unavailable, _failed, _pairs, _errors, _discards;
    private int _previousSlot = -2;
    private LinkCounterSample? _previous;
    private LinkCounters _largest;

    internal void Record(int slot, LinkCounterSample? sample)
    {
        _recorded |= sample is not null;
        switch (sample?.State)
        {
            case LinkCounterState.Captured:
                _captured++;
                if (slot == _previousSlot + 1 && _previous is not null && sample.TryCompare(_previous, out var delta))
                {
                    _pairs++;
                    if (delta.InErrors > 0 || delta.OutErrors > 0) _errors++;
                    if (delta.InDiscards > 0 || delta.OutDiscards > 0) _discards++;
                    _largest = _largest.Maximum(delta);
                }
                break;
            case LinkCounterState.Unavailable: _unavailable++; break;
            case LinkCounterState.Failed: _failed++; break;
            default: _unknown++; break;
        }
        // Only adjacent accepted slots may establish a pair. Late or skipped slots
        // never contribute a hidden baseline, including across five-minute windows.
        _previous = sample?.State == LinkCounterState.Captured ? sample : null;
        _previousSlot = slot;
    }

    internal LinkCounterSlotSummary? Snapshot()
    {
        var summary = _recorded ? new LinkCounterSlotSummary(_captured, _unknown, _unavailable, _failed,
            _pairs, _errors, _discards, _pairs == 0 ? null : _largest.InErrors,
            _pairs == 0 ? null : _largest.OutErrors, _pairs == 0 ? null : _largest.InDiscards,
            _pairs == 0 ? null : _largest.OutDiscards) : null;
        _previous = null; // no raw baseline retained by the result
        return summary;
    }
}

