using System.Text.Json.Serialization;
using Opti.Native;
using Opti.Workflow.Game;

namespace Opti.Workflow.Monitoring;

public enum BrainGameEligibilityState { NotObserved, Unavailable, NoCandidate, CandidateObserved, UnconfirmedWindow, Cancelled }
public enum BrainGameEligibilityRole { Paint, Photos }

/// <summary>Read-only, pre-change evidence near accepted passive Brain polls. The native source's
/// system/game/background CPU counters are taken together independently of the passive sample.
/// This is neither a verified frame/render target nor protected-workload or effect evidence.</summary>
public sealed record BrainGameEligibilityReceipt(
    BrainGameEligibilityState State, int PlannedSlots, int ObservedPassiveSlots, int CpuCoveredPassiveSlots,
    int AttemptedNativeReads, int ValidNativeSnapshots, int UnavailableNativeReads, int DiscardedNativeReads,
    int OverlapSkippedSlots, BrainGameEligibilityRole? CandidateRole = null, int? ConsecutivePressureIntervals = null,
    double? MinimumTotalCpuPercent = null, double? MinimumBackgroundShareOfTotalCpuPercent = null)
{
    public bool CanAuthorizeAction => false;
    public bool CanMeasurePerformanceEffect => false;
    public bool ProtectedWorkloadQualityKnown => false;
}

/// <summary>Local one-use identity for a later explicit fresh review, never a write capability.
/// No public identity, serialization, or process actions. Lazily expires on access; the owning
/// review context must dispose it when leaving that context. Owner cancellation clears it immediately.</summary>
internal sealed class BrainGameEligibilityReviewCapability : IDisposable
{
    internal static readonly TimeSpan ReviewLifetime = TimeSpan.FromSeconds(10);
    private sealed record Identity(ForegroundGame Game, BackgroundFocusProcess Target);
    private Identity? _identity;
    private readonly TimeProvider _clock;
    private readonly long _observedAt;
    private readonly CancellationToken _ownerToken, _runToken;
    private readonly CancellationTokenRegistration _ownerRegistration, _runRegistration;

    internal BrainGameEligibilityReviewCapability(GamePressure pressure, TimeProvider clock, long observedAt, CancellationToken runToken, CancellationToken ownerToken)
    {
        _identity = new(pressure.Game, pressure.Target);
        _clock = clock; _observedAt = observedAt; _ownerToken = ownerToken; _runToken = runToken;
        _ownerRegistration = ownerToken.Register(static state => ((BrainGameEligibilityReviewCapability)state!).Invalidate(), this);
        _runRegistration = runToken.Register(static state => ((BrainGameEligibilityReviewCapability)state!).Invalidate(), this);
    }

    // One retrieval for review only. The later port must obtain and revalidate the exact living
    // foreground/game and background instance under fresh consent; this observation grants no rights.
    internal bool TryTakeForReview(out ForegroundGame game, out BackgroundFocusProcess target)
    {
        game = default; target = default;
        var identity = Interlocked.Exchange(ref _identity, null);
        var age = _clock.GetElapsedTime(_observedAt, _clock.GetTimestamp());
        _ownerRegistration.Dispose(); _runRegistration.Dispose();
        if (identity is null || Cancelled || age < TimeSpan.Zero || age > ReviewLifetime) return false;
        game = identity.Game; target = identity.Target;
        return !Cancelled || Clear(ref game, ref target);
    }

    private bool Cancelled => _ownerToken.IsCancellationRequested || _runToken.IsCancellationRequested;
    private static bool Clear(ref ForegroundGame game, ref BackgroundFocusProcess target)
    { game = default; target = default; return false; }
    private void Invalidate() => Interlocked.Exchange(ref _identity, null);
    public void Dispose() { Invalidate(); _ownerRegistration.Dispose(); _runRegistration.Dispose(); }
    public override string ToString() => "Read-only eligibility review (no action authority)";
}

internal sealed record BrainGameEligibilityOutcome(BrainGameEligibilityReceipt Receipt,
    [property: JsonIgnore] BrainGameEligibilityReviewCapability? Candidate = null);

/// <summary>Optional one-in-flight read lane driven ONLY by already attempted passive Brain slots.
/// No extra timer, queue/catch-up, native frame or action port. Never waits for a source on the poll.
/// A blocked read retains the process-wide lease through actual completion, even after cancellation.
/// One observer is owned by a single Brain runner; terminal release requires its exact accepted window.</summary>
internal sealed class BrainGameEligibilityObserver(TimeProvider clock, IProcessControl source,
    CancellationToken runToken, CancellationToken ownerToken) : IDisposable
{
    internal static readonly TimeSpan ReadBudget = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan SourceClockTolerance = TimeSpan.FromMilliseconds(500);
    internal const int PlannedSlots = 60;
    // Do not widen known-name recognition to arbitrary paths/configured executable names. This is
    // only foreground recognition, never authority over a process/barrier service.
    private static readonly HashSet<string> KnownGames = new(BackgroundThrottler.KnownGames, StringComparer.OrdinalIgnoreCase);
    private static int _nativeInFlight;

    internal sealed record Window(long StartedAt);
    private enum ReadState { Valid, Unavailable, Discarded }
    private sealed record Acquisition(ReadState State, GameCpuSnapshot? Sample, long CompletedAt);
    private sealed record Pending(int Slot, Task<Acquisition> Task);
    // Outer Brain timeout/cancellation may retire a window while its passive child is still
    // completing. Serialize only short ownership/bookkeeping, never the native acquisition.
    private readonly object _gate = new();
    private readonly GameCpuMonitor _cpu = new();
    private readonly CancellationTokenSource _stop = new();
    private Window? _active;
    private Pending? _pending;
    private MonitoringResult? _recordedResult, _confirmedResult;
    private BrainGameEligibilityReceipt? _recordedReceipt;
    private GamePressure? _pressure, _sealedPressure;
    private TimeSpan? _previousSourceAt;
    private long? _previousCompletedAt;
    private long _sealedAt;
    private int _lastSlot = -1, _lastValidSlot = -1, _observed, _cpuCovered, _attempted, _valid, _unavailable, _discarded, _overlap;
    private bool _invalidWindow, _completed, _disposed;

    private bool Cancelled => _disposed || runToken.IsCancellationRequested || ownerToken.IsCancellationRequested;
    internal Task? PendingRead { get { lock (_gate) return _pending?.Task; } } // deterministic tests only

    internal Window BeginWindow(long startedAt)
    { lock (_gate) return BeginWindowCore(startedAt); }

    private Window BeginWindowCore(long startedAt)
    {
        if (_completed || _disposed) throw new InvalidOperationException("The read-only observation is terminal.");
        _pending = null; // previous native task (if blocked) owns its global lease until it really exits
        ResetContinuity();
        _recordedResult = _confirmedResult = null; _recordedReceipt = null; _sealedPressure = null;
        _lastSlot = -1; _observed = _cpuCovered = _attempted = _valid = _unavailable = _discarded = _overlap = 0;
        _invalidWindow = false;
        return _active = new Window(startedAt);
    }

    internal void ObserveAcceptedSlot(Window window, int slot, MonitoringSample passive, long completedAt)
    { lock (_gate) ObserveAcceptedSlotCore(window, slot, passive, completedAt); }

    private void ObserveAcceptedSlotCore(Window window, int slot, MonitoringSample passive, long completedAt)
    {
        if (_completed || Cancelled || !ReferenceEquals(window, _active) || _recordedResult is not null || _invalidWindow) return;
        if (slot <= _lastSlot || slot is < 0 or >= PlannedSlots) { _invalidWindow = true; DropPending(); ResetContinuity(); return; }
        bool adjacent = _lastSlot + 1 == slot;
        if (!adjacent) { DropPending(); ResetContinuity(); }
        else HarvestPending();
        _lastSlot = slot; _observed++;
        var reading = passive[MonitoringMetric.CpuPercent];
        // The source is independent of PDH; a missing passive CPU poll is not accepted cadence.
        if (!WithinSlot(window, slot, completedAt) || reading.Availability != MonitoringAvailability.Available ||
            reading.Value is not double cpu || !MetricAccumulator.IsValidValue(MonitoringMetric.CpuPercent, cpu))
        { ResetContinuity(); return; }
        _cpuCovered++;
        if (Interlocked.CompareExchange(ref _nativeInFlight, 1, 0) != 0)
        { _overlap++; ResetContinuity(); return; }
        _attempted++;
        try
        {
            // Every setup operation after acquiring the process-wide gate is protected by
            // the failure path, including token access. Dispose cannot race this short block.
            var stopToken = _stop.Token;
            _pending = new(slot, Task.Run(() =>
            {
                try { return Acquire(window, slot, completedAt, stopToken); }
                catch (Exception) { return new Acquisition(ReadState.Unavailable, null, completedAt); }
                finally { Volatile.Write(ref _nativeInFlight, 0); }
            }, CancellationToken.None));
        }
        catch (Exception)
        {
            Volatile.Write(ref _nativeInFlight, 0);
            _pending = null; _unavailable++; ResetContinuity();
        }
    }

    private Acquisition Acquire(Window window, int slot, long acceptedAt, CancellationToken stopToken)
    {
        bool Stopped() => stopToken.IsCancellationRequested || runToken.IsCancellationRequested || ownerToken.IsCancellationRequested;
        var start = clock.GetTimestamp();
        if (Stopped() || !WithinBudget(acceptedAt, start) || !WithinSlot(window, slot, start))
            return new(ReadState.Discarded, null, start);
        GameCpuSnapshot? sample;
        try { sample = GameCpuMonitor.Sample(source, KnownGames.Contains, includeTargets: true); }
        catch (Exception) { sample = null; } // optional acquisition never propagates native failures
        if (sample is not null && sample.Background.Count <= 32)
            sample = sample with { Background = Array.AsReadOnly(sample.Background.ToArray()) };
        else sample = null;
        var end = clock.GetTimestamp();
        if (Stopped() || !WithinBudget(start, end) || !WithinBudget(acceptedAt, end) || !WithinSlot(window, slot, end))
            return new(ReadState.Discarded, null, end);
        // Existing native implementation bounds its candidates; recheck the boundary for all adapters.
        if (sample is null || sample.Background.Count > 32) return new(ReadState.Unavailable, null, end);
        return new(ReadState.Valid, sample, end);
    }

    private bool WithinBudget(long start, long end) =>
        clock.GetElapsedTime(start, end) is var elapsed && elapsed >= TimeSpan.Zero && elapsed <= ReadBudget;

    private bool WithinSlot(Window window, int slot, long at)
    {
        var elapsed = clock.GetElapsedTime(window.StartedAt, at);
        var due = MonitoringRunner.Interval * slot;
        return elapsed >= due && elapsed < due + MonitoringRunner.Interval;
    }

    private void DropPending()
    {
        if (_pending is not null) { _pending = null; _discarded++; }
    }

    private void HarvestPending()
    {
        var pending = _pending; _pending = null;
        if (pending is null) { ResetContinuity(); return; }
        if (!pending.Task.IsCompletedSuccessfully)
        { _discarded++; ResetContinuity(); return; } // no wait, no retry or late resurrection
        var result = pending.Task.Result;
        if (result.State != ReadState.Valid || result.Sample is not { } sample)
        {
            if (result.State == ReadState.Discarded) _discarded++; else _unavailable++;
            ResetContinuity(); return;
        }
        _valid++;
        if (_lastValidSlot != pending.Slot - 1 ||
            (_previousSourceAt is { } previous && _previousCompletedAt is { } previousCompleted &&
             Math.Abs((sample.At - previous).TotalSeconds - clock.GetElapsedTime(previousCompleted, result.CompletedAt).TotalSeconds) > SourceClockTolerance.TotalSeconds))
            ResetContinuity();
        _pressure = _cpu.Observe(sample, KnownGames.Contains);
        _lastValidSlot = pending.Slot;
        _previousSourceAt = sample.At; _previousCompletedAt = result.CompletedAt;
    }

    private void ResetContinuity()
    {
        _cpu.Reset(); _pressure = null; _lastValidSlot = -1;
        _previousSourceAt = null; _previousCompletedAt = null;
    }

    private static BrainGameEligibilityReceipt Empty(BrainGameEligibilityState state) => new(state, PlannedSlots, 0, 0, 0, 0, 0, 0, 0);
    private BrainGameEligibilityReceipt Snapshot(BrainGameEligibilityState state, GamePressure? candidate = null) =>
        new(state, PlannedSlots, _observed, _cpuCovered, _attempted, _valid, _unavailable, _discarded, _overlap,
            candidate?.Target.App switch
            {
                BackgroundFocusApp.Paint => BrainGameEligibilityRole.Paint,
                BackgroundFocusApp.Photos => BrainGameEligibilityRole.Photos,
                _ => null
            }, candidate?.Evidence.Intervals, candidate?.Evidence.MinimumTotalPercent, candidate?.Evidence.MinimumAppPercent);

    internal void RecordWindowResult(Window window, MonitoringResult result)
    { lock (_gate) RecordWindowResultCore(window, result); }

    private void RecordWindowResultCore(Window window, MonitoringResult result)
    {
        if (_disposed || _completed || !ReferenceEquals(window, _active) || _recordedResult is not null) return;
        _recordedResult = result;
        if (Cancelled || result.Cancelled || _invalidWindow || result.Duration != MonitoringDuration.Minutes5 ||
            result.SamplingInterval != MonitoringRunner.Interval || result.ExpectedSamples != PlannedSlots ||
            result.AttemptedSamples != _observed || result.SkippedSamples != PlannedSlots - _observed ||
            result.Elapsed < TimeSpan.FromMinutes(5))
        {
            DropPending(); ResetContinuity();
            _recordedReceipt = Empty(Cancelled || result.Cancelled ? BrainGameEligibilityState.Cancelled : BrainGameEligibilityState.UnconfirmedWindow);
            return;
        }
        HarvestPending();
        // Historical pressure alone is not actionable eligibility. Latest planned slot must be
        // valid and qualify on the exact same target/foreground after a consecutive run.
        if (_lastSlot == PlannedSlots - 1 && _lastValidSlot == _lastSlot && _pressure is { } pressure &&
            _previousCompletedAt is long observedAt && Fresh(observedAt))
        {
            _sealedPressure = pressure; _sealedAt = observedAt;
            _recordedReceipt = Snapshot(BrainGameEligibilityState.CandidateObserved, pressure);
        }
        else _recordedReceipt = Snapshot(_valid == 0 ? BrainGameEligibilityState.Unavailable : BrainGameEligibilityState.NoCandidate);
        ResetContinuity();
    }

    internal void ConfirmAcceptedWindow(MonitoringResult result)
    {
        lock (_gate)
            if (!_disposed && !_completed && ReferenceEquals(result, _recordedResult)) _confirmedResult = result;
    }

    private bool Fresh(long observedAt) => clock.GetElapsedTime(observedAt, clock.GetTimestamp()) is var age &&
        age >= TimeSpan.Zero && age <= BrainGameEligibilityReviewCapability.ReviewLifetime;

    internal BrainGameEligibilityOutcome Complete(BrainObservationResult run)
    { lock (_gate) return CompleteCore(run); }

    private BrainGameEligibilityOutcome CompleteCore(BrainObservationResult run)
    {
        if (_completed) return new(Empty(BrainGameEligibilityState.NotObserved));
        _completed = true;
        var pressure = _sealedPressure; _sealedPressure = null;
        DropPending(); ResetContinuity();
        if (Cancelled || run.Reason == BrainObservationReason.Cancelled)
            return new(Empty(BrainGameEligibilityState.Cancelled));
        if (_recordedReceipt is not { } receipt || _confirmedResult is null || !ReferenceEquals(_confirmedResult, run.LastWindow) ||
            !run.AllowsCurrentConfigurationReview)
            return new(Empty(BrainGameEligibilityState.UnconfirmedWindow));
        if (receipt.State != BrainGameEligibilityState.CandidateObserved || pressure is null) return new(receipt);
        if (!Fresh(_sealedAt)) return new(Snapshot(BrainGameEligibilityState.NoCandidate));
        return new(receipt, new BrainGameEligibilityReviewCapability(pressure, clock, _sealedAt, runToken, ownerToken));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true; _stop.Cancel(); _stop.Dispose();
            DropPending(); ResetContinuity(); _sealedPressure = null; _active = null;
        }
        // A running native call retains the separate static gate until its own finally.
    }
}
