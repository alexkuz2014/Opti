using Opti.AntiStutterCapture.Experimental;

namespace Opti.AntiStutterCapture.Experimental.Tests;

public sealed class VideoMemoryBudgetProbeTests
{
    // All values below are invented; the port never calls the operating system or a real process.
    private static readonly VideoMemoryClock Clock = new(new Guid("15ce0ecf-0779-4c0c-91b5-b36fc3df394e"), 1_000);
    private static readonly VideoMemoryClock OtherClock = new(new Guid("0f7df085-aa4d-448f-933c-9c3754837cef"), 1_000);
    private static readonly TargetInstance Target = new(101, 2_000);
    private static readonly VideoMemoryNode Node = new(0xff00123455667788, 1, 2, VideoMemorySegment.Local);
    private static readonly VideoMemoryProbeRequest Request = new(Target,
        new(Target, Node, new(Clock, 100, 400), VideoMemoryRenderEvidence.IndependentlyCorrelated),
        new(Clock, 50, 500), 100);

    [Fact]
    public void NativeFactoryRemainsHardDisabledAndManagedLayoutDoesNotEnableIt()
    {
        if (IntPtr.Size == 8) Assert.True(NativeVideoMemoryBudgetPort.HasExpectedX64Layout());
        Assert.False(NativeVideoMemoryBudgetPort.IsAvailable);
        Assert.Null(NativeVideoMemoryBudgetPort.TryCreateValidated(Clock));
        Assert.Null(NativeVideoMemoryBudgetPort.TryCreateValidated(default));
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public void SameTargetAdapterNodeAndClockReturnOnlyUnqualifiedPair(bool local)
    {
        var node = Node with { Segment = local ? VideoMemorySegment.Local : VideoMemorySegment.NonLocal };
        var request = Request with { Render = Request.Render with { Node = node } };
        var fake = new FakePort();
        var probe = new VideoMemoryBudgetProbe(fake);
        var result = probe.Run(request, true);
        Assert.Equal(VideoMemoryProbeStatus.ApiSampleUnqualified, result.Status);
        var sample = Assert.IsType<VideoMemoryUnqualifiedSample>(result.Sample);
        Assert.Equal(Target, sample.Target);
        Assert.Equal(node, sample.Node);
        Assert.Equal(new VideoMemoryCallBracket(Clock, 150, 151), sample.Bracket);
        Assert.Equal(new VideoMemoryAccountingPair(9_000, 8_000), sample.Accounting);
        Assert.False(sample.CanQualifyTargetBudget);
        Assert.False(sample.IsNativeEvidence);
        Assert.False(result.CanQualifyTargetBudget);
        Assert.False(result.IsComparable);
        Assert.False(result.CanAuthorizeActions);
        Assert.Equal(Target, fake.OpenedTarget);
        Assert.Equal(Node.Luid, fake.OpenedLuid);
        Assert.Equal(node, fake.QueriedNode);
        Assert.Equal(new[] { "open-process", "check-target", "open-adapter", "check-target", "clock", "query", "clock", "check-target", "close-adapter", "close-process" }, fake.Calls);
        Assert.Equal(VideoMemoryProbeStatus.AlreadyUsed, probe.Run(request, true).Status);
        Assert.Single(fake.Calls, c => c == "query");
    }

    [Fact]
    public void EqualQpcEndpointsAndActualZeroPairAreRawSampleNotPositiveEvidence()
    {
        var fake = new FakePort { Pair = new(0, 0), After = new(Clock, 150) };
        var result = new VideoMemoryBudgetProbe(fake).Run(Request, true);
        var sample = Assert.IsType<VideoMemoryUnqualifiedSample>(result.Sample);
        Assert.Equal(sample.Bracket.Before, sample.Bracket.After);
        Assert.Equal(new VideoMemoryAccountingPair(0, 0), sample.Accounting);
        Assert.False(result.CanQualifyTargetBudget);
    }

    [Fact]
    public void ConsentAndCollectorSelfAreRefusedBeforePortOperations()
    {
        var fake = new FakePort { CollectorPid = Target.Pid };
        Denied(new VideoMemoryBudgetProbe(fake).Run(Request, true), VideoMemoryProbeStatus.Refused);
        fake.CollectorPid = 999;
        Denied(new VideoMemoryBudgetProbe(fake).Run(Request, false), VideoMemoryProbeStatus.Refused);
        fake.CollectorPid = 0;
        Denied(new VideoMemoryBudgetProbe(fake).Run(Request, true), VideoMemoryProbeStatus.Refused);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public void InvalidOrUnverifiedBindingsNeverBecomeAnotherScope()
    {
        var variants = new[]
        {
            Request with { Target = default },
            Request with { Render = Request.Render with { Target = Target with { CreationToken = 3_000 } } },
            Request with { Render = Request.Render with { Evidence = VideoMemoryRenderEvidence.Unverified } },
            Request with { Render = Request.Render with { Node = Node with { Luid = 0 } } },
            Request with { Render = Request.Render with { Node = Node with { ObservedPhysicalNodeCount = 0 } } },
            Request with { Render = Request.Render with { Node = Node with { PhysicalNode = Node.ObservedPhysicalNodeCount } } },
            Request with { Render = Request.Render with { Node = Node with { Segment = (VideoMemorySegment)900 } } },
            Request with { Render = Request.Render with { Range = new(OtherClock, 100, 400) } },
            Request with { Capture = new(Clock, 500, 500) },
            Request with { MaximumSampleSpanTicks = 0 },
            Request with { MaximumSampleSpanTicks = Clock.Frequency + 1 },
        };
        foreach (var request in variants)
        {
            var fake = new FakePort();
            Denied(new VideoMemoryBudgetProbe(fake).Run(request, true), VideoMemoryProbeStatus.InvalidRequest);
            Assert.Empty(fake.Calls);
        }
    }

    [Theory]
    [InlineData(0, false)] [InlineData(1, false)] [InlineData(2, true)]
    public void TargetLifetimeChangeAtAnyCheckDropsSampleAndClosesExactLeases(int failedCheck, bool queryOccurred)
    {
        var fake = new FakePort { FailTargetCheck = failedCheck };
        Denied(new VideoMemoryBudgetProbe(fake).Run(Request, true), VideoMemoryProbeStatus.TargetUnavailable);
        Assert.Equal(queryOccurred, fake.Calls.Contains("query"));
        Assert.Equal(failedCheck != 0, fake.Calls.Contains("close-adapter"));
        Assert.Equal("close-process", fake.Calls.Last());
        Assert.Single(fake.Calls, c => c == "close-process");
    }

    [Fact]
    public void UnavailableProcessOrGraphicsAdapterDoNotFallbackOrCloseUnacquiredLease()
    {
        var noProcess = new FakePort { ProcessUnavailable = true };
        Denied(new VideoMemoryBudgetProbe(noProcess).Run(Request, true), VideoMemoryProbeStatus.TargetUnavailable);
        Assert.Equal(new[] { "open-process" }, noProcess.Calls);
        var noAdapter = new FakePort { AdapterUnavailable = true };
        Denied(new VideoMemoryBudgetProbe(noAdapter).Run(Request, true), VideoMemoryProbeStatus.AdapterUnavailable);
        Assert.Equal(new[] { "open-process", "check-target", "open-adapter", "close-process" }, noAdapter.Calls);
    }

    [Fact]
    public void MismatchedAdapterLeaseIsNotQueriedAndIsReleasedOnce()
    {
        var fake = new FakePort { ReturnedLuid = Node.Luid + 1 };
        Denied(new VideoMemoryBudgetProbe(fake).Run(Request, true), VideoMemoryProbeStatus.AdapterUnavailable);
        Assert.DoesNotContain("query", fake.Calls);
        Assert.Equal(new[] { "close-adapter", "close-process" }, fake.Calls.TakeLast(2));
    }

    [Fact]
    public void ClockSourceAndBothWindowsAreCheckedBeforeDispatch()
    {
        foreach (var reading in new VideoMemoryClockReading?[] { null, new(OtherClock, 150), new(Clock with { Frequency = 2_000 }, 150), new(Clock, 99), new(Clock, 400), new(Clock, -1) })
        {
            var fake = new FakePort { Before = reading };
            Denied(new VideoMemoryBudgetProbe(fake).Run(Request, true), VideoMemoryProbeStatus.ClockUnavailable);
            Assert.DoesNotContain("query", fake.Calls);
            Assert.Equal(new[] { "close-adapter", "close-process" }, fake.Calls.TakeLast(2));
        }
    }

    [Fact]
    public void RegressingOutOfWindowMismatchedOrTooWideBracketDoesNotPublish()
    {
        foreach (var reading in new VideoMemoryClockReading?[] { null, new(OtherClock, 151), new(Clock with { Frequency = 2_000 }, 151), new(Clock, 149), new(Clock, 400), new(Clock, 251), new(Clock, long.MaxValue) })
        {
            var fake = new FakePort { After = reading };
            Denied(new VideoMemoryBudgetProbe(fake).Run(Request, true), VideoMemoryProbeStatus.ClockUnavailable);
            Assert.Single(fake.Calls, c => c == "query");
            Assert.Equal(new[] { "close-adapter", "close-process" }, fake.Calls.TakeLast(2));
        }
    }

    [Fact]
    public void FailureIsNotZeroUsageAndCannotRetry()
    {
        var fake = new FakePort { ApiAcknowledged = false };
        var probe = new VideoMemoryBudgetProbe(fake);
        Denied(probe.Run(Request, true), VideoMemoryProbeStatus.ApiFailed);
        Denied(probe.Run(Request, true), VideoMemoryProbeStatus.AlreadyUsed);
        Assert.Single(fake.Calls, c => c == "query");
        Assert.Equal(new[] { "close-adapter", "close-process" }, fake.Calls.TakeLast(2));
    }

    [Fact]
    public void ExceptionsAndUnconfirmedCleanupNeverReleaseSample()
    {
        var throwing = new FakePort { QueryThrows = true };
        Denied(new VideoMemoryBudgetProbe(throwing).Run(Request, true), VideoMemoryProbeStatus.Unconfirmed);
        Assert.Equal(new[] { "close-adapter", "close-process" }, throwing.Calls.TakeLast(2));
        foreach (var fake in new[]
        {
            new FakePort { CloseAdapterOk = false }, new FakePort { CloseAdapterThrows = true }, new FakePort { CloseProcessOk = false },
        })
        {
            var probe = new VideoMemoryBudgetProbe(fake);
            Denied(probe.Run(Request, true), VideoMemoryProbeStatus.CleanupUnconfirmed);
            Denied(probe.Run(Request, true), VideoMemoryProbeStatus.AlreadyUsed);
            Assert.Single(fake.Calls, c => c == "close-adapter");
            Assert.Single(fake.Calls, c => c == "close-process");
        }
    }

    [Theory]
    [InlineData("before")]
    [InlineData("clock")]
    [InlineData("query")]
    [InlineData("close-adapter")]
    public void CancellationBeforeDuringOrAfterCallDiscardsSampleAndDoesNotAbandonAcquiredLeases(string when)
    {
        using var cts = new CancellationTokenSource();
        var fake = new FakePort { OnCall = call => { if (call == when) cts.Cancel(); } };
        if (when == "before") cts.Cancel();
        Denied(new VideoMemoryBudgetProbe(fake).Run(Request, true, cts.Token), VideoMemoryProbeStatus.Cancelled);
        Assert.Equal(when is "query" or "close-adapter", fake.Calls.Contains("query"));
        if (when == "before") Assert.Empty(fake.Calls);
        else Assert.Equal(new[] { "close-adapter", "close-process" }, fake.Calls.TakeLast(2));
    }

    private static void Denied(VideoMemoryProbeResult result, VideoMemoryProbeStatus expected)
    {
        Assert.Equal(expected, result.Status);
        Assert.Null(result.Sample);
        Assert.False(result.CanQualifyTargetBudget);
        Assert.False(result.CanAuthorizeActions);
    }

    private sealed class FakePort : IVideoMemoryQueryPort, IVideoMemoryProcessLease, IVideoMemoryAdapterLease
    {
        public int CollectorPid { get; set; } = 999;
        public bool ProcessUnavailable, AdapterUnavailable, QueryThrows, CloseAdapterThrows;
        public bool ApiAcknowledged = true, CloseAdapterOk = true, CloseProcessOk = true;
        public int FailTargetCheck = -1;
        public ulong ReturnedLuid = Node.Luid;
        public VideoMemoryClockReading? Before = new(Clock, 150), After = new(Clock, 151);
        public VideoMemoryAccountingPair Pair = new(9_000, 8_000);
        public List<string> Calls { get; } = [];
        public Action<string>? OnCall;
        public TargetInstance? OpenedTarget;
        public ulong? OpenedLuid;
        public VideoMemoryNode? QueriedNode;
        private int _targetChecks, _clockReads;
        ulong IVideoMemoryAdapterLease.Luid => ReturnedLuid;
        private void Record(string call) { Calls.Add(call); OnCall?.Invoke(call); }
        public IVideoMemoryProcessLease? OpenExactProcess(TargetInstance target) { Record("open-process"); OpenedTarget = target; return ProcessUnavailable ? null : this; }
        public IVideoMemoryAdapterLease? OpenExactAdapter(ulong luid) { Record("open-adapter"); OpenedLuid = luid; return AdapterUnavailable ? null : this; }
        public bool IsSameLivingTarget(TargetInstance target) { Record("check-target"); return target == OpenedTarget && _targetChecks++ != FailTargetCheck; }
        public VideoMemoryClockReading? ReadClock() { Record("clock"); return _clockReads++ == 0 ? Before : After; }
        public bool TryQuery(IVideoMemoryProcessLease process, IVideoMemoryAdapterLease adapter, VideoMemoryNode node, out VideoMemoryAccountingPair pair)
        {
            Record("query");
            Assert.Same(this, process); Assert.Same(this, adapter); QueriedNode = node;
            if (QueryThrows) throw new InvalidOperationException();
            pair = Pair;
            return ApiAcknowledged;
        }
        bool IVideoMemoryAdapterLease.Close() { Record("close-adapter"); if (CloseAdapterThrows) throw new InvalidOperationException(); return CloseAdapterOk; }
        bool IVideoMemoryProcessLease.Close() { Record("close-process"); return CloseProcessOk; }
    }
}
