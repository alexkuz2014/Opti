namespace Opti.Workflow.Monitoring;

// Own-process opportunity only. Inputs come from one accepted system poll, never
// reconstructed from separate peak values. Missing slots remain explicitly null.
internal sealed record PassiveMemoryPoll(double? PhysicalUsedPercent, double? CommitUsedPercent,
    double? PagesInputPerSecond, double? ReadOperationsPerSecond, double? ReadLatencyMilliseconds);
[Flags]
internal enum PassiveMemoryPressure { None = 0, PhysicalRead = 1, Commit = 2, IoOnly = 4 }
internal enum PassiveMemoryCacheKey { DerivedChart, DerivedPreview, DerivedSummary, DerivedIcon }
internal sealed record PassiveMemoryMinuteEvidence(int CoveredSlots, int PhysicalReadSlots,
    int CommitSlots, int IoOnlySlots, int CalmSlots);
internal sealed record PassiveMemoryReserveReceipt(PassiveMemoryPressure RepeatedPressure,
    bool SufficientCoverage, bool OptionalDiskWorkDeferred, long DroppedCachePayloadBytes,
    int CachePayloadBytes, bool SuppressedCache)
{
    // Dropped arrays indicate cache references removed, not OS resident/commit savings.
    // Same-clock copied receipts are not authentication; this prototype can only grant explicit help URL, no setting authority.
    internal TimeProvider? OwnerClock { get; init; }
    internal long? AcceptedTimestamp { get; init; }
    internal long? OwnerTimestampFrequency { get; init; }
    public bool CanClaimSystemMemoryReduction => false;
    public bool CanClaimGameBenefit => false;
    public bool CanModifyForeignApp => false;
}

/// <summary>Single-owner internal service for reproducible derived presentation buffers only.
/// No imported reports, primary state, user documents, journals, process handles or setting writes.
/// A product caller must supply real accepted five-second slots with a monotonic minute boundary.
/// This component is not a native collector or connected app adapter.</summary>
internal sealed class PassiveMemoryReserve(TimeProvider clock)
{
    internal const int SlotsPerMinute = 12, MinimumCoverage = 10, MinimumPatternSlots = 6;
    internal const int MaxEntryBytes = 1024 * 1024, MaxCacheBytes = 4 * MaxEntryBytes;
    private readonly Dictionary<PassiveMemoryCacheKey, byte[]> _cache = new(4);
    private readonly object _gate = new();
    private long? _lastSequence, _lastEnd, _lastNow, _frequency;
    private bool _clockInvalid;
    private PassiveMemoryPressure _previous;
    private int _calm, _bytes;
    private bool _suppressed, _defer;

    internal bool TryStoreDerived(PassiveMemoryCacheKey key, ReadOnlySpan<byte> payload)
    {
        lock (_gate)
        {
            if (_suppressed || !Enum.IsDefined(key) || payload.IsEmpty || payload.Length > MaxEntryBytes) return false;
            int old = _cache.TryGetValue(key, out var previous) ? previous.Length : 0;
            if (_bytes - old + payload.Length > MaxCacheBytes) return false;
            _cache[key] = payload.ToArray(); // exclusively owned cache copy, never retain caller's buffer
            _bytes = _bytes - old + payload.Length;
            return true;
        }
    }

    internal bool TryCopyDerived(PassiveMemoryCacheKey key, Span<byte> destination, out int bytes)
    {
        lock (_gate)
        {
            bytes = 0;
            if (_suppressed || !_cache.TryGetValue(key, out var payload) || destination.Length < payload.Length) return false;
            payload.AsSpan().CopyTo(destination);
            bytes = payload.Length; return true;
        }
    }

    // Coverage includes actual active read latency; zero operations with no latency is valid idle context.
    internal static PassiveMemoryMinuteEvidence Assess(IReadOnlyList<PassiveMemoryPoll?>? polls)
    {
        try { return AssessCore(polls); }
        catch (Exception ex) when (PassiveMemoryClock.IsInputFailure(ex)) { return new(0, 0, 0, 0, 0); }
    }

    private static PassiveMemoryMinuteEvidence AssessCore(IReadOnlyList<PassiveMemoryPoll?>? polls)
    {
        if (polls is null || polls.Count != SlotsPerMinute) return new(0, 0, 0, 0, 0);
        int covered = 0, physical = 0, commit = 0, io = 0, calm = 0;
        static bool Valid(double? value, double maximum = double.MaxValue) => value is double d && double.IsFinite(d) && d >= 0 && d <= maximum;
        for (int i = 0; i < SlotsPerMinute; i++)
        {
            var p = polls[i];
            if (p is null || !Valid(p.PhysicalUsedPercent, 100) || !Valid(p.CommitUsedPercent, 100) ||
                !Valid(p.PagesInputPerSecond) || !Valid(p.ReadOperationsPerSecond) ||
                (p.ReadOperationsPerSecond > 0 && !Valid(p.ReadLatencyMilliseconds)) ||
                (p.ReadLatencyMilliseconds is not null && !Valid(p.ReadLatencyMilliseconds))) continue;
            covered++;
            bool elevatedRead = p.ReadOperationsPerSecond > 0 && p.ReadLatencyMilliseconds >= 25;
            if (p.PhysicalUsedPercent >= 90 && p.PagesInputPerSecond > 0 && elevatedRead) physical++;
            if (p.CommitUsedPercent >= 92) commit++;
            if (p.PhysicalUsedPercent < 90 && p.CommitUsedPercent < 92 && p.PagesInputPerSecond == 0 && elevatedRead) io++;
            if (p.PhysicalUsedPercent < 85 && p.CommitUsedPercent < 85 && p.PagesInputPerSecond == 0 &&
                (p.ReadOperationsPerSecond == 0 || p.ReadLatencyMilliseconds < 15)) calm++;
        }
        return new(covered, physical, commit, io, calm);
    }

    // Caller owns a monotonically numbered, completed minute. Replayed/old/invalid/gapped
    // minutes never create a new opportunity; missing coverage never resumes optional work.
    internal PassiveMemoryReserveReceipt Observe(long sequence, long started, long ended, IReadOnlyList<PassiveMemoryPoll?>? polls)
    {
        lock (_gate)
        {
            try { return ObserveCore(sequence, started, ended, polls); }
            catch (Exception ex) when (PassiveMemoryClock.IsInputFailure(ex)) { return Unknown(); }
        }
    }

    private PassiveMemoryReserveReceipt ObserveCore(long sequence, long started, long ended, IReadOnlyList<PassiveMemoryPoll?>? polls)
    {
            if (_clockInvalid || clock is null) return Unknown();
            long frequency = clock.TimestampFrequency;
            if (frequency <= 0 || (_frequency.HasValue && _frequency.Value != frequency)) { _clockInvalid = true; return Unknown(); }
            _frequency = frequency;
            long now = clock.GetTimestamp();
            if (clock.TimestampFrequency != frequency) { _clockInvalid = true; return Unknown(); }
            if (now < 0 || (_lastNow.HasValue && now < _lastNow.Value)) return Unknown();
            _lastNow = now;
            // No raw timestamps retained beyond last accepted boundary; no wall-clock identity.
            if (sequence < 0 || (_lastSequence.HasValue && sequence <= _lastSequence.Value) ||
                started < 0 || ended < started || ended > now ||
                PassiveMemoryClock.Elapsed(started, ended, frequency) < TimeSpan.FromSeconds(55) ||
                PassiveMemoryClock.Elapsed(started, ended, frequency) > TimeSpan.FromSeconds(65) ||
                PassiveMemoryClock.Elapsed(ended, now, frequency) > TimeSpan.FromSeconds(5) ||
                (_lastEnd.HasValue && started < _lastEnd.Value)) return Unknown();
            bool adjacent = _lastSequence.HasValue && sequence - _lastSequence.Value == 1 &&
                PassiveMemoryClock.Elapsed(_lastEnd!.Value, started, frequency) <= TimeSpan.FromSeconds(5);
            if (!adjacent) { _previous = PassiveMemoryPressure.None; _calm = 0; }
            _lastSequence = sequence; _lastEnd = ended;
            var m = Assess(polls);
            if (clock.TimestampFrequency != frequency) { _clockInvalid = true; return Unknown(); }
            if (m.CoveredSlots < MinimumCoverage) return Unknown();
            var pressure = PassiveMemoryPressure.None;
            if (m.PhysicalReadSlots >= MinimumPatternSlots) pressure |= PassiveMemoryPressure.PhysicalRead;
            if (m.CommitSlots >= MinimumPatternSlots) pressure |= PassiveMemoryPressure.Commit;
            if (m.IoOnlySlots >= MinimumPatternSlots) pressure |= PassiveMemoryPressure.IoOnly;
            var repeated = pressure & _previous;
            _previous = pressure;
            long dropped = 0;
            if ((repeated & (PassiveMemoryPressure.PhysicalRead | PassiveMemoryPressure.Commit)) != 0)
            {
                _suppressed = true;
                dropped = _bytes;
                _cache.Clear(); // releases cache references; never forces GC or working-set trimming
                _bytes = 0;
            }
            if (repeated != PassiveMemoryPressure.None) _defer = true;
            if (pressure == PassiveMemoryPressure.None && m.CalmSlots >= MinimumCoverage)
            {
                if (++_calm >= 3) { _calm = 3; _suppressed = false; _defer = false; }
            }
            else _calm = 0;
            return new(repeated, true, _defer, dropped, _bytes, _suppressed) { OwnerClock = clock, AcceptedTimestamp = ended, OwnerTimestampFrequency = frequency };
    }

    private PassiveMemoryReserveReceipt Unknown()
    {
        _previous = PassiveMemoryPressure.None; _calm = 0;
        return new(PassiveMemoryPressure.None, false, _defer, 0, _bytes, _suppressed);
    }
}

// External cooperation is an explicit, fixed official help route rather than an arbitrary
// process command. The source does not prove Chrome is installed or read its settings.
internal enum PassiveMemoryChromeState { Ineligible, Offered, Declined, HelpLinkGranted, ReadbackUnknown, ObservedComparison }
internal sealed record PassiveMemoryChromeObservation(object Scope, DateTimeOffset CapturedAtUtc, long CapturedTimestamp, long CapturedFrequency,
    long PrivateResidentBytes, long PrivateCommitBytes, long PhysicalAvailableBytes, long CommitHeadroomBytes,
    int CoveredProcesses, int ExpectedProcesses, bool ExactChromeIdentity, bool ComparableActiveWorkload);
internal sealed record PassiveMemoryChromeComparison(PassiveMemoryChromeState State,
    long? PrivateResidentDelta = null, long? PrivateCommitDelta = null,
    long? PhysicalAvailableDelta = null, long? CommitHeadroomDelta = null)
{
    public bool SettingReadbackVerified => false; // no supported native Memory Saver readback
    public bool CanClaimCausalBenefit => false;
    public bool CanClaimGameBenefit => false;
    public bool CanModifyForeignApp => false;
}
internal sealed class PassiveMemoryChromeReview(TimeProvider clock)
{
    internal const string OfficialHelp = "https://support.google.com/chrome/answer/12929150";
    private const long GiB = 1024L * 1024L * 1024L;
    private PassiveMemoryChromeObservation? _before;
    private PassiveMemoryPressure _pressure;
    private PassiveMemoryClock.Sample _offered, _granted;
    private long? _frequency;
    private bool _clockInvalid;
    internal PassiveMemoryChromeState State { get; private set; }
    internal bool Offer(PassiveMemoryReserveReceipt? pressure, PassiveMemoryChromeObservation? before)
    {
        if (State != PassiveMemoryChromeState.Ineligible || pressure is null || before is null || !pressure.SufficientCoverage ||
            !ReferenceEquals(pressure.OwnerClock, clock) || pressure.AcceptedTimestamp is not long stamp ||
            !Sample(out var now) || pressure.OwnerTimestampFrequency != now.Frequency || !PassiveMemoryClock.Within(stamp, now.Timestamp, now.Frequency, TimeSpan.FromMinutes(1)) ||
            (pressure.RepeatedPressure & ~(PassiveMemoryPressure.PhysicalRead | PassiveMemoryPressure.Commit | PassiveMemoryPressure.IoOnly)) != 0 || !Fresh(before, now) ||
            !before.ExactChromeIdentity || !before.ComparableActiveWorkload ||
            !((pressure.RepeatedPressure.HasFlag(PassiveMemoryPressure.PhysicalRead) && before.PrivateResidentBytes >= 2 * GiB) ||
              (pressure.RepeatedPressure.HasFlag(PassiveMemoryPressure.Commit) && before.PrivateCommitBytes >= 2 * GiB))) return false;
        _before = before; _pressure = pressure.RepeatedPressure; _offered = now; State = PassiveMemoryChromeState.Offered; return true;
    }
    // Consent is for opening only this official help page. User retains control of actual
    // settings and app exclusions; no URL/page data, tab discard or arbitrary UI automation.
    internal string? GrantHelpLink(bool userConsented)
    {
        if (State != PassiveMemoryChromeState.Offered || _before is null) return null;
        if (!Sample(out var now) ||
            !PassiveMemoryClock.Aligned( _offered, now, TimeSpan.FromMinutes(1)) || !Fresh(_before, now))
        { State = PassiveMemoryChromeState.ReadbackUnknown; _before = null; return null; }
        if (!userConsented) { State = PassiveMemoryChromeState.Declined; _before = null; return null; }
        _granted = now; State = PassiveMemoryChromeState.HelpLinkGranted; return OfficialHelp;
    }
    // The user's attestation that active pages were excluded and they chose a change in
    // Chrome is NOT a machine setting readback. Only comparable measured deltas are returned.
    internal PassiveMemoryChromeComparison ObserveAfter(bool userConfirmedOwnChangeAndProtectedWork, PassiveMemoryChromeObservation? after)
    {
        if (State != PassiveMemoryChromeState.HelpLinkGranted || _before is not { } before) return new(PassiveMemoryChromeState.ReadbackUnknown);
        _before = null; State = PassiveMemoryChromeState.ReadbackUnknown;
        if (!userConfirmedOwnChangeAndProtectedWork || after is null || !Sample(out var now) ||
            !PassiveMemoryClock.Aligned( _granted, now, TimeSpan.FromMinutes(10)) || !Fresh(after, now) ||
            after.CapturedTimestamp <= _granted.Timestamp || after.CapturedAtUtc <= _granted.Utc ||
            !PassiveMemoryClock.Aligned( _granted, new(after.CapturedTimestamp, after.CapturedAtUtc, after.CapturedFrequency), TimeSpan.FromMinutes(10)) ||
            !ReferenceEquals(before.Scope, after.Scope) || !after.ExactChromeIdentity || !after.ComparableActiveWorkload ||
            (_pressure & (PassiveMemoryPressure.PhysicalRead | PassiveMemoryPressure.Commit)) == 0)
            return new(State);
        State = PassiveMemoryChromeState.ObservedComparison;
        return new(State, after.PrivateResidentBytes-before.PrivateResidentBytes, after.PrivateCommitBytes-before.PrivateCommitBytes,
            after.PhysicalAvailableBytes-before.PhysicalAvailableBytes, after.CommitHeadroomBytes-before.CommitHeadroomBytes);
    }
    private bool Sample(out PassiveMemoryClock.Sample now)
    {
        now = default;
        if (_clockInvalid || !PassiveMemoryClock.TrySample(clock, out now)) return false;
        if (_frequency.HasValue && _frequency.Value != now.Frequency) { _clockInvalid = true; return false; }
        _frequency = now.Frequency;
        return true;
    }
    private bool Fresh(PassiveMemoryChromeObservation o, PassiveMemoryClock.Sample now)
    {
        const long MaxBytes = 1L << 50; // reject impossible/unbounded arithmetic
        return o.Scope is not null && o.CapturedAtUtc.Offset == TimeSpan.Zero && PassiveMemoryClock.Aligned( new(o.CapturedTimestamp, o.CapturedAtUtc, o.CapturedFrequency), now, TimeSpan.FromMinutes(1)) &&
            o.CoveredProcesses == o.ExpectedProcesses && o.ExpectedProcesses is > 0 and <= 4096 &&
            o.PrivateResidentBytes is >= 0 and <= MaxBytes && o.PrivateCommitBytes is >= 0 and <= MaxBytes &&
            o.PhysicalAvailableBytes is >= 0 and <= MaxBytes && o.CommitHeadroomBytes is >= 0 and <= MaxBytes;
    }
}

// One clock for the bounded review; UTC is required for measurement ordering, but
// monotonic time limits authority. A wall clock jump/regression is not elapsed time.
internal static class PassiveMemoryClock
{
    internal readonly record struct Sample(long Timestamp, DateTimeOffset Utc, long Frequency);
    internal static bool IsInputFailure(Exception e) => e is ArgumentException or InvalidOperationException or
        IndexOutOfRangeException or NullReferenceException or NotSupportedException or ArithmeticException;
    internal static bool TrySample(TimeProvider? clock, out Sample sample)
    {
        sample = default;
        try
        {
            if (clock is null) return false;
            long frequency = clock.TimestampFrequency;
            if (frequency <= 0) return false;
            long timestamp = clock.GetTimestamp(); var utc = clock.GetUtcNow();
            if (clock.TimestampFrequency != frequency || timestamp < 0 || utc.Offset != TimeSpan.Zero || utc == default) return false;
            sample = new(timestamp, utc, frequency); return true;
        }
        catch (Exception ex) when (IsInputFailure(ex)) { return false; }
    }
    // Use only the captured frequency, never TimeProvider.GetElapsedTime, which would
    // reread a potentially changed frequency and reinterpret older clock samples.
    internal static TimeSpan Elapsed(long from, long to, long frequency)
    {
        if (frequency <= 0 || from < 0 || to < from) throw new ArgumentOutOfRangeException();
        decimal ticks = (decimal)(to-from) * TimeSpan.TicksPerSecond / frequency;
        if (ticks > long.MaxValue) throw new OverflowException();
        return TimeSpan.FromTicks((long)ticks);
    }
    internal static bool Within(long from, long to, long frequency, TimeSpan maximum)
    {
        try { return Elapsed(from,to,frequency) <= maximum; }
        catch (Exception ex) when (IsInputFailure(ex)) { return false; }
    }
    internal static bool Aligned(Sample from, Sample to, TimeSpan maximum)
    {
        try
        {
            if (from.Utc.Offset != TimeSpan.Zero || from.Utc == default || to.Utc.Offset != TimeSpan.Zero || to.Utc < from.Utc ||
                from.Frequency != to.Frequency || !Within(from.Timestamp, to.Timestamp, from.Frequency, maximum)) return false;
            var elapsed = Elapsed(from.Timestamp, to.Timestamp, from.Frequency); var wall = to.Utc-from.Utc;
            return wall <= maximum && (wall-elapsed).Duration() <= TimeSpan.FromSeconds(2);
        }
        catch (Exception ex) when (IsInputFailure(ex)) { return false; }
    }
}
