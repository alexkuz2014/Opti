namespace Opti.AntiStutterCapture.Experimental;

// Standalone internal experiment. Neither the port nor its fake receipts establish Windows evidence.
internal readonly record struct TargetInstance(int Pid, long CreationToken)
{
    public bool IsValid => Pid > 0 && CreationToken > 0;
}
internal sealed record CaptureRequest(TargetInstance Target, TimeSpan Duration, int MaxObservations, long MaxPayloadBytes)
{
    public bool IsValid => Target.IsValid && Duration > TimeSpan.Zero && Duration <= TimeSpan.FromMinutes(5)
        && MaxObservations is >= 1 and <= 100_000 && MaxPayloadBytes is >= 1 and <= 8 * 1024 * 1024;
}
internal enum StartState { NotAttempted, Acquired, Collision, Denied, Unavailable, Unconfirmed }
internal enum Confirmation { NotAttempted, Confirmed, Failed, Unconfirmed }
internal enum LifecycleState { Refused, Partial, SyntheticLifecycleComplete }
[Flags]
internal enum CaptureIssue
{
    None = 0, Consent = 1, InvalidRequest = 2, Busy = 4, UnresolvedPriorRun = 8, Cancelled = 16,
    TargetUnavailable = 32, TargetChanged = 64, AcquisitionFailed = 128, OwnershipUnconfirmed = 256,
    StopUnconfirmed = 512, DrainUnconfirmed = 1024, ReaderEndedEarly = 2048, ReaderFault = 4096,
    ObservationLimit = 8192, InvalidObservation = 16384, LossUnknown = 32768, LossReported = 65536,
    SourceUnconfirmed = 131072, NoObservation = 262144,
}
internal sealed record SessionIdentity(ulong Handle, string Name, Guid Id)
{
    public bool IsValid => Handle is not (0 or ulong.MaxValue) && Id != Guid.Empty && Name == CaptureLifecycle.SessionName;
}
internal sealed record StartReply(StartState State, SessionIdentity? Session = null);
internal sealed record StopReply(Confirmation Status, long? EventsLost = null, long? RealTimeBuffersLost = null, long? LogBuffersLost = null);
internal sealed record ReaderReply(Confirmation Drain, bool? SourceEnabled = null, long? ConsumerDrops = null);
internal sealed record LifecycleReceipt(LifecycleState State, CaptureIssue Issues, StartState Acquisition, Confirmation Stop, Confirmation Drain,
    int Observations, long PayloadBytes, bool? SourceEnabled, long? EventsLost, long? RealTimeBuffersLost, long? LogBuffersLost, long? ConsumerDrops)
{
    // Never adapt these receipts to MeasurementRun or positive native evidence.
    public bool IsNativeCapture => false;
    public bool IsComparable => false;
}

internal interface ITraceControlPort
{
    // Implementations must promptly return a task. Native APIs themselves have no proven hard deadline.
    Task<StartReply> StartAsync(Guid requestedSessionId);
    Task<SessionIdentity?> InspectAsync(ulong acquiredHandle);
    Task<StopReply> StopAsync(SessionIdentity acquired);
}
internal interface IFakeCapturePort : ITraceControlPort
{
    Task<TargetInstance?> CheckTargetAsync(int exactPid);
    // A cooperative reader ends after the owned session stops. No raw payload or process names accepted.
    Task<ReaderReply> ReadUntilStoppedAsync(SessionIdentity acquired, TargetInstance target, ObservationBudget sink);
}

internal sealed class ObservationBudget(CaptureRequest request)
{
    private readonly object _sync = new();
    private readonly TaskCompletionSource _stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _count;
    private long _bytes;
    private bool _closed;
    private CaptureIssue _issue;
    public Task StopRequested => _stop.Task;

    public bool TryAccept(TargetInstance? reported, int payloadLength)
    {
        lock (_sync)
        {
            if (_closed) return false;
            if (_issue != CaptureIssue.None) return false;
            if (reported != request.Target)
                _issue = reported is null ? CaptureIssue.TargetUnavailable : CaptureIssue.TargetChanged;
            else if (payloadLength is < 0 or > 65_536) _issue = CaptureIssue.InvalidObservation;
            else if (_count >= request.MaxObservations || payloadLength > request.MaxPayloadBytes - _bytes)
                _issue = CaptureIssue.ObservationLimit;
            else { _count++; _bytes += payloadLength; return true; }
            _stop.TrySetResult();
            return false;
        }
    }

    public (int Count, long Bytes, CaptureIssue Issue) Close()
    {
        lock (_sync) { _closed = true; return (_count, _bytes, _issue); }
    }
}

internal sealed class CaptureLifecycle
{
    // One reserved descriptive name. Collision (even with our name) is never permission to restart or clean up.
    public const string SessionName = "Opti.AntiStutter.ExperimentalCapture";
    private readonly IFakeCapturePort _port;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _stageTimeout;
    private int _busy;
    private bool _held;

    public CaptureLifecycle(IFakeCapturePort port, TimeProvider? clock = null, TimeSpan? stageTimeout = null)
    {
        _port = port ?? throw new ArgumentNullException(nameof(port));
        _clock = clock ?? TimeProvider.System;
        _stageTimeout = stageTimeout ?? TimeSpan.FromSeconds(5);
        if (_stageTimeout <= TimeSpan.Zero || _stageTimeout > TimeSpan.FromSeconds(10)) throw new ArgumentOutOfRangeException(nameof(stageTimeout));
    }

    internal sealed class Consent(CaptureLifecycle owner, CaptureRequest request, long timestamp)
    {
        private int _used;
        internal bool Consume(CaptureLifecycle caller, CaptureRequest current, TimeProvider clock)
        {
            if (!ReferenceEquals(owner, caller) || request != current || Interlocked.Exchange(ref _used, 1) != 0) return false;
            return IsFresh(clock);
        }
        internal bool IsFresh(TimeProvider clock)
        {
            var age = clock.GetElapsedTime(timestamp);
            return age >= TimeSpan.Zero && age <= TimeSpan.FromSeconds(30);
        }
    }
    // Only the standalone fixture invokes this today; a future approved UI must supply a fresh explicit Yes.
    public Consent? Confirm(CaptureRequest request, bool explicitApproval) =>
        explicitApproval && request.IsValid ? new(this, request, _clock.GetTimestamp()) : null;

    private static LifecycleReceipt Refuse(CaptureIssue issue) => new(LifecycleState.Refused, issue, StartState.NotAttempted,
        Confirmation.NotAttempted, Confirmation.NotAttempted, 0, 0, null, null, null, null, null);

    public async Task<LifecycleReceipt> RunAsync(CaptureRequest request, Consent? consent, CancellationToken cancellationToken = default)
    {
        if (!request.IsValid) return Refuse(CaptureIssue.InvalidRequest);
        if (consent?.Consume(this, request, _clock) != true) return Refuse(CaptureIssue.Consent);
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return Refuse(CaptureIssue.Busy);
        try
        {
            if (_held) return Refuse(CaptureIssue.UnresolvedPriorRun);
            if (cancellationToken.IsCancellationRequested) return Refuse(CaptureIssue.Cancelled);
            var initial = await Probe(request.Target).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested) return Refuse(CaptureIssue.Cancelled);
            if (initial != CaptureIssue.None) return Refuse(initial);
            var requestedId = Guid.NewGuid(); // private lease correlation, not an additional logger name
            if (!consent.IsFresh(_clock)) return Refuse(CaptureIssue.Consent);
            if (cancellationToken.IsCancellationRequested) return Refuse(CaptureIssue.Cancelled);
            var start = await Stage(() => _port.StartAsync(requestedId)).ConfigureAwait(false);
            // Once start is dispatched, user cancellation is not allowed to abandon a known acquired lease.
            if (start is not { State: StartState.Acquired, Session: { IsValid: true } acquired } || acquired.Id != requestedId)
            {
                var state = start?.State is StartState.Collision or StartState.Denied or StartState.Unavailable
                    ? start.State : StartState.Unconfirmed;
                if (state == StartState.Unconfirmed) _held = true;
                return Refuse(CaptureIssue.AcquisitionFailed) with { Acquisition = state };
            }
            return await RunOwned(request, acquired, cancellationToken).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private async Task<CaptureIssue> Probe(TargetInstance expected)
    {
        var observed = await Stage(async () => new TargetReply(await _port.CheckTargetAsync(expected.Pid).ConfigureAwait(false))).ConfigureAwait(false);
        return observed?.Instance is not { IsValid: true } actual ? CaptureIssue.TargetUnavailable
            : actual != expected ? CaptureIssue.TargetChanged : CaptureIssue.None;
    }
    private sealed record TargetReply(TargetInstance? Instance);

    private async Task<LifecycleReceipt> RunOwned(CaptureRequest request, SessionIdentity acquired, CancellationToken caller)
    {
        var sink = new ObservationBudget(request);
        CaptureIssue issues = caller.IsCancellationRequested ? CaptureIssue.Cancelled : await Probe(request.Target).ConfigureAwait(false);
        if (caller.IsCancellationRequested) issues |= CaptureIssue.Cancelled;
        Task<ReaderReply>? reader = null;
        if (issues == CaptureIssue.None)
        {
            try
            {
                reader = _port.ReadUntilStoppedAsync(acquired, request.Target, sink);
                using var capture = CancellationTokenSource.CreateLinkedTokenSource(caller);
                var deadline = Task.Delay(request.Duration, capture.Token);
                var ended = await Task.WhenAny(reader, deadline, sink.StopRequested).ConfigureAwait(false);
                if (ended == reader) issues |= CaptureIssue.ReaderEndedEarly;
                capture.Cancel();
                if (caller.IsCancellationRequested) issues |= CaptureIssue.Cancelled;
            }
            catch (Exception)
            {
                issues |= CaptureIssue.ReaderFault;
                if (reader is null) { issues |= CaptureIssue.DrainUnconfirmed; _held = true; }
            }
        }

        // The only stop route takes a freshly checked, positively acquired handle and GUID.
        // Independent cleanup deadlines ignore caller cancellation. Never use session-name recovery.
        var current = await Stage(() => _port.InspectAsync(acquired.Handle)).ConfigureAwait(false);
        StopReply? stopped = null;
        if (current != acquired) issues |= CaptureIssue.OwnershipUnconfirmed;
        else stopped = await Stage(() => _port.StopAsync(acquired)).ConfigureAwait(false);
        if (stopped?.Status != Confirmation.Confirmed)
        {
            issues |= CaptureIssue.StopUnconfirmed;
            _held = true;
        }
        ReaderReply? drained = reader is null ? null : await Stage(() => reader).ConfigureAwait(false);
        if (reader is not null && drained?.Drain != Confirmation.Confirmed)
        {
            issues |= CaptureIssue.DrainUnconfirmed;
            _held = true;
        }
        var observed = sink.Close(); // even a late callback cannot change the returned receipt
        issues |= observed.Issue;
        if (caller.IsCancellationRequested) issues |= CaptureIssue.Cancelled;
        if (reader is not null) issues |= await Probe(request.Target).ConfigureAwait(false);
        if (drained?.SourceEnabled != true) issues |= CaptureIssue.SourceUnconfirmed;
        if (observed.Count == 0) issues |= CaptureIssue.NoObservation;
        static long? Valid(long? value) => value is >= 0 ? value : null;
        var events = stopped?.Status == Confirmation.Confirmed ? Valid(stopped.EventsLost) : null;
        var realTime = stopped?.Status == Confirmation.Confirmed ? Valid(stopped.RealTimeBuffersLost) : null;
        var log = stopped?.Status == Confirmation.Confirmed ? Valid(stopped.LogBuffersLost) : null;
        var drops = drained?.Drain == Confirmation.Confirmed ? Valid(drained.ConsumerDrops) : null;
        if (events is null || realTime is null || log is null || drops is null) issues |= CaptureIssue.LossUnknown;
        if (events > 0 || realTime > 0 || log > 0 || drops > 0) issues |= CaptureIssue.LossReported;
        return new(issues == CaptureIssue.None ? LifecycleState.SyntheticLifecycleComplete : LifecycleState.Partial,
            issues, StartState.Acquired, stopped?.Status ?? Confirmation.Unconfirmed,
            reader is null ? Confirmation.NotAttempted : drained?.Drain ?? Confirmation.Unconfirmed,
            observed.Count, observed.Bytes, drained?.SourceEnabled, events, realTime, log, drops);
    }

    private async Task<T?> Stage<T>(Func<Task<T>> operation) where T : class?
    {
        Task<T>? task = null;
        try { task = operation(); return await task.WaitAsync(_stageTimeout).ConfigureAwait(false); }
        catch (Exception)
        {
            // Do not wait indefinitely or log arbitrary provider exceptions. Late faults are observed, not retried.
            if (task is not null) _ = task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return null;
        }
    }
}
