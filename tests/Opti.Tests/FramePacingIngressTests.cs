using System.Text.Json;
using Opti.Core.Stutter;
using Opti.Measure.Capture;

namespace Opti.Tests;

public sealed class FramePacingIngressTests
{
    private static readonly FramePacingClock Clock = new(7, 1000);
    private static readonly FramePacingRange Capture = new(Clock, 1000, 1200);
    private static readonly ReplayProcessIdentity Process = new(420001, 99000001);
    private static readonly ReplayStreamIdentity Target = new(Process, ReplayPresentSource.DxgiPresentCall, 88800001);
    private static readonly ReplayCompletion Completion = new(ReplayEnd.Exhausted, ReplayConfirmation.Confirmed, ReplayConfirmation.Confirmed, 0);
    private static readonly FramePacingCaptureQuality Quality = new(true, true, 0, 0, 0, Completion);
    private static readonly FramePacingIngressSourceReport Report = new(Quality, 0, Process, true);
    private static readonly FramePacingPolicy Policy = new(FramePacingLongRule.StrictAbove33Ms);

    private static FramePacingObservation Obs(long? sequence, long? tick) => new(Target, Clock, tick, sequence);
    private static FramePacingSegment Span(long start = 1000, long end = 1200, FramePacingActivity activity = FramePacingActivity.ActiveFocused)
        => new(Target, new(Clock, start, end), activity);
    private static FramePacingIngress New(FramePacingPolicy? policy = null, FramePacingOrigin origin = FramePacingOrigin.OfflineReplay)
        => new(origin, ReplayMode.Game, Target, Capture, policy ?? Policy);
    private static FramePacingIngress Prepared(FramePacingPolicy? policy = null)
    {
        var ingress = New(policy);
        Assert.Equal(FramePacingIngressDelivery.Accepted, ingress.TryRecordActivity(Span()));
        Assert.Equal(FramePacingIngressDelivery.Accepted, ingress.TryRecord(Obs(71, 1000)));
        Assert.Equal(FramePacingIngressDelivery.Accepted, ingress.TryRecord(Obs(72, 1050)));
        return ingress;
    }
    private static FramePacingEvidence Analyze(FramePacingIngressResult result) => FramePacingAnalyzer.Analyze(result.LocalContract!);
    private static void NotComplete(FramePacingIngressResult result, FramePacingIngressIssue issue)
    {
        Assert.NotEqual(FramePacingIngressState.FrozenCandidate, result.State);
        Assert.True(result.Issues.HasFlag(issue), $"Expected {issue}; actual {result.Issues}");
        Assert.False(result.IsNativeEvidence);
        Assert.False(result.IsComparable);
        if (result.LocalContract is not null)
        {
            var analyzed = Analyze(result);
            Assert.NotEqual(FramePacingStatus.CompleteObserved, analyzed.Status);
            Assert.Null(analyzed.EpisodesPerMinute);
            Assert.Empty(analyzed.Hypotheses);
            Assert.False(analyzed.IsNativeEvidence);
        }
    }

    [Fact]
    public void CompleteNormalizedMetadataIsFrozenVerbatimAndOnlyAnalyzerCalculatesCadence()
    {
        var ingress = Prepared();
        var result = ingress.Close(Report);
        Assert.Equal(FramePacingIngressState.FrozenCandidate, result.State);
        Assert.Equal(FramePacingIngressIssue.None, result.Issues);
        Assert.Equal(2, result.ExaminedObservations);
        Assert.Equal(2, result.RetainedObservations);
        Assert.Equal(1, result.ExaminedActivitySegments);
        Assert.Equal(1, result.RetainedActivitySegments);
        Assert.Equal(Report, result.SourceReport);
        var contract = Assert.IsType<FramePacingContract>(result.LocalContract);
        Assert.Equal(Quality, contract.Quality);
        Assert.Equal(new[] { Obs(71, 1000), Obs(72, 1050) }, contract.Observations!);
        Assert.Equal(Span(), Assert.Single(contract.Segments!));
        Assert.Null(contract.Context);
        Assert.Throws<NotSupportedException>(() => ((IList<FramePacingObservation>)contract.Observations!)[0] = default);
        Assert.Throws<NotSupportedException>(() => ((IList<FramePacingSegment>)contract.Segments!)[0] = default);
        Assert.False(result.IsNativeEvidence);
        Assert.False(result.IsComparable);
        var analyzed = Analyze(result);
        Assert.Equal(FramePacingStatus.CompleteObserved, analyzed.Status);
        Assert.Equal(new FramePacingEpisode(0, 50, 1, 50, 50), Assert.Single(analyzed.Episodes));
        Assert.False(analyzed.IsNativeEvidence);
        var json = JsonSerializer.Serialize(result);
        foreach (var raw in new[] { "420001", "99000001", "88800001", "LocalContract", "SourceReport", "CreationToken", "StreamToken", "payload" })
            Assert.DoesNotContain(raw, json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OtherNormalizedStreamsConsumeDeliveryBudgetButDoNotRetainOtherIdentities()
    {
        var ingress = New();
        ingress.TryRecordActivity(Span());
        ingress.TryRecord(Obs(1, 1000));
        Assert.Equal(FramePacingIngressDelivery.IgnoredOtherStream, ingress.TryRecord(Obs(900, 1010) with { Stream = Target with { StreamToken = 7 } }));
        Assert.Equal(FramePacingIngressDelivery.IgnoredOtherStream, ingress.TryRecord(Obs(901, 1020) with { Stream = Target with { Source = ReplayPresentSource.D3d9PresentCall } }));
        Assert.Equal(FramePacingIngressDelivery.IgnoredOtherStream, ingress.TryRecord(Obs(902, 1030) with { Stream = Target with { Process = new ReplayProcessIdentity(420002, 99000002) } }));
        ingress.TryRecord(Obs(2, 1050));
        var result = ingress.Close(Report);
        Assert.Equal(FramePacingIngressState.FrozenCandidate, result.State);
        Assert.Equal(5, result.ExaminedObservations);
        Assert.Equal(3, result.IgnoredOtherObservations);
        Assert.Equal(new[] { Obs(1, 1000), Obs(2, 1050) }, result.LocalContract!.Observations!);
        Assert.Equal(new FramePacingEpisode(0, 50, 1, 50, 50), Assert.Single(Analyze(result).Episodes));
    }

    [Fact]
    public void VerifiedReusedPidHaltsIngressEvenWhenReplacementStreamIsUnknown()
    {
        var ingress = Prepared();
        Assert.Equal(FramePacingIngressDelivery.Unavailable, ingress.TryRecord(Obs(73, 1060) with
        { Stream = new ReplayStreamIdentity(Process with { CreationToken = Process.CreationToken + 1 }, Target.Source, 0) }));
        Assert.Equal(FramePacingIngressDelivery.Unavailable, ingress.TryRecord(Obs(74, 1100)));
        var result = ingress.Close(Report);
        NotComplete(result, FramePacingIngressIssue.TargetIdentityChanged);
        Assert.Equal(3, result.ExaminedObservations);
        Assert.Equal(new[] { Obs(71, 1000), Obs(72, 1050) }, result.LocalContract!.Observations!);
        Assert.Equal(1, Analyze(result).EligibleIntervals);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingIdentityKeepsAnUnknownBoundaryWithoutRawMetadataOrInventedSequence(bool absent)
    {
        var ingress = Prepared();
        var unknown = Obs(999999, 1099) with { Stream = absent ? null : Target with { StreamToken = 0 } };
        Assert.Equal(FramePacingIngressDelivery.AcceptedIncomplete, ingress.TryRecord(unknown));
        ingress.TryRecord(Obs(73, 1100));
        ingress.TryRecord(Obs(74, 1150));
        var result = ingress.Close(Report);
        NotComplete(result, FramePacingIngressIssue.IdentityUnverified);
        Assert.Equal(new FramePacingObservation(null, default, null, null), result.LocalContract!.Observations![2]);
        Assert.Equal(Obs(73, 1100), result.LocalContract.Observations[3]);
        Assert.Equal(Obs(74, 1150), result.LocalContract.Observations[4]);
        var analyzed = Analyze(result);
        Assert.True(analyzed.Issues.HasFlag(FramePacingIssue.TargetUnverified));
        Assert.Equal(2, analyzed.EligibleIntervals);
        Assert.Equal(100d, analyzed.ObservedActiveDurationMs);
        Assert.Equal(2, analyzed.ObservedEpisodeCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1L)]
    public void UnknownSequenceIsNeverSynthesizedFromCallbackCount(long? sequence)
    {
        var ingress = Prepared();
        Assert.Equal(FramePacingIngressDelivery.AcceptedIncomplete, ingress.TryRecord(Obs(sequence, 1060)));
        ingress.TryRecord(Obs(73, 1100));
        ingress.TryRecord(Obs(74, 1150));
        var result = ingress.Close(Report);
        NotComplete(result, FramePacingIngressIssue.SequenceUnverified);
        Assert.Null(result.LocalContract!.Observations![2].Sequence);
        Assert.Equal(73L, result.LocalContract.Observations[3].Sequence);
        Assert.Equal(74L, result.LocalContract.Observations[4].Sequence);
        var analyzed = Analyze(result);
        Assert.True(analyzed.Issues.HasFlag(FramePacingIssue.SequenceUnverified));
        Assert.Equal(2, analyzed.EligibleIntervals);
    }

    [Fact]
    public void GapsAndDuplicateChronologyArePreservedForTheAnalyzerInsteadOfRepairedByIngress()
    {
        var ingress = Prepared();
        ingress.TryRecord(Obs(78, 1100)); // explicit source sequence gap
        ingress.TryRecord(Obs(79, 1150));
        ingress.TryRecord(Obs(79, 1150)); // duplicate delivery remains visible
        var result = ingress.Close(Report);
        Assert.Equal(FramePacingIngressState.FrozenCandidate, result.State); // custody, not chronology
        Assert.Equal(new[] { Obs(71, 1000), Obs(72, 1050), Obs(78, 1100), Obs(79, 1150), Obs(79, 1150) }, result.LocalContract!.Observations!);
        var analyzed = Analyze(result);
        Assert.Equal(FramePacingStatus.Partial, analyzed.Status);
        Assert.True(analyzed.Issues.HasFlag(FramePacingIssue.SequenceGap));
        Assert.True(analyzed.Issues.HasFlag(FramePacingIssue.DuplicateObservation));
        Assert.Equal(2, analyzed.EligibleIntervals);
        Assert.Null(analyzed.EpisodesPerMinute);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1L)]
    [InlineData(1200L)]
    public void UnverifiedOrOutsideTimestampStaysUnknownInsteadOfBeingClamped(long? tick)
    {
        var ingress = Prepared();
        Assert.Equal(FramePacingIngressDelivery.AcceptedIncomplete, ingress.TryRecord(Obs(73, tick)));
        ingress.TryRecord(Obs(74, 1100));
        ingress.TryRecord(Obs(75, 1150));
        var result = ingress.Close(Report);
        NotComplete(result, FramePacingIngressIssue.TimestampUnverified);
        Assert.Null(result.LocalContract!.Observations![2].Tick);
        Assert.Equal(73L, result.LocalContract.Observations[2].Sequence);
        Assert.True(Analyze(result).Issues.HasFlag(FramePacingIssue.InvalidTimestamp));
    }

    [Theory]
    [InlineData(8, 1000L)]
    [InlineData(7, 999L)]
    public void ClockMismatchHaltsSelectedEvidenceEvenIfTicksLookPlausible(int domain, long frequency)
    {
        var ingress = Prepared();
        Assert.Equal(FramePacingIngressDelivery.Unavailable, ingress.TryRecord(Obs(73, 1100) with { Clock = new(domain, frequency) }));
        Assert.Equal(FramePacingIngressDelivery.Unavailable, ingress.TryRecord(Obs(74, 1150)));
        var result = ingress.Close(Report);
        NotComplete(result, FramePacingIngressIssue.ClockMismatch);
        Assert.Equal(FramePacingIngressState.Unavailable, result.State);
        Assert.True(result.SourceReport.Acquisition.ClockContinuous);
        Assert.False(result.LocalContract!.Quality.ClockContinuous);
        Assert.Equal(FramePacingStatus.Unavailable, Analyze(result).Status);
        Assert.Null(Analyze(result).ObservedActiveDurationMs);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public void UnconfirmedIndependentActivitySourceCannotMakeStoredActiveSpanEligible(bool? confirmed)
    {
        var result = Prepared().Close(Report with { ActivitySourceConfirmed = confirmed });
        NotComplete(result, FramePacingIngressIssue.ActivityUnconfirmed);
        Assert.Equal(FramePacingIngressState.Unavailable, result.State);
        Assert.Null(result.LocalContract!.Segments);
        Assert.Equal(0, result.RetainedActivitySegments);
        Assert.Null(Analyze(result).ObservedActiveDurationMs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void MalformedActivityIdentityClockOrRangeIsNotReassignedOrTrimmed(int variant)
    {
        var ingress = Prepared();
        var segment = variant switch { 0 => Span() with { Stream = Target with { StreamToken = 2 } },
            1 => Span() with { Range = Capture with { Clock = Clock with { Domain = 8 } } }, _ => Span(990, 1200) };
        Assert.Equal(FramePacingIngressDelivery.Rejected, ingress.TryRecordActivity(segment));
        var result = ingress.Close(Report);
        NotComplete(result, FramePacingIngressIssue.ActivityInvalid);
        Assert.Null(result.LocalContract!.Segments);
        Assert.Null(Analyze(result).ObservedActiveDurationMs);
    }

    [Fact]
    public void NoActivityAndExplicitUnknownActivityDoNotBecomeFocus()
    {
        var empty = New();
        empty.TryRecord(Obs(1, 1000)); empty.TryRecord(Obs(2, 1150));
        var result = empty.Close(Report);
        NotComplete(result, FramePacingIngressIssue.NoActivity);
        Assert.Null(Analyze(result).ObservedThresholds);
        var unknown = New();
        Assert.Equal(FramePacingIngressDelivery.AcceptedIncomplete, unknown.TryRecordActivity(Span(activity: FramePacingActivity.Unknown)));
        unknown.TryRecord(Obs(1, 1000)); unknown.TryRecord(Obs(2, 1150));
        result = unknown.Close(Report);
        NotComplete(result, FramePacingIngressIssue.ActivityUnconfirmed);
        Assert.Equal(FramePacingActivity.Unknown, Assert.Single(result.LocalContract!.Segments!).Activity);
        Assert.Null(Analyze(result).ObservedThresholds);
    }

    [Fact]
    public void ActivityOverlapsAndGapsAreDeliveredUnchangedForAnalyzerValidation()
    {
        var ingress = New();
        ingress.TryRecordActivity(Span(1000, 1100)); ingress.TryRecordActivity(Span(1120, 1200));
        ingress.TryRecord(Obs(1, 1000)); ingress.TryRecord(Obs(2, 1050)); ingress.TryRecord(Obs(3, 1130)); ingress.TryRecord(Obs(4, 1180));
        var result = ingress.Close(Report);
        Assert.Equal(FramePacingIssue.ActivityCoverageUnknown, Analyze(result).Issues);
        Assert.Equal(2, Analyze(result).EligibleIntervals);
        ingress = New();
        ingress.TryRecordActivity(Span(1000, 1150)); ingress.TryRecordActivity(Span(1100, 1200));
        ingress.TryRecord(Obs(1, 1000)); ingress.TryRecord(Obs(2, 1050));
        result = ingress.Close(Report);
        Assert.Equal(FramePacingStatus.Unavailable, Analyze(result).Status);
        Assert.True(Analyze(result).Issues.HasFlag(FramePacingIssue.ActivityTimelineInvalid));
    }

    [Theory]
    [InlineData(0, FramePacingIngressIssue.LossUnknown)]
    [InlineData(1, FramePacingIngressIssue.LossReported)]
    [InlineData(2, FramePacingIngressIssue.LossUnknown)]
    [InlineData(3, FramePacingIngressIssue.LossReported)]
    [InlineData(4, FramePacingIngressIssue.LossUnknown)]
    [InlineData(5, FramePacingIngressIssue.LossReported)]
    [InlineData(6, FramePacingIngressIssue.LossUnknown)]
    [InlineData(7, FramePacingIngressIssue.LossReported)]
    [InlineData(8, FramePacingIngressIssue.LossUnknown)]
    [InlineData(9, FramePacingIngressIssue.LossReported)]
    [InlineData(10, FramePacingIngressIssue.CompletionUnconfirmed)]
    [InlineData(11, FramePacingIngressIssue.CompletionUnconfirmed)]
    public void IndependentLossChannelsAndStopDrainNeverBecomeZeroOrInventedCompletion(int variant, FramePacingIngressIssue issue)
    {
        var report = variant switch
        {
            0 => Report with { Acquisition = Quality with { ProviderEventsLost = null } },
            1 => Report with { Acquisition = Quality with { ProviderEventsLost = 1 } },
            2 => Report with { Acquisition = Quality with { RealTimeBuffersLost = null } },
            3 => Report with { Acquisition = Quality with { RealTimeBuffersLost = 1 } },
            4 => Report with { LogBuffersLost = null },
            5 => Report with { LogBuffersLost = 1 },
            6 => Report with { Acquisition = Quality with { ConsumerDrops = null } },
            7 => Report with { Acquisition = Quality with { ConsumerDrops = 1 } },
            8 => Report with { Acquisition = Quality with { Completion = Completion with { SourceDroppedObservations = null } } },
            9 => Report with { Acquisition = Quality with { Completion = Completion with { SourceDroppedObservations = 1 } } },
            10 => Report with { Acquisition = Quality with { Completion = Completion with { Stop = ReplayConfirmation.Failed } } },
            _ => Report with { Acquisition = Quality with { Completion = Completion with { Drain = ReplayConfirmation.Unreported } } },
        };
        var result = Prepared().Close(report);
        NotComplete(result, issue);
        Assert.Equal(report, result.SourceReport);
        Assert.Equal(report.Acquisition.Completion.Stop, result.LocalContract!.Quality.Completion.Stop);
        Assert.Equal(report.Acquisition.Completion.Drain, result.LocalContract.Quality.Completion.Drain);
        if (variant is 4 or 5) Assert.Null(result.LocalContract.Quality.Completion.SourceDroppedObservations);
        Assert.Equal(1, Analyze(result).EligibleIntervals); // only descriptive prefix
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void MissingOrDifferentFinalLifetimeCannotBeRecoveredFromSelectedRequest(int variant)
    {
        var report = Report with { FinalProcessIdentity = variant == 0 ? null : Process with { CreationToken = 90000002 } };
        var result = Prepared().Close(report);
        NotComplete(result, FramePacingIngressIssue.FinalIdentityUnconfirmed);
        Assert.Equal(report, result.SourceReport);
        Assert.Equal(1, Analyze(result).EligibleIntervals);
    }

    [Theory]
    [InlineData(0, FramePacingIngressIssue.SourceUnconfirmed)]
    [InlineData(1, FramePacingIngressIssue.ClockUnconfirmed)]
    public void UnknownSourceOrClockReceiptMakesCadenceUnavailableEvenForPlausibleMetadata(int variant, FramePacingIngressIssue issue)
    {
        var report = Report with { Acquisition = variant == 0 ? Quality with { SourceEnabled = null } : Quality with { ClockContinuous = null } };
        var result = Prepared().Close(report);
        NotComplete(result, issue);
        Assert.Equal(FramePacingIngressState.Unavailable, result.State);
        Assert.Equal(FramePacingStatus.Unavailable, Analyze(result).Status);
    }

    [Fact]
    public void ObservationCapCountsOtherStreamsAndStopsAllDeliveriesWithoutInventingUnseenTail()
    {
        var ingress = New(Policy with { MaxObservations = 2 });
        ingress.TryRecordActivity(Span());
        ingress.TryRecord(Obs(1, 1000));
        ingress.TryRecord(Obs(70, 1020) with { Stream = Target with { StreamToken = 9 } });
        Assert.Equal(FramePacingIngressDelivery.LimitReached, ingress.TryRecord(Obs(2, 1050)));
        Assert.Equal(FramePacingIngressDelivery.LimitReached, ingress.TryRecord(Obs(3, 1100)));
        Assert.Equal(FramePacingIngressDelivery.LimitReached, ingress.TryRecordActivity(Span()));
        var result = ingress.Close(Report);
        NotComplete(result, FramePacingIngressIssue.InputLimit);
        Assert.Equal(2, result.ExaminedObservations);
        Assert.Equal(1, result.RetainedObservations);
        Assert.Equal(1, result.IgnoredOtherObservations);
        Assert.Null(result.LocalContract!.Quality.Completion.SourceDroppedObservations);
        Assert.Null(Analyze(result).ObservedActiveDurationMs);
        // Exactly reaching the cap and independently reporting completion isn't itself truncation.
        var exact = Prepared(Policy with { MaxObservations = 2 }).Close(Report);
        Assert.Equal(FramePacingIngressState.FrozenCandidate, exact.State);
    }

    [Fact]
    public void ActivityDeliveryCapIsIndependentAndAlsoStopsFurtherObservationDeliveries()
    {
        var ingress = New(Policy with { MaxSegments = 1 });
        Assert.Equal(FramePacingIngressDelivery.Accepted, ingress.TryRecordActivity(Span()));
        Assert.Equal(FramePacingIngressDelivery.LimitReached, ingress.TryRecordActivity(Span()));
        Assert.Equal(FramePacingIngressDelivery.LimitReached, ingress.TryRecord(Obs(1, 1000)));
        var result = ingress.Close(Report);
        NotComplete(result, FramePacingIngressIssue.InputLimit);
        Assert.Equal(1, result.ExaminedActivitySegments);
        Assert.Equal(0, result.ExaminedObservations);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void CancellationBeforeOrAtCloseCannotBeConvertedIntoSuccessfulExhaustion(int variant)
    {
        var ingress = Prepared();
        if (variant == 0) Assert.True(ingress.Cancel());
        if (variant == 1) Assert.Equal(FramePacingIngressDelivery.Cancelled, ingress.TryRecord(Obs(73, 1100), new CancellationToken(true)));
        if (variant < 2) Assert.Equal(FramePacingIngressDelivery.Cancelled, ingress.TryRecordActivity(Span()));
        var result = ingress.Close(Report, new CancellationToken(variant == 2));
        Assert.Equal(FramePacingIngressState.Cancelled, result.State);
        NotComplete(result, FramePacingIngressIssue.Cancelled);
        Assert.Equal(2, result.ExaminedObservations);
        Assert.Equal(Report, result.SourceReport);
        Assert.Equal(ReplayEnd.Cancelled, result.LocalContract!.Quality.Completion.End);
        Assert.Equal(ReplayConfirmation.Confirmed, result.LocalContract.Quality.Completion.Drain);
        Assert.Equal(FramePacingStatus.Cancelled, Analyze(result).Status);
    }

    [Fact]
    public void SealedSnapshotRejectsLateCallbacksAndRepeatedCloseWithoutChangingItsReceipt()
    {
        var ingress = Prepared();
        var result = ingress.Close(Report);
        Parallel.For(0, 40, i =>
        {
            Assert.Equal(FramePacingIngressDelivery.Closed, ingress.TryRecord(Obs(100 + i, 1100), new CancellationToken(true)));
            Assert.Equal(FramePacingIngressDelivery.Closed, ingress.TryRecordActivity(Span()));
        });
        Assert.False(ingress.Cancel());
        Assert.Same(result, ingress.Close(default, new CancellationToken(true)));
        Assert.Equal(Report, result.SourceReport);
        Assert.Equal(2, result.ExaminedObservations);
        Assert.Equal(1, result.ExaminedActivitySegments);
        Assert.Equal(2, result.LocalContract!.Observations!.Count);
    }

    [Fact]
    public async Task ConcurrentDeliveryAndCloseHaveOneLinearizedOutcomeAndNoMutationAfterSeal()
    {
        var ingress = Prepared();
        using var release = new ManualResetEventSlim(false);
        var delivery = Task.Run(() => { release.Wait(); return ingress.TryRecord(Obs(73, 1100)); });
        var sealedResult = Task.Run(() => { release.Wait(); return ingress.Close(Report); });
        release.Set();
        var status = await delivery;
        var result = await sealedResult;
        Assert.True(status is FramePacingIngressDelivery.Accepted or FramePacingIngressDelivery.Closed);
        Assert.Equal(status == FramePacingIngressDelivery.Accepted ? 3 : 2, result.LocalContract!.Observations!.Count);
        Assert.Same(result, ingress.Close(default));
        Assert.Equal(FramePacingIngressDelivery.Closed, ingress.TryRecord(Obs(74, 1150)));
    }

    [Fact]
    public void MonitorAllOrMissingPinnedIdentityCannotBecomeAFrameContractEvenWithPlausibleMetadata()
    {
        var monitor = new FramePacingIngress(FramePacingOrigin.OfflineReplay, ReplayMode.MonitorAll, Target, Capture, Policy);
        Assert.Equal(FramePacingIngressDelivery.Unavailable, monitor.TryRecord(Obs(1, 1000)));
        Assert.Equal(FramePacingIngressDelivery.Unavailable, monitor.TryRecordActivity(Span()));
        var result = monitor.Close(Report);
        NotComplete(result, FramePacingIngressIssue.ScopeUnavailable);
        Assert.Null(result.LocalContract);
        var unknown = new FramePacingIngress(FramePacingOrigin.OfflineReplay, ReplayMode.Game, null, Capture, Policy);
        Assert.Equal(FramePacingIngressDelivery.Unavailable, unknown.TryRecord(Obs(1, 1000)));
        result = unknown.Close(Report);
        NotComplete(result, FramePacingIngressIssue.SelectedStreamUnverified);
        Assert.Null(result.LocalContract);
    }

    [Fact]
    public void ReportedNormalizedEtwOriginDoesNotMakeTheFrozenReceiptOrAnalyzerNativeEvidence()
    {
        var ingress = New(origin: FramePacingOrigin.NormalizedEtwPresentCalls);
        ingress.TryRecordActivity(Span()); ingress.TryRecord(Obs(1, 1000)); ingress.TryRecord(Obs(2, 1050));
        var result = ingress.Close(Report);
        Assert.Equal(FramePacingOrigin.NormalizedEtwPresentCalls, result.LocalContract!.ReportedOrigin);
        Assert.False(result.IsNativeEvidence);
        Assert.False(Analyze(result).IsNativeEvidence);
        Assert.False(Analyze(result).IsComparable);
    }

    [Fact]
    public void InvalidStorageConfigurationRejectedBeforeReceivingAnyMetadata()
    {
        Assert.Throws<ArgumentException>(() => New(Policy with { MaxObservations = 0 }));
        Assert.Throws<ArgumentException>(() => New(Policy with { MaxSegments = FramePacingAnalyzer.MaximumSegments + 1 }));
        Assert.Throws<ArgumentException>(() => new FramePacingIngress(FramePacingOrigin.OfflineReplay, ReplayMode.Game, Target,
            Capture with { Clock = default }, Policy));
    }
}
