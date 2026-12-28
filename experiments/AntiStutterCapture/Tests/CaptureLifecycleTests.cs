using Opti.AntiStutterCapture.Experimental;

namespace Opti.AntiStutterCapture.Experimental.Tests;

public sealed class CaptureLifecycleTests
{
    private static CaptureRequest Request => new(new TargetInstance(2017, 42), TimeSpan.FromMilliseconds(20), 8, 1024);
    private static CaptureLifecycle Lifecycle(FixturePort port, TimeProvider? clock = null) => new(port, clock, TimeSpan.FromMilliseconds(120));
    private static Task<LifecycleReceipt> Run(CaptureLifecycle life, CaptureRequest request, CancellationToken ct = default) =>
        life.RunAsync(request, life.Confirm(request, true), ct);

    [Fact]
    public void NativeControllerIsUnavailableOnEveryCurrentBuild()
    {
        Assert.False(NativeOwnedEtwControl.IsAvailable);
        Assert.Null(NativeOwnedEtwControl.TryCreateValidated());
    }

    [Fact]
    public async Task PositiveFixtureStopsAndDrainsOnlyTheExactAcquiredLease()
    {
        var port = new FixturePort();
        var result = await Run(Lifecycle(port), Request);
        Assert.Equal(LifecycleState.SyntheticLifecycleComplete, result.State);
        Assert.Equal(StartState.Acquired, result.Acquisition);
        Assert.Equal(Confirmation.Confirmed, result.Stop);
        Assert.Equal(Confirmation.Confirmed, result.Drain);
        Assert.Equal(2, result.Observations);
        Assert.Equal(64L, result.PayloadBytes);
        Assert.Equal(0L, result.EventsLost);
        Assert.Equal(0L, result.RealTimeBuffersLost);
        Assert.Equal(0L, result.ConsumerDrops);
        Assert.False(result.IsNativeCapture);
        Assert.False(result.IsComparable);
        Assert.Equal(new[] { "target", "start", "target", "read", "inspect", "stop", "target" }, port.Calls);
        Assert.Equal(port.Acquired, Assert.Single(port.Stopped));
        Assert.False(port.Sink!.TryAccept(Request.Target, 1)); // returned counts are frozen
    }

    [Fact]
    public async Task DeclineExpiredChangedOrReusedConsentCannotStart()
    {
        var port = new FixturePort();
        var clock = new FixtureClock();
        var life = Lifecycle(port, clock);
        var request = Request;
        Assert.Null(life.Confirm(request, false));
        Assert.Equal(CaptureIssue.Consent, (await life.RunAsync(request, null)).Issues);
        var expired = life.Confirm(request, true);
        clock.Tick += TimeSpan.FromSeconds(31).Ticks;
        Assert.Equal(CaptureIssue.Consent, (await life.RunAsync(request, expired)).Issues);
        var approved = life.Confirm(request, true);
        Assert.Equal(CaptureIssue.Consent, (await life.RunAsync(request with { MaxObservations = 2 }, approved)).Issues);
        Assert.Empty(port.Calls);
        var other = Lifecycle(new FixturePort(), clock);
        Assert.Equal(CaptureIssue.Consent, (await other.RunAsync(request, approved)).Issues);
        Assert.Equal(LifecycleState.SyntheticLifecycleComplete, (await life.RunAsync(request, approved)).State);
        int before = port.Calls.Count;
        Assert.Equal(CaptureIssue.Consent, (await life.RunAsync(request, approved)).Issues);
        Assert.Equal(before, port.Calls.Count);
    }

    [Fact]
    public async Task ConsentThatExpiresDuringPreflightCannotStart()
    {
        var clock = new FixtureClock();
        var port = new FixturePort { OnProbe = () => clock.Tick += TimeSpan.FromSeconds(31).Ticks };
        var life = Lifecycle(port, clock);
        Assert.Equal(CaptureIssue.Consent, (await Run(life, Request)).Issues);
        Assert.Equal(new[] { "target" }, port.Calls);
    }

    [Theory]
    [InlineData((int)StartState.Collision)]
    [InlineData((int)StartState.Denied)]
    [InlineData((int)StartState.Unavailable)]
    public async Task FailedAcquisitionNeverInspectsOrStopsAnyLogger(int status)
    {
        var state = (StartState)status;
        var port = new FixturePort { StartState = state };
        var result = await Run(Lifecycle(port), Request);
        Assert.Equal(LifecycleState.Refused, result.State);
        Assert.Equal(state, result.Acquisition);
        Assert.Empty(port.Stopped);
        Assert.Equal(new[] { "target", "start" }, port.Calls);
    }

    [Theory]
    [InlineData(false, (int)CaptureIssue.TargetUnavailable)]
    [InlineData(true, (int)CaptureIssue.TargetChanged)]
    public async Task MissingOrStaleTargetCannotAcquire(bool changed, int issueValue)
    {
        var issue = (CaptureIssue)issueValue;
        var port = new FixturePort { Target = changed ? Request.Target with { CreationToken = 43 } : null };
        var result = await Run(Lifecycle(port), Request);
        Assert.Equal(issue, result.Issues);
        Assert.Equal(new[] { "target" }, port.Calls);
        Assert.Empty(port.Stopped);
    }

    [Fact]
    public async Task ReplacementAfterAcquisitionStopsOwnLeaseButNeverStartsReader()
    {
        var port = new FixturePort { ChangeTargetAtStart = true };
        var result = await Run(Lifecycle(port), Request);
        Assert.Equal(LifecycleState.Partial, result.State);
        Assert.True(result.Issues.HasFlag(CaptureIssue.TargetChanged));
        Assert.Equal(0, result.Observations);
        Assert.DoesNotContain("read", port.Calls);
        Assert.Equal(port.Acquired, Assert.Single(port.Stopped));
    }

    [Fact]
    public async Task CancellationAfterAcquisitionStillStopsOwnLease()
    {
        using var cancel = new CancellationTokenSource();
        var port = new FixturePort { OnStart = cancel.Cancel };
        var result = await Run(Lifecycle(port), Request, cancel.Token);
        Assert.Equal(LifecycleState.Partial, result.State);
        Assert.True(result.Issues.HasFlag(CaptureIssue.Cancelled));
        Assert.DoesNotContain("read", port.Calls);
        Assert.Equal(port.Acquired, Assert.Single(port.Stopped));
    }

    [Fact]
    public async Task CancellationWhileReadingStopsTheOwnedSessionAndFreezesReceipt()
    {
        using var cancel = new CancellationTokenSource();
        var port = new FixturePort { OnRead = cancel.Cancel };
        var result = await Run(Lifecycle(port), Request, cancel.Token);
        Assert.Equal(LifecycleState.Partial, result.State);
        Assert.True(result.Issues.HasFlag(CaptureIssue.Cancelled));
        Assert.Equal(port.Acquired, Assert.Single(port.Stopped));
        Assert.Equal(Confirmation.Confirmed, result.Drain);
        Assert.False(port.Sink!.TryAccept(Request.Target, 1));
    }

    [Fact]
    public async Task AnObservationOfADifferentLifetimeCannotIncreaseQualifiedCounts()
    {
        var port = new FixturePort { ReplaceSecondObservation = true };
        var result = await Run(Lifecycle(port), Request);
        Assert.Equal(LifecycleState.Partial, result.State);
        Assert.True(result.Issues.HasFlag(CaptureIssue.TargetChanged));
        Assert.Equal(1, result.Observations);
        Assert.Equal(32L, result.PayloadBytes);
        Assert.Equal(port.Acquired, Assert.Single(port.Stopped));
    }

    [Fact]
    public async Task IncompleteOwnershipReceiptHoldsNextRunWithoutStop()
    {
        var port = new FixturePort { WrongStartId = true };
        var life = Lifecycle(port);
        var result = await Run(life, Request);
        Assert.Equal(StartState.Unconfirmed, result.Acquisition);
        Assert.Empty(port.Stopped);
        Assert.Equal(CaptureIssue.UnresolvedPriorRun, (await Run(life, Request)).Issues);
        Assert.Single(port.Calls, c => c == "start");
    }

    [Fact]
    public async Task OwnershipNoLongerConfirmedDoesNotUseNameFallbackAndWaitsForDrainOnlyBoundedly()
    {
        var port = new FixturePort { LoseOwnership = true };
        var life = Lifecycle(port);
        var result = await Run(life, Request).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(LifecycleState.Partial, result.State);
        Assert.True(result.Issues.HasFlag(CaptureIssue.OwnershipUnconfirmed));
        Assert.True(result.Issues.HasFlag(CaptureIssue.DrainUnconfirmed));
        Assert.Empty(port.Stopped);
        Assert.Equal(CaptureIssue.UnresolvedPriorRun, (await Run(life, Request)).Issues);
        Assert.False(port.Sink!.TryAccept(Request.Target, 1));
    }

    [Fact]
    public async Task UnconfirmedStartTimesOutWithoutClaimOrRetry()
    {
        var port = new FixturePort { DelayStart = true };
        var life = Lifecycle(port);
        var result = await Run(life, Request).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(StartState.Unconfirmed, result.Acquisition);
        Assert.Equal(CaptureIssue.UnresolvedPriorRun, (await Run(life, Request)).Issues);
        Assert.Empty(port.Stopped);
        port.PendingStart.TrySetResult(new(StartState.Acquired, port.Acquired));
        Assert.Equal(new[] { "target", "start" }, port.Calls);
    }

    [Fact]
    public async Task StopTimeoutAndReaderTimeoutRemainUnconfirmedNeverZeroLoss()
    {
        var port = new FixturePort { DelayStop = true };
        var life = Lifecycle(port);
        var result = await Run(life, Request).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(Confirmation.Unconfirmed, result.Stop);
        Assert.Equal(Confirmation.Unconfirmed, result.Drain);
        Assert.Null(result.EventsLost);
        Assert.Null(result.ConsumerDrops);
        Assert.True(result.Issues.HasFlag(CaptureIssue.LossUnknown));
        Assert.Equal(port.Acquired, Assert.Single(port.Stopped));
        Assert.Equal(CaptureIssue.UnresolvedPriorRun, (await Run(life, Request)).Issues);
        Assert.False(port.Sink!.TryAccept(Request.Target, 1));
        port.PendingStop.TrySetResult(new(Confirmation.Confirmed, 0, 0, 0));
    }

    [Theory]
    [InlineData(null, 0L, (int)CaptureIssue.LossUnknown)]
    [InlineData(0L, 3L, (int)CaptureIssue.LossReported)]
    [InlineData(-1L, 0L, (int)CaptureIssue.LossUnknown)]
    public async Task MissingInvalidOrPositiveLossCannotBeQualifiedAsComplete(long? sourceLoss, long? drops, int issueValue)
    {
        var issue = (CaptureIssue)issueValue;
        var port = new FixturePort { StopResult = new(Confirmation.Confirmed, sourceLoss, 0, 0), ReaderResult = new(Confirmation.Confirmed, true, drops) };
        var result = await Run(Lifecycle(port), Request);
        Assert.Equal(LifecycleState.Partial, result.State);
        Assert.True(result.Issues.HasFlag(issue));
        Assert.Equal(sourceLoss >= 0 ? sourceLoss : null, result.EventsLost);
        Assert.Equal(drops, result.ConsumerDrops);
    }

    [Fact]
    public async Task FailedStopDoesNotPublishUnverifiedFinalCounters()
    {
        var port = new FixturePort { StopResult = new(Confirmation.Failed, 0, 0, 0) };
        var life = Lifecycle(port);
        var result = await Run(life, Request);
        Assert.Equal(LifecycleState.Partial, result.State);
        Assert.True(result.Issues.HasFlag(CaptureIssue.StopUnconfirmed));
        Assert.Null(result.EventsLost);
        Assert.Null(result.RealTimeBuffersLost);
        Assert.Null(result.LogBuffersLost);
        Assert.Equal(CaptureIssue.UnresolvedPriorRun, (await Run(life, Request)).Issues);
    }

    [Fact]
    public async Task CountAndByteBoundsRejectAdditionalObservationsAndStillCleanlyStop()
    {
        foreach (var request in new[] { Request with { MaxObservations = 1 }, Request with { MaxPayloadBytes = 33 } })
        {
            var port = new FixturePort();
            var result = await Run(Lifecycle(port), request);
            Assert.Equal(LifecycleState.Partial, result.State);
            Assert.True(result.Issues.HasFlag(CaptureIssue.ObservationLimit));
            Assert.Equal(1, result.Observations);
            Assert.Equal(32L, result.PayloadBytes);
            Assert.Equal(port.Acquired, Assert.Single(port.Stopped));
        }
    }

    [Fact]
    public async Task PrematureReaderEndIsNotElapsedCapture()
    {
        var port = new FixturePort { ReaderEndsImmediately = true };
        var result = await Run(Lifecycle(port), Request);
        Assert.True(result.Issues.HasFlag(CaptureIssue.ReaderEndedEarly));
        Assert.Equal(LifecycleState.Partial, result.State);
        Assert.Equal(port.Acquired, Assert.Single(port.Stopped));
    }

    [Fact]
    public async Task PendingRunCannotOverlap()
    {
        var port = new FixturePort { DelayStart = true };
        var life = new CaptureLifecycle(port, stageTimeout: TimeSpan.FromSeconds(3));
        var first = Run(life, Request);
        await port.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(CaptureIssue.Busy, (await Run(life, Request)).Issues);
        port.PendingStart.TrySetResult(new(StartState.Acquired, port.Acquired));
        Assert.Equal(LifecycleState.SyntheticLifecycleComplete, (await first).State);
        Assert.Single(port.Calls, c => c == "start");
    }

    private sealed class FixtureClock : TimeProvider
    {
        public long Tick { get; set; }
        public override long GetTimestamp() => Tick;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    private sealed class FixturePort : IFakeCapturePort
    {
        private readonly TaskCompletionSource<ReaderReply> _reader = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<StartReply> PendingStart { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<StopReply> PendingStop { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Calls { get; } = [];
        public List<SessionIdentity> Stopped { get; } = [];
        public TargetInstance? Target { get; set; } = Request.Target;
        public SessionIdentity? Acquired { get; private set; }
        public ObservationBudget? Sink { get; private set; }
        public StartState StartState { get; init; } = StartState.Acquired;
        public bool WrongStartId { get; init; }
        public bool DelayStart { get; init; }
        public bool DelayStop { get; init; }
        public bool LoseOwnership { get; init; }
        public bool ChangeTargetAtStart { get; init; }
        public bool ReaderEndsImmediately { get; init; }
        public bool ReplaceSecondObservation { get; init; }
        public Action? OnRead { get; init; }
        public Action? OnStart { get; init; }
        public Action? OnProbe { get; init; }
        public StopReply StopResult { get; init; } = new(Confirmation.Confirmed, 0, 0, 0);
        public ReaderReply ReaderResult { get; init; } = new(Confirmation.Confirmed, true, 0);

        public Task<TargetInstance?> CheckTargetAsync(int exactPid)
        {
            Calls.Add("target");
            OnProbe?.Invoke();
            Assert.Equal(Request.Target.Pid, exactPid);
            return Task.FromResult(Target);
        }
        public Task<StartReply> StartAsync(Guid requestedSessionId)
        {
            Calls.Add("start");
            Acquired = new(7, CaptureLifecycle.SessionName, WrongStartId ? Guid.NewGuid() : requestedSessionId);
            if (ChangeTargetAtStart) Target = Request.Target with { CreationToken = 43 };
            OnStart?.Invoke();
            Started.TrySetResult();
            return DelayStart ? PendingStart.Task : Task.FromResult(new StartReply(StartState, Acquired));
        }
        public Task<SessionIdentity?> InspectAsync(ulong acquiredHandle)
        {
            Calls.Add("inspect");
            Assert.Equal(Acquired!.Handle, acquiredHandle);
            return Task.FromResult(LoseOwnership ? null : Acquired);
        }
        public Task<StopReply> StopAsync(SessionIdentity acquired)
        {
            Calls.Add("stop");
            Assert.Equal(Acquired, acquired);
            Stopped.Add(acquired);
            if (DelayStop) return PendingStop.Task;
            _reader.TrySetResult(ReaderResult);
            return Task.FromResult(StopResult);
        }
        public Task<ReaderReply> ReadUntilStoppedAsync(SessionIdentity acquired, TargetInstance target, ObservationBudget sink)
        {
            Calls.Add("read");
            Assert.Equal(Acquired, acquired);
            Assert.Equal(Request.Target, target);
            Sink = sink;
            if (sink.TryAccept(target, 32)) sink.TryAccept(ReplaceSecondObservation ? target with { CreationToken = 43 } : target, 32);
            OnRead?.Invoke();
            return ReaderEndsImmediately ? Task.FromResult(ReaderResult) : _reader.Task;
        }
    }
}
