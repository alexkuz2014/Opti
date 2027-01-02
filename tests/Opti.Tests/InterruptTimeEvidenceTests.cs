using System.Text.Json;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class InterruptTimeEvidenceTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddYears(55).AddTicks(GetTimestamp());
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
        public Task Delay(TimeSpan by, CancellationToken token) { token.ThrowIfCancellationRequested(); Advance(by); return Task.CompletedTask; }
    }

    private static MonitoringSample ReadSample(int index, string pattern)
    {
        var sample = MonitoringSample.Unknown();
        sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(30);
        sample[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(40);
        sample[MonitoringMetric.CommitUsedPercent] = MetricReading.Valid(40);
        sample[MonitoringMetric.DpcPercent] = MetricReading.Valid(0);
        sample[MonitoringMetric.InterruptPercent] = MetricReading.Valid(0);
        if (pattern.StartsWith("cpu-",StringComparison.Ordinal) || pattern.StartsWith("joint-",StringComparison.Ordinal))
        {
            // Flat, complete joint context, no memory pressure and no active disk I/O.
            sample[MonitoringMetric.MemoryPagesInputPerSecond] = MetricReading.Valid(0);
            sample[MonitoringMetric.DiskReadOperationsPerSecond] = MetricReading.Valid(0);
            sample[MonitoringMetric.DiskWriteOperationsPerSecond] = MetricReading.Valid(0);
        }
        switch (pattern)
        {
            case "cpu-separated":
            case "cpu-with-io":
                if (index is 4 or 5 or 20) sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(95);
                if(pattern=="cpu-with-io")
                {
                    sample[MonitoringMetric.DiskReadOperationsPerSecond]=MetricReading.Valid(20);
                    sample[MonitoringMetric.DiskAverageReadLatencyMilliseconds]=MetricReading.Valid(32);
                    sample[MonitoringMetric.DiskQueueLength]=MetricReading.Valid(4);
                }
                break;
            case "cpu-single":
                if (index is 4 or 5 or 6) sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(95);
                break;
            case "cpu-gap":
                if (index is 4 or 6 or 7) sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(95);
                if (index == 5) sample[MonitoringMetric.CpuPercent] = MetricReading.Unknown;
                break;
            case "cpu-chatter":
                if (index is 4 or 6 or 7) sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(95);
                if (index == 5) sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(80);
                break;
            case "cpu-sparse":
                if (index is 4 or 5 or 20) sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(95);
                else if (index >= 45) sample[MonitoringMetric.CpuPercent] = MetricReading.Unknown;
                break;
            case "cpu-high-mean":
                sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(index==12 ? 65 : 95);
                break;
            case "joint-high":
            case "joint-low":
            case "joint-mixed":
            case "joint-mid":
            case "joint-sparse":
                if (index is 4 or 5 or 20) sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(95);
                if (pattern is "joint-high" or "joint-mixed" or "joint-sparse" && index is 4 or 5 or 20)
                    sample[MonitoringMetric.DpcPercent] = MetricReading.Valid(20);
                if (pattern is "joint-low" or "joint-mixed" or "joint-mid" && index is 7 or 40 or 41)
                {
                    sample[MonitoringMetric.DpcPercent] = MetricReading.Valid(20);
                    if (pattern == "joint-mid") sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(80);
                }
                if (pattern == "joint-sparse")
                {
                    if (index >= 48) sample[MonitoringMetric.CpuPercent] = MetricReading.Unknown;
                    if (index is >=30 and <42) sample[MonitoringMetric.DpcPercent] = MetricReading.Unknown;
                }
                break;
            case "separated":
                if (index is 4 or 5 or 20) sample[MonitoringMetric.DpcPercent] = MetricReading.Valid(20);
                if (index is 7 or 40 or 41) sample[MonitoringMetric.InterruptPercent] = MetricReading.Valid(15);
                break;
            case "single":
                if (index is 4 or 5 or 6) sample[MonitoringMetric.DpcPercent] = MetricReading.Valid(20);
                break;
            case "gap":
                if (index is 4 or 6 or 7) sample[MonitoringMetric.DpcPercent] = MetricReading.Valid(20);
                if (index == 5) sample[MonitoringMetric.DpcPercent] = MetricReading.Unknown;
                break;
            case "sparse":
                if (index is 4 or 5 or 20) sample[MonitoringMetric.DpcPercent] = MetricReading.Valid(20);
                else if (index >= 45) sample[MonitoringMetric.DpcPercent] = MetricReading.Unknown;
                break;
            case "mean":
                sample[MonitoringMetric.DpcPercent] = MetricReading.Valid(15);
                break;
        }
        return sample;
    }

    private sealed class Probe(Clock clock, string pattern) : IMonitoringProbe
    {
        private int _index;
        public MonitoringSample Read(CancellationToken cancellationToken)
        {
            clock.Advance(TimeSpan.FromMilliseconds(20));
            return ReadSample(_index++, pattern);
        }
        public void Dispose() { }
    }

    private static async Task<MonitoringResult> Run(Clock clock, string pattern, bool actualRead = true, CancellationToken token = default)
    {
        if (!actualRead)
        {
            int index = 0;
            return await new MonitoringRunner(clock, clock.Delay)
                .RunAsync(MonitoringDuration.Minutes5, () => Task.FromResult(ReadSample(index++, pattern)), null, token);
        }
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new MonitoringWorker(new Probe(clock, pattern), () => released.SetResult(), clock);
        try
        {
            return await new MonitoringRunner(clock, clock.Delay, readDomain: worker.ReadDomain)
                .RunAsync(MonitoringDuration.Minutes5, worker.TryStart, null, token);
        }
        finally { worker.Finish(); await released.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    private static DiagnosticDecisionResult Decide(MonitoringResult result, DateTimeOffset now,
        DiagnosticDecisionScope scope = DiagnosticDecisionScope.SystemMonitorAll) =>
        DiagnosticDecisionEngine.Evaluate(new(result, null, null, now, scope));

    [Fact]
    public async Task RepeatedElevatedReadGroupsReachExistingCardAndOfflineReportWithoutDriverOrFrameClaims()
    {
        var clock = new Clock();
        var result = await Run(clock, "separated");
        var signals = InterruptTimeEvidence.Assess(result, clock.GetUtcNow());
        Assert.Equal(2, signals.Count);
        Assert.All(signals, s => { Assert.Equal(3, s.ElevatedSamples); Assert.Equal(2, s.SeparatedHighGroups); Assert.Equal(60, s.CoveredSamples); });
        Assert.All(result.Metrics.Where(m => m.Metric is MonitoringMetric.DpcPercent or MonitoringMetric.InterruptPercent), m => Assert.True(m.Average < 10));
        var decision = Decide(result, clock.GetUtcNow());
        var step = Assert.Single(decision.NextSteps, r => r.Step == DiagnosticDecisionStep.MeasureInterruptDurations);
        Assert.Equal(2, step.Evidence.Count);
        Assert.All(step.Evidence, e => { Assert.Equal(DiagnosticDecisionReason.RepeatedElevatedInterruptCpuShare,e.Reason); Assert.Equal(3,e.PatternSlots); Assert.Equal(60,e.Covered); });
        Assert.False(decision.HasNativeFrameEvidence);
        Assert.False(decision.CanApplyAutomatically);
        var card = Assert.Single(PracticalMonitoringResolution.Project(result), c => c.Title == "Прерывания и звук");
        Assert.Contains("3/60", card.Observed);
        Assert.Contains("DPC", card.Observed);
        Assert.Contains("ISR", card.Observed);
        Assert.Contains("Нет доказательства виновного драйвера", card.Tradeoff);
        var html = System.Net.WebUtility.HtmlDecode(MonitoringHtmlReport.Build(result));
        Assert.Contains("Прерывания и звук", html);
        Assert.Contains("3/60 подтверждённых опросах", html);
        Assert.Contains("Нет доказательства виновного драйвера", html);
        Assert.DoesNotContain("ActualRead", html);

        var clone = result with { };
        Assert.Empty(InterruptTimeEvidence.Assess(clone, clock.GetUtcNow()));
        Assert.DoesNotContain(Decide(clone, clock.GetUtcNow()).NextSteps, r => r.Step == DiagnosticDecisionStep.MeasureInterruptDurations);
        Assert.DoesNotContain(PracticalMonitoringResolution.Project(clone), c => c.Title == "Прерывания и звук");
        Assert.DoesNotContain("3/60 подтверждённых опросах", System.Net.WebUtility.HtmlDecode(MonitoringHtmlReport.Build(clone)));
        // A report's bounded copy may carry the original source only for identical
        // scalar chronology and a metric row which still equals the exact original.
        var mismatched = result with { Metrics = result.Metrics.Select(m => m.Metric == MonitoringMetric.DpcPercent
            ? m with { Maximum = 21 } : m).ToArray() };
        var mismatchDecision = DiagnosticDecisionEngine.Evaluate(new(mismatched, null, null, clock.GetUtcNow(),
            DiagnosticDecisionScope.SystemMonitorAll), result);
        Assert.DoesNotContain(mismatchDecision.NextSteps.SelectMany(r => r.Evidence),
            e => e.Reason == DiagnosticDecisionReason.RepeatedElevatedInterruptCpuShare && e.Metric == MonitoringMetric.DpcPercent);
        Assert.DoesNotContain(Decide(result, clock.GetUtcNow().AddMinutes(6)).NextSteps,
            r => r.Evidence.Any(e => e.Reason == DiagnosticDecisionReason.RepeatedElevatedInterruptCpuShare));

        Assert.DoesNotContain(Decide(result, clock.GetUtcNow(), DiagnosticDecisionScope.ImportedReport).NextSteps,
            r => r.Evidence.Any(e => e.Reason == DiagnosticDecisionReason.RepeatedElevatedInterruptCpuShare));
        var serialized = JsonSerializer.Serialize(result);
        Assert.DoesNotContain(nameof(InterruptTimeSignal), serialized);
        Assert.DoesNotContain("ActualRead", serialized);
    }

    [Theory]
    [InlineData("single")]
    [InlineData("gap")]
    [InlineData("sparse")]
    public async Task UnknownGapSingleGroupAndInsufficientCoverageDoNotInventRepeatedBurden(string pattern)
    {
        var clock = new Clock();
        var result = await Run(clock, pattern);
        Assert.Empty(InterruptTimeEvidence.Assess(result, clock.GetUtcNow()));
        Assert.DoesNotContain(Decide(result, clock.GetUtcNow()).NextSteps, r => r.Step == DiagnosticDecisionStep.MeasureInterruptDurations);
    }

    [Fact]
    public async Task DispatchOnlySamplesDoNotQualifyAndExistingHighMeanRuleRemains()
    {
        var clock = new Clock();
        var dispatchOnly = await Run(clock, "separated", actualRead: false);
        Assert.Empty(InterruptTimeEvidence.Assess(dispatchOnly, clock.GetUtcNow()));
        Assert.DoesNotContain(Decide(dispatchOnly, clock.GetUtcNow()).NextSteps, r => r.Step == DiagnosticDecisionStep.MeasureInterruptDurations);
        var mean = await Run(clock, "mean");
        var step = Assert.Single(Decide(mean,clock.GetUtcNow()).NextSteps,r=>r.Step==DiagnosticDecisionStep.MeasureInterruptDurations);
        Assert.Equal(DiagnosticDecisionReason.HighMeanInterruptCpuShare, Assert.Single(step.Evidence).Reason);
    }

    [Fact]
    public async Task RepeatedCpuReadsBelowMeanThresholdQualifyExactExistingCardButDoNotStartWorkloadCapture()
    {
        var clock = new Clock();
        var result = await Run(clock,"cpu-separated");
        var signal = Assert.Single(InterruptTimeEvidence.AssessDecisionSignals(result,clock.GetUtcNow()));
        Assert.Equal(MonitoringMetric.CpuPercent,signal.Metric);
        Assert.Equal(3,signal.ElevatedSamples);
        Assert.Equal(2,signal.SeparatedHighGroups);
        Assert.Equal(60,signal.CoveredSamples);
        Assert.Equal(95,signal.MaximumPercent);
        Assert.Empty(InterruptTimeEvidence.Assess(result,clock.GetUtcNow())); // old recorder stays interrupt-only
        Assert.True(result.Metrics.Single(m=>m.Metric==MonitoringMetric.CpuPercent).Average<85);
        var decision = Decide(result,clock.GetUtcNow());
        var step = Assert.Single(decision.NextSteps,r=>r.Step==DiagnosticDecisionStep.CheckCpuAndBackground);
        var evidence = Assert.Single(step.Evidence);
        Assert.Equal(DiagnosticDecisionReason.RepeatedElevatedCpuReadGroups,evidence.Reason);
        Assert.Equal(3,evidence.PatternSlots);
        Assert.Equal(60,evidence.Covered);
        Assert.Equal(95,evidence.WindowMaximum);
        Assert.Null(evidence.WindowAverage); // read groups are not a second mean or a duration
        Assert.False(decision.HasNativeFrameEvidence || decision.CanApplyAutomatically);
        Assert.False(BrainWorkloadResourceReport.NeedsFollowup(decision));
        Assert.Contains("пробной записи",step.Instruction);
        var card=Assert.Single(PracticalMonitoringResolution.Project(result),c=>c.Title=="Игра и запись: нагрузка CPU");
        Assert.Equal("CPU: повторные высокие показания",card.BriefObserved);
        Assert.Contains("3/60",card.Observed);
        Assert.Contains("Длительность нагрузки",card.Observed);
        Assert.Contains("Не закрывайте браузер",card.NextTest);
        Assert.Contains("Opti не меняет OBS",card.Tradeoff);
        var html=System.Net.WebUtility.HtmlDecode(MonitoringHtmlReport.Build(result));
        Assert.Contains("3/60 подтверждённых опросах",html);
        Assert.DoesNotContain("ActualRead",html);
        var clone=result with { };
        Assert.DoesNotContain(Decide(clone,clock.GetUtcNow()).NextSteps,r=>r.Step==DiagnosticDecisionStep.CheckCpuAndBackground);
        Assert.DoesNotContain(PracticalMonitoringResolution.Project(clone),c=>c.Title==card.Title);
        var altered=result with { Metrics=result.Metrics.Select(m=>m.Metric==MonitoringMetric.CpuPercent?m with {Maximum=96}:m).ToArray() };
        Assert.DoesNotContain(DiagnosticDecisionEngine.Evaluate(new(altered,null,null,clock.GetUtcNow(),DiagnosticDecisionScope.SystemMonitorAll),result)
            .NextSteps.SelectMany(r=>r.Evidence),e=>e.Reason==DiagnosticDecisionReason.RepeatedElevatedCpuReadGroups);
        Assert.DoesNotContain(Decide(result,clock.GetUtcNow().AddMinutes(6)).NextSteps.SelectMany(r=>r.Evidence),e=>e.Reason==DiagnosticDecisionReason.RepeatedElevatedCpuReadGroups);
        Assert.DoesNotContain(Decide(result,clock.GetUtcNow(),DiagnosticDecisionScope.ImportedReport).NextSteps.SelectMany(r=>r.Evidence),e=>e.Reason==DiagnosticDecisionReason.RepeatedElevatedCpuReadGroups);
        Assert.DoesNotContain("ActualRead",JsonSerializer.Serialize(result));
        var stability=new ReliabilityResult(result.EndedUtc,result.StartedUtc,result.EndedUtc,
            [new(ReliabilitySource.Hardware,ReliabilityQueryState.CompleteRetained,[new(17,1,1,1,result.EndedUtc)])]);
        Assert.DoesNotContain(PracticalMonitoringResolution.Project(result,stability),c=>c.Title==card.Title);
    }

    [Theory]
    [InlineData("cpu-single")]
    [InlineData("cpu-gap")]
    [InlineData("cpu-chatter")]
    [InlineData("cpu-sparse")]
    public async Task CpuGroupsRequireConfirmedSeparationAndCoveredReads(string pattern)
    {
        var clock=new Clock();var result=await Run(clock,pattern);
        Assert.DoesNotContain(Decide(result,clock.GetUtcNow()).NextSteps.SelectMany(r=>r.Evidence),e=>e.Reason==DiagnosticDecisionReason.RepeatedElevatedCpuReadGroups);
    }

    [Fact]
    public async Task CpuDispatchOnlyDoesNotQualifyAndHighMeanRuleIsNotDuplicated()
    {
        var clock=new Clock();var dispatchOnly=await Run(clock,"cpu-separated",actualRead:false);
        Assert.DoesNotContain(Decide(dispatchOnly,clock.GetUtcNow()).NextSteps,r=>r.Step==DiagnosticDecisionStep.CheckCpuAndBackground);
        var mean=await Run(clock,"cpu-high-mean");
        var decision=Decide(mean,clock.GetUtcNow());
        var step=Assert.Single(decision.NextSteps,r=>r.Step==DiagnosticDecisionStep.CheckCpuAndBackground);
        Assert.Equal(DiagnosticDecisionReason.HighMeanCpu,Assert.Single(step.Evidence).Reason);
        Assert.True(BrainWorkloadResourceReport.NeedsFollowup(decision));
    }

    [Fact]
    public async Task PreviouslyEligibleWorkloadSnapshotCanRankCpuWithoutAttributingEarlierReadsToObs()
    {
        var clock=new Clock();var result=await Run(clock,"cpu-with-io");
        var decision=Decide(result,clock.GetUtcNow());
        Assert.True(BrainWorkloadResourceReport.NeedsFollowup(decision)); // existing active I/O trigger
        Assert.Contains(decision.NextSteps,r=>r.Step==DiagnosticDecisionStep.CheckActiveStorageIo);
        var requested=clock.GetUtcNow();clock.Advance(TimeSpan.FromMilliseconds(2200));
        var snapshot=BrainObservationTests.PriorityEvidence(requested,clock.GetUtcNow(),"cpu-obs");
        var report=BrainWorkloadResourceReport.Capture(snapshot,result,requested,clock.GetUtcNow());
        var card=Assert.IsType<PracticalResolutionCard>(report.CompactCard(decision));
        Assert.Contains("большее значение у OBS",card.Observed);
        Assert.Contains("Отдельно после системного окна",card.Observed);
        Assert.Contains("аппаратный кодировщик",card.NextTest);
        Assert.Contains("не доказанная причина рывка",card.Tradeoff);
        Assert.Contains("Opti не закрывает приложения",card.Tradeoff);
        Assert.Null(report.CompactCard(decision with {StabilityStop=true}));
    }

    [Theory]
    [InlineData("joint-high", true, false)]
    [InlineData("joint-low", false, true)]
    [InlineData("joint-mixed", true, true)]
    public async Task ExactJointCpuAndInterruptPollsChooseChecksWithoutSuppressingIndependentCpu(string pattern, bool high, bool low)
    {
        var clock = new Clock(); var result = await Run(clock, pattern);
        var decision = Decide(result, clock.GetUtcNow());
        var cpu = Assert.Single(decision.NextSteps, x=>x.Step==DiagnosticDecisionStep.CheckCpuAndBackground);
        var irq = Assert.Single(decision.NextSteps, x=>x.Step==DiagnosticDecisionStep.MeasureInterruptDurations);
        Assert.Contains(cpu.Evidence,e=>e.Reason==DiagnosticDecisionReason.RepeatedElevatedCpuReadGroups);
        Assert.Contains(irq.Evidence,e=>e.Reason==DiagnosticDecisionReason.RepeatedElevatedInterruptCpuShare);
        var joint = irq.Evidence.Where(e=>e.Source==DiagnosticEvidenceSource.JointPollingReceipt).ToArray();
        Assert.Equal((high ? 1 : 0)+(low ? 1 : 0),joint.Length);
        Assert.Equal(high,joint.Any(e=>e.Reason==DiagnosticDecisionReason.InterruptHighWithHighCpuPolls));
        Assert.Equal(low,joint.Any(e=>e.Reason==DiagnosticDecisionReason.InterruptHighWithLowCpuPolls));
        Assert.All(joint,e=>{
            Assert.Equal(DiagnosticEvidenceStrength.CoObservedWithinPolls,e.Strength);
            Assert.Equal(MonitoringMetric.DpcPercent,e.Metric);
            Assert.Equal(60,e.Covered); Assert.Equal(60,e.Expected); Assert.Equal(3,e.PatternSlots);
            Assert.Equal(20,e.WindowMaximum); Assert.Null(e.WindowAverage);
        });
        Assert.Equal(high,Array.IndexOf(decision.NextSteps.ToArray(),irq)<Array.IndexOf(decision.NextSteps.ToArray(),cpu));
        Assert.Contains("Не отключайте",irq.Instruction);
        Assert.False(decision.HasNativeFrameEvidence || decision.CanApplyAutomatically);
        var cards=PracticalMonitoringResolution.Project(result).ToArray();
        var interrupt=Assert.Single(cards,x=>x.Title=="Прерывания и звук");
        var cpuCard=Assert.Single(cards,x=>x.Title=="Игра и запись: нагрузка CPU");
        Assert.Equal(high,Array.IndexOf(cards,interrupt)<Array.IndexOf(cards,cpuCard));
        Assert.Contains("3/60 совместных опросах",interrupt.Observed);
        if(high) Assert.Contains("CPU ≥85%",interrupt.Observed);
        if(low) Assert.Contains("CPU <70%",interrupt.Observed);
        Assert.Contains("официальный драйвер",interrupt.NextTest);
        Assert.Contains("Нет доказательства виновного драйвера",interrupt.Tradeoff);
        Assert.Contains("отдельно",interrupt.CompactNextStep);
        var html=System.Net.WebUtility.HtmlDecode(MonitoringHtmlReport.Build(result));
        Assert.Contains("3/60 совместных опросах",html);
        Assert.DoesNotContain("ActualRead",html);
        Assert.DoesNotContain("InterruptCpuJointSignal",JsonSerializer.Serialize(result));
    }

    [Theory]
    [InlineData("joint-mid")]
    [InlineData("joint-sparse")]
    public async Task IndividuallyCoveredCountersCannotInventJointHighOrLowCpuPolls(string pattern)
    {
        var clock=new Clock();var result=await Run(clock,pattern);
        var decision=Decide(result,clock.GetUtcNow());
        Assert.Contains(decision.NextSteps,x=>x.Step==DiagnosticDecisionStep.CheckCpuAndBackground);
        Assert.Contains(decision.NextSteps,x=>x.Step==DiagnosticDecisionStep.MeasureInterruptDurations);
        Assert.DoesNotContain(decision.NextSteps.SelectMany(x=>x.Evidence),e=>e.Reason is
            DiagnosticDecisionReason.InterruptHighWithHighCpuPolls or DiagnosticDecisionReason.InterruptHighWithLowCpuPolls);
    }

    [Fact]
    public async Task JointEvidenceRejectsDispatchOnlyClonesMismatchedRowsStaleAndImportedInput()
    {
        var clock=new Clock();var dispatch=await Run(clock,"joint-high",actualRead:false);
        var result=await Run(clock,"joint-high");
        bool Joint(DiagnosticDecisionEvidence e)=>e.Reason is DiagnosticDecisionReason.InterruptHighWithHighCpuPolls or DiagnosticDecisionReason.InterruptHighWithLowCpuPolls;
        Assert.DoesNotContain(Decide(dispatch,clock.GetUtcNow()).NextSteps.SelectMany(x=>x.Evidence),Joint);
        Assert.DoesNotContain(Decide(result with { },clock.GetUtcNow()).NextSteps.SelectMany(x=>x.Evidence),Joint);
        foreach(var metric in new[]{MonitoringMetric.CpuPercent,MonitoringMetric.DpcPercent})
        {
            var mismatch=result with {Metrics=result.Metrics.Select(m=>m.Metric==metric?m with {Maximum=m.Maximum+1}:m).ToArray()};
            Assert.DoesNotContain(DiagnosticDecisionEngine.Evaluate(new(mismatch,null,null,clock.GetUtcNow(),DiagnosticDecisionScope.SystemMonitorAll),result)
                .NextSteps.SelectMany(x=>x.Evidence),Joint);
        }
        Assert.DoesNotContain(Decide(result,clock.GetUtcNow().AddMinutes(6)).NextSteps.SelectMany(x=>x.Evidence),Joint);
        Assert.DoesNotContain(Decide(result,clock.GetUtcNow(),DiagnosticDecisionScope.ImportedReport).NextSteps.SelectMany(x=>x.Evidence),Joint);
    }

    private sealed class CpuBurstHomeBrain(Clock clock, string pattern="cpu-separated") : IBrainMonitoringService
    {
        public BrainObservationResult? Outcome;
        public int Calls;
        public Task<MonitoringResult> RunAsync(MonitoringDuration duration,IProgress<MonitoringProgress>? progress=null,CancellationToken cancellationToken=default)
            => throw new InvalidOperationException("Only actual Brain command expected.");
        public async Task<BrainObservationResult> RunBrainAsync(BrainObservationBudget budget,IProgress<BrainObservationProgress>? progress=null,CancellationToken cancellationToken=default)
            => Outcome=await new BrainObservationRunner(clock).RunAsync(budget,(_,ct)=>
            {
                Calls++;
                return Run(clock,pattern,token:ct);
            },progress,cancellationToken);
    }
    private sealed class UnexpectedWorkloadRead : IWorkloadResourceObservationService
    {
        public int Calls;
        public Task<Opti.Native.WorkloadResourceEvidence?> ReadAsync(int osBuild,int osRevision,CancellationToken token)
        { Calls++; return Task.FromResult<Opti.Native.WorkloadResourceEvidence?>(null); }
    }

    private sealed class ClearEvents : IReliabilityEvidenceService
    {
        public Task<ReliabilityResult> ReadAsync(DateTimeOffset start,DateTimeOffset end,CancellationToken token=default)
            => Task.FromResult(new ReliabilityResult(end,start,end,Enum.GetValues<ReliabilitySource>()
                .Select(s=>new ReliabilitySourceSummary(s,ReliabilityQueryState.CompleteRetained,[])).ToArray()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualHomeBrainUsesQualifiedCpuGroupsAndHtmlWithoutAnotherProviderReadOrSettingsWrite(bool withAcceptedAnalysis)
    {
        string dir=Directory.CreateTempSubdirectory("opti-cpu-bursts-").FullName;
        var clock=new Clock();var provider=new CpuBurstHomeBrain(clock);var workload=new UnexpectedWorkloadRead();
        var host=new ViewModelTests.FakeServices(dir,"desktop-rtx",_=>throw new InvalidOperationException("No benchmark"))
        {SystemMonitoring=provider,MonitoringClock=clock,WorkloadResourceObservation=workload};
        host.Settings.ExcludedFixIds=host.Workflow.Catalog.Select(f=>f.Id).ToList();
        if(withAcceptedAnalysis)
        {
            // Make the existing post-window workload capture otherwise eligible. It must still
            // not be started solely due to the new read-only cue.
            host.ReliabilityEvidence=new ClearEvents();
            host.Profile.Os.Build=22621;
            host.Profile.Os.Ubr=2361;
            host.Profile.Os.PendingReboot=false;
            host.Profile.Thermals.ThrottleObserved=false;
            host.Profile.Device.IsLaptop=false;
            host.Profile.Device.FormFactorUnverified=false;
            host.Profile.Power.OnAcPower=true;
            host.Profile.CollectorErrors.Clear();
            host.MonitoringAnalysisFixture=_=>
            {
                clock.Advance(TimeSpan.FromMilliseconds(100));
                host.Profile.CollectedAt=clock.GetUtcNow();
                var analysis=Opti.Analysis.SystemAnalyzer.FromProfile(host.Profile);
                analysis.Timings.AddRange(new[]{"Windows","Видеокарты и экраны","Графические настройки Windows"}
                    .Select(n=>new Opti.Analysis.Collectors.CollectorTiming(n,TimeSpan.FromMilliseconds(20),null)));
                return Task.FromResult<Opti.Analysis.AnalysisResult?>(analysis);
            };
        }
        var main=new MainViewModel(host);
        try
        {
            var primary=Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
            Assert.True(main.Home.ExecutePrimaryCommand.CanExecute(primary));
            await main.Home.ExecutePrimaryCommand.ExecuteAsync(primary).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(main.QuickMonitor.HasResult);
            Assert.Equal(BrainObservationReason.QualifiedSystemEvidence,provider.Outcome!.Reason);
            Assert.Equal(1,provider.Calls);
            Assert.Equal(0,workload.Calls);
            if(withAcceptedAnalysis)
            {
                Assert.Equal(1,host.MonitoringAnalyses);
                Assert.NotNull(main.Session);
            }
            var card=Assert.Single(main.QuickMonitor.BrainResolutionCards,c=>c.Title=="Игра и запись: нагрузка CPU");
            Assert.Contains("3/60",card.Observed);
            Assert.Contains(main.QuickMonitor.HomeBriefCards,c=>c.BriefObserved=="CPU: повторные высокие показания");
            await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
            Assert.Contains("3/60 подтверждённых опросах",System.Net.WebUtility.HtmlDecode(File.ReadAllText(Assert.Single(host.Opened))));
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
        }
        finally {main.QuickMonitor.Shutdown();Directory.Delete(dir,true);}
    }

    [Fact]
    public async Task ActualHomeBrainUsesJointPollsToPutAudioCheckBeforeCpuWithoutAnotherProbeOrWrite()
    {
        string dir=Directory.CreateTempSubdirectory("opti-joint-interrupt-").FullName;
        var clock=new Clock();var provider=new CpuBurstHomeBrain(clock,"joint-high");var workload=new UnexpectedWorkloadRead();
        var host=new ViewModelTests.FakeServices(dir,"desktop-rtx",_=>throw new InvalidOperationException("No benchmark"))
        {SystemMonitoring=provider,MonitoringClock=clock,WorkloadResourceObservation=workload};
        host.Settings.ExcludedFixIds=host.Workflow.Catalog.Select(f=>f.Id).ToList();
        var main=new MainViewModel(host);
        try
        {
            var primary=Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
            Assert.True(main.Home.ExecutePrimaryCommand.CanExecute(primary));
            await main.Home.ExecutePrimaryCommand.ExecuteAsync(primary).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(main.QuickMonitor.HasResult);
            Assert.Equal(1,provider.Calls);Assert.Equal(0,workload.Calls);
            var cards=main.QuickMonitor.BrainResolutionCards.ToArray();
            var irq=Assert.Single(cards,c=>c.Title=="Прерывания и звук");
            var cpu=Assert.Single(cards,c=>c.Title=="Игра и запись: нагрузка CPU");
            Assert.True(Array.IndexOf(cards,irq)<Array.IndexOf(cards,cpu));
            Assert.Equal("CPU и DPC/ISR: совместные опросы",irq.BriefObserved);
            Assert.Contains(main.QuickMonitor.HomeBriefCards,c=>c.BriefObserved==irq.BriefObserved);
            await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
            Assert.Contains("3/60 совместных опросах",System.Net.WebUtility.HtmlDecode(File.ReadAllText(Assert.Single(host.Opened))));
            Assert.Empty(host.Journal.GetAll());Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
        }
        finally {main.QuickMonitor.Shutdown();Directory.Delete(dir,true);}
    }

    private sealed class StartupProvider(Clock clock) : IMonitoringService
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Complete = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;
        public async Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Assert.Equal(MonitoringDuration.Minutes5, duration);
            if (Interlocked.Increment(ref Calls) == 1)
            {
                Started.TrySetResult();
                await Complete.Task.WaitAsync(cancellationToken);
                return await Run(clock, "separated", token: cancellationToken);
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The next uncompleted window must not return.");
        }
    }

    [Fact]
    public async Task ActualHomeHistoryActionShowsQualifiedRepeatedReadCueWithoutRestartingProviderOrAnalyzing()
    {
        string dir = Directory.CreateTempSubdirectory("opti-interrupt-history-").FullName;
        var clock = new Clock();
        var provider = new StartupProvider(clock);
        var host = new ViewModelTests.FakeServices(dir, "desktop-rtx", _ => throw new InvalidOperationException("No benchmark"))
        { SystemMonitoring = provider, MonitoringClock = clock, Confirm = (_, _) => throw new InvalidOperationException("No consent") };
        host.Settings.StartupPassiveObservation = true;
        host.Settings.ExcludedFixIds = host.Workflow.Catalog.Select(f => f.Id).ToList();
        var main = new MainViewModel(host);
        var quick = main.QuickMonitor;
        try
        {
            quick.StartStartupObservation();
            await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            provider.Complete.TrySetResult();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            while (main.Home.NextAction?.Title != "Посмотреть наблюдения") await Task.Delay(10, timeout.Token);
            var card = Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.NextAction);
            await main.Home.ExecuteNextCommand.ExecuteAsync(card);
            Assert.Contains("Повторная нагрузка DPC (история всего ПК", quick.FlightRecorderSummaryText);
            Assert.Contains("3/60", quick.FlightRecorderSummaryText);
            Assert.Contains("не длительность прерывания или виновный драйвер", quick.FlightRecorderSummaryText);
            Assert.Equal(1, provider.Calls);
            Assert.Equal(0, host.MonitoringAnalyses);
            Assert.Null(main.Session);
            Assert.False(quick.HasReviewPlan);
            Assert.Empty(host.Opened);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
        }
        finally { quick.Shutdown(); Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task FlightRecorderKeepsOnlyBoundedHistoricalCueWhenLaterWindowIsCalmAndAfterPause()
    {
        var clock = new Clock();
        var recorder = new PassiveFlightRecorder(clock);
        var owner = new object();
        Assert.True(recorder.Start(owner));
        var firstTicket = recorder.BeginWindow(owner)!;
        var first = await Run(clock, "separated");
        Assert.True(recorder.AcceptWindow(owner, firstTicket, first));
        var firstSummary = recorder.Snapshot(owner)!.Windows[0];
        Assert.Equal(2, firstSummary.InterruptTimeSignals.Count);
        Assert.False(firstSummary.HasTargetFrameEvidence);
        Assert.False(firstSummary.CanAuthorizeAction);
        var secondTicket = recorder.BeginWindow(owner)!;
        var calm = await Run(clock, "single");
        Assert.True(recorder.AcceptWindow(owner, secondTicket, calm));
        var history = recorder.Snapshot(owner)!;
        Assert.Empty(history.Windows[^1].InterruptTimeSignals);
        var text = FlightRecorderSummaryPresentation.Format(history, clock.GetUtcNow(), recorder.LatestForBrain(owner));
        Assert.Contains("Повторная нагрузка DPC (история всего ПК", text);
        Assert.Contains("3/60", text);
        Assert.Contains("это не длительность прерывания или виновный драйвер", text);
        Assert.True(recorder.Pause(owner));
        Assert.Null(recorder.LatestForBrain(owner));
        Assert.Contains("история всего ПК", FlightRecorderSummaryPresentation.Format(recorder.Snapshot(owner)!, clock.GetUtcNow(), null));
        Assert.Null(recorder.Snapshot(new object()));
    }
}
