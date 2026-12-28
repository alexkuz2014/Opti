using System.Text.Json;
using Opti.Core.Stutter;
using Opti.Measure.Capture;

namespace Opti.Tests;

public sealed class CaptureReplayCollectorTests
{
    private static readonly ReplayProcessIdentity Process = new(420001, 99000001);
    private static readonly ReplayStreamIdentity Selected = new(Process, ReplayPresentSource.DxgiPresentCall, 88800001);
    private static readonly ReplayClock Clock = new(1, 1000);
    private static readonly ReplayCompletion Exhausted = new(ReplayEnd.Exhausted, ReplayConfirmation.Confirmed, ReplayConfirmation.Confirmed, 0);

    private static ReplayCaptureRequest Request(ReplayMode mode = ReplayMode.Game, int maxObservations = 10,
        int maxIntervals = 10) => new(mode, mode == ReplayMode.MonitorAll ? null : Selected, Clock, 1000, 1100, 10,
            maxObservations, maxIntervals);

    private static ReplayObservation Frame(long? seq, long? tick, ReplayActivity activity = ReplayActivity.ActiveFocused) =>
        new(Selected, Clock, tick, seq, activity);

    private static ReplayCaptureEvidence Read(ReplayCaptureRequest request, params ReplayObservation[] observations)
    {
        var collector = new CaptureReplayCollector(request);
        foreach (var observation in observations) Assert.True(collector.TryRecord(observation));
        return collector.Complete(Exhausted);
    }

    [Theory]
    [InlineData(ReplayMode.Game)]
    [InlineData(ReplayMode.Application)]
    public void CompleteReplayKeepsOnlySelectedStreamIntervalsAndNeverBecomesMeasurement(ReplayMode mode)
    {
        var differentChain = Selected with { StreamToken = 7 };
        var anotherSource = Selected with { Source = ReplayPresentSource.D3d9PresentCall };
        var anotherProcess = Selected with { Process = new ReplayProcessIdentity(420002, 99000002) };
        var report = Read(Request(mode), Frame(8, 1005), Frame(999, 1008) with { Stream = differentChain },
            Frame(900, 1012) with { Stream = anotherSource }, Frame(700, 1018) with { Stream = anotherProcess },
            Frame(9, 1040), Frame(10, 1095));

        Assert.Equal(ReplayStatus.CompleteReplay, report.Status);
        Assert.Equal(ReplayIssue.None, report.Issues);
        Assert.Equal(6, report.Observations);
        Assert.Equal(Selected, report.Target!.RequestedStream);
        Assert.Equal(3, report.Target.OtherObservations);
        Assert.Equal(3, report.Target.ActiveObservations);
        Assert.Equal(0, report.Target.ExcludedObservations);
        Assert.Equal(0, report.Target.DroppedIntervals);
        Assert.Equal(1000L, report.Target.Frequency);
        Assert.Equal(new[] { new ReplayPresentInterval(5, 40), new ReplayPresentInterval(40, 95) }, report.Target.Intervals);
        Assert.False(report.IsNativeCapture);
        Assert.False(report.IsComparable);
        string json = JsonSerializer.Serialize(report);
        Assert.Contains("opti-offline-capture-replay", json);
        Assert.DoesNotContain("420001", json);
        Assert.DoesNotContain("99000001", json);
        Assert.DoesNotContain("88800001", json);
        Assert.DoesNotContain("RequestedStream", json);
        Assert.DoesNotContain("frametimesms", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fps", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("action", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cause", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MonitorAllCountsInputNeverSelectingIdentityOrProducingFrameEvidence()
    {
        var report = Read(Request(ReplayMode.MonitorAll), Frame(0, 1000), Frame(1, 1050),
            Frame(null, 1099, ReplayActivity.Unknown) with { Stream = null });
        Assert.Equal(ReplayStatus.CompleteReplay, report.Status);
        Assert.Equal(3, report.Observations);
        Assert.Equal(ReplayIssue.None, report.Issues);
        Assert.Null(report.Target);
        Assert.False(report.IsComparable);
        Assert.False(report.IsNativeCapture);
        Assert.DoesNotContain("420001", JsonSerializer.Serialize(report));
    }

    [Fact]
    public void MonitorAllStillReportsUnverifiedClockOrTimeWithoutInventingTarget()
    {
        var report = Read(Request(ReplayMode.MonitorAll), Frame(0, 1000),
            Frame(1, 1050) with { Clock = Clock with { Domain = 2 } }, Frame(2, 1100));
        Assert.Equal(ReplayStatus.PartialReplay, report.Status);
        Assert.Equal(ReplayIssue.ClockMismatch | ReplayIssue.OutsideWindow, report.Issues);
        Assert.Null(report.Target);
    }

    [Theory]
    [InlineData(ReplayActivity.Unfocused, ReplayIssue.InactiveContext)]
    [InlineData(ReplayActivity.Inactive, ReplayIssue.InactiveContext)]
    [InlineData(ReplayActivity.Unknown, ReplayIssue.UnknownContext)]
    [InlineData((ReplayActivity)100, ReplayIssue.UnknownContext)]
    public void ExcludedActivityBreaksBothSidesOfInterval(ReplayActivity activity, ReplayIssue issue)
    {
        var report = Read(Request(), Frame(0, 1000), Frame(1, 1010), Frame(2, 1020, activity),
            Frame(3, 1080), Frame(4, 1095));
        Assert.Equal(ReplayStatus.PartialReplay, report.Status);
        Assert.Equal(issue, report.Issues);
        Assert.Equal(4, report.Target!.ActiveObservations);
        Assert.Equal(1, report.Target.ExcludedObservations);
        Assert.Equal(new[] { new ReplayPresentInterval(0, 10), new ReplayPresentInterval(80, 95) }, report.Target.Intervals);
    }

    [Theory]
    [InlineData(0UL)] // Lifetime evidence is meaningful even without a verified new swap chain.
    [InlineData(99UL)]
    public void ReusedPidCannotJoinOldLifetimeEvenIfOldStreamLaterAppears(ulong streamToken)
    {
        var changed = new ReplayStreamIdentity(new(Process.Pid, Process.CreationToken + 1), Selected.Source, streamToken);
        var report = Read(Request(), Frame(0, 1000), Frame(1, 1010), Frame(2, 1040) with { Stream = changed },
            Frame(3, 1070), Frame(4, 1095));
        Assert.Equal(ReplayStatus.PartialReplay, report.Status);
        Assert.True(report.Issues.HasFlag(ReplayIssue.TargetIdentityChanged));
        Assert.Equal(3, report.Target!.ExcludedObservations);
        Assert.Equal(2, report.Target.ActiveObservations);
        Assert.Equal(new ReplayPresentInterval(0, 10), Assert.Single(report.Target.Intervals));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void UnverifiedIdentityCannotSupplyOrBridgeAnInterval(int unknown)
    {
        ReplayStreamIdentity? stream = unknown switch
        {
            0 => null,
            1 => Selected with { Process = new(Process.Pid, 0) },
            _ => Selected with { StreamToken = 0 },
        };
        var report = Read(Request(), Frame(0, 1000), Frame(1, 1020) with { Stream = stream }, Frame(2, 1080), Frame(3, 1095));
        Assert.Equal(ReplayStatus.PartialReplay, report.Status);
        Assert.True(report.Issues.HasFlag(ReplayIssue.UnverifiedIdentity));
        Assert.Equal(1, report.Target!.ExcludedObservations);
        Assert.Equal(new ReplayPresentInterval(80, 95), Assert.Single(report.Target.Intervals));
    }

    [Fact]
    public void MissingSequenceOrdinalStartsANewSegmentInsteadOfInventingLongFrame()
    {
        var report = Read(Request(), Frame(8, 1000), Frame(9, 1010), Frame(11, 1080), Frame(12, 1095));
        Assert.Equal(ReplayStatus.PartialReplay, report.Status);
        Assert.Equal(ReplayIssue.SequenceGap, report.Issues);
        Assert.Equal(new[] { new ReplayPresentInterval(0, 10), new ReplayPresentInterval(80, 95) }, report.Target!.Intervals);
    }

    [Theory]
    [InlineData(8L, 1030L, ReplayIssue.DuplicateObservation)]
    [InlineData(8L, 1010L, ReplayIssue.DuplicateObservation)]
    [InlineData(9L, 1010L, ReplayIssue.DuplicateObservation)]
    [InlineData(7L, 1030L, ReplayIssue.TimelineRegression)]
    [InlineData(9L, 1001L, ReplayIssue.TimelineRegression)]
    [InlineData(null, 1030L, ReplayIssue.InvalidSequence)]
    [InlineData(-1L, 1030L, ReplayIssue.InvalidSequence)]
    [InlineData(9L, null, ReplayIssue.InvalidTimestamp)]
    [InlineData(9L, -1L, ReplayIssue.InvalidTimestamp)]
    [InlineData(9L, 1100L, ReplayIssue.OutsideWindow)]
    [InlineData(9L, 999L, ReplayIssue.OutsideWindow)]
    public void InvalidTimeOrOrdinalDoesNotResetHighWaterMarkOrBridgeInterval(long? sequence, long? tick, ReplayIssue expected)
    {
        var report = Read(Request(), Frame(7, 1000), Frame(8, 1010), Frame(sequence, tick), Frame(9, 1080), Frame(10, 1095));
        Assert.Equal(ReplayStatus.PartialReplay, report.Status);
        Assert.Equal(expected, report.Issues);
        Assert.Equal(4, report.Target!.ActiveObservations);
        Assert.Equal(new[] { new ReplayPresentInterval(0, 10), new ReplayPresentInterval(80, 95) }, report.Target.Intervals);
    }

    [Theory]
    [InlineData(2, 1000)]
    [InlineData(1, 999)]
    public void ClockMismatchNeverBecomesAnIntervalEvenWithPlausibleTimestamp(int domain, long frequency)
    {
        var report = Read(Request(), Frame(0, 1000), Frame(1, 1010), Frame(2, 1050) with { Clock = new(domain, frequency) },
            Frame(3, 1080), Frame(4, 1095));
        Assert.Equal(ReplayStatus.PartialReplay, report.Status);
        Assert.True(report.Issues.HasFlag(ReplayIssue.ClockMismatch));
        Assert.Equal(new[] { new ReplayPresentInterval(0, 10), new ReplayPresentInterval(80, 95) }, report.Target!.Intervals);
    }

    [Fact]
    public void ALongConsecutiveActivePresentIntervalRemainsDescriptiveRatherThanAnInventedTransportGap()
    {
        var report = Read(Request(), Frame(80, 1000), Frame(81, 1099));
        Assert.Equal(ReplayStatus.CompleteReplay, report.Status);
        Assert.Equal(new ReplayPresentInterval(0, 99), Assert.Single(report.Target!.Intervals));
        Assert.False(report.IsComparable);
    }

    [Theory]
    [InlineData(1040, 1099)]
    [InlineData(1000, 1060)]
    public void ExhaustedSourceCannotClaimCoverageOfUnobservedWindowBoundaries(long first, long last)
    {
        var report = Read(Request(), Frame(0, first), Frame(1, last));
        Assert.Equal(ReplayStatus.PartialReplay, report.Status);
        Assert.Equal(ReplayIssue.WindowNotCovered, report.Issues);
        Assert.Single(report.Target!.Intervals);
    }

    [Fact]
    public void EmptyAndOnlyUnfocusedInputsNeverSupplyFrames()
    {
        var empty = Read(Request());
        Assert.Equal(ReplayStatus.NoEligibleData, empty.Status);
        Assert.Empty(empty.Target!.Intervals);
        var idle = Read(Request(), Frame(0, 1000, ReplayActivity.Unfocused), Frame(1, 1099, ReplayActivity.Inactive));
        Assert.Equal(ReplayStatus.PartialReplay, idle.Status);
        Assert.Equal(ReplayIssue.InactiveContext, idle.Issues);
        Assert.Equal(0, idle.Target!.ActiveObservations);
        Assert.Empty(idle.Target.Intervals);
    }

    [Fact]
    public void InputCapCountsOnlyActuallyRejectedDeliveriesAndCannotBeErasedBySuccessfulDrainReport()
    {
        var collector = new CaptureReplayCollector(Request(maxObservations: 2));
        Assert.True(collector.TryRecord(Frame(0, 1000)));
        Assert.True(collector.TryRecord(Frame(1, 1095)));
        Assert.False(collector.TryRecord(Frame(2, 1096)));
        Assert.False(collector.TryRecord(Frame(3, 1097)));
        var report = collector.Complete(Exhausted);
        Assert.Equal(2, report.Observations);
        Assert.Equal(2, report.RejectedByLimit);
        Assert.Equal(ReplayIssue.InputLimit, report.Issues);
        Assert.Equal(ReplayStatus.PartialReplay, report.Status);
        Assert.Equal(new ReplayPresentInterval(0, 95), Assert.Single(report.Target!.Intervals));
        var exactly = Read(Request(maxObservations: 2), Frame(0, 1000), Frame(1, 1095));
        Assert.Equal(ReplayStatus.CompleteReplay, exactly.Status);
        Assert.Equal(0, exactly.RejectedByLimit);
    }

    [Fact]
    public void TheBoundedIntervalPrefixAndDroppedIntervalCountAreExplicit()
    {
        var report = Read(Request(maxObservations: 6, maxIntervals: 1), Frame(0, 1000), Frame(1, 1020),
            Frame(2, 1040), Frame(3, 1070), Frame(4, 1095));
        Assert.Equal(ReplayStatus.PartialReplay, report.Status);
        Assert.Equal(ReplayIssue.IntervalLimit, report.Issues);
        Assert.Equal(5, report.Target!.ActiveObservations);
        Assert.Equal(3, report.Target.DroppedIntervals);
        Assert.Equal(new ReplayPresentInterval(0, 20), Assert.Single(report.Target.Intervals));
        Assert.Throws<NotSupportedException>(() => ((IList<ReplayPresentInterval>)report.Target.Intervals)[0] = default);
    }

    [Theory]
    [InlineData(ReplayEnd.Unreported, ReplayConfirmation.Confirmed, ReplayConfirmation.Confirmed, 0L, ReplayIssue.SourceEndUnconfirmed)]
    [InlineData(ReplayEnd.Faulted, ReplayConfirmation.Confirmed, ReplayConfirmation.Confirmed, 0L, ReplayIssue.SourceEndUnconfirmed)]
    [InlineData(ReplayEnd.Exhausted, ReplayConfirmation.Failed, ReplayConfirmation.Confirmed, 0L, ReplayIssue.StopUnconfirmed)]
    [InlineData(ReplayEnd.Exhausted, ReplayConfirmation.Confirmed, ReplayConfirmation.Failed, 0L, ReplayIssue.DrainUnconfirmed)]
    [InlineData(ReplayEnd.Exhausted, ReplayConfirmation.Confirmed, ReplayConfirmation.Unreported, 0L, ReplayIssue.DrainUnconfirmed)]
    [InlineData(ReplayEnd.Exhausted, ReplayConfirmation.Confirmed, ReplayConfirmation.Confirmed, null, ReplayIssue.SourceLossUnknown)]
    [InlineData(ReplayEnd.Exhausted, ReplayConfirmation.Confirmed, ReplayConfirmation.Confirmed, -1L, ReplayIssue.SourceLossUnknown)]
    [InlineData(ReplayEnd.Exhausted, ReplayConfirmation.Confirmed, ReplayConfirmation.Confirmed, 9L, ReplayIssue.SourceReportedLoss)]
    public void CompletionAndSourceLossRemainIndependentOfRetainedIntervals(ReplayEnd end, ReplayConfirmation stop,
        ReplayConfirmation drain, long? lost, ReplayIssue expected)
    {
        var collector = new CaptureReplayCollector(Request());
        Assert.True(collector.TryRecord(Frame(0, 1000)));
        Assert.True(collector.TryRecord(Frame(1, 1095)));
        var report = collector.Complete(new(end, stop, drain, lost));
        Assert.Equal(ReplayStatus.PartialReplay, report.Status);
        Assert.Equal(expected, report.Issues);
        Assert.Equal(stop, report.Completion.Stop);
        Assert.Equal(drain, report.Completion.Drain);
        Assert.Equal(lost >= 0 ? lost : null, report.Completion.SourceDroppedObservations);
        Assert.Equal(new ReplayPresentInterval(0, 95), Assert.Single(report.Target!.Intervals));
        Assert.False(report.IsComparable);
    }

    [Theory]
    [InlineData(false, ReplayConfirmation.Confirmed)]
    [InlineData(true, ReplayConfirmation.Failed)]
    public void CancelledReplayRetainsDrainReportButNeverProcessesMoreFramesOrPublishesSuccess(bool cancelledToken, ReplayConfirmation drain)
    {
        var collector = new CaptureReplayCollector(Request());
        Assert.True(collector.TryRecord(Frame(0, 1000)));
        Assert.True(collector.TryRecord(Frame(1, 1095)));
        if (!cancelledToken) collector.Cancel();
        Assert.False(collector.TryRecord(Frame(2, 1096), new CancellationToken(cancelledToken)));
        Assert.False(collector.TryRecord(Frame(3, 1097)));
        var report = collector.Complete(new(ReplayEnd.Cancelled, ReplayConfirmation.Confirmed, drain, null));
        Assert.Equal(ReplayStatus.CancelledReplay, report.Status);
        Assert.Equal(2, report.Observations);
        Assert.True(report.Issues.HasFlag(ReplayIssue.Cancelled));
        Assert.Equal(drain, report.Completion.Drain);
        Assert.Null(report.Completion.SourceDroppedObservations);
        Assert.Single(report.Target!.Intervals);
        Assert.False(report.IsComparable);
        Assert.Throws<InvalidOperationException>(() => collector.Complete(Exhausted));
        Assert.Throws<InvalidOperationException>(() => collector.TryRecord(Frame(4, 1098)));
        Assert.Throws<InvalidOperationException>(() => collector.Cancel());
    }

    [Fact]
    public void CancellationBetweenLastDeliveryAndCompletionCannotPublishSuccessfulReplay()
    {
        var collector = new CaptureReplayCollector(Request());
        Assert.True(collector.TryRecord(Frame(0, 1000)));
        Assert.True(collector.TryRecord(Frame(1, 1095)));
        var report = collector.Complete(Exhausted, new CancellationToken(true));
        Assert.Equal(ReplayStatus.CancelledReplay, report.Status);
        Assert.Equal(ReplayIssue.Cancelled, report.Issues);
        Assert.Equal(Exhausted, report.Completion); // The fixture's source report remains separate.
        Assert.Single(report.Target!.Intervals);
    }

    [Fact]
    public void RelativeIntervalArithmeticDoesNotOverflowAtLargeValidTickAndOrdinalOrigins()
    {
        var req = Request() with { StartTick = long.MaxValue - 100, EndTick = long.MaxValue };
        var report = Read(req, Frame(long.MaxValue - 2, long.MaxValue - 100), Frame(long.MaxValue - 1, long.MaxValue - 60),
            Frame(long.MaxValue, long.MaxValue - 1));
        Assert.Equal(ReplayStatus.CompleteReplay, report.Status);
        Assert.Equal(new[] { new ReplayPresentInterval(0, 40), new ReplayPresentInterval(40, 99) }, report.Target!.Intervals);
    }

    [Fact]
    public void ModeIdentityClockRangeAndCapacityMustBeBoundedBeforeAnyInput()
    {
        var req = Request();
        foreach (var invalid in new[]
        {
            req with { Mode = (ReplayMode)0 }, req with { SelectedStream = null },
            req with { SelectedStream = Selected with { Process = default } },
            req with { SelectedStream = Selected with { StreamToken = 0 } },
            req with { Mode = ReplayMode.MonitorAll }, req with { Clock = default },
            req with { EndTick = req.StartTick }, req with { StartTick = -1 }, req with { EndTick = long.MaxValue },
            req with { BoundaryToleranceTicks = 0 }, req with { BoundaryToleranceTicks = 51 },
            req with { MaxObservations = 0 }, req with { MaxIntervals = 0 },
            req with { MaxObservations = CaptureReplayCollector.MaximumObservations + 1 },
            req with { MaxIntervals = CaptureReplayCollector.MaximumIntervals + 1 },
        }) Assert.Throws<ArgumentException>(() => new CaptureReplayCollector(invalid));
    }
}
