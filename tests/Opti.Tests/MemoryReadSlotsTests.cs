using Opti.Core.Profile;
using Opti.ViewModels;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Tests;

public sealed class MemoryReadSlotsTests
{
    private sealed class Clock(DateTimeOffset epoch) : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => epoch.AddTicks(_ticks);
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
        public Task Delay(TimeSpan by, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Advance(by); return Task.CompletedTask; }
    }
    private static readonly DateTimeOffset Start = new(2031, 5, 6, 9, 0, 0, TimeSpan.Zero);

    private static MonitoringSample Sample(double ram, double commit, double pages, double? reads, double? latency)
    {
        var s = MonitoringSample.Unknown();
        s[MonitoringMetric.CpuPercent] = MetricReading.Valid(47);
        s[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(ram);
        s[MonitoringMetric.CommitUsedPercent] = MetricReading.Valid(commit);
        s[MonitoringMetric.MemoryPagesInputPerSecond] = MetricReading.Valid(pages);
        if (reads is double active) s[MonitoringMetric.DiskReadOperationsPerSecond] = MetricReading.Valid(active);
        // Same qualification as the real Windows probe: unavailable during idle/unknown activity.
        if (latency is double observed && reads > 0) s[MonitoringMetric.DiskAverageReadLatencyMilliseconds] = MetricReading.Valid(observed);
        return s;
    }

    private static async Task<MonitoringResult> Produce(Func<int, MonitoringSample> sample, CancellationToken ct = default)
    {
        var clock = new Clock(Start);
        int i = 0;
        return await new MonitoringRunner(clock, clock.Delay).RunAsync(MonitoringDuration.Minutes5,
            () => Task.FromResult(sample(i++)), null, ct);
    }

    private static Task<MonitoringResult> Coupled() => Produce(i => i < 30
        ? Sample(94, 92, 24, 21, 28) : Sample(42, 51, 0, 21, 3));

    private static ReliabilityResult CompleteEvents(MonitoringResult r) => new(r.EndedUtc, r.StartedUtc, r.EndedUtc,
        Enum.GetValues<ReliabilitySource>().Select(s => new ReliabilitySourceSummary(s, ReliabilityQueryState.CompleteRetained, [])).ToArray());

    private static DiagnosticDecisionResult Decision(MonitoringResult r, IReadOnlyList<MonitoringResult>? prior = null,
        SystemProfile? profile = null) =>
        DiagnosticDecisionEngine.Evaluate(new(r, CompleteEvents(r), profile, r.EndedUtc.AddSeconds(1),
            DiagnosticDecisionScope.SystemMonitorAll, IndependentPriorWindows: prior));

    private static IEnumerable<DiagnosticDecisionEvidence> JointEvidence(DiagnosticDecisionResult result) =>
        result.NextSteps.SelectMany(s => s.Evidence).Where(e => e.Source == DiagnosticEvidenceSource.JointPollingReceipt);

    private static MemoryReadSlotRow Row(MemoryReadAssessment a, MemoryPagePattern pattern) =>
        Assert.Single(a.Rows!, r => r.Pattern == pattern);

    [Fact]
    public async Task IdenticalIndependentMeansCanHideOppositeRelationships_ActualRunnerReceiptDisambiguates()
    {
        var aligned = await Coupled();
        var disjoint = await Produce(i => i < 30 ? Sample(94, 92, 0, 21, 3) : Sample(42, 51, 24, 21, 28));
        Assert.Equal(aligned.Metrics.ToArray().Select(m => (m.Metric, m.ValidSamples, m.Minimum, m.Maximum)),
            disjoint.Metrics.ToArray().Select(m => (m.Metric, m.ValidSamples, m.Minimum, m.Maximum)));
        foreach (var pair in aligned.Metrics.Zip(disjoint.Metrics))
            if (pair.First.Average is double x && pair.Second.Average is double y) Assert.Equal(x, y, 10);
        var a = MemoryReadEvidence.Assess(aligned);
        var b = MemoryReadEvidence.Assess(disjoint);
        Assert.Equal(MemoryReadCoverageState.MemoryAndReadContextCovered, a.State);
        Assert.Equal(MemoryReadCoverageState.MemoryAndReadContextCovered, b.State);
        Assert.Equal(60, a.MemoryPageCoveredSlots);
        Assert.Equal(30, Row(a, MemoryPagePattern.PressureAndInput).ActiveReadElevatedSlots);
        Assert.Equal(0, Row(b, MemoryPagePattern.PressureAndInput).Slots);
        Assert.Equal(30, Row(b, MemoryPagePattern.PressureWithoutInput).Slots);
        Assert.Equal(30, Row(b, MemoryPagePattern.InputWithoutPressure).ActiveReadElevatedSlots);
        var one = Decision(aligned);
        var two = Decision(disjoint);
        Assert.Contains(JointEvidence(one), e => e.Reason == DiagnosticDecisionReason.ElevatedReadWithPressureAndPageReads &&
            e.Strength == DiagnosticEvidenceStrength.CoObservedWithinPolls && e.PatternSlots == 30 && e.Covered == 60 && e.Expected == 60);
        Assert.DoesNotContain(JointEvidence(two), e => e.Reason is DiagnosticDecisionReason.PressurePageReadsTogether or DiagnosticDecisionReason.ElevatedReadWithPressureAndPageReads);
        Assert.Contains(JointEvidence(two), e => e.Reason == DiagnosticDecisionReason.PressureWithoutPageReads);
        Assert.Contains(JointEvidence(two), e => e.Reason == DiagnosticDecisionReason.PageReadsWithoutHighPressure);
        Assert.Contains(JointEvidence(two), e => e.Reason == DiagnosticDecisionReason.ElevatedReadWithOtherMemorySignals);
        Assert.Contains("совместных опросах", one.NextSteps.Single(s => s.Step == DiagnosticDecisionStep.CheckMemoryAndCommit).Instruction);
        Assert.Contains("не доказывают", one.NextSteps.Single(s => s.Step == DiagnosticDecisionStep.CheckMemoryAndCommit).Instruction);
        Assert.False(a.CanAttributeCause);
        Assert.False(a.CanClaimComparableEffect);
        Assert.False(one.HasNativeFrameEvidence);
        Assert.False(two.CanApplyAutomatically);
        Assert.Empty(one.ReviewCandidates);
        Assert.Empty(two.ReviewCandidates);
    }

    [Fact]
    public async Task ReadDelayWithLowMemorySignalsRoutesSeparateActiveReadCheck_NotDiskFault()
    {
        var r = await Produce(i => i switch
        {
            < 20 => Sample(95, 92, 12, 14, 3),
            < 40 => Sample(95, 92, 0, 0, null),
            _ => Sample(40, 50, 0, 14, 28),
        });
        var a = MemoryReadEvidence.Assess(r);
        Assert.True(a.HasReadCoverage);
        Assert.Equal(40, a.KnownActiveReadSlots);
        Assert.Equal(40, a.ActiveReadLatencyCoveredSlots);
        Assert.Equal(20, Row(a, MemoryPagePattern.PressureWithoutInput).NoReadSlots);
        Assert.Equal(20, Row(a, MemoryPagePattern.NeitherAboveReviewThreshold).ActiveReadElevatedSlots);
        var decision = Decision(r);
        Assert.Contains(JointEvidence(decision), e => e.Reason == DiagnosticDecisionReason.ElevatedReadWithoutPressureOrPageReads && e.PatternSlots == 20);
        Assert.DoesNotContain(JointEvidence(decision), e => e.Reason == DiagnosticDecisionReason.ElevatedReadWithPressureAndPageReads);
        var text = decision.NextSteps.Single(s => s.Step == DiagnosticDecisionStep.CheckActiveStorageIo).Instruction;
        Assert.Contains("отдельно", text);
        Assert.Contains("не подтверждает неисправность", text);
    }

    [Fact]
    public async Task PartialJointCoverageAndMissingActiveLatencyCannotPromoteReadAssociation()
    {
        var r = await Produce(i =>
        {
            var s = i switch
            {
                < 36 => Sample(95, 92, 24, 0, null),
                < 42 => Sample(95, 92, 24, 21, 28),
                _ => Sample(95, 92, 24, 21, null),
            };
            if (i >= 48) s[MonitoringMetric.CommitUsedPercent] = MetricReading.Unknown;
            return s;
        });
        var a = MemoryReadEvidence.Assess(r);
        Assert.Equal(MemoryReadCoverageState.MemoryPageCovered, a.State);
        Assert.Equal(48, a.MemoryPageCoveredSlots);
        Assert.Equal(42, a.ReadContextCoveredSlots);
        Assert.Equal(12, a.KnownActiveReadSlots);
        Assert.Equal(6, a.ActiveReadLatencyCoveredSlots);
        var decision = Decision(r);
        Assert.Contains(JointEvidence(decision), e => e.Reason == DiagnosticDecisionReason.PressurePageReadsTogether);
        Assert.Contains(JointEvidence(decision), e => e.Reason == DiagnosticDecisionReason.MemoryReadContextInsufficient);
        Assert.DoesNotContain(JointEvidence(decision), e => e.Reason == DiagnosticDecisionReason.ElevatedReadWithPressureAndPageReads);
        Assert.Contains(MemoryReadEvidence.DetailLines(a), text => text.Contains("6 из 12", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BelowMinimumCoverageNeverPromotesEvenPositiveObservedSlots()
    {
        var r = await Produce(i =>
        {
            var s = Sample(96, 93, 30, 25, 30);
            if (i >= 47) s[MonitoringMetric.MemoryPagesInputPerSecond] = MetricReading.Unknown;
            return s;
        });
        var a = MemoryReadEvidence.Assess(r);
        Assert.Equal(MemoryReadCoverageState.Partial, a.State);
        Assert.Equal(47, a.MemoryPageCoveredSlots);
        Assert.Equal(47, Row(a, MemoryPagePattern.PressureAndInput).ActiveReadElevatedSlots);
        var evidence = JointEvidence(Decision(r)).ToArray();
        Assert.Equal(DiagnosticDecisionReason.MemoryReadJointCoverageMissing, Assert.Single(evidence).Reason);
        Assert.Null(evidence[0].PatternSlots);
    }

    [Fact]
    public async Task IdleReadContextCanBeCoveredButLatencyIsStillUnmeasured()
    {
        var r = await Produce(_ => Sample(50, 55, 0, 0, null));
        var a = MemoryReadEvidence.Assess(r);
        Assert.True(a.HasReadCoverage);
        Assert.Equal(60, a.ReadContextCoveredSlots);
        Assert.Equal(0, a.KnownActiveReadSlots);
        Assert.Equal(0, a.ActiveReadLatencyCoveredSlots);
        Assert.Equal(60, Row(a, MemoryPagePattern.NeitherAboveReviewThreshold).NoReadSlots);
        Assert.DoesNotContain(JointEvidence(Decision(r)), e => e.PatternSlots.HasValue);
        Assert.Contains(MemoryReadEvidence.DetailLines(a), line => line.Contains("0 опросов не означает 0 мс", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("negative")]
    [InlineData("overflow")]
    [InlineData("wrong-count")]
    [InlineData("contradicts-metrics")]
    public async Task ForgedOrInconsistentJointRowsAreNotEvidence(string issue)
    {
        var r = await Produce(_ => Sample(40, 50, 0, 11, 3));
        var valid = r.MemoryReadSlots!.Rows;
        var rows = issue switch
        {
            "duplicate" => valid.Select((row, i) => i == 1 ? valid[0] : row).ToArray(),
            "negative" => valid.Select((row, i) => i == 0 ? row with { NoReadSlots = -1 } : row).ToArray(),
            "overflow" => valid.Select((row, i) => i == 0 ? row with { ActiveReadElevatedSlots = int.MaxValue } : row).ToArray(),
            "wrong-count" => valid.Take(3).ToArray(),
            _ => valid.Select(row => new MemoryReadSlotRow(row.Pattern, 0, 0, 0, 0,
                row.Pattern == MemoryPagePattern.PressureAndInput ? 60 : 0)).ToArray(),
        };
        r = r with { MemoryReadSlots = new(rows) };
        var assessed = MemoryReadEvidence.Assess(r);
        Assert.Equal(MemoryReadCoverageState.Invalid, assessed.State);
        Assert.Null(assessed.Rows);
        Assert.Null(assessed.MemoryPageCoveredSlots);
        Assert.DoesNotContain(JointEvidence(Decision(r)), e => e.PatternSlots.HasValue);
        Assert.Contains("Сводка совместных опросов не подтверждена", System.Net.WebUtility.HtmlDecode(MonitoringHtmlReport.Build(r)));
    }

    [Fact]
    public async Task LegacyWithoutJointReceiptNeverReconstructsOverlapFromMeans()
    {
        var r = (await Coupled()) with { MemoryReadSlots = null };
        var assessed = MemoryReadEvidence.Assess(r);
        Assert.Equal(MemoryReadCoverageState.NotRecorded, assessed.State);
        Assert.Null(assessed.Rows);
        Assert.DoesNotContain(JointEvidence(Decision(r)), e => e.PatternSlots.HasValue);
        Assert.Contains(JointEvidence(Decision(r)), e => e.Reason == DiagnosticDecisionReason.MemoryReadJointCoverageMissing);
    }

    [Fact]
    public async Task CancellationPreservesOnlyAcceptedPartialCountsAndNoQualifiedAssociation()
    {
        using var cts = new CancellationTokenSource();
        var r = await Produce(i =>
        {
            if (i == 13) cts.Cancel();
            return Sample(96, 93, 25, 14, 25);
        }, cts.Token);
        Assert.True(r.Cancelled);
        var a = MemoryReadEvidence.Assess(r);
        Assert.Equal(MemoryReadCoverageState.Partial, a.State);
        Assert.Equal(13, a.MemoryPageCoveredSlots);
        Assert.Equal(13, Row(a, MemoryPagePattern.PressureAndInput).ActiveReadElevatedSlots);
        Assert.DoesNotContain(JointEvidence(Decision(r)), e => e.PatternSlots.HasValue);
    }

    [Fact]
    public async Task LatePollAndUnknownFirstRateAreNotJointObservations()
    {
        var clock = new Clock(Start);
        int index = 0;
        Task<MonitoringSample> Wait(Task<MonitoringSample> pending, TimeSpan budget, CancellationToken _)
        {
            var sample = pending.Result;
            if (index == 2) clock.Advance(budget.Add(TimeSpan.FromMilliseconds(20)));
            return Task.FromResult(sample);
        }
        var r = await new MonitoringRunner(clock, clock.Delay, Wait).RunAsync(MonitoringDuration.Minutes5, () =>
        {
            var s = Sample(96, 93, 25, 14, 25);
            if (++index == 1) s[MonitoringMetric.MemoryPagesInputPerSecond] = MetricReading.Unknown;
            return Task.FromResult(s);
        }, null, default);
        var a = MemoryReadEvidence.Assess(r);
        Assert.Equal(r.AttemptedSamples - 2, a.MemoryPageCoveredSlots);
        Assert.Equal(r.AttemptedSamples - 2, Row(a, MemoryPagePattern.PressureAndInput).ActiveReadElevatedSlots);
    }

    [Fact]
    public async Task RepeatedPatternRequiresDistinctNonoverlappingWindowsAndStillCannotClaimEffect()
    {
        var current = await Coupled();
        var prior = current with { StartedUtc = current.StartedUtc.AddMinutes(-10), EndedUtc = current.EndedUtc.AddMinutes(-10) };
        var repeated = JointEvidence(Decision(current, [prior])).Where(e =>
            e.Reason == DiagnosticDecisionReason.PressurePageReadsTogether).ToArray();
        Assert.Equal(2, repeated.Length);
        Assert.All(repeated, e => Assert.Equal(DiagnosticEvidenceStrength.RepeatedIndependentWindows, e.Strength));
        foreach (var invalidPrior in new[] { new[] { prior, prior }, new[] { current } })
        {
            var single = Assert.Single(JointEvidence(Decision(current, invalidPrior)), e => e.Reason == DiagnosticDecisionReason.PressurePageReadsTogether);
            Assert.Equal(DiagnosticEvidenceStrength.CoObservedWithinPolls, single.Strength);
        }
        Assert.False(MemoryReadEvidence.Assess(current).CanClaimComparableEffect);
    }

    [Fact]
    public async Task LaterPrivateBrowserSnapshotRemainsStaticAndIsOnlyANextMeasurementSuggestion()
    {
        var current = await Coupled();
        const long GiB = 1024L * 1024 * 1024;
        var memory = new ProcessMemorySnapshot(current.EndedUtc, 20, true, true, false, false, 2, 2, 2, 1, 2, 2,
            [new BrowserMemoryGroup(BrowserMemoryKind.Chrome, 2, 2, 2, new(1, GiB), new(2, 4 * GiB), new(2, 6 * GiB))],
            [GiB], [3 * GiB, GiB]);
        Assert.True(memory.IsValid);
        var result = Decision(current, profile: new SystemProfile { Memory = new() { ProcessMemory = memory } });
        var browser = result.NextSteps.Single(s => s.Step == DiagnosticDecisionStep.CompareBrowserMemory);
        Assert.Equal(DiagnosticStepPriority.NextMeasurement, browser.Priority);
        Assert.All(browser.Evidence, e =>
        {
            Assert.Equal(DiagnosticEvidenceSource.StaticProcessMemory, e.Source);
            Assert.Equal(DiagnosticEvidenceStrength.ObservedStaticSnapshot, e.Strength);
            Assert.Null(e.PatternSlots);
        });
        Assert.False(result.CanApplyAutomatically);
    }

    private sealed class ProducedMonitor(MonitoringResult result) : IMonitoringService
    {
        public Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
            CancellationToken cancellationToken = default) => Task.FromResult(result);
    }
    private sealed class ProducedEvents(ReliabilityResult events) : IReliabilityEvidenceService
    {
        public Task<ReliabilityResult> ReadAsync(DateTimeOffset startedUtc, DateTimeOffset endedUtc,
            CancellationToken cancellationToken = default) => Task.FromResult(events);
    }

    [Fact]
    public async Task ActualQuickMonitorAndHtmlUseTheRunnerReceipt_NoActionOrFrames()
    {
        var r = await Coupled();
        var dir = Directory.CreateTempSubdirectory("opti-memory-read-route-").FullName;
        try
        {
            var host = new ViewModelTests.FakeServices(dir, "desktop-rtx", _ => 16)
            {
                SystemMonitoring = new ProducedMonitor(r),
                ReliabilityEvidence = new ProducedEvents(CompleteEvents(r)),
                MonitoringClock = new Clock(r.EndedUtc.AddSeconds(1)),
                Confirm = (_, _) => throw new InvalidOperationException("No action during observation."),
            };
            var main = new MainViewModel(host);
            await main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
            Assert.True(main.QuickMonitor.HasResult);
            Assert.Contains("нескольких совместных опросах", main.QuickMonitor.ResultText);
            Assert.Contains("время кадров игры не записано", main.QuickMonitor.ResultText);
            Assert.Contains("30 опросов", main.QuickMonitor.DetailText);
            Assert.Contains("60 из 60", main.QuickMonitor.DetailText);
            Assert.Contains("не доказательство причины", main.QuickMonitor.DetailText);
            Assert.False(main.QuickMonitor.HasReviewPlan);
            Assert.Empty(host.Journal.GetAll());
            await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
            var html = System.Net.WebUtility.HtmlDecode(File.ReadAllText(Assert.Single(host.Opened)));
            Assert.Contains("Совместные опросы памяти и чтения диска", html);
            Assert.Contains("Высокая занятость RAM/commit и чтение страниц: 30", html);
            Assert.Contains("нескольких совместных опросах", html);
            Assert.Contains("Эффект «до/после» не подтверждён", html);
            Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(host.Journal.GetAll());
            main.QuickMonitor.Shutdown();
        }
        finally { Directory.Delete(dir, true); }
    }
}
