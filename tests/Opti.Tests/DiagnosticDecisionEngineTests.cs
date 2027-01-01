using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Stutter;

namespace Opti.Tests;

public sealed class DiagnosticDecisionEngineTests
{
    private static readonly DateTimeOffset End = new(2031, 2, 3, 4, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = End.AddSeconds(40);

    private static MonitoringMetricSummary Row(MonitoringMetric metric, double value, int valid = 60) =>
        new(metric, valid == 60 ? MonitoringAvailability.Available : MonitoringAvailability.Partial,
            valid, 0, 60 - valid, 0, value, value, value, 100d * valid / 60);

    private static MonitoringResult Observe(params MonitoringMetricSummary[] overrides) =>
        new(MonitoringDuration.Minutes5, End.AddMinutes(-5), End, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5),
            60, 60, 0, false, Enum.GetValues<MonitoringMetric>().Select(m => overrides.FirstOrDefault(r => r.Metric == m) ??
                (m == MonitoringMetric.GpuUtilizationPercent
                    ? new(m, MonitoringAvailability.Unavailable, 0, 60, 0, 0, null, null, null, 0)
                    : Row(m, m switch { MonitoringMetric.CpuPercent => 45, MonitoringMetric.MemoryUsedPercent => 60,
                        MonitoringMetric.CommitUsedPercent => 50, _ => 0 }))).ToArray());

    private static ReliabilityResult Events(MonitoringResult window, params ReliabilitySourceSummary[] overrides) =>
        new(window.EndedUtc, window.StartedUtc, window.EndedUtc, Enum.GetValues<ReliabilitySource>()
            .Select(s => overrides.FirstOrDefault(r => r.Source == s) ?? new(s, ReliabilityQueryState.CompleteRetained, [])).ToArray());

    private static ReliabilitySourceSummary Event(ReliabilitySource source, int id, int during = 1, int recent = 1,
        ReliabilityQueryState queryState = ReliabilityQueryState.CompleteRetained) =>
        new(source, queryState, [new(id, 1, recent, during,
            during > 0 ? End.AddMinutes(-1) : recent > 0 ? End.AddHours(-1) : End.AddDays(-2))]);

    private static DiagnosticDecisionResult Evaluate(MonitoringResult? observation, ReliabilityResult? reliability = null,
        SystemProfile? profile = null, IReadOnlyList<MonitoringResult>? prior = null) =>
        DiagnosticDecisionEngine.Evaluate(new(observation, reliability, profile, Now,
            DiagnosticDecisionScope.SystemMonitorAll, IndependentPriorWindows: prior));

    private static IEnumerable<DiagnosticDecisionEvidence> All(DiagnosticDecisionResult result) =>
        result.NextSteps.SelectMany(s => s.Evidence);

    [Fact]
    public void CoveredCountersRankConcreteMeasurementsNotCausalOrExecutableAdvice()
    {
        var o = Observe(Row(MonitoringMetric.CpuPercent, 89), Row(MonitoringMetric.MemoryUsedPercent, 91),
            Row(MonitoringMetric.CommitUsedPercent, 94), Row(MonitoringMetric.MemoryPagesInputPerSecond, 62),
            Row(MonitoringMetric.DpcPercent, 13), Row(MonitoringMetric.DiskQueueLength, 4),
            Row(MonitoringMetric.DiskReadOperationsPerSecond, 44), Row(MonitoringMetric.DiskAverageReadLatencyMilliseconds, 25),
            Row(MonitoringMetric.NetworkReceivedBytesPerSecond, 8192));
        var result = Evaluate(o, Events(o));
        var reasons = All(result).Select(e => e.Reason).ToArray();
        Assert.Contains(DiagnosticDecisionReason.HighMeanCpu, reasons);
        Assert.Contains(DiagnosticDecisionReason.HighMeanMemoryUsed, reasons);
        Assert.Contains(DiagnosticDecisionReason.NearCommitLimit, reasons);
        Assert.Contains(DiagnosticDecisionReason.RecordedPagesInput, reasons);
        Assert.Contains(DiagnosticDecisionReason.HighMeanInterruptCpuShare, reasons);
        Assert.Contains(DiagnosticDecisionReason.ActiveDiskQueue, reasons);
        Assert.Contains(DiagnosticDecisionReason.ActiveDiskLatency, reasons);
        Assert.Contains(DiagnosticDecisionReason.PassiveNetworkNotLatency, reasons);
        Assert.All(All(result).Where(e => e.Source == DiagnosticEvidenceSource.PassiveMonitoring), e =>
        {
            Assert.Equal(60, e.Covered); Assert.Equal(60, e.Expected);
            Assert.Equal(o.StartedUtc, e.FromUtc); Assert.Equal(o.EndedUtc, e.ToUtc);
            Assert.Equal(DiagnosticEvidenceStrength.ObservedCoveredWindow, e.Strength);
        });
        Assert.Equal(DiagnosticStepPriority.NextMeasurement, result.NextSteps[0].Priority);
        Assert.Contains("не является задержкой", result.NextSteps.Single(s => s.Step == DiagnosticDecisionStep.MeasureInterruptDurations).Instruction);
        Assert.False(result.CanApplyAutomatically);
        Assert.False(result.HasNativeFrameEvidence);
        Assert.Empty(result.ReviewCandidates);
    }

    [Fact]
    public void IdleSystemAndUnqualifiedDiskOrCpuUtilityNeverBecomeHealthyFrameOrLatencyFacts()
    {
        var o = Observe(Row(MonitoringMetric.CpuPercent, 7), Row(MonitoringMetric.CpuUtilityPercentOfNominalCapacity, 185),
            Row(MonitoringMetric.DiskAverageReadLatencyMilliseconds, 30), Row(MonitoringMetric.DiskQueueLength, 8),
            Row(MonitoringMetric.MemoryPagesInputPerSecond, 17));
        var result = Evaluate(o, Events(o));
        Assert.DoesNotContain(result.NextSteps, s => s.Step is DiagnosticDecisionStep.CheckCpuAndBackground or
            DiagnosticDecisionStep.CheckMemoryAndCommit or DiagnosticDecisionStep.CheckActiveStorageIo or DiagnosticDecisionStep.MeasureNetworkLatencySeparately);
        Assert.Contains(All(result), e => e.Reason == DiagnosticDecisionReason.LowCpuMeanNotTargetActivity);
        Assert.Contains(All(result), e => e.Reason == DiagnosticDecisionReason.DiskIdleOrUnverified);
        Assert.False(result.HasNativeFrameEvidence);
        Assert.False(result.CanApplyAutomatically);
    }

    [Theory]
    [InlineData(48, true)]
    [InlineData(47, false)]
    public void PartialMetricUsesExactPlannedCoverageThreshold(int slots, bool expected)
    {
        var o = Observe(Row(MonitoringMetric.CpuPercent, 88, slots));
        var result = Evaluate(o, Events(o));
        var rows = All(result).Where(e => e.Reason == DiagnosticDecisionReason.HighMeanCpu).ToArray();
        if (expected)
        {
            var e = Assert.Single(rows);
            Assert.Equal(slots, e.Covered);
            Assert.Equal(60, e.Expected);
        }
        else
        {
            Assert.Empty(rows);
            var missing = Assert.Single(All(result), e => e.Reason == DiagnosticDecisionReason.InsufficientCounterCoverage);
            Assert.Null(missing.Covered);
        }
    }

    [Theory]
    [InlineData("nan")]
    [InlineData("range")]
    [InlineData("ratio")]
    [InlineData("false-zero")]
    [InlineData("duplicate")]
    public void MalformedCounterNeverPromotesPressure(string issue)
    {
        var good = Row(MonitoringMetric.CpuPercent, 88);
        var bad = issue switch
        {
            "nan" => good with { Average = double.NaN },
            "range" => good with { Maximum = 101 },
            "ratio" => good with { CoveragePercent = 80 },
            "false-zero" => good with { Availability = MonitoringAvailability.Unknown, ValidSamples = 0, UnknownSamples = 60, CoveragePercent = 0 },
            _ => good,
        };
        var o = Observe(bad);
        if (issue == "duplicate") o = o with { Metrics = o.Metrics.Where(m => m.Metric != MonitoringMetric.InterruptPercent).Append(good).ToArray() };
        var result = Evaluate(o, Events(o));
        Assert.DoesNotContain(All(result), e => e.Reason == DiagnosticDecisionReason.HighMeanCpu);
        Assert.Contains(All(result), e => e.Reason == DiagnosticDecisionReason.InsufficientCounterCoverage);
        Assert.Empty(result.ReviewCandidates);
    }

    [Theory]
    [InlineData("cancelled", DiagnosticDecisionReason.CancelledOrIncomplete)]
    [InlineData("clock", DiagnosticDecisionReason.ClockAlignmentUnverified)]
    [InlineData("ledger", DiagnosticDecisionReason.InvalidMonitoringLedger)]
    [InlineData("stale", DiagnosticDecisionReason.StaleMonitoring)]
    [InlineData("future", DiagnosticDecisionReason.StaleMonitoring)]
    public void InvalidOrIncompleteWindowDoesNotPromotePressure(string issue, DiagnosticDecisionReason reason)
    {
        var o = Observe(Row(MonitoringMetric.CpuPercent, 90));
        o = issue switch
        {
            "cancelled" => o with { Cancelled = true },
            "clock" => o with { EndedUtc = End.AddSeconds(-20) },
            "ledger" => o with { AttemptedSamples = 61 },
            "stale" => Shift(o, -20),
            _ => Shift(o, 2),
        };
        var result = Evaluate(o, Events(o));
        Assert.Contains(All(result), e => e.Reason == reason);
        Assert.DoesNotContain(All(result), e => e.Reason == DiagnosticDecisionReason.HighMeanCpu);
        Assert.Empty(result.ReviewCandidates);
    }

    private static MonitoringResult Shift(MonitoringResult result, int minutes) => result with
    { StartedUtc = result.StartedUtc.AddMinutes(minutes), EndedUtc = result.EndedUtc.AddMinutes(minutes) };

    [Fact]
    public void RepeatedMeansIndependentNonoverlappingTimeWindowsNotDuplicatesOrCausalConfidence()
    {
        var o = Observe(Row(MonitoringMetric.CpuPercent, 92));
        var earlier = Shift(o, -10);
        var repeated = All(Evaluate(o, Events(o), prior: [earlier])).Where(e => e.Reason == DiagnosticDecisionReason.HighMeanCpu).ToArray();
        Assert.Equal(2, repeated.Length);
        Assert.All(repeated, e => Assert.Equal(DiagnosticEvidenceStrength.RepeatedIndependentWindows, e.Strength));
        Assert.Equal(o.StartedUtc, repeated[0].FromUtc);
        Assert.Equal(earlier.StartedUtc, repeated[1].FromUtc);
        foreach (var invalid in new IReadOnlyList<MonitoringResult>[] { [earlier, earlier], [Shift(o, -2)],
            [earlier, Shift(o, -8)], [Shift(o, -8 * 24 * 60)] })
        {
            var e = Assert.Single(All(Evaluate(o, Events(o), prior: invalid)), e => e.Reason == DiagnosticDecisionReason.HighMeanCpu);
            Assert.Equal(DiagnosticEvidenceStrength.ObservedCoveredWindow, e.Strength);
        }
    }

    [Theory]
    [InlineData(ReliabilitySource.Hardware, 17)]
    [InlineData(ReliabilitySource.Disk, 7)]
    [InlineData(ReliabilitySource.StorageController, 129)]
    [InlineData(ReliabilitySource.FileSystem, 55)]
    public void ContemporaneousStabilityRecordsStopReviewEvenWhenRetainedSourceIsPartial(ReliabilitySource source, int id)
    {
        var input = ConfigInput();
        var result = DiagnosticDecisionEngine.Evaluate(input with { Reliability = Events(input.Observation!,
            Event(source, id, queryState: ReliabilityQueryState.PartialLimit)) });
        Assert.True(result.StabilityStop);
        Assert.Empty(result.ReviewCandidates);
        var first = result.NextSteps[0];
        Assert.Equal(DiagnosticDecisionStep.ReviewStabilityFirst, first.Step);
        Assert.Equal(DiagnosticStepPriority.StabilityFirst, first.Priority);
        var e = Assert.Single(first.Evidence);
        Assert.Equal(DiagnosticEvidenceStrength.TemporalEventClue, e.Strength);
        Assert.Equal(ReliabilityQueryState.PartialLimit, e.EventSourceCoverage);
        Assert.Equal(1, e.RetainedRecordCount);
        Assert.Equal(source, e.EventSource);
        Assert.Equal(id, e.EventId);
        Assert.False(result.CanApplyAutomatically);
    }

    [Fact]
    public void RecentAndOlderRecordsHaveDifferentConsequences()
    {
        var input = ConfigInput();
        var recent = DiagnosticDecisionEngine.Evaluate(input with { Reliability = Events(input.Observation!,
            Event(ReliabilitySource.Hardware, 17, during: 0)) });
        Assert.False(recent.StabilityStop);
        Assert.Empty(recent.ReviewCandidates);
        Assert.Contains(All(recent), e => e.Reason == DiagnosticDecisionReason.RecentStabilityEvent);
        var older = DiagnosticDecisionEngine.Evaluate(input with { Reliability = Events(input.Observation!,
            Event(ReliabilitySource.Hardware, 17, during: 0, recent: 0)) });
        Assert.False(older.StabilityStop);
        Assert.NotEmpty(older.ReviewCandidates);
        Assert.Contains(All(older), e => e.Reason == DiagnosticDecisionReason.HistoricalReliabilityEvent);
    }

    [Theory]
    [InlineData("misaligned")]
    [InlineData("invalid-id")]
    [InlineData("invalid-count")]
    [InlineData("duplicate")]
    [InlineData("missing")]
    [InlineData("partial-empty")]
    public void UnverifiedCriticalSourceIsNeitherClearanceNorFabricatedStabilityEvent(string issue)
    {
        var input = ConfigInput();
        var o = input.Observation!;
        var good = Events(o);
        var r = issue switch
        {
            "misaligned" => Events(o, Event(ReliabilitySource.Hardware, 17)) with { MonitoringStartedUtc = o.StartedUtc.AddSeconds(1) },
            "invalid-id" => Events(o, Event(ReliabilitySource.Hardware, 4101)),
            "invalid-count" => Events(o, new ReliabilitySourceSummary(ReliabilitySource.Hardware, ReliabilityQueryState.CompleteRetained, [new(17, 1, 0, 1, End)])),
            "duplicate" => good with { Sources = good.Sources.Where(r => r.Source != ReliabilitySource.AppHang).Append(Event(ReliabilitySource.Hardware, 17)).ToArray() },
            "missing" => good with { Sources = good.Sources.Where(r => r.Source != ReliabilitySource.Hardware).ToArray() },
            _ => Events(o, new ReliabilitySourceSummary(ReliabilitySource.Hardware, ReliabilityQueryState.PartialLimit, [])),
        };
        var result = DiagnosticDecisionEngine.Evaluate(input with { Reliability = r });
        Assert.False(result.StabilityStop);
        Assert.Empty(result.ReviewCandidates);
        Assert.Contains(All(result), e => e.Reason == DiagnosticDecisionReason.RetainedReliabilityMissingOrPartial);
    }

    [Fact]
    public void FutureWindowCannotClaimContemporaneousEvents()
    {
        var o = Shift(Observe(), 2);
        var r = Events(o, new ReliabilitySourceSummary(ReliabilitySource.Hardware, ReliabilityQueryState.CompleteRetained,
            [new(17, 1, 1, 1, o.EndedUtc)]));
        var result = Evaluate(o, r);
        Assert.False(result.StabilityStop);
        Assert.Contains(All(result), e => e.Reason == DiagnosticDecisionReason.RetainedReliabilityMissingOrPartial);
    }

    [Fact]
    public void OtherRetainedEventsRemainTemporalClues()
    {
        var o = Observe();
        var result = Evaluate(o, Events(o, Event(ReliabilitySource.Display, 4101), Event(ReliabilitySource.ResourceExhaustion, 2004),
            Event(ReliabilitySource.AppHang, 1002), Event(ReliabilitySource.KernelPower, 41)));
        Assert.False(result.StabilityStop);
        foreach (var reason in new[] { DiagnosticDecisionReason.DisplayResetClue, DiagnosticDecisionReason.ResourceExhaustionClue,
            DiagnosticDecisionReason.ApplicationClue, DiagnosticDecisionReason.ShutdownClue })
            Assert.Contains(All(result), e => e.Reason == reason && e.Strength == DiagnosticEvidenceStrength.TemporalEventClue);
    }

    [Theory]
    [InlineData(2,2,1014,ReliabilityQueryState.CompleteRetained,true)]
    [InlineData(128,128,1014,ReliabilityQueryState.PartialLimit,true)]
    [InlineData(1,1,1014,ReliabilityQueryState.CompleteRetained,false)]
    [InlineData(2,0,1014,ReliabilityQueryState.CompleteRetained,false)]
    [InlineData(2,2,1000,ReliabilityQueryState.CompleteRetained,false)]
    [InlineData(2,2,1014,ReliabilityQueryState.Failed,false)]
    [InlineData(2,2,1014,ReliabilityQueryState.Cancelled,false)]
    [InlineData(2,2,1014,ReliabilityQueryState.AccessDenied,false)]
    [InlineData(129,129,1014,ReliabilityQueryState.PartialLimit,false)]
    public void DnsClientReviewRequiresRepeatedCurrentBoundedMetadata(int count,int during,int id,ReliabilityQueryState state,bool expected)
    {
        var o=Observe();
        var events=Events(o,new ReliabilitySourceSummary(ReliabilitySource.DnsClient,state,
            [new(id,count,count,during,during>0?End:End.AddHours(-1))]));
        var decision=Evaluate(o,events);
        Assert.False(decision.StabilityStop);Assert.False(decision.CanApplyAutomatically);Assert.Empty(decision.ReviewCandidates);
        Assert.DoesNotContain(All(decision),e=>e.Reason==DiagnosticDecisionReason.ApplicationClue);
        Assert.Equal(expected,decision.NextSteps.Any(s=>s.Step==DiagnosticDecisionStep.ReviewDnsClientEvents));
        var cards=Opti.Workflow.Reports.PracticalMonitoringResolution.Project(o,events);
        var card=cards.SingleOrDefault(c=>c.Title=="DNS: повторные записи Windows");
        Assert.Equal(expected,card is not null);
        if(card is not null)
        {
            Assert.Contains(count.ToString(),card.BriefObserved);Assert.Contains("Пинг и потери не измерялись",card.CheckResult);
            Assert.Contains("не меняет DNS",card.Tradeoff);
            Assert.Null(card.DisplaySeverity);
            Assert.Equal(state==ReliabilityQueryState.PartialLimit,card.Observed.Contains("Выборка неполная"));
        }
    }

    [Fact]
    public void DnsClientNeverCreatesAProposedActionFromCancelledOrOtherWindow()
    {
        var o=Observe();
        var events=Events(o,new ReliabilitySourceSummary(ReliabilitySource.DnsClient,ReliabilityQueryState.CompleteRetained,[new(1014,2,2,2,End)]));
        foreach(var result in new[]{Evaluate(o with {Cancelled=true},events),
            Evaluate(o,events with {MonitoringStartedUtc=o.StartedUtc.AddSeconds(-1)})})
            Assert.DoesNotContain(result.NextSteps,s=>s.Step==DiagnosticDecisionStep.ReviewDnsClientEvents);
        // Existing hardware stability remains higher priority.
        var withHardware=Events(o,new ReliabilitySourceSummary(ReliabilitySource.DnsClient,ReliabilityQueryState.CompleteRetained,[new(1014,2,2,2,End)]),
            Event(ReliabilitySource.Hardware,17));
        Assert.True(Evaluate(o,withHardware).StabilityStop);
        Assert.DoesNotContain(Opti.Workflow.Reports.PracticalMonitoringResolution.Project(o,withHardware),c=>c.Title=="DNS: повторные записи Windows");
    }

    private const long GiB = 1024L * 1024 * 1024;
    private static ProcessMemorySnapshot Memory(bool residentKnown) => new(End.AddSeconds(5), 40, true, true, false, false,
        2, 2, 2, residentKnown ? 1 : 0, 2, 2, [new BrowserMemoryGroup(BrowserMemoryKind.Chrome, 2, 2, 2,
            residentKnown ? new(1, GiB) : new(0, null), new(2, 3 * GiB), new(2, 4 * GiB))],
        residentKnown ? [GiB] : [], [2 * GiB, GiB]);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BrowserSnapshotSeparatesSubsetsAndUnavailableResidentFromSharedAndCommit(bool known)
    {
        var o = Observe();
        var memory = Memory(known);
        Assert.True(memory.IsValid);
        var result = Evaluate(o, Events(o), new SystemProfile { Memory = new() { ProcessMemory = memory } });
        var data = result.NextSteps.Single(s => s.Step == DiagnosticDecisionStep.CompareBrowserMemory).Evidence;
        Assert.Equal(3, data.Count);
        var resident = data.Single(e => e.ProcessMetric == DiagnosticProcessMetric.PrivateResident);
        Assert.Equal(known ? GiB : (long?)null, resident.ProcessBytes);
        Assert.Equal(known ? 1 : 0, resident.Covered);
        Assert.Equal(2, resident.Expected);
        Assert.Equal(known ? DiagnosticEvidenceStrength.ObservedStaticSnapshot : DiagnosticEvidenceStrength.Missing, resident.Strength);
        Assert.Equal(3 * GiB, data.Single(e => e.ProcessMetric == DiagnosticProcessMetric.PrivateCommit).ProcessBytes);
        Assert.Equal(4 * GiB, data.Single(e => e.ProcessMetric == DiagnosticProcessMetric.SharedInclusiveWorkingSet).ProcessBytes);
        Assert.All(data, e => Assert.Equal(memory.CapturedAt, e.FromUtc));
        Assert.Empty(result.ReviewCandidates);
    }

    [Fact]
    public void OlderProcessSnapshotIsNotCurrentMemoryEvidence()
    {
        var o = Observe();
        var result = Evaluate(o, Events(o), new SystemProfile { Memory = new() { ProcessMemory = Memory(true) with { CapturedAt = End.AddSeconds(-1) } } });
        var e = Assert.Single(result.NextSteps.Single(s => s.Step == DiagnosticDecisionStep.CompareBrowserMemory).Evidence);
        Assert.Equal(DiagnosticDecisionReason.StaleOrUnavailableProcessMemory, e.Reason);
        Assert.Null(e.ProcessBytes);
    }

    private static StuttometerImportSummary Imported(params StuttometerReportedCategoryCount[] rows) =>
        new(12) { SummaryCount = 15, ToolVersion = "PRIVATE-RAW-SENTINEL", ReportedBenchmark = new(StuttometerReportScope.NoFixedTarget,
            0, null, 0, 0, new(StuttometerReportedCountsStatus.Reported, rows, 0), null) };

    [Fact]
    public void ImportClassificationOnlyRoutesMeasurementsAndNeverOffersConfigurationEvenWithLocalPlan()
    {
        var input = ConfigInput();
        var result = DiagnosticDecisionEngine.Evaluate(input with { ImportedSummary = Imported(new(StuttometerReportedCategory.GpuPipelineStall, 4),
            new(StuttometerReportedCategory.PageFaultStall, 2), new(StuttometerReportedCategory.DpcIsrSpike, 1)) });
        Assert.Empty(result.ReviewCandidates);
        var reported = All(result).Where(e => e.Source == DiagnosticEvidenceSource.ImportedClassifier).ToArray();
        Assert.Equal(4, reported.Length);
        Assert.All(reported, e => Assert.Equal(DiagnosticEvidenceStrength.ReportedOnly, e.Strength));
        Assert.Contains(reported, e => e.ImportedCategory == StuttometerReportedCategory.GpuPipelineStall && e.ImportedReportedCount == 4);
        Assert.False(result.HasNativeFrameEvidence);
        Assert.False(result.CanApplyAutomatically);
        Assert.DoesNotContain("PRIVATE-RAW-SENTINEL", System.Text.Json.JsonSerializer.Serialize(result));
    }

    [Fact]
    public void ContradictoryOrDuplicateImportedCategoriesRemainUnqualifiedReportedOnly()
    {
        var result = DiagnosticDecisionEngine.Evaluate(new(null, null, null, Now, DiagnosticDecisionScope.ImportedReport,
            ImportedSummary: Imported(new(StuttometerReportedCategory.GpuPipelineStall, 8), new(StuttometerReportedCategory.GpuPipelineStall, 8))));
        Assert.Equal(DiagnosticDecisionReason.ImportedReportOnly, Assert.Single(All(result), e => e.Source == DiagnosticEvidenceSource.ImportedClassifier).Reason);
        Assert.Empty(result.ReviewCandidates);
    }

    private static DiagnosticDecisionInput ConfigInput()
    {
        var o = Observe();
        var p = new SystemProfile { Label = "PRIVATE-RAW-SENTINEL", CollectedAt = End.AddSeconds(10),
            Os = new() { Build = 22621 }, Graphics = new() { GameModeEnabled = false, WindowedOptimizationsEnabled = false, VrrOptimizationsEnabled = true },
            Displays = [new() { DeviceName = "PRIVATE-RAW-DISPLAY", Width = 1920, Height = 1080, CurrentHz = 60,
                MaxHzAtCurrentResolution = 120, VrrSupported = true }] };
        TestProfiles.CaptureSyntheticCurrentDisplays(p);
        var a = SystemAnalyzer.FromProfile(p);
        a.Timings.AddRange(new[] { "Windows", "Видеокарты и экраны", "Графические настройки Windows" }
            .Select(c => new CollectorTiming(c, TimeSpan.FromSeconds(1), null)));
        var plan = new StrategyEngine([new DisplayMaxHzFix(), new GameModeOnFix(), new WindowedOptimizationsFix()])
            .Build(p, a.Findings, UserGoal.MaxFps);
        return new(o, Events(o), p, Now, DiagnosticDecisionScope.CurrentLocalConfigurationReview, new(a, plan, End.AddSeconds(20)));
    }

    [Fact]
    public void OnlyFreshVerifiedCurrentConfigurationCanOfferThreeSafeCatalogReviewChoices()
    {
        var result = DiagnosticDecisionEngine.Evaluate(ConfigInput());
        Assert.False(result.StabilityStop);
        Assert.Equal(new[] { DiagnosticReviewFix.DisplayMaxHz, DiagnosticReviewFix.GameModeOn, DiagnosticReviewFix.WindowedOptimizations },
            result.ReviewCandidates.Select(c => c.Fix).ToArray());
        Assert.All(result.ReviewCandidates, c => Assert.Equal(DiagnosticEvidenceStrength.ConfirmedSettingMismatch, c.Evidence.Strength));
        Assert.False(result.CanApplyAutomatically);
        var json = System.Text.Json.JsonSerializer.Serialize(result);
        Assert.DoesNotContain("PRIVATE-RAW", json);
        Assert.DoesNotContain("TriggeredBy", json);
        Assert.DoesNotContain("DeviceName", json);
    }

    [Theory]
    [InlineData(DiagnosticDecisionScope.Unknown)]
    [InlineData(DiagnosticDecisionScope.SystemMonitorAll)]
    [InlineData(DiagnosticDecisionScope.ImportedReport)]
    [InlineData(DiagnosticDecisionScope.SelectedTargetWithoutNativeEvidence)]
    public void OtherScopesNeverOfferReviewCandidateEvenWithMatchingLocalConfiguration(DiagnosticDecisionScope scope) =>
        Assert.Empty(DiagnosticDecisionEngine.Evaluate(ConfigInput() with { Scope = scope }).ReviewCandidates);

    [Theory]
    [InlineData("separate-profile")]
    [InlineData("old-profile")]
    [InlineData("collection-error")]
    [InlineData("no-collector-receipt")]
    [InlineData("partial-core")]
    [InlineData("cancelled")]
    public void MissingActualFreshConfigurationOrFullCoreEvidenceDoesNotOfferReview(string issue)
    {
        var input = ConfigInput();
        if (issue == "separate-profile") input = input with { CurrentProfile = new() { CollectedAt = input.CurrentProfile!.CollectedAt } };
        if (issue == "old-profile") input.CurrentProfile!.CollectedAt = End.AddSeconds(-1);
        if (issue == "collection-error") input.CurrentProfile!.CollectorErrors.Add("PRIVATE-RAW-SENTINEL");
        if (issue == "no-collector-receipt") input.Configuration!.ActualAnalysis.Timings.Clear();
        if (issue == "partial-core") input = input with { Observation = Observe(Row(MonitoringMetric.CpuPercent, 88, 59)) };
        if (issue == "cancelled") input = input with { Observation = input.Observation! with { Cancelled = true } };
        Assert.Empty(DiagnosticDecisionEngine.Evaluate(input).ReviewCandidates);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("already-applied")]
    [InlineData("unchecked")]
    [InlineData("unrelated-finding")]
    public void ReviewRechecksActualSettingAndExistingUnattendedSelection(string issue)
    {
        var input = ConfigInput();
        switch (issue)
        {
            case "unknown": input.CurrentProfile!.Graphics.GameModeEnabled = null; break;
            case "already-applied": input.CurrentProfile!.Graphics.GameModeEnabled = true; break;
            case "unchecked": input.Configuration!.ExistingPlan.Fixes.Single(p => p.Fix.Id == FixIds.GameModeOn).Selected = false; break;
            case "unrelated-finding": input.Configuration!.ExistingPlan.Fixes.Single(p => p.Fix.Id == FixIds.GameModeOn).TriggeredBy.Add("OTHER"); break;
        }
        var result = DiagnosticDecisionEngine.Evaluate(input);
        Assert.DoesNotContain(result.ReviewCandidates, c => c.Fix == DiagnosticReviewFix.GameModeOn);
        Assert.False(result.CanApplyAutomatically);
    }
}
