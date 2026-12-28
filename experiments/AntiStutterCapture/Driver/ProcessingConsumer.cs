namespace Opti.AntiStutterCapture.Experimental;

// A processing handle is a different kind of handle from the StartTrace controller ID.
internal sealed record ProcessingIdentity(ulong Handle, Guid AttemptId)
{
    public bool IsValidFor(SessionIdentity owner, Guid attempt) => Handle is not (0 or ulong.MaxValue)
        && Handle != owner.Handle && AttemptId == attempt && attempt != Guid.Empty;
}
internal enum ConsumerOpenState { NotAttempted, Opened, Denied, Unavailable, Unconfirmed }
internal enum ConsumerCloseState { NotAttempted, Closed, ClosePending, Failed, Unconfirmed }
internal enum ConsumerReadEnd { Unreported, Exhausted, Cancelled, Faulted }
internal enum ConsumerLifecycleState { Refused, Partial, SyntheticLifecycleComplete }
[Flags]
internal enum ConsumerIssue
{
    None = 0, InvalidRequest = 1, UnverifiedControl = 2, AlreadyUsed = 4, Cancelled = 8,
    OpenUnconfirmed = 16, BindingUnverified = 32, CloseUnconfirmed = 64, DrainUnconfirmed = 128,
    ControllerStopUnconfirmed = 256, ReadEndedEarly = 512, Deadline = 1024, ReaderFault = 2048,
    ForeignHeader = 4096, InvalidHeader = 8192, InputLimit = 16384, TimelineUnknown = 32768,
    ClockMismatch = 65536, LossUnknown = 131072, LossReported = 262144, NoEligibleHeaders = 524288,
    LateCallbacksSuppressed = 1048576,
}

/// <summary>Independent binding supplied only by the synthetic port. Never construct this from a reusable logger name.</summary>
internal sealed record FixtureBindingProof(ProcessingIdentity Processing, SessionIdentity Controller, ConsumerRequest Request);
internal sealed record ConsumerOpenReply(ConsumerOpenState State, ProcessingIdentity? Processing = null, FixtureBindingProof? Binding = null);
internal sealed record ConsumerReadReply(ConsumerReadEnd End, Confirmation Drain, long? ConsumerDrops = null);
internal sealed record OwnedControllerStop(SessionIdentity Controller, StopReply Result);
internal readonly record struct FixtureReaderClock(int Domain, long Frequency)
{
    public bool IsValid => Domain > 0 && Frequency > 0;
}
internal readonly record struct FixtureReaderRange(FixtureReaderClock Clock, long StartTick, long EndTick)
{
    public bool IsValid => Clock.IsValid && StartTick >= 0 && EndTick > StartTick;
}
internal sealed record ConsumerRequest(CaptureRequest Capture, byte FixtureEventVersion, ulong? SelectedStreamToken = null, FixtureReaderRange? Range = null)
{
    public bool IsValid => Capture is { IsValid: true } && (SelectedStreamToken is null or > 0) && (Range is null || Range.Value.IsValid);
}
// There are no text/process paths, payload bytes, stack/argument fields or actual native pointers in this contract.
internal sealed record FixturePresentHeader(ProcessingIdentity Processing, TargetInstance? Target, Guid Provider, ushort EventId,
    byte? Version, int PayloadLength, ulong? StreamToken = null, FixtureReaderClock? Clock = null, long? Tick = null, long? Sequence = null);

/// <summary>Transient fixture-only type for future FramePacingIngress mapping; no payload, handle, title or serialized report.</summary>
internal sealed record QualifiedFixturePresent(TargetInstance Target, ulong StreamToken, FixtureReaderClock Clock, long Tick, long Sequence);
internal static class FixturePresentProjection
{
    // The calling consumer has already verified the fixture binding before invoking the ingress.
    // No browser/native source can mint this proof and unknown chronology never becomes a normalized observation.
    public static QualifiedFixturePresent? TryProject(SessionIdentity expectedOwner, ProcessingIdentity expectedProcessing, FixtureBindingProof binding,
        ConsumerRequest request, FixturePresentHeader header)
    {
        if (binding is not { Controller: { IsValid: true } owner, Processing: { } processing } || owner != expectedOwner
            || processing != expectedProcessing || binding.Request != request || request is not { IsValid: true } || header is null
            || !processing.IsValidFor(owner, expectedProcessing.AttemptId)
            || header.Processing != binding.Processing || header.Target != request.Capture.Target
            || header.Provider != DxgiProviderFilters.Provider || header.EventId != DxgiProviderFilters.PresentStart
            || header.Version != request.FixtureEventVersion || header.PayloadLength is < 0 or > 65_536
            || request.SelectedStreamToken is not > 0 || header.StreamToken != request.SelectedStreamToken
            || request.Range is not { IsValid: true } range || header.Clock != range.Clock
            || header.Tick is not long tick || tick < range.StartTick || tick >= range.EndTick
            || header.Sequence is not >= 0) return null;
        return new(request.Capture.Target, request.SelectedStreamToken.Value, range.Clock, tick, header.Sequence.Value);
    }
}
internal sealed record ConsumerReceipt(ConsumerLifecycleState State, ConsumerIssue Issues, ConsumerOpenState Open,
    Confirmation ControllerStop, ConsumerCloseState Close, ConsumerReadEnd ReadEnd, Confirmation Drain,
    int AcceptedHeaders, int QualifiedHeaders, int LateCallbacksSuppressed, long PayloadBytes, long? EventsLost, long? RealTimeBuffersLost, long? LogBuffersLost, long? ConsumerDrops)
{
    public bool IsNativeCapture => false;
    public bool IsComparable => false;
    // Even a synthetic lifecycle-complete receipt is not a chronology/coverage assertion.
    public bool ChronologicalCoverageEstablished => false;
}

/// <summary>Strictly synthetic seam. It receives only processing-handle operations, never a controller stop/start operation.</summary>
internal interface IFakeRealtimeReaderPort
{
    // Open must only acquire a processing handle; it must not start delivering callbacks before ProcessAsync.
    // All operations must return a task promptly; finite waits cannot preempt arbitrary native work.
    Task<ConsumerOpenReply> OpenAsync(SessionIdentity confirmedOwner, Guid requestedAttempt, ConsumerRequest exactRequest);
    Task<ConsumerReadReply> ProcessAsync(ProcessingIdentity acquired, Func<FixturePresentHeader, bool> onHeader);
    Task<ConsumerCloseState> CloseAsync(ProcessingIdentity acquired);
}

/// <summary>Source-level native gate. No production/optional-build flag can instantiate a native reader here.</summary>
internal sealed class NativeRealtimeReader
{
    private NativeRealtimeReader() { }
    public static bool IsAvailable => false;
    public static NativeRealtimeReader? TryCreateValidated() => null;
}

/// <summary>
/// One bounded, synthetic processing lease. The caller must own the controller and independently provide its final
/// stop receipt. This class queries that existing lease but has no control-start/stop or provider operation.
/// </summary>
internal sealed class ProcessingConsumer
{
    private readonly Func<ulong, Task<SessionIdentity?>> _inspectOwnedControl;
    private readonly IFakeRealtimeReaderPort _port;
    private readonly TimeSpan _stageWait;
    private readonly TimeProvider _clock;
    private int _used;

    public ProcessingConsumer(Func<ulong, Task<SessionIdentity?>> inspectOwnedControl, IFakeRealtimeReaderPort port,
        TimeProvider? clock = null, TimeSpan? stageWait = null)
    {
        _inspectOwnedControl = inspectOwnedControl ?? throw new ArgumentNullException(nameof(inspectOwnedControl));
        _port = port ?? throw new ArgumentNullException(nameof(port));
        _clock = clock ?? TimeProvider.System;
        _stageWait = stageWait ?? TimeSpan.FromSeconds(5);
        if (_stageWait <= TimeSpan.Zero || _stageWait > TimeSpan.FromSeconds(10)) throw new ArgumentOutOfRangeException(nameof(stageWait));
    }

    private static ConsumerReceipt Refused(ConsumerIssue reason, ConsumerOpenState open = ConsumerOpenState.NotAttempted) => new(
        ConsumerLifecycleState.Refused, reason, open, Confirmation.NotAttempted, ConsumerCloseState.NotAttempted,
        ConsumerReadEnd.Unreported, Confirmation.NotAttempted, 0, 0, 0, 0, null, null, null, null);

    public async Task<ConsumerReceipt> RunAsync(StartReply acquisition, Guid requestedControllerId, ConsumerRequest request,
        Task<OwnedControllerStop> controllerStop, CancellationToken caller = default)
    {
        if (request is not { IsValid: true } || controllerStop is null) return Refused(ConsumerIssue.InvalidRequest);
        if (acquisition is not { State: StartState.Acquired, Session: { IsValid: true } owner } || owner.Id != requestedControllerId)
            return Refused(ConsumerIssue.UnverifiedControl);
        if (Interlocked.Exchange(ref _used, 1) != 0) return Refused(ConsumerIssue.AlreadyUsed);
        ObserveLateFault(controllerStop);
        if (caller.IsCancellationRequested) return Refused(ConsumerIssue.Cancelled);
        if (controllerStop.IsCompleted || await Stage(() => _inspectOwnedControl(owner.Handle)).ConfigureAwait(false) != owner)
            return Refused(ConsumerIssue.UnverifiedControl);
        if (caller.IsCancellationRequested) return Refused(ConsumerIssue.Cancelled);
        if (controllerStop.IsCompleted) return Refused(ConsumerIssue.UnverifiedControl);

        var attempt = Guid.NewGuid();
        // Independent wait after dispatch: cancellation cannot abandon a positively returned processing handle.
        var opened = await Stage(() => _port.OpenAsync(owner, attempt, request)).ConfigureAwait(false);
        if (opened is not { State: ConsumerOpenState.Opened, Processing: { } acquired } || !acquired.IsValidFor(owner, attempt))
        {
            var state = opened?.State is ConsumerOpenState.Denied or ConsumerOpenState.Unavailable
                ? opened.State : ConsumerOpenState.Unconfirmed;
            return Refused(ConsumerIssue.OpenUnconfirmed, state); // no guessed handle or subsequent retry
        }
        return await RunAcquired(owner, acquired, opened.Binding, request, controllerStop, caller).ConfigureAwait(false);
    }

    private async Task<ConsumerReceipt> RunAcquired(SessionIdentity owner, ProcessingIdentity acquired, FixtureBindingProof? binding,
        ConsumerRequest request, Task<OwnedControllerStop> controllerStop, CancellationToken caller)
    {
        var issues = ConsumerIssue.None;
        // Even a positive open does not prove which controller supplied that processing stream.
        if (binding is null || binding.Processing != acquired || binding.Controller != owner || binding.Request != request)
            issues |= ConsumerIssue.BindingUnverified;
        if (controllerStop.IsCompleted || await Stage(() => _inspectOwnedControl(owner.Handle)).ConfigureAwait(false) != owner)
            issues |= ConsumerIssue.UnverifiedControl;
        if (caller.IsCancellationRequested) issues |= ConsumerIssue.Cancelled;
        if (controllerStop.IsCompleted) issues |= ConsumerIssue.UnverifiedControl;

        var sink = new HeaderBudget(request, owner, acquired, binding, _clock, controllerStop, caller);
        Task<ConsumerReadReply>? reader = null;
        bool independentStopFirst = false;
        if (issues == ConsumerIssue.None)
        {
            // Recheck the time/cancel/owner-stop signals immediately before dispatch.
            if (caller.IsCancellationRequested) issues |= ConsumerIssue.Cancelled;
            else if (controllerStop.IsCompleted) issues |= ConsumerIssue.UnverifiedControl;
            else try
            {
                using var wake = CancellationTokenSource.CreateLinkedTokenSource(caller);
                var deadline = Task.Delay(request.Capture.Duration, wake.Token);
                reader = _port.ProcessAsync(acquired, sink.TryAccept);
                if (reader.IsCompleted) issues |= ConsumerIssue.ReadEndedEarly;
                else
                {
                    var first = await Task.WhenAny(reader, controllerStop, deadline, sink.StopRequested).ConfigureAwait(false);
                    if (first == controllerStop && ExactConfirmedStop(controllerStop, owner) is not null) independentStopFirst = true;
                    else if (first == reader) issues |= ConsumerIssue.ReadEndedEarly;
                    else if (first == deadline && !caller.IsCancellationRequested) issues |= ConsumerIssue.Deadline;
                }
                wake.Cancel();
            }
            catch (Exception) { issues |= ConsumerIssue.ReaderFault; }
        }
        // Do not admit queued or late callbacks after the observed capture boundary, even during drain/close.
        var observed = sink.Freeze();
        issues |= observed.Issues;
        if (caller.IsCancellationRequested) issues |= ConsumerIssue.Cancelled;
        if (observed.Count == 0) issues |= ConsumerIssue.NoEligibleHeaders;

        ConsumerReadReply? drained = null;
        // In the normal owner-stop path allow ProcessTrace to return first. A timeout is not silently repaired by CloseTrace.
        if (reader is not null && independentStopFirst && issues == ConsumerIssue.None)
        {
            drained = await Stage(() => reader).ConfigureAwait(false);
            if (drained?.Drain != Confirmation.Confirmed) issues |= ConsumerIssue.DrainUnconfirmed;
        }
        // Closing the acquired *processing* handle is always independent of logger stop and safe after refusal.
        // A pending close acknowledges the CloseTrace request, not ProcessTrace exhaustion.
        var close = await Stage(async () => new CloseReceipt(await _port.CloseAsync(acquired).ConfigureAwait(false))).ConfigureAwait(false);
        var closeState = close?.State is ConsumerCloseState.Closed or ConsumerCloseState.ClosePending or ConsumerCloseState.Failed
            ? close.State : ConsumerCloseState.Unconfirmed;
        if (closeState is not (ConsumerCloseState.Closed or ConsumerCloseState.ClosePending)) issues |= ConsumerIssue.CloseUnconfirmed;
        if (reader is not null && drained is null) drained = await Stage(() => reader).ConfigureAwait(false);
        if (reader is not null && drained?.Drain != Confirmation.Confirmed) issues |= ConsumerIssue.DrainUnconfirmed;
        if (reader is not null && drained?.End != ConsumerReadEnd.Exhausted) issues |= ConsumerIssue.ReaderFault;
        if (reader is null && issues.HasFlag(ConsumerIssue.ReaderFault)) issues |= ConsumerIssue.DrainUnconfirmed;
        if (caller.IsCancellationRequested) issues |= ConsumerIssue.Cancelled;

        var stop = ExactConfirmedStop(controllerStop, owner);
        if (stop is null) issues |= ConsumerIssue.ControllerStopUnconfirmed;
        static long? Valid(long? value) => value >= 0 ? value : null;
        var events = Valid(stop?.EventsLost);
        var realTime = Valid(stop?.RealTimeBuffersLost);
        var log = Valid(stop?.LogBuffersLost);
        var drops = drained?.Drain == Confirmation.Confirmed ? Valid(drained.ConsumerDrops) : null;
        if (events is null || realTime is null || log is null || drops is null) issues |= ConsumerIssue.LossUnknown;
        if (events > 0 || realTime > 0 || log > 0 || drops > 0) issues |= ConsumerIssue.LossReported;
        int late = sink.Seal(); // only observed suppressed callbacks before the receipt, never inferred source loss
        if (late != 0) issues |= ConsumerIssue.LateCallbacksSuppressed;
        // The only successful path is a complete *fixture* lifecycle. No raw fields escape this receipt.
        return new(issues == ConsumerIssue.None && independentStopFirst ? ConsumerLifecycleState.SyntheticLifecycleComplete : ConsumerLifecycleState.Partial,
            issues, ConsumerOpenState.Opened, stop is null ? Confirmation.Unconfirmed : Confirmation.Confirmed, closeState,
            drained?.End is ConsumerReadEnd.Exhausted or ConsumerReadEnd.Cancelled or ConsumerReadEnd.Faulted ? drained.End : ConsumerReadEnd.Unreported,
            reader is null && !issues.HasFlag(ConsumerIssue.ReaderFault) ? Confirmation.NotAttempted :
                drained?.Drain is Confirmation.Confirmed or Confirmation.Failed ? drained.Drain : Confirmation.Unconfirmed,
            observed.Count, observed.Qualified, late, observed.Bytes, events, realTime, log, drops);
    }

    private static StopReply? ExactConfirmedStop(Task<OwnedControllerStop> completion, SessionIdentity owner) =>
        completion.IsCompletedSuccessfully && completion.Result is { Controller: { } controller, Result: { Status: Confirmation.Confirmed } result }
        && controller == owner ? result : null;
    private sealed record CloseReceipt(ConsumerCloseState State);

    private async Task<T?> Stage<T>(Func<Task<T>> operation) where T : class?
    {
        Task<T>? task = null;
        try { task = operation(); return await task.WaitAsync(_stageWait).ConfigureAwait(false); }
        catch (Exception) { if (task is not null) ObserveLateFault(task); return null; }
    }
    private static void ObserveLateFault(Task task) => _ = task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private sealed class HeaderBudget
    {
        private readonly ConsumerRequest _request;
        private readonly SessionIdentity _owner;
        private readonly ProcessingIdentity _processing;
        private readonly FixtureBindingProof? _binding;
        private readonly TimeProvider _clock;
        private readonly long _began;
        private readonly Task _controllerStop;
        private readonly CancellationToken _caller;
        private readonly object _sync = new();
        private readonly TaskCompletionSource _stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _reject;
        private int _freezeRequested, _sealed;
        private int _count, _qualified, _late;
        private long _bytes;
        private ConsumerIssue _issues;
        public Task StopRequested => _stop.Task;

        public HeaderBudget(ConsumerRequest request, SessionIdentity owner, ProcessingIdentity processing, FixtureBindingProof? binding,
            TimeProvider clock, Task controllerStop, CancellationToken caller)
        {
            _request = request; _owner = owner; _processing = processing; _binding = binding; _clock = clock; _controllerStop = controllerStop; _caller = caller;
            _began = clock.GetTimestamp();
        }
        public bool TryAccept(FixturePresentHeader header)
        {
            if (Volatile.Read(ref _sealed) != 0) return false;
            lock (_sync)
            {
                if (Volatile.Read(ref _sealed) != 0) return false;
                if (Volatile.Read(ref _freezeRequested) != 0 || _controllerStop.IsCompleted)
                {
                    // Fixed-size saturated counter: already queued pre-boundary callbacks may arrive here.
                    // No inspection/payload handling after freeze and no mutation once finalized.
                    if (_late < int.MaxValue) _late++;
                    return false;
                }
                if (_reject) return false;
                if (_caller.IsCancellationRequested) return Reject(ConsumerIssue.Cancelled);
                var elapsed = _clock.GetElapsedTime(_began);
                if (elapsed < TimeSpan.Zero || elapsed >= _request.Capture.Duration) return Reject(ConsumerIssue.Deadline);
                if (header is null || header.Processing != _processing || header.Target != _request.Capture.Target
                    || header.Provider != DxgiProviderFilters.Provider || header.EventId != DxgiProviderFilters.PresentStart
                    || header.Version != _request.FixtureEventVersion) return Reject(ConsumerIssue.ForeignHeader);
                if (header.PayloadLength is < 0 or > 65_536 || header.Tick < 0 || header.Sequence < 0 || header.StreamToken == 0)
                    return Reject(ConsumerIssue.InvalidHeader);
                if (_request.SelectedStreamToken is { } selected && header.StreamToken is { } stream && selected != stream)
                    return Reject(ConsumerIssue.ForeignHeader);
                if (_request.Range is { } range)
                {
                    if (header.Clock is { } clock && clock != range.Clock) return Reject(ConsumerIssue.ClockMismatch);
                    if (header.Tick is long tick && (tick < range.StartTick || tick >= range.EndTick)) return Reject(ConsumerIssue.InvalidHeader);
                }
                if (_count >= _request.Capture.MaxObservations || header.PayloadLength > _request.Capture.MaxPayloadBytes - _bytes)
                    return Reject(ConsumerIssue.InputLimit);
                // No clock/stream/sequence inference, no order/interval computation here. The separate FramePacingIngress
                // owns future typed chronology, activity and stream checks. A descriptor count is not a displayed frame.
                if (_binding is null || FixturePresentProjection.TryProject(_owner, _processing, _binding, _request, header) is null)
                    _issues |= ConsumerIssue.TimelineUnknown;
                else _qualified++;
                _count++; _bytes += header.PayloadLength;
                return true;
            }
        }
        private bool Reject(ConsumerIssue reason) { _issues |= reason; _reject = true; _stop.TrySetResult(); return false; }
        public (int Count, int Qualified, long Bytes, ConsumerIssue Issues) Freeze()
        {
            Interlocked.Exchange(ref _freezeRequested, 1);
            lock (_sync) return (_count, _qualified, _bytes, _issues);
        }
        public int Seal()
        {
            Interlocked.Exchange(ref _freezeRequested, 1);
            Interlocked.Exchange(ref _sealed, 1); // new callbacks do not contend for finalization
            lock (_sync) return _late;
        }
    }
}
