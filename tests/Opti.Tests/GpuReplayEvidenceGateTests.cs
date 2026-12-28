using System.Text.Json;
using Opti.Core.Stutter;
using Opti.Measure.Capture;

namespace Opti.Tests;

public sealed class GpuReplayEvidenceGateTests
{
    private static readonly GpuReplayQpcClock Clock = new(7, 1000);
    private static readonly ReplayProcessIdentity Process = new(420001, 99000001);
    private static readonly ReplayStreamIdentity Stream = new(Process, ReplayPresentSource.DxgiPresentCall, 88800001);
    private static readonly GpuReplayAdapterNode Adapter = new(77700001, 2);
    private static readonly GpuReplayMemoryDomain Discrete = new(Adapter, GpuReplayArchitecture.Discrete, GpuReplaySegment.Local);
    private static readonly ReplayCompletion Drained = new(ReplayEnd.Exhausted, ReplayConfirmation.Confirmed, ReplayConfirmation.Confirmed, 0);
    private const GpuReplayAlternativeState Checked = GpuReplayAlternativeState.CheckedNotObserved;
    private static readonly GpuReplayAlternatives Alternatives = new(Checked, Checked, Checked, Checked, Checked, Checked);

    private static GpuReplayTime Time(long start, long end) => new(Clock, start, end);
    private static GpuReplayRequest Request(GpuReplayMemoryDomain? domain = null, ReplayMode mode = ReplayMode.Game) =>
        new(mode, Stream, domain ?? Discrete, Time(1000, 1300), new(GpuReplayPressureRule.CurrentUsageAbovePositiveBudget, 30));
    private static GpuReplayBudgetSnapshot Budget(long tick, GpuReplayMemoryDomain domain, ulong? usage = 900, ulong? budget = 800) =>
        new(GpuReplayScope.TargetProcess, Process, domain, GpuReplayBudgetOrigin.TargetProcessBudgetQuery, Clock, tick, usage, budget);
    private static GpuReplayResidencyOperation Residency(long start, long end, ulong id, GpuReplayMemoryDomain domain) =>
        new(id, GpuReplayScope.TargetProcess, Stream, domain, Time(start, end), GpuReplayResidencyKind.Paging, GpuReplayResidencyState.ObservedCompleted);
    private static GpuReplayWindow Window(long start, ulong id, GpuReplayMemoryDomain? memoryDomain = null)
    {
        var domain = memoryDomain ?? Discrete;
        var window = Time(start, start + 100);
        var coverage = new GpuReplayCoverage(window, GpuReplayCoverageState.Complete, GpuReplayContinuity.ContinuousInFixture, Drained);
        return new(window, new GpuReplaySymptom(Stream, Time(start + 30, start + 70), GpuReplaySymptomKind.ConsecutivePresentInterval, GpuReplayContext.ActiveFocused),
            new GpuReplayRenderBinding(Stream, domain.Adapter, domain.Architecture, GpuReplayAdapterRole.VerifiedRender, window),
            coverage, coverage, coverage, coverage, Alternatives,
            [Budget(start + 10, domain), Budget(start + 90, domain)],
            [Residency(start + 35, start + 60, id, domain)]);
    }

    private static void Insufficient(GpuReplayEvidenceResult result, GpuReplayIssue issue)
    {
        Assert.Equal(GpuReplayConclusion.InsufficientEvidence, result.Conclusion);
        Assert.True(result.Issues.HasFlag(issue), $"Expected {issue}; actual {result.Issues}");
        Assert.Equal(0, result.IndependentlyAlignedWindows);
        Assert.False(result.IsComparable);
        Assert.False(result.IsNativeEvidence);
    }

    [Theory]
    [InlineData(GpuReplayArchitecture.Discrete, GpuReplaySegment.Local, GpuReplayMemoryKind.DiscreteLocal, ReplayMode.Game)]
    [InlineData(GpuReplayArchitecture.Discrete, GpuReplaySegment.NonLocal, GpuReplayMemoryKind.DiscreteNonLocal, ReplayMode.Application)]
    [InlineData(GpuReplayArchitecture.Uma, GpuReplaySegment.Local, GpuReplayMemoryKind.UmaLocalShared, ReplayMode.Game)]
    public void AdjacentNonOverlappingActiveWindowsWithIndependentPagingAndDemotionAreDescriptivelyAligned(
        GpuReplayArchitecture architecture, GpuReplaySegment segment, GpuReplayMemoryKind memoryKind, ReplayMode mode)
    {
        var domain = new GpuReplayMemoryDomain(Adapter, architecture, segment);
        var second = Window(1100, 2, domain);
        second = second with { Residency = [second.Residency![0] with { Kind = GpuReplayResidencyKind.Demotion }] };
        var result = GpuReplayEvidenceGate.Evaluate(Request(domain, mode), [Window(1000, 1, domain), second]);
        Assert.Equal(GpuReplayConclusion.RepeatedAlignedReplayEvidence, result.Conclusion);
        Assert.Equal(GpuReplayIssue.None, result.Issues);
        Assert.Equal(memoryKind, result.RequestedMemoryKind);
        Assert.Equal(2, result.ExaminedWindows);
        Assert.Equal(2, result.ReportedPressureWindows);
        Assert.Equal(2, result.IndependentlyAlignedWindows);
        Assert.False(result.IsNativeEvidence);
        Assert.False(result.IsComparable);
        var json = JsonSerializer.Serialize(result);
        foreach (var privateValue in new[] { "420001", "99000001", "88800001", "77700001", "CurrentUsageBytes", "BudgetBytes",
            "fps", "action", "cause", "recommendation", "luid", "creationtoken" })
            Assert.DoesNotContain(privateValue, json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("opti-offline-gpu-evidence", json);
    }

    [Fact]
    public void MultipleDistinctResidencyOperationsInOneWindowAreStillOneObservationOfAlignment()
    {
        var window = Window(1000, 1) with { Residency = [Residency(1035, 1050, 1, Discrete),
            Residency(1050, 1060, 2, Discrete) with { Kind = GpuReplayResidencyKind.Eviction }] };
        var result = GpuReplayEvidenceGate.Evaluate(Request(), [window]);
        Assert.Equal(GpuReplayConclusion.PossibleReportedPressure, result.Conclusion);
        Assert.Equal(GpuReplayIssue.None, result.Issues);
        Assert.Equal(1, result.IndependentlyAlignedWindows);
        Assert.Equal(1, result.ReportedPressureWindows);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void ValidPressureWithoutCorroboratingBracketsOrOverlapStaysPossible(int variant)
    {
        var window = Window(1000, 1);
        window = variant switch
        {
            0 => window with { Residency = [] },
            1 => window with { Budgets = [Budget(1040, Discrete)] },
            2 => window with { Residency = [Residency(1070, 1085, 1, Discrete)] }, // touching only, after symptom
            _ => window with { Residency = [Residency(1035, 1095, 1, Discrete)] }, // after sample no longer brackets operation
        };
        var result = GpuReplayEvidenceGate.Evaluate(Request(), [window]);
        Assert.Equal(GpuReplayConclusion.PossibleReportedPressure, result.Conclusion);
        Assert.True(result.Issues.HasFlag(GpuReplayIssue.PressureNotBracketed));
        Assert.Equal(0, result.IndependentlyAlignedWindows);
        Assert.Equal(1, result.ReportedPressureWindows);
    }

    [Fact]
    public void ExplicitSymptomThresholdIsAFixturePolicyNotAnInventedNativeBoundary()
    {
        var request = Request();
        var result = GpuReplayEvidenceGate.Evaluate(request with { Policy = request.Policy! with { MinimumSymptomTicks = 41 } },
            [Window(1000, 1), Window(1100, 2)]);
        Assert.Equal(GpuReplayConclusion.PossibleReportedPressure, result.Conclusion);
        Assert.True(result.Issues.HasFlag(GpuReplayIssue.SymptomBelowPolicy));
        Assert.Equal(0, result.IndependentlyAlignedWindows);
    }

    [Theory]
    [InlineData(1050L)]
    [InlineData(1000L)]
    public void OverlappingOrRegressingCandidateWindowsCannotCountAsIndependent(long secondStart)
    {
        var result = GpuReplayEvidenceGate.Evaluate(Request(), [Window(1000, 1), Window(secondStart, 2)]);
        Insufficient(result, GpuReplayIssue.OverlappingOrRegressingWindow);
    }

    [Fact]
    public void ReusedResidencyOperationIdentityAcrossDisjointWindowsCannotBeCountedAsIndependent()
    {
        var result = GpuReplayEvidenceGate.Evaluate(Request(), [Window(1000, 1), Window(1100, 1)]);
        Insufficient(result, GpuReplayIssue.DuplicateResidency);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DuplicateBudgetTickWithConflictingValuesSuppliesNeitherPressurePairRegardlessOfOrder(bool positiveFirst)
    {
        var high = Budget(1010, Discrete);
        var low = Budget(1010, Discrete, 10, 800);
        var result = GpuReplayEvidenceGate.Evaluate(Request(), [Window(1000, 1) with
        { Budgets = positiveFirst ? [high, low] : [low, high] }]);
        Insufficient(result, GpuReplayIssue.DuplicateBudget);
        Assert.Equal(0, result.ReportedPressureWindows);
    }

    [Fact]
    public void IdenticalDuplicateBudgetPairIsStillNotAnIndependentPressureObservation()
    {
        var pair = Budget(1010, Discrete);
        var result = GpuReplayEvidenceGate.Evaluate(Request(), [Window(1000, 1) with { Budgets = [pair, pair] }]);
        Insufficient(result, GpuReplayIssue.DuplicateBudget);
        Assert.Equal(0, result.ReportedPressureWindows);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RegressionInNormalizedBudgetOrResidencyTimesCannotBeSilentlySortedIntoSupportingEvidence(bool budget)
    {
        var first = Window(1000, 1);
        first = budget ? first with { Budgets = [Budget(1090, Discrete), Budget(1010, Discrete)] }
            : first with { Residency = [Residency(1055, 1060, 1, Discrete), Residency(1035, 1040, 4, Discrete)] };
        Insufficient(GpuReplayEvidenceGate.Evaluate(Request(), [first, Window(1100, 2)]), GpuReplayIssue.TimelineRegression);
    }

    [Fact]
    public void MixedMatchedPressureSamplesBlockRepeatedAlignmentEvenWithOtherGoodWindows()
    {
        var first = Window(1000, 1) with { Budgets = [Budget(1010, Discrete), Budget(1040, Discrete, 700, 800), Budget(1090, Discrete)] };
        var result = GpuReplayEvidenceGate.Evaluate(Request(), [first, Window(1100, 2)]);
        Insufficient(result, GpuReplayIssue.MixedPressure);
        Assert.Equal(2, result.ReportedPressureWindows);
    }

    [Theory]
    [InlineData(GpuReplayScope.CollectorSelf)]
    [InlineData(GpuReplayScope.OtherProcess)]
    [InlineData(GpuReplayScope.AdapterAggregate)]
    public void NonTargetBudgetNeverSuppliesPressureEvenIfItsIdentityAndBytesSeemToMatch(GpuReplayScope scope)
    {
        var window = Window(1000, 1) with { Budgets = [Budget(1010, Discrete) with { Scope = scope }, Budget(1090, Discrete) with { Scope = scope }] };
        var result = GpuReplayEvidenceGate.Evaluate(Request(), [window]);
        Insufficient(result, GpuReplayIssue.TargetBudgetMissing);
        Assert.Equal(0, result.ReportedPressureWindows);
    }

    [Fact]
    public void IndependentValidTargetEvidenceMayCoexistWithIrrelevantSelfOrAdapterSamples()
    {
        var first = Window(1000, 1);
        first = first with { Budgets = [Budget(1010, Discrete), Budget(1020, Discrete) with { Scope = GpuReplayScope.CollectorSelf,
            Origin = GpuReplayBudgetOrigin.CollectorSelfBudgetQuery }, Budget(1090, Discrete)],
            Residency = [first.Residency![0], Residency(1040, 1050, 1, Discrete) with { Scope = GpuReplayScope.AdapterAggregate }] };
        var result = GpuReplayEvidenceGate.Evaluate(Request(), [first, Window(1100, 2)]);
        Assert.Equal(GpuReplayConclusion.RepeatedAlignedReplayEvidence, result.Conclusion);
        Assert.Equal(GpuReplayIssue.None, result.Issues);
        Assert.Equal(2, result.IndependentlyAlignedWindows);
    }

    [Theory]
    [InlineData(GpuReplayBudgetOrigin.CollectorSelfBudgetQuery)]
    [InlineData(GpuReplayBudgetOrigin.CounterUsageOnly)]
    [InlineData(GpuReplayBudgetOrigin.AdapterCapacity)]
    [InlineData(GpuReplayBudgetOrigin.Unknown)]
    public void TargetLabelCannotUpgradeAnUnverifiedOrSelfOnlyBudgetOrigin(GpuReplayBudgetOrigin origin)
    {
        var window = Window(1000, 1) with { Budgets = [Budget(1010, Discrete) with { Origin = origin }, Budget(1090, Discrete) with { Origin = origin }] };
        var result = GpuReplayEvidenceGate.Evaluate(Request(), [window]);
        Insufficient(result, GpuReplayIssue.BudgetMismatch);
        Assert.Equal(0, result.ReportedPressureWindows);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void TargetBudgetIdentityAndMemoryDomainCannotBeReplacedByALikeNamedOrOtherGpuKey(int variant)
    {
        var sample = Budget(1010, Discrete);
        sample = variant switch
        {
            0 => sample with { Process = Process with { CreationToken = Process.CreationToken + 1 } },
            1 => sample with { Domain = Discrete with { Adapter = Adapter with { Luid = Adapter.Luid + 1 } } },
            2 => sample with { Domain = Discrete with { Adapter = Adapter with { PhysicalNode = Adapter.PhysicalNode + 1 } } },
            3 => sample with { Domain = Discrete with { Segment = GpuReplaySegment.NonLocal } },
            _ => sample with { Domain = Discrete with { Architecture = GpuReplayArchitecture.Uma } },
        };
        var window = Window(1000, 1) with { Budgets = [sample, sample with { Tick = 1090 }] };
        var result = GpuReplayEvidenceGate.Evaluate(Request(), [window]);
        Insufficient(result, GpuReplayIssue.BudgetMismatch);
        Assert.Equal(0, result.ReportedPressureWindows);
    }

    [Theory]
    [InlineData(GpuReplayAdapterRole.OutputOnly)]
    [InlineData(GpuReplayAdapterRole.Unknown)]
    [InlineData(GpuReplayAdapterRole.Ambiguous)]
    public void OutputAndUnknownAdaptersNeverSubstituteForVerifiedRenderAssociation(GpuReplayAdapterRole role)
    {
        var first = Window(1000, 1);
        first = first with { Render = first.Render!.Value with { Role = role } };
        Insufficient(GpuReplayEvidenceGate.Evaluate(Request(), [first, Window(1100, 2)]), GpuReplayIssue.RenderUnverified);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void RenderAssociationMustCoverThisWindowOnThisQpcTimebase(int variant)
    {
        var first = Window(1000, 1);
        var range = variant switch { 0 => Time(1000, 1050), 1 => Time(1100, 1200), _ => first.Range with { Clock = Clock with { Domain = 8 } } };
        first = first with { Render = first.Render!.Value with { ObservedRange = range } };
        Insufficient(GpuReplayEvidenceGate.Evaluate(Request(), [first, Window(1100, 2)]), GpuReplayIssue.RenderUnverified);
    }

    [Fact]
    public void SelfOrAggregateResidencyDoesNotCorroborateTargetDespiteMatchingFixtureKeys()
    {
        var first = Window(1000, 1);
        first = first with { Residency = [first.Residency![0] with { Scope = GpuReplayScope.CollectorSelf },
            first.Residency[0] with { OperationIdentity = 2, Scope = GpuReplayScope.AdapterAggregate }] };
        var result = GpuReplayEvidenceGate.Evaluate(Request(), [first]);
        Assert.Equal(GpuReplayConclusion.PossibleReportedPressure, result.Conclusion);
        Assert.True(result.Issues.HasFlag(GpuReplayIssue.ResidencyNotAligned));
        Assert.Equal(0, result.IndependentlyAlignedWindows);
    }

    [Fact]
    public void RenderNodeAndResidencyStreamMustMatchEvenWhenPidAloneMatches()
    {
        var first = Window(1000, 1);
        first = first with { Render = first.Render!.Value with { Adapter = Adapter with { PhysicalNode = 3 } } };
        Insufficient(GpuReplayEvidenceGate.Evaluate(Request(), [first]), GpuReplayIssue.RenderUnverified);
        first = Window(1000, 1);
        first = first with { Residency = [first.Residency![0] with { Stream = Stream with { StreamToken = 7 } }] };
        Insufficient(GpuReplayEvidenceGate.Evaluate(Request(), [first]), GpuReplayIssue.ResidencyMismatch);
    }

    [Theory]
    [InlineData(GpuReplayResidencyState.ReportedOnly)]
    [InlineData(GpuReplayResidencyState.Unverified)]
    public void SourceLabelsAreNotActualCompletedPagingOrDemotion(GpuReplayResidencyState state)
    {
        var first = Window(1000, 1);
        first = first with { Residency = [first.Residency![0] with { State = state }] };
        Insufficient(GpuReplayEvidenceGate.Evaluate(Request(), [first, Window(1100, 2)]), GpuReplayIssue.ResidencyUnverified);
    }

    [Theory]
    [InlineData(GpuReplayContext.Unknown)]
    [InlineData(GpuReplayContext.Idle)]
    [InlineData(GpuReplayContext.Inactive)]
    [InlineData(GpuReplayContext.Unfocused)]
    [InlineData(GpuReplayContext.Transition)]
    public void InactiveOrUnverifiedTargetContextCannotSupportAnAttribution(GpuReplayContext context)
    {
        var first = Window(1000, 1);
        first = first with { Symptom = first.Symptom!.Value with { Context = context } };
        Insufficient(GpuReplayEvidenceGate.Evaluate(Request(), [first]), GpuReplayIssue.ContextUnverified);
    }

    [Fact]
    public void UserMarkerIsNotAConsecutivePresentSymptom()
    {
        var first = Window(1000, 1);
        first = first with { Symptom = first.Symptom!.Value with { Kind = GpuReplaySymptomKind.MarkerOnly } };
        Insufficient(GpuReplayEvidenceGate.Evaluate(Request(), [first]), GpuReplayIssue.InvalidSymptom);
    }

    [Theory]
    [InlineData(GpuReplayAlternativeState.Unknown, GpuReplayIssue.AlternativeUnverified)]
    [InlineData(GpuReplayAlternativeState.CompetingSignalObserved, GpuReplayIssue.CompetingAlternative)]
    public void KnownOrUnknownCompetingSignalsInAnyDomainPreventPromotion(GpuReplayAlternativeState state, GpuReplayIssue issue)
    {
        var variants = new[] { Alternatives with { Cpu = state }, Alternatives with { SystemMemory = state }, Alternatives with { DiskOrIo = state },
            Alternatives with { ShaderOrLoading = state }, Alternatives with { ThermalOrPower = state }, Alternatives with { FocusTransition = state } };
        foreach (var evidence in variants)
        {
            var result = GpuReplayEvidenceGate.Evaluate(Request(), [Window(1000, 1), Window(1100, 2) with { Alternatives = evidence }]);
            Insufficient(result, issue);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void EachOfTheFourIndependentSourceCoverageReportsIsRequired(int source)
    {
        var first = Window(1000, 1);
        first = source switch
        {
            0 => first with { FrameCoverage = null }, 1 => first with { BudgetCoverage = null },
            2 => first with { ResidencyCoverage = null }, _ => first with { AlternativeCoverage = null },
        };
        var result = GpuReplayEvidenceGate.Evaluate(Request(), [first, Window(1100, 2)]);
        Insufficient(result, GpuReplayIssue.CoverageUnconfirmed);
        Assert.True(result.Issues.HasFlag(GpuReplayIssue.SourceLossUnknown));
    }

    [Theory]
    [InlineData(0, GpuReplayIssue.CoverageUnconfirmed)]
    [InlineData(1, GpuReplayIssue.ContinuityUnconfirmed)]
    [InlineData(2, GpuReplayIssue.ContinuityUnconfirmed)]
    [InlineData(3, GpuReplayIssue.SourceLossUnknown)]
    [InlineData(4, GpuReplayIssue.SourceReportedLoss)]
    [InlineData(5, GpuReplayIssue.CoverageUnconfirmed)]
    [InlineData(6, GpuReplayIssue.CoverageUnconfirmed)]
    [InlineData(7, GpuReplayIssue.CoverageUnconfirmed)]
    public void PartialCoverageClockContinuityLossAndDrainAreIndependentRequirements(int variant, GpuReplayIssue issue)
    {
        var first = Window(1000, 1);
        var coverage = first.ResidencyCoverage!.Value;
        coverage = variant switch
        {
            0 => coverage with { State = GpuReplayCoverageState.Partial },
            1 => coverage with { Continuity = GpuReplayContinuity.Unknown },
            2 => coverage with { Continuity = GpuReplayContinuity.Discontinuous },
            3 => coverage with { Completion = Drained with { SourceDroppedObservations = null } },
            4 => coverage with { Completion = Drained with { SourceDroppedObservations = 1 } },
            5 => coverage with { Completion = Drained with { Drain = ReplayConfirmation.Failed } },
            6 => coverage with { Completion = Drained with { Stop = ReplayConfirmation.Unreported } },
            _ => coverage with { Range = Time(1005, 1099) },
        };
        Insufficient(GpuReplayEvidenceGate.Evaluate(Request(), [first with { ResidencyCoverage = coverage }, Window(1100, 2)]), issue);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void SameFrequencyOrPlausibleTicksDoNotAlignDifferentQpcDomains(int variant)
    {
        var first = Window(1000, 1);
        var otherClock = Clock with { Domain = Clock.Domain + 1 };
        first = variant switch
        {
            0 => first with { Range = first.Range with { Clock = otherClock } },
            1 => first with { Budgets = [Budget(1010, Discrete) with { Clock = otherClock }, Budget(1090, Discrete)] },
            2 => first with { Residency = [first.Residency![0] with { Time = first.Residency[0].Time with { Clock = otherClock } }] },
            _ => first with { FrameCoverage = first.FrameCoverage!.Value with { Range = first.Range with { Clock = otherClock } } },
        };
        Insufficient(GpuReplayEvidenceGate.Evaluate(Request(), [first, Window(1100, 2)]), GpuReplayIssue.ClockMismatch);
    }

    [Fact]
    public void ByteRuleUsesPositiveBudgetWithoutPercentagesOrOverflowAndMeasuredZeroIsNotUnknown()
    {
        var first = Window(1000, 1) with { Budgets = [Budget(1010, Discrete, ulong.MaxValue, ulong.MaxValue - 1),
            Budget(1090, Discrete, ulong.MaxValue, ulong.MaxValue - 1)] };
        Assert.Equal(GpuReplayConclusion.PossibleReportedPressure, GpuReplayEvidenceGate.Evaluate(Request(), [first]).Conclusion);
        var zeros = Window(1000, 1) with { Budgets = [Budget(1010, Discrete, 0, 900), Budget(1090, Discrete, 0, 900)] };
        var result = GpuReplayEvidenceGate.Evaluate(Request(), [zeros]);
        Assert.Equal(GpuReplayConclusion.InsufficientEvidence, result.Conclusion);
        Assert.Equal(GpuReplayIssue.PressureNotObserved, result.Issues);
        Assert.Equal(0, result.ReportedPressureWindows);
        foreach (var sample in new[] { Budget(1010, Discrete, null, 900), Budget(1010, Discrete, 900, null), Budget(1010, Discrete, 900, 0) })
            Insufficient(GpuReplayEvidenceGate.Evaluate(Request(), [first with { Budgets = [sample, sample with { Tick = 1090 }] }]), GpuReplayIssue.InvalidBudget);
    }

    [Fact]
    public void MonitorAllAndUnknownOrImpossibleMemoryDomainsNeverReceiveTargetConclusion()
    {
        var monitor = GpuReplayEvidenceGate.Evaluate(Request(mode: ReplayMode.MonitorAll), [Window(1000, 1), Window(1100, 2)]);
        Insufficient(monitor, GpuReplayIssue.MonitorAll);
        Assert.Equal(0, monitor.ReportedPressureWindows);
        Assert.Equal(0, monitor.ExaminedWindows);
        Assert.Equal(GpuReplayMemoryKind.Unknown, monitor.RequestedMemoryKind);
        foreach (var domain in new[] { Discrete with { Architecture = GpuReplayArchitecture.Unknown },
            Discrete with { Architecture = GpuReplayArchitecture.Uma, Segment = GpuReplaySegment.NonLocal },
            Discrete with { Adapter = Adapter with { Luid = 0 } }, Discrete with { Adapter = Adapter with { PhysicalNode = -1 } } })
            Insufficient(GpuReplayEvidenceGate.Evaluate(Request(domain), [Window(1000, 1)]), GpuReplayIssue.MemoryDomainUnverified);
        Insufficient(GpuReplayEvidenceGate.Evaluate(Request() with { SelectedStream = null }, [Window(1000, 1)]), GpuReplayIssue.TargetUnverified);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void CapsRejectTheWholeBatchBeforeEvidenceCanPromote(int variant)
    {
        var request = Request();
        var policy = request.Policy!;
        policy = variant switch { 0 => policy with { MaxWindows = 1 }, 1 => policy with { MaxBudgetSnapshots = 3 },
            _ => policy with { MaxResidencyOperations = 1 } };
        var result = GpuReplayEvidenceGate.Evaluate(request with { Policy = policy }, [Window(1000, 1), Window(1100, 2)]);
        Insufficient(result, GpuReplayIssue.InputLimit);
        Assert.Equal(0, result.ExaminedWindows);
        Assert.Equal(0, result.ReportedPressureWindows);
    }

    [Fact]
    public void InvalidOrUnboundedCaptureAndUnknownPressureRuleFailClosed()
    {
        var request = Request();
        foreach (var invalid in new[] { request with { Policy = null }, request with { Capture = Time(0, long.MaxValue) },
            request with { Capture = Time(1000, 1000) }, request with { Policy = request.Policy! with { PressureRule = (GpuReplayPressureRule)0 } },
            request with { Policy = request.Policy! with { MinimumSymptomTicks = 0 } }, request with { Policy = request.Policy! with { MaxWindows = 0 } } })
            Insufficient(GpuReplayEvidenceGate.Evaluate(invalid, [Window(1000, 1)]), GpuReplayIssue.InvalidRequest);
    }
}
