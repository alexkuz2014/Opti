using System.Text.Json;
using Opti.Core.Stutter;
using Opti.Measure.Capture;

namespace Opti.Tests;

public sealed class FramePacingAnalyzerTests
{
    private static readonly FramePacingClock Clock = new(7, 1000);
    private static readonly ReplayProcessIdentity Process = new(420001, 99000001);
    private static readonly ReplayStreamIdentity Target = new(Process, ReplayPresentSource.DxgiPresentCall, 88800001);
    private static readonly ReplayCompletion Completion = new(ReplayEnd.Exhausted, ReplayConfirmation.Confirmed, ReplayConfirmation.Confirmed, 0);
    private static readonly FramePacingCaptureQuality Quality = new(true, true, 0, 0, 0, Completion);
    private static readonly FramePacingPolicy Policy = new(FramePacingLongRule.StrictAbove33Ms);

    private static FramePacingRange Range(long start, long end) => new(Clock, start, end);
    private static FramePacingSegment Span(long start, long end, FramePacingActivity activity = FramePacingActivity.ActiveFocused)
        => new(Target, Range(start, end), activity);
    private static FramePacingObservation Observation(long? sequence, long? tick) => new(Target, Clock, tick, sequence);
    private static FramePacingObservation[] At(params long[] ticks) => ticks.Select((tick, i) => Observation(i, tick)).ToArray();
    private static FramePacingContract Contract(IReadOnlyList<FramePacingObservation>? observations, long start = 1000, long end = 2000,
        IReadOnlyList<FramePacingSegment>? spans = null) => new(FramePacingOrigin.OfflineReplay, ReplayMode.Game,
            Target, Range(start, end), Quality, Policy, spans ?? [Span(start, end)], observations);
    private static FramePacingContextEvidence Signal(ulong id, FramePacingContextKind kind, long start, long end) =>
        new(id, kind, FramePacingContextScope.ExactTarget, Target, Range(start, end), FramePacingQualification.QualifiedByIndependentSource, Quality);

    private static void NoMetrics(FramePacingEvidence result)
    {
        Assert.Null(result.ObservedActiveDurationMs);
        Assert.Null(result.ObservedThresholds);
        Assert.Null(result.ObservedEpisodeCount);
        Assert.Null(result.MaxPresentIntervalMs);
        Assert.Null(result.EpisodesPerMinute);
        Assert.Null(result.Percentiles.MedianMs);
        Assert.Null(result.Percentiles.P99Ms);
        Assert.Null(result.Percentiles.P999Ms);
        Assert.Empty(result.Episodes);
        Assert.Empty(result.Hypotheses);
    }

    private static void Partial(FramePacingEvidence result, FramePacingIssue issue)
    {
        Assert.Equal(FramePacingStatus.Partial, result.Status);
        Assert.True(result.Issues.HasFlag(issue), $"Expected {issue}; actual {result.Issues}");
        Assert.Null(result.EpisodesPerMinute);
        Assert.Null(result.Percentiles.MedianMs);
        Assert.Null(result.Percentiles.P95Ms);
        Assert.Null(result.Percentiles.P99Ms);
        Assert.Null(result.Percentiles.P999Ms);
        Assert.Empty(result.Hypotheses);
        Assert.False(result.IsComparable);
    }

    [Fact]
    public void StrictNestedThresholdsAndAdjacentLongIntervalsProduceOneDisjointEpisode()
    {
        var result = FramePacingAnalyzer.Analyze(Contract(At(1000, 1033, 1067, 1117, 1168, 1268, 1369, 1619, 1870)));
        Assert.Equal(FramePacingStatus.CompleteObserved, result.Status);
        Assert.Equal(FramePacingIssue.None, result.Issues);
        Assert.Equal(8, result.EligibleIntervals);
        Assert.Equal(870d, result.ObservedActiveDurationMs);
        Assert.Equal(1000d, result.KnownActiveDurationMs);
        Assert.Equal(new FramePacingThresholdCounts(7, 5, 3, 1), result.ObservedThresholds);
        Assert.Equal(251d, result.MaxPresentIntervalMs);
        Assert.Equal(75.5d, result.Percentiles.MedianMs);
        Assert.Null(result.Percentiles.P95Ms);
        Assert.Equal(1, result.ObservedEpisodeCount);
        Assert.Equal(new FramePacingEpisode(33, 870, 7, 837, 251), Assert.Single(result.Episodes));
        Assert.Equal(60_000d / 870d, result.EpisodesPerMinute!.Value, 9);
        Assert.Equal(1000L, result.RelativeTickFrequency);
        Assert.False(result.IsNativeEvidence);
        Assert.False(result.IsComparable);
        var json = JsonSerializer.Serialize(result);
        foreach (var raw in new[] { "420001", "99000001", "88800001", "StreamToken", "CreationToken", "fps", "action" })
            Assert.DoesNotContain(raw, json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("opti-frame-pacing-evidence", json);
    }

    [Fact]
    public void ConsecutiveLongIntervalsAreNotErasedAsAnAssumedMissingFrame()
    {
        var result = FramePacingAnalyzer.Analyze(Contract(At(1000, 1900)));
        Assert.Equal(FramePacingStatus.CompleteObserved, result.Status);
        Assert.Equal(new FramePacingEpisode(0, 900, 1, 900, 900), Assert.Single(result.Episodes));
        Assert.Equal(new FramePacingThresholdCounts(1, 1, 1, 1), result.ObservedThresholds);
    }

    [Fact]
    public void KnownIdleLoadingAndTransitionAreExcludedAndRateUsesOnlyDisjointObservedActiveIntervals()
    {
        var contract = Contract(At(1005, 1055, 1065, 1115, 1200, 1250, 1300, 1400, 1505, 1570, 1635), 1000, 1700,
            [Span(1000, 1200), Span(1200, 1300, FramePacingActivity.Idle), Span(1300, 1400, FramePacingActivity.Loading),
                Span(1400, 1500, FramePacingActivity.Transition), Span(1500, 1700)]) with { Mode = ReplayMode.Application };
        var result = FramePacingAnalyzer.Analyze(contract);
        Assert.Equal(FramePacingStatus.CompleteObserved, result.Status);
        Assert.Equal(5, result.EligibleIntervals);
        Assert.Equal(240d, result.ObservedActiveDurationMs);
        Assert.Equal(400d, result.KnownActiveDurationMs);
        Assert.Equal(new FramePacingThresholdCounts(4, 2, 0, 0), result.ObservedThresholds);
        Assert.Equal(3, result.ObservedEpisodeCount);
        Assert.Equal(new[] { new FramePacingEpisode(5, 55, 1, 50, 50), new FramePacingEpisode(65, 115, 1, 50, 50),
            new FramePacingEpisode(505, 635, 2, 130, 65) }, result.Episodes);
        Assert.Equal(750d, result.EpisodesPerMinute);
    }

    [Fact]
    public void AdjacentActiveSpansAndHalfOpenBoundariesStillCannotCreateABridgedInterval()
    {
        var result = FramePacingAnalyzer.Analyze(Contract(At(1000, 1050, 1100, 1150), 1000, 1200, [Span(1000, 1100), Span(1100, 1200)]));
        Assert.Equal(FramePacingStatus.CompleteObserved, result.Status);
        Assert.Equal(100, result.ObservedActiveDurationMs);
        Assert.Equal(new[] { new FramePacingEpisode(0, 50, 1, 50, 50), new FramePacingEpisode(100, 150, 1, 50, 50) }, result.Episodes);
    }

    [Fact]
    public void MissingActivityCoveragePreservesOnlyObservedSubsetAndNoRate()
    {
        var result = FramePacingAnalyzer.Analyze(Contract(At(1010, 1050, 1160, 1200), 1000, 1300, [Span(1000, 1100), Span(1150, 1300)]));
        Partial(result, FramePacingIssue.ActivityCoverageUnknown);
        Assert.Equal(80d, result.ObservedActiveDurationMs);
        Assert.Equal(2, result.ObservedEpisodeCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OverlappingOrRegressingActivitySpansAreNotArbitrarilySelected(bool overlap)
    {
        var spans = overlap ? new[] { Span(1000, 1150), Span(1100, 1300, FramePacingActivity.Idle) }
            : new[] { Span(1150, 1300), Span(1000, 1150) };
        var result = FramePacingAnalyzer.Analyze(Contract(At(1005, 1095), 1000, 1300, spans));
        Assert.Equal(FramePacingStatus.Unavailable, result.Status);
        Assert.True(result.Issues.HasFlag(FramePacingIssue.ActivityTimelineInvalid));
        NoMetrics(result);
    }

    [Theory]
    [InlineData(FramePacingActivity.Idle)]
    [InlineData(FramePacingActivity.Loading)]
    [InlineData(FramePacingActivity.Transition)]
    [InlineData(FramePacingActivity.Unfocused)]
    [InlineData(FramePacingActivity.Inactive)]
    public void KnownNonActiveOnlyInputHasNoFrametimeOrEpisodeMetric(FramePacingActivity activity)
    {
        var result = FramePacingAnalyzer.Analyze(Contract(At(1000, 1900), spans: [Span(1000, 2000, activity)]));
        Assert.Equal(FramePacingStatus.NoEligibleData, result.Status);
        Assert.Equal(0d, result.KnownActiveDurationMs);
        NoMetrics(result);
    }

    [Fact]
    public void UnknownActivityOrActiveSpanWithoutIntervalsDoesNotBecomeAZeroEpisodeClaim()
    {
        var unknown = FramePacingAnalyzer.Analyze(Contract(At(1000, 1900), spans: [Span(1000, 2000, FramePacingActivity.Unknown)]));
        Partial(unknown, FramePacingIssue.UnknownActivity);
        Assert.Null(unknown.KnownActiveDurationMs);
        NoMetrics(unknown);
        var onlyOne = FramePacingAnalyzer.Analyze(Contract(At(1000)));
        Partial(onlyOne, FramePacingIssue.ActiveSegmentWithoutIntervals);
        NoMetrics(onlyOne);
    }

    [Theory]
    [InlineData(2, false, false, false, false)]
    [InlineData(3, true, false, false, false)]
    [InlineData(19, true, false, false, false)]
    [InlineData(20, true, true, false, false)]
    [InlineData(99, true, true, false, false)]
    [InlineData(100, true, true, true, false)]
    [InlineData(999, true, true, true, false)]
    [InlineData(1000, true, true, true, true)]
    public void PercentilesRequireTheirOwnExplicitMinimumAndZeroEpisodesIsAnActualObservation(int count, bool median, bool p95, bool p99, bool p999)
    {
        var ticks = Enumerable.Range(0, count + 1).Select(i => 1000L + i).ToArray();
        var result = FramePacingAnalyzer.Analyze(Contract(At(ticks), 1000, 1001L + count));
        Assert.Equal(FramePacingStatus.CompleteObserved, result.Status);
        Assert.Equal(count, result.EligibleIntervals);
        Assert.Equal(median ? 1d : (double?)null, result.Percentiles.MedianMs);
        Assert.Equal(p95 ? 1d : (double?)null, result.Percentiles.P95Ms);
        Assert.Equal(p99 ? 1d : (double?)null, result.Percentiles.P99Ms);
        Assert.Equal(p999 ? 1d : (double?)null, result.Percentiles.P999Ms);
        Assert.Equal(0, result.ObservedEpisodeCount);
        Assert.Equal(new FramePacingThresholdCounts(0, 0, 0, 0), result.ObservedThresholds);
        Assert.Equal(0d, result.EpisodesPerMinute);
    }

    [Fact]
    public void FractionalMillisecondsAtExactBoundariesUseTickArithmeticNotRoundedDisplay()
    {
        var clock = new FramePacingClock(5, 10_000);
        var observations = new[] { 0L, 330, 661, 1161, 1662, 2662, 3663, 6163, 8664 }.Select((tick, i) =>
            new FramePacingObservation(Target, clock, tick, i)).ToArray();
        var range = new FramePacingRange(clock, 0, 9000);
        var result = FramePacingAnalyzer.Analyze(new(FramePacingOrigin.OfflineReplay, ReplayMode.Game, Target, range, Quality, Policy,
            [new FramePacingSegment(Target, range, FramePacingActivity.ActiveFocused)], observations));
        Assert.Equal(FramePacingStatus.CompleteObserved, result.Status);
        Assert.Equal(new FramePacingThresholdCounts(7, 5, 3, 1), result.ObservedThresholds);
        Assert.Equal(250.1d, result.MaxPresentIntervalMs);
    }

    [Theory]
    [InlineData(0, FramePacingIssue.SourceLossUnknown)]
    [InlineData(1, FramePacingIssue.SourceReportedLoss)]
    [InlineData(2, FramePacingIssue.SourceLossUnknown)]
    [InlineData(3, FramePacingIssue.SourceReportedLoss)]
    [InlineData(4, FramePacingIssue.SourceLossUnknown)]
    [InlineData(5, FramePacingIssue.CompletionUnconfirmed)]
    [InlineData(6, FramePacingIssue.CompletionUnconfirmed)]
    public void IndependentLossesOrUnconfirmedCompletionKeepOnlyDescriptiveObservedSubset(int variant, FramePacingIssue issue)
    {
        var quality = variant switch
        {
            0 => Quality with { ProviderEventsLost = null }, 1 => Quality with { ProviderEventsLost = 1 },
            2 => Quality with { RealTimeBuffersLost = null }, 3 => Quality with { ConsumerDrops = 1 },
            4 => Quality with { Completion = Completion with { SourceDroppedObservations = null } },
            5 => Quality with { Completion = Completion with { Drain = ReplayConfirmation.Failed } },
            _ => Quality with { Completion = Completion with { Stop = ReplayConfirmation.Unreported } },
        };
        var result = FramePacingAnalyzer.Analyze(Contract(At(1000, 1050, 1060, 1110)) with { Quality = quality });
        Partial(result, issue);
        Assert.Equal(2, result.ObservedThresholds!.Above33Ms);
        Assert.Equal(2, result.ObservedEpisodeCount);
    }

    [Theory]
    [InlineData(0, FramePacingIssue.SourceUnavailable)]
    [InlineData(1, FramePacingIssue.SourceUnavailable)]
    [InlineData(2, FramePacingIssue.ClockUnconfirmed)]
    [InlineData(3, FramePacingIssue.ClockUnconfirmed)]
    public void NoSourceOrUnverifiedClockCannotProduceEvenCadenceMetrics(int variant, FramePacingIssue issue)
    {
        var quality = variant switch { 0 => Quality with { SourceEnabled = null }, 1 => Quality with { SourceEnabled = false },
            2 => Quality with { ClockContinuous = null }, _ => Quality with { ClockContinuous = false } };
        var result = FramePacingAnalyzer.Analyze(Contract(At(1000, 1900)) with { Quality = quality });
        Assert.Equal(FramePacingStatus.Unavailable, result.Status);
        Assert.True(result.Issues.HasFlag(issue));
        NoMetrics(result);
    }

    [Theory]
    [InlineData(1L, 1050L, FramePacingIssue.DuplicateObservation)]
    [InlineData(1L, 1060L, FramePacingIssue.DuplicateObservation)]
    [InlineData(2L, 1050L, FramePacingIssue.DuplicateObservation)]
    [InlineData(0L, 1060L, FramePacingIssue.TimelineRegression)]
    [InlineData(2L, 1040L, FramePacingIssue.TimelineRegression)]
    [InlineData(null, 1060L, FramePacingIssue.SequenceUnverified)]
    [InlineData(2L, null, FramePacingIssue.InvalidTimestamp)]
    [InlineData(2L, 2000L, FramePacingIssue.InvalidTimestamp)]
    public void InvalidChronologyNeverBridgesAnOtherwiseLongInterval(long? sequence, long? tick, FramePacingIssue issue)
    {
        var result = FramePacingAnalyzer.Analyze(Contract([Observation(0, 1000), Observation(1, 1050), Observation(sequence, tick),
            Observation(2, 1100), Observation(3, 1150)]));
        Partial(result, issue);
        Assert.Equal(2, result.EligibleIntervals);
        Assert.Equal(100d, result.ObservedActiveDurationMs);
        Assert.Equal(2, result.ObservedEpisodeCount);
        Assert.Equal(new[] { new FramePacingEpisode(0, 50, 1, 50, 50), new FramePacingEpisode(100, 150, 1, 50, 50) }, result.Episodes);
    }

    [Fact]
    public void KnownSequenceGapResetsTheActiveAnchorInsteadOfCountingMissingPresentsAsLongFrame()
    {
        var result = FramePacingAnalyzer.Analyze(Contract([Observation(0, 1000), Observation(1, 1050), Observation(4, 1400), Observation(5, 1450)]));
        Partial(result, FramePacingIssue.SequenceGap);
        Assert.Equal(100d, result.ObservedActiveDurationMs);
        Assert.Equal(50d, result.MaxPresentIntervalMs);
        Assert.Equal(2, result.ObservedEpisodeCount);
    }

    [Fact]
    public void UnknownNativeOrdinalCannotBeInventedFromDeliveryOrder()
    {
        var result = FramePacingAnalyzer.Analyze(Contract([Observation(null, 1000), Observation(null, 1900)]) with
            { ReportedOrigin = FramePacingOrigin.NormalizedEtwPresentCalls });
        Partial(result, FramePacingIssue.SequenceUnverified);
        NoMetrics(result);
        Assert.False(result.IsNativeEvidence);
    }

    [Fact]
    public void ExplicitlyPinnedStreamIgnoresOtherKnownStreamsAndCannotMixTheirRates()
    {
        var result = FramePacingAnalyzer.Analyze(Contract([Observation(0, 1000), Observation(77, 1020) with { Stream = Target with { StreamToken = 7 } },
            Observation(28, 1025) with { Stream = Target with { Source = ReplayPresentSource.D3d9PresentCall } }, Observation(1, 1050),
            Observation(999, 1060) with { Stream = Target with { Process = new ReplayProcessIdentity(420002, 99000002) } }, Observation(2, 1100)]));
        Assert.Equal(FramePacingStatus.CompleteObserved, result.Status);
        Assert.Equal(3, result.OtherObservations);
        Assert.Equal(2, result.EligibleIntervals);
        Assert.Equal(new FramePacingEpisode(0, 100, 2, 100, 50), Assert.Single(result.Episodes));
    }

    [Fact]
    public void ReusedPidInvalidatesPinnedLifetimeEvenWithUnknownReplacementChain()
    {
        var changed = new ReplayStreamIdentity(Process with { CreationToken = Process.CreationToken + 1 }, Target.Source, 0);
        var result = FramePacingAnalyzer.Analyze(Contract([Observation(0, 1000), Observation(1, 1050), Observation(2, 1060) with { Stream = changed },
            Observation(3, 1100), Observation(4, 1150)]));
        Partial(result, FramePacingIssue.TargetIdentityChanged);
        Assert.Equal(1, result.EligibleIntervals);
        Assert.Equal(50d, result.ObservedActiveDurationMs);
    }

    [Theory]
    [InlineData(0, FramePacingIssue.TargetUnverified)]
    [InlineData(1, FramePacingIssue.ObservationClockMismatch)]
    public void MissingIdentityOrDifferentTimebaseCannotSupplyAnActiveInterval(int kind, FramePacingIssue issue)
    {
        var invalid = kind == 0 ? Observation(2, 1060) with { Stream = null } : Observation(2, 1060) with { Clock = Clock with { Domain = 8 } };
        var result = FramePacingAnalyzer.Analyze(Contract([Observation(0, 1000), Observation(1, 1050), invalid, Observation(3, 1100), Observation(4, 1150)]));
        Partial(result, issue);
        Assert.Equal(2, result.EligibleIntervals);
        Assert.Equal(2, result.ObservedEpisodeCount);
    }

    [Fact]
    public void LargeAbsoluteClockOriginOnlyProducesRelativeTicksWithoutOverflowOrExposingOrigin()
    {
        long start = long.MaxValue - 1000;
        var result = FramePacingAnalyzer.Analyze(Contract(At(start, start + 40, start + 100), start, long.MaxValue));
        Assert.Equal(FramePacingStatus.CompleteObserved, result.Status);
        Assert.Equal(new FramePacingEpisode(0, 100, 2, 100, 60), Assert.Single(result.Episodes));
        Assert.DoesNotContain(start.ToString(), JsonSerializer.Serialize(result));
    }

    [Fact]
    public void BoundedEpisodeDetailsNeverPretendACompleteListWhenDetailsAreDiscarded()
    {
        var contract = Contract(At(1000, 1050, 1060, 1110, 1120, 1170));
        var result = FramePacingAnalyzer.Analyze(contract with { Policy = Policy with { MaxEpisodes = 1 } });
        Partial(result, FramePacingIssue.EpisodeDetailLimit);
        Assert.Equal(3, result.ObservedEpisodeCount);
        Assert.Equal(2, result.DroppedEpisodeDetails);
        Assert.Equal(new FramePacingEpisode(0, 50, 1, 50, 50), Assert.Single(result.Episodes));
        Assert.Equal(new FramePacingThresholdCounts(3, 0, 0, 0), result.ObservedThresholds);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void CapsRejectTheWholeInputBeforeAnyEvidenceCalculation(int variant)
    {
        var contract = Contract(At(1000, 1050, 1100), spans: [Span(1000, 1500), Span(1500, 2000)]);
        contract = contract with { Context = [Signal(1, FramePacingContextKind.CpuContention, 1005, 1040), Signal(2, FramePacingContextKind.CpuContention, 1060, 1090)],
            Policy = variant switch { 0 => Policy with { MaxObservations = 2 }, 1 => Policy with { MaxSegments = 1 }, _ => Policy with { MaxContextSignals = 1 } } };
        var result = FramePacingAnalyzer.Analyze(contract);
        Assert.Equal(FramePacingStatus.Unavailable, result.Status);
        Assert.Equal(FramePacingIssue.InputLimit, result.Issues);
        Assert.Equal(0, result.Observations);
        NoMetrics(result);
    }

    [Fact]
    public void MonitorAllCannotAcquireAFrameTargetAndReportedNativeSourceCannotCertifyNativeMeasurement()
    {
        var contract = Contract(At(1000, 1900));
        var result = FramePacingAnalyzer.Analyze(contract with { Mode = ReplayMode.MonitorAll });
        Assert.Equal(FramePacingStatus.Unavailable, result.Status);
        Assert.True(result.Issues.HasFlag(FramePacingIssue.MonitorAll));
        NoMetrics(result);
        result = FramePacingAnalyzer.Analyze(contract with { ReportedOrigin = FramePacingOrigin.NormalizedEtwPresentCalls });
        Assert.Equal(FramePacingOrigin.NormalizedEtwPresentCalls, result.ReportedOrigin);
        Assert.False(result.IsNativeEvidence);
        Assert.False(result.IsComparable);
    }

    [Fact]
    public void CancelledAndMissingRealSourceStayUnavailableNotZero()
    {
        var contract = Contract(At(1000, 1900));
        var result = FramePacingAnalyzer.Analyze(contract, new CancellationToken(true));
        Assert.Equal(FramePacingStatus.Cancelled, result.Status);
        NoMetrics(result);
        result = FramePacingAnalyzer.Analyze(contract with { Quality = Quality with { Completion = Completion with { End = ReplayEnd.Cancelled } } });
        Assert.Equal(FramePacingStatus.Cancelled, result.Status);
        NoMetrics(result);
        result = FramePacingAnalyzer.Analyze(contract with { Observations = null });
        Assert.Equal(FramePacingStatus.Unavailable, result.Status);
        NoMetrics(result);
    }

    [Theory]
    [InlineData(FramePacingContextKind.GpuResidency)]
    [InlineData(FramePacingContextKind.GpuPipeline)]
    [InlineData(FramePacingContextKind.CpuContention)]
    [InlineData(FramePacingContextKind.SystemMemory)]
    [InlineData(FramePacingContextKind.DiskOrIo)]
    [InlineData(FramePacingContextKind.Dpc)]
    [InlineData(FramePacingContextKind.ThermalOrPower)]
    public void OnlyIndependentlyQualifiedTargetContextCanHaveRepeatedTemporalOverlapWithoutCausalClaim(FramePacingContextKind kind)
    {
        var contract = Contract(At(1000, 1050, 1060, 1110));
        var result = FramePacingAnalyzer.Analyze(contract with { Context = [Signal(1, kind, 1005, 1040), Signal(2, kind, 1070, 1100)] });
        Assert.Equal(FramePacingStatus.CompleteObserved, result.Status);
        Assert.Equal(FramePacingContextStatus.ObservedOverlap, result.ContextStatus);
        Assert.Equal(new FramePacingHypothesis(kind, 2, FramePacingAssociation.RepeatedIndependentOverlap), Assert.Single(result.Hypotheses));
        Assert.False(result.IsNativeEvidence);
        Assert.False(result.IsComparable);
    }

    [Fact]
    public void ALongSignalOrOverlappingSignalsCannotBeCountedAsTwoIndependentAssociations()
    {
        var contract = Contract(At(1000, 1050, 1060, 1110));
        var signal = Signal(1, FramePacingContextKind.CpuContention, 1005, 1100);
        var one = FramePacingAnalyzer.Analyze(contract with { Context = [signal] });
        Assert.Equal(new FramePacingHypothesis(FramePacingContextKind.CpuContention, 1, FramePacingAssociation.ObservedOverlap), Assert.Single(one.Hypotheses));
        var overlap = FramePacingAnalyzer.Analyze(contract with { Context = [signal, Signal(2, signal.Kind, 1065, 1110)] });
        Assert.Equal(new FramePacingHypothesis(signal.Kind, 1, FramePacingAssociation.ObservedOverlap), Assert.Single(overlap.Hypotheses));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void UnqualifiedOrWrongScopeIdentityClockLossOrDuplicateSignalsCannotLabelCause(int variant)
    {
        var contract = Contract(At(1000, 1050, 1060, 1110));
        var one = Signal(1, FramePacingContextKind.GpuResidency, 1005, 1040);
        var second = Signal(2, one.Kind, 1070, 1100);
        second = variant switch
        {
            0 => second with { Qualification = FramePacingQualification.ReportLabelOnly },
            1 => second with { Stream = Target with { StreamToken = 5 } },
            2 => second with { Range = second.Range with { Clock = Clock with { Domain = 9 } } },
            3 => second with { Quality = Quality with { ConsumerDrops = 1 } },
            4 => second with { ObservationIdentity = 1 },
            _ => second with { Scope = FramePacingContextScope.Unknown },
        };
        var result = FramePacingAnalyzer.Analyze(contract with { Context = [one, second] });
        Assert.Equal(FramePacingStatus.CompleteObserved, result.Status); // this separately unverified source must not erase cadence
        Assert.Equal(FramePacingContextStatus.Unverified, result.ContextStatus);
        Assert.Empty(result.Hypotheses);
    }

    [Fact]
    public void SystemWideAndOutOfEpisodeSignalsAreNotTargetHypotheses()
    {
        var contract = Contract(At(1000, 1050, 1060, 1110));
        var signal = Signal(1, FramePacingContextKind.SystemMemory, 1005, 1040) with { Scope = FramePacingContextScope.WholeSystem };
        var result = FramePacingAnalyzer.Analyze(contract with { Context = [signal] });
        Assert.Equal(FramePacingContextStatus.Unverified, result.ContextStatus);
        Assert.Empty(result.Hypotheses);
        result = FramePacingAnalyzer.Analyze(contract with { Context = [Signal(2, FramePacingContextKind.DiskOrIo, 1050, 1060)] });
        Assert.Equal(FramePacingContextStatus.NoQualifiedOverlap, result.ContextStatus);
        Assert.Empty(result.Hypotheses);
    }

    [Fact]
    public void PartialFrameSourceNeverQualifiesContextDespiteSupportingSignal()
    {
        var contract = Contract(At(1000, 1050, 1060, 1110)) with { Quality = Quality with { ProviderEventsLost = 1 },
            Context = [Signal(1, FramePacingContextKind.CpuContention, 1005, 1040)] };
        var result = FramePacingAnalyzer.Analyze(contract);
        Partial(result, FramePacingIssue.SourceReportedLoss);
        Assert.Equal(FramePacingContextStatus.Unverified, result.ContextStatus);
    }
}
