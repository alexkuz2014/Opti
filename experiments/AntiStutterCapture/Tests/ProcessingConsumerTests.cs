using Opti.AntiStutterCapture.Experimental;

namespace Opti.AntiStutterCapture.Experimental.Tests;

public sealed class ProcessingConsumerTests
{
    private static SessionIdentity Owner => new(5, CaptureLifecycle.SessionName, new("11111111-2222-3333-4444-555555555555"));
    private static ConsumerRequest Request => new(new(new(2017, 42), TimeSpan.FromSeconds(2), 8, 1024), 0, 77,
        new FixtureReaderRange(new(6, 1000), 0, 2000));
    private static ProcessingConsumer Consumer(FakeReaderPort port, TimeSpan? wait = null, TimeProvider? clock = null) =>
        new(port.Inspect, port, clock, wait ?? TimeSpan.FromSeconds(1));
    private static Task<ConsumerReceipt> Run(ProcessingConsumer consumer, FakeReaderPort port, ConsumerRequest? request = null,
        CancellationToken ct = default, StartReply? acquisition = null)
        => consumer.RunAsync(acquisition ?? new(StartState.Acquired, Owner), Owner.Id, request ?? Request, port.ControllerStop.Task, ct);

    [Fact]
    public void NeitherNativeGateNorNativeReaderCapabilityIsAvailable()
    {
        Assert.False(NativeRealtimeReader.IsAvailable);
        Assert.Null(NativeRealtimeReader.TryCreateValidated());
        Assert.Null(ValidatedNativeReader.TryCreateValidated(Owner, Request.Capture.Target));
        Assert.False(ExperimentalCaptureBuild.NativeCaptureAvailable);
    }

    [Fact]
    public async Task ExactBindingAndIndependentOwnerStopDrainBeforeProcessingClose()
    {
        var port = new FakeReaderPort();
        var pending = Run(Consumer(port), port);
        await port.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        port.ConfirmStop();
        port.ReaderEnd.TrySetResult(new(ConsumerReadEnd.Exhausted, Confirmation.Confirmed, 0));
        var result = await pending;
        Assert.Equal(ConsumerLifecycleState.SyntheticLifecycleComplete, result.State);
        Assert.Equal(ConsumerIssue.None, result.Issues);
        Assert.Equal(Confirmation.Confirmed, result.ControllerStop);
        Assert.Equal(ConsumerCloseState.Closed, result.Close);
        Assert.Equal(Confirmation.Confirmed, result.Drain);
        Assert.Equal(2, result.AcceptedHeaders);
        Assert.Equal(2, result.QualifiedHeaders);
        Assert.Equal(64L, result.PayloadBytes);
        Assert.Equal(0L, result.EventsLost);
        Assert.Equal(0L, result.ConsumerDrops);
        Assert.False(result.IsNativeCapture);
        Assert.False(result.IsComparable);
        Assert.False(result.ChronologicalCoverageEstablished);
        Assert.Equal(0, result.LateCallbacksSuppressed);
        Assert.Equal(new[] { "inspect", "open", "inspect", "process", "close" }, port.Calls);
        Assert.Equal(port.Acquired, Assert.Single(port.Closed));
        Assert.True(port.ReaderEndedWhenClosed);
        Assert.False(port.Deliver!(Header(port.Acquired!, 30, 3))); // no callback can mutate final receipt
    }

    [Fact]
    public async Task UnverifiedOriginalControlDoesNotOpenAnyReader()
    {
        var port = new FakeReaderPort();
        var rejected = await Run(Consumer(port), port, acquisition: new(StartState.Collision, Owner));
        Assert.Equal(ConsumerIssue.UnverifiedControl, rejected.Issues);
        Assert.Empty(port.Calls);
        port = new FakeReaderPort { LoseBeforeOpen = true };
        rejected = await Run(Consumer(port), port);
        Assert.Equal(ConsumerIssue.UnverifiedControl, rejected.Issues);
        Assert.Equal(new[] { "inspect" }, port.Calls);
        Assert.Empty(port.Closed);
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("invalid-handle")]
    [InlineData("control-number")]
    [InlineData("wrong-attempt")]
    public async Task NoPositiveProcessingHandleNoCloseAndNoProcessing(string issue)
    {
        var port = new FakeReaderPort { OpenIssue = issue };
        var result = await Run(Consumer(port), port);
        Assert.Equal(ConsumerLifecycleState.Refused, result.State);
        Assert.Equal(issue == "denied" ? ConsumerOpenState.Denied : ConsumerOpenState.Unconfirmed, result.Open);
        Assert.Equal(new[] { "inspect", "open" }, port.Calls);
        Assert.Empty(port.Closed);
    }

    [Theory]
    [InlineData("missing-binding")]
    [InlineData("different-bound-controller")]
    [InlineData("different-bound-processing")]
    [InlineData("different-bound-request")]
    [InlineData("controller-lost-after-open")]
    public async Task PositiveOpenButUnverifiedBindingClosesOnlyTheFreshProcessingHandle(string issue)
    {
        var port = new FakeReaderPort { OpenIssue = issue };
        var result = await Run(Consumer(port), port);
        Assert.Equal(ConsumerLifecycleState.Partial, result.State);
        Assert.True(result.Issues.HasFlag(issue == "controller-lost-after-open" ? ConsumerIssue.UnverifiedControl : ConsumerIssue.BindingUnverified));
        Assert.Equal(ConsumerOpenState.Opened, result.Open);
        Assert.Equal(ConsumerCloseState.Closed, result.Close);
        Assert.Equal(0, result.AcceptedHeaders);
        Assert.Equal(Confirmation.NotAttempted, result.Drain);
        Assert.DoesNotContain("process", port.Calls);
        Assert.Equal(port.Acquired, Assert.Single(port.Closed));
    }

    [Fact]
    public async Task CancellationWhileOpenStillClosesExactReturnedProcessingHandleWithoutReading()
    {
        using var cancel = new CancellationTokenSource();
        var port = new FakeReaderPort { OnOpen = cancel.Cancel };
        var result = await Run(Consumer(port), port, ct: cancel.Token);
        Assert.True(result.Issues.HasFlag(ConsumerIssue.Cancelled));
        Assert.DoesNotContain("process", port.Calls);
        Assert.Equal(port.Acquired, Assert.Single(port.Closed));
    }

    [Fact]
    public async Task CancelledReaderClosePendingAndActualDrainAreDifferentFromControllerStop()
    {
        using var cancel = new CancellationTokenSource();
        var port = new FakeReaderPort { CloseState = ConsumerCloseState.ClosePending, FinishedOnClose = new(ConsumerReadEnd.Cancelled, Confirmation.Confirmed, 0) };
        var pending = Run(Consumer(port), port, ct: cancel.Token);
        await port.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancel.Cancel();
        var result = await pending;
        Assert.Equal(ConsumerLifecycleState.Partial, result.State);
        Assert.True(result.Issues.HasFlag(ConsumerIssue.Cancelled));
        Assert.Equal(Confirmation.Unconfirmed, result.ControllerStop);
        Assert.Equal(ConsumerCloseState.ClosePending, result.Close);
        Assert.Equal(ConsumerReadEnd.Cancelled, result.ReadEnd);
        Assert.Equal(Confirmation.Confirmed, result.Drain);
        Assert.Null(result.EventsLost);
        Assert.False(port.ReaderEndedWhenClosed);
        Assert.Equal(port.Acquired, Assert.Single(port.Closed));
    }

    [Fact]
    public async Task ClosePendingWithoutAReaderCompletionLeavesDrainUnknownAndLateCallbacksCannotReviveIt()
    {
        var port = new FakeReaderPort { CloseState = ConsumerCloseState.ClosePending };
        var request = Request with { Capture = Request.Capture with { Duration = TimeSpan.FromMilliseconds(50) } };
        var result = await Run(Consumer(port, TimeSpan.FromMilliseconds(100)), port, request).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(ConsumerCloseState.ClosePending, result.Close);
        Assert.Equal(Confirmation.Unconfirmed, result.Drain);
        Assert.True(result.Issues.HasFlag(ConsumerIssue.Deadline));
        Assert.True(result.Issues.HasFlag(ConsumerIssue.DrainUnconfirmed));
        Assert.Null(result.ConsumerDrops);
        Assert.False(port.Deliver!(Header(port.Acquired!, 30, 3)));
        port.ReaderEnd.TrySetResult(new(ConsumerReadEnd.Exhausted, Confirmation.Confirmed, 0));
        Assert.Equal(Confirmation.Unconfirmed, result.Drain);
        Assert.Equal(port.Acquired, Assert.Single(port.Closed));
    }

    [Fact]
    public async Task ObservedLateQueuedCallbackIsExplicitPartialEvenWithConfirmedCloseAndDrain()
    {
        var port = new FakeReaderPort();
        var pending = Run(Consumer(port), port);
        await port.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        port.ConfirmStop();
        Assert.False(port.Deliver!(Header(port.Acquired!, 15, 3))); // potentially queued before stop; no unsafe inference
        port.ReaderEnd.TrySetResult(new(ConsumerReadEnd.Exhausted, Confirmation.Confirmed, 0));
        var result = await pending;
        Assert.Equal(ConsumerLifecycleState.Partial, result.State);
        Assert.True(result.Issues.HasFlag(ConsumerIssue.LateCallbacksSuppressed));
        Assert.Equal(1, result.LateCallbacksSuppressed);
        Assert.Equal(2, result.AcceptedHeaders);
        Assert.Equal(2, result.QualifiedHeaders);
        Assert.False(result.ChronologicalCoverageEstablished);
        Assert.False(port.Deliver!(Header(port.Acquired!, 16, 4)));
        Assert.Equal(1, result.LateCallbacksSuppressed);
    }

    [Fact]
    public async Task DrainCanSucceedWhileCloseFailsWithoutProvingCompleteLifecycle()
    {
        var port = new FakeReaderPort { CloseState = ConsumerCloseState.Failed };
        var pending = Run(Consumer(port), port);
        await port.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        port.ConfirmStop();
        port.ReaderEnd.TrySetResult(new(ConsumerReadEnd.Exhausted, Confirmation.Confirmed, 0));
        var result = await pending;
        Assert.Equal(Confirmation.Confirmed, result.ControllerStop);
        Assert.Equal(Confirmation.Confirmed, result.Drain);
        Assert.Equal(ConsumerCloseState.Failed, result.Close);
        Assert.True(result.Issues.HasFlag(ConsumerIssue.CloseUnconfirmed));
        Assert.Equal(ConsumerLifecycleState.Partial, result.State);
        Assert.Single(port.Closed);
    }

    [Theory]
    [InlineData("other-processing")]
    [InlineData("other-provider")]
    [InlineData("other-event")]
    [InlineData("other-version")]
    [InlineData("other-lifetime")]
    [InlineData("other-stream")]
    [InlineData("other-clock")]
    [InlineData("out-of-range")]
    public async Task ForeignOrUnmatchedHeadersNeverIncreaseAcceptedCounts(string issue)
    {
        var port = new FakeReaderPort
        {
            SecondHeader = header => issue switch
            {
                "other-processing" => header with { Processing = header.Processing with { AttemptId = Guid.NewGuid() } },
                "other-provider" => header with { Provider = Guid.Empty },
                "other-event" => header with { EventId = 43 },
                "other-version" => header with { Version = 1 },
                "other-lifetime" => header with { Target = Request.Capture.Target with { CreationToken = 43 } },
                "other-stream" => header with { StreamToken = 88 },
                "other-clock" => header with { Clock = new FixtureReaderClock(7, 1000) },
                "out-of-range" => header with { Tick = 2000 },
                _ => throw new ArgumentOutOfRangeException(nameof(issue)),
            },
            FinishedOnClose = new(ConsumerReadEnd.Cancelled, Confirmation.Confirmed, 0),
        };
        var result = await Run(Consumer(port), port);
        Assert.Equal(1, result.AcceptedHeaders);
        Assert.Equal(1, result.QualifiedHeaders);
        Assert.Equal(32L, result.PayloadBytes);
        var expected = issue switch { "other-clock" => ConsumerIssue.ClockMismatch, "out-of-range" => ConsumerIssue.InvalidHeader, _ => ConsumerIssue.ForeignHeader };
        Assert.True(result.Issues.HasFlag(expected));
        Assert.Equal(ConsumerLifecycleState.Partial, result.State);
        Assert.Single(port.Closed);
    }

    [Fact]
    public async Task KnownGeometryWithoutSequenceIsDescriptiveOnlyNoTypedHandoff()
    {
        var port = new FakeReaderPort { SecondHeader = h => h with { Sequence = null } };
        var pending = Run(Consumer(port), port);
        await port.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        port.ConfirmStop();
        port.ReaderEnd.TrySetResult(new(ConsumerReadEnd.Exhausted, Confirmation.Confirmed, 0));
        var result = await pending;
        Assert.Equal(2, result.AcceptedHeaders);
        Assert.Equal(1, result.QualifiedHeaders);
        Assert.True(result.Issues.HasFlag(ConsumerIssue.TimelineUnknown));
        Assert.Equal(ConsumerLifecycleState.Partial, result.State);
    }

    [Fact]
    public void TypedFixtureProjectionPreservesExplicitOrdinalsAndClockNeverInventsUnknowns()
    {
        var identity = new ProcessingIdentity(9, new Guid("22222222-3333-4444-5555-666666666666"));
        var proof = new FixtureBindingProof(identity, Owner, Request);
        var header = Header(identity, 432, 19);
        var projected = Assert.IsType<QualifiedFixturePresent>(FixturePresentProjection.TryProject(Owner, identity, proof, Request, header));
        Assert.Equal(Request.Capture.Target, projected.Target);
        Assert.Equal(77UL, projected.StreamToken);
        Assert.Equal(new FixtureReaderClock(6, 1000), projected.Clock);
        Assert.Equal(432L, projected.Tick);
        Assert.Equal(19L, projected.Sequence);
        foreach (var incomplete in new[] { header with { Sequence = null }, header with { Clock = null }, header with { Tick = null },
            header with { StreamToken = null }, header with { Target = null }, header with { Version = null } })
            Assert.Null(FixturePresentProjection.TryProject(Owner, identity, proof, Request, incomplete));
        Assert.Null(FixturePresentProjection.TryProject(Owner, identity, proof, Request with { SelectedStreamToken = null }, header));
        Assert.Null(FixturePresentProjection.TryProject(Owner, identity, proof, Request with { Range = null }, header));
        Assert.Null(FixturePresentProjection.TryProject(Owner with { Id = Guid.NewGuid() }, identity, proof, Request, header));
        Assert.Null(FixturePresentProjection.TryProject(Owner, identity with { AttemptId = Guid.NewGuid() }, proof, Request, header));
    }

    [Fact]
    public async Task ByteOrEventCapStopsReadingWithoutExtraQualifiedHeader()
    {
        foreach (var limit in new[] { Request.Capture with { MaxObservations = 1 }, Request.Capture with { MaxPayloadBytes = 33 } })
        {
            var port = new FakeReaderPort { FinishedOnClose = new(ConsumerReadEnd.Cancelled, Confirmation.Confirmed, 0) };
            var result = await Run(Consumer(port), port, Request with { Capture = limit });
            Assert.Equal(1, result.AcceptedHeaders);
            Assert.Equal(1, result.QualifiedHeaders);
            Assert.Equal(32L, result.PayloadBytes);
            Assert.True(result.Issues.HasFlag(ConsumerIssue.InputLimit));
            Assert.Single(port.Closed);
        }
    }

    [Fact]
    public async Task CallbackAtExpiredMonotonicDeadlineIsRejectedBeforeBudgetChanges()
    {
        var clock = new SyntheticClock();
        var port = new FakeReaderPort { BeforeSecond = () => clock.Tick += TimeSpan.FromSeconds(2).Ticks,
            FinishedOnClose = new(ConsumerReadEnd.Cancelled, Confirmation.Confirmed, 0) };
        var result = await Run(Consumer(port, clock: clock), port);
        Assert.True(result.Issues.HasFlag(ConsumerIssue.Deadline));
        Assert.Equal(1, result.AcceptedHeaders);
        Assert.Equal(1, result.QualifiedHeaders);
    }

    [Fact]
    public async Task UnconfirmedOpenTimesOutAndCannotBeRetriedOrClosedByGuess()
    {
        var port = new FakeReaderPort { DelayOpen = true };
        var consumer = Consumer(port, TimeSpan.FromMilliseconds(100));
        var result = await Run(consumer, port).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(ConsumerOpenState.Unconfirmed, result.Open);
        Assert.Empty(port.Closed);
        Assert.Equal(ConsumerIssue.AlreadyUsed, (await Run(consumer, port)).Issues);
        port.LateOpen.TrySetResult(new(ConsumerOpenState.Opened, port.Acquired));
        Assert.Empty(port.Closed);
        Assert.DoesNotContain("process", port.Calls);
    }

    [Fact]
    public async Task EarlyReaderReturnDoesNotInventOwnerStopOrZeroLoss()
    {
        var port = new FakeReaderPort { FinishInProcess = new(ConsumerReadEnd.Exhausted, Confirmation.Confirmed, null) };
        var result = await Run(Consumer(port), port);
        Assert.True(result.Issues.HasFlag(ConsumerIssue.ReadEndedEarly));
        Assert.True(result.Issues.HasFlag(ConsumerIssue.LossUnknown));
        Assert.Equal(Confirmation.Unconfirmed, result.ControllerStop);
        Assert.Null(result.EventsLost);
        Assert.Null(result.ConsumerDrops);
        Assert.Single(port.Closed);
    }

    [Fact]
    public async Task StopReceiptForAnotherControllerNeverSuppliesCounters()
    {
        var port = new FakeReaderPort { FinishedOnClose = new(ConsumerReadEnd.Exhausted, Confirmation.Confirmed, 0) };
        var pending = Run(Consumer(port), port);
        await port.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        port.ControllerStop.TrySetResult(new(Owner with { Id = Guid.NewGuid() }, new(Confirmation.Confirmed, 0, 0, 0)));
        var result = await pending;
        Assert.Equal(Confirmation.Unconfirmed, result.ControllerStop);
        Assert.True(result.Issues.HasFlag(ConsumerIssue.ControllerStopUnconfirmed));
        Assert.Null(result.EventsLost);
        Assert.Null(result.RealTimeBuffersLost);
        Assert.Null(result.LogBuffersLost);
        Assert.Single(port.Closed);
    }

    private static FixturePresentHeader Header(ProcessingIdentity identity, long tick, long sequence) => new(identity, Request.Capture.Target,
        DxgiProviderFilters.Provider, DxgiProviderFilters.PresentStart, 0, 32, 77, new FixtureReaderClock(6, 1000), tick, sequence);

    private sealed class SyntheticClock : TimeProvider
    {
        public long Tick { get; set; }
        public override long GetTimestamp() => Tick;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }
    private sealed class FakeReaderPort : IFakeRealtimeReaderPort
    {
        // Stop receipt and reader completion really are independent signals. Inline completion of stop makes its
        // order before reader deterministic; the consumer itself never signals this task.
        public TaskCompletionSource<OwnedControllerStop> ControllerStop { get; } = new();
        public TaskCompletionSource<ConsumerReadReply> ReaderEnd { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<ConsumerOpenReply> LateOpen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Calls { get; } = [];
        public List<ProcessingIdentity> Closed { get; } = [];
        public ProcessingIdentity? Acquired { get; private set; }
        public Func<FixturePresentHeader, bool>? Deliver { get; private set; }
        public bool ReaderEndedWhenClosed { get; private set; }
        public bool LoseBeforeOpen { get; init; }
        public bool DelayOpen { get; init; }
        public Action? OnOpen { get; init; }
        public Action? BeforeSecond { get; init; }
        public string? OpenIssue { get; init; }
        public ConsumerCloseState CloseState { get; init; } = ConsumerCloseState.Closed;
        public ConsumerReadReply? FinishedOnClose { get; init; }
        public ConsumerReadReply? FinishInProcess { get; init; }
        public Func<FixturePresentHeader, FixturePresentHeader>? SecondHeader { get; init; }

        public Task<SessionIdentity?> Inspect(ulong handle)
        {
            Calls.Add("inspect"); Assert.Equal(Owner.Handle, handle);
            return Task.FromResult<SessionIdentity?>(LoseBeforeOpen || (Acquired is not null && OpenIssue == "controller-lost-after-open") ? null : Owner);
        }
        public Task<ConsumerOpenReply> OpenAsync(SessionIdentity confirmedOwner, Guid requestedAttempt, ConsumerRequest exactRequest)
        {
            Calls.Add("open"); Assert.Equal(Owner, confirmedOwner);
            Acquired = new(9, requestedAttempt);
            OnOpen?.Invoke();
            if (DelayOpen) return LateOpen.Task;
            if (OpenIssue == "denied") return Task.FromResult(new ConsumerOpenReply(ConsumerOpenState.Denied, Acquired));
            if (OpenIssue == "invalid-handle") return Task.FromResult(new ConsumerOpenReply(ConsumerOpenState.Opened, Acquired with { Handle = 0 }));
            if (OpenIssue == "control-number") return Task.FromResult(new ConsumerOpenReply(ConsumerOpenState.Opened, Acquired with { Handle = Owner.Handle }));
            if (OpenIssue == "wrong-attempt") return Task.FromResult(new ConsumerOpenReply(ConsumerOpenState.Opened, Acquired with { AttemptId = Guid.NewGuid() }));
            FixtureBindingProof? binding = OpenIssue switch
            {
                "missing-binding" => null,
                "different-bound-controller" => new(Acquired, Owner with { Id = Guid.NewGuid() }, exactRequest),
                "different-bound-processing" => new(Acquired with { AttemptId = Guid.NewGuid() }, Owner, exactRequest),
                "different-bound-request" => new(Acquired, Owner, exactRequest with { SelectedStreamToken = 88 }),
                _ => new(Acquired, Owner, exactRequest),
            };
            return Task.FromResult(new ConsumerOpenReply(ConsumerOpenState.Opened, Acquired, binding));
        }
        public Task<ConsumerReadReply> ProcessAsync(ProcessingIdentity acquired, Func<FixturePresentHeader, bool> onHeader)
        {
            Calls.Add("process"); Assert.Equal(Acquired, acquired); Deliver = onHeader;
            if (onHeader(Header(acquired, 10, 1)))
            {
                BeforeSecond?.Invoke();
                var second = Header(acquired, 20, 2);
                onHeader(SecondHeader?.Invoke(second) ?? second);
            }
            Started.TrySetResult();
            return FinishInProcess is null ? ReaderEnd.Task : Task.FromResult(FinishInProcess);
        }
        public Task<ConsumerCloseState> CloseAsync(ProcessingIdentity acquired)
        {
            Calls.Add("close"); Assert.Equal(Acquired, acquired); Closed.Add(acquired);
            ReaderEndedWhenClosed = ReaderEnd.Task.IsCompleted;
            if (FinishedOnClose is not null) ReaderEnd.TrySetResult(FinishedOnClose);
            return Task.FromResult(CloseState);
        }
        public void ConfirmStop() => ControllerStop.TrySetResult(new(Owner, new(Confirmation.Confirmed, 0, 0, 0)));
    }
}
