using System.Text.Json;
using Opti.Workflow.Dev;
using Opti.Workflow.Reports;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Native;
using Opti.Core.Fixes;
using Opti.ViewModels;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class BrainObservationTests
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

    private static MonitoringSample Sample(double ram, double commit = 55, double cpu = 45,
        double pages = 0, double reads = 0, double latency = 0)
    {
        var s = MonitoringSample.Unknown();
        s[MonitoringMetric.CpuPercent] = MetricReading.Valid(cpu);
        s[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(ram);
        s[MonitoringMetric.CommitUsedPercent] = MetricReading.Valid(commit);
        s[MonitoringMetric.MemoryPagesInputPerSecond] = MetricReading.Valid(pages);
        s[MonitoringMetric.DiskReadOperationsPerSecond] = MetricReading.Valid(reads);
        if (reads > 0) s[MonitoringMetric.DiskAverageReadLatencyMilliseconds] = MetricReading.Valid(latency);
        return s;
    }

    private static MonitoringSample Rising(int slot) => Sample(new[] { 57d, 62, 69, 75, 79 }[slot / 12]);
    private static MonitoringSample Falling(int slot) => Sample(new[] { 79d, 75, 69, 62, 57 }[slot / 12]);

    private static async Task<MonitoringResult> Window(Clock clock, Func<int, MonitoringSample> sample,
        IProgress<MonitoringProgress>? progress = null, CancellationToken token = default)
    {
        int i = 0;
        return await new MonitoringRunner(clock, clock.Delay).RunAsync(MonitoringDuration.Minutes5,
            () => Task.FromResult(sample(i++)), progress, token);
    }

    [Fact]
    public async Task SameGlobalMeansProduceOppositeMinuteTrendsWithoutPredictingFreeze()
    {
        var clock = new Clock(new(2031, 5, 6, 9, 0, 0, TimeSpan.Zero));
        var rising = await Window(clock, Rising);
        var falling = await Window(clock, Falling);
        Assert.Equal(rising.Metrics.Single(m => m.Metric == MonitoringMetric.MemoryUsedPercent).Average!.Value,
            falling.Metrics.Single(m => m.Metric == MonitoringMetric.MemoryUsedPercent).Average!.Value, 10);
        var a = CongestionRadar.Evaluate(rising);
        var b = CongestionRadar.Evaluate(falling);
        Assert.Equal(CongestionCoverage.Covered, a.Coverage);
        Assert.Equal(60, a.JointCoveredSlots);
        Assert.Equal(5, a.Minutes!.Count);
        Assert.True(a.EmergingOnly);
        var signal = Assert.Single(a.Signals);
        Assert.Equal(CongestionSignalKind.RisingRam, signal.Kind);
        Assert.Equal(69d, signal.FirstAverage);
        Assert.Equal(79d, signal.LastAverage);
        Assert.Equal(2, signal.FirstMinuteIndex);
        Assert.Equal(4, signal.LastMinuteIndex);
        Assert.Empty(b.Signals);
        Assert.False(a.HasNativeTargetEvidence);
        Assert.False(a.HasThermalWindowEvidence);
        Assert.False(a.CanPredictFreeze);
        Assert.False(a.CanClaimCause);
        Assert.False(a.CanActAutomatically);
    }

    [Fact]
    public async Task HeavyJointCpuMemoryReadPressureGivesWorkloadPreservingChecksNotStarvation()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var observed = await Window(clock, i => i < 36 ? Sample(55) : Sample(94, 93, 89, 24, 21, 28));
        var radar = CongestionRadar.Evaluate(observed);
        Assert.Equal(CongestionCoverage.Covered, radar.Coverage);
        Assert.Contains(radar.Signals, s => s.Kind == CongestionSignalKind.RepeatedCpuMemoryPressure && s.LastPatternSlots == 12);
        Assert.Contains(radar.Signals, s => s.Kind == CongestionSignalKind.RepeatedReadMemoryPressure && s.LastPatternSlots == 12);
        Assert.Contains(radar.Signals, s => s.Kind == CongestionSignalKind.RepeatedMemoryPressure);
        var text = string.Join("\n", CongestionRadar.DetailLines(radar));
        Assert.Contains("Сохраняйте активные рабочие приложения", text);
        Assert.Contains("неиспользуемых вкладок", text);
        Assert.Contains("аппаратный кодировщик", text);
        Assert.Contains("допустимым качеством", text);
        Assert.Contains("Не останавливайте активную запись, удалённое соединение или аудио", text);
        Assert.Contains("Температуры, VRAM", text);
        Assert.False(radar.CanActAutomatically);
    }

    [Fact]
    public async Task LastMinuteCoverageGapCannotBeCalledCurrentRisingTrend()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var r = await Window(clock, i =>
        {
            var s = Rising(i);
            if (i >= 48) s[MonitoringMetric.MemoryPagesInputPerSecond] = MetricReading.Unknown;
            return s;
        });
        var radar = CongestionRadar.Evaluate(r);
        Assert.Equal(48, radar.JointCoveredSlots);
        Assert.Equal(CongestionCoverage.Partial, radar.Coverage);
        Assert.Empty(radar.Signals);
    }

    [Theory]
    [InlineData("duplicate-minute")]
    [InlineData("too-many-slots")]
    [InlineData("false-mean")]
    [InlineData("false-joint")]
    [InlineData("missing-memory-read")]
    public async Task InconsistentRadarReceiptsFailClosed(string issue)
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var r = await Window(clock, _ => Sample(41));
        var minutes = r.CongestionRadar!.Minutes;
        var bad = minutes.Select((m, i) => i != 4 ? m : issue switch
        {
            "duplicate-minute" => m with { MinuteIndex = 3 },
            "too-many-slots" => m with { AttemptedSlots = 13 },
            "false-mean" => m with { RamAverage = 96 },
            "false-joint" => m with { PressureAndPageInputSlots = 9, MemoryPressureSlots = 9, PageInputSlots = 9 },
            _ => m,
        }).ToArray();
        r = r with { CongestionRadar = new(bad), MemoryReadSlots = issue == "missing-memory-read" ? null : r.MemoryReadSlots };
        var radar = CongestionRadar.Evaluate(r);
        Assert.Equal(CongestionCoverage.Invalid, radar.Coverage);
        Assert.Empty(radar.Signals);
        Assert.Null(radar.Minutes);
    }

    private static async Task<BrainObservationResult> Brain(Clock clock, BrainObservationBudget budget,
        Func<int, int, MonitoringSample> sample, CancellationToken token = default)
    {
        int window = 0;
        return await new BrainObservationRunner(clock).RunAsync(budget, (p, ct) =>
        {
            int number = window++;
            return Window(clock, i => sample(number, i), p, ct);
        }, null, token);
    }

    [Fact]
    public async Task QuietCoveredSystemStopsAfterOneWindowBecauseTargetFramesCannotBeCreatedByWaiting()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var result = await Brain(clock, new(true), (_, _) => Sample(53));
        Assert.Equal(BrainObservationReason.NeedSelectedTarget, result.Reason);
        Assert.Equal(1, result.CompletedWindows);
        Assert.Equal(TimeSpan.FromMinutes(5), result.Elapsed);
        Assert.Empty(result.PriorWindows);
        Assert.False(result.CanApplyAutomatically);
        Assert.False(result.CanClaimNativeTargetFrames);
    }

    [Theory]
    [InlineData(true, BrainObservationReason.RepeatedTrendObserved)]
    [InlineData(false, BrainObservationReason.TrendNotRepeated)]
    public async Task EmergingTrendRequestsOneMoreWindowThenStopsWhenRepeatedOrResolved(bool repeats, BrainObservationReason expected)
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var result = await Brain(clock, new(true), (w, i) => w == 0 || repeats ? Rising(i) : Sample(62));
        Assert.Equal(expected, result.Reason);
        Assert.Equal(2, result.CompletedWindows);
        Assert.Equal(TimeSpan.FromMinutes(10), result.Elapsed);
        var first = Assert.Single(result.PriorWindows);
        Assert.True(first.EndedUtc <= result.LastWindow!.StartedUtc);
        Assert.Equal(first.StartedUtc, result.OverallStartedUtc);
        Assert.Equal(result.LastWindow.EndedUtc, result.OverallEndedUtc);
        Assert.False(result.CanClaimNativeTargetFrames);
    }

    [Fact]
    public async Task ExtensionNeedsExplicitBudgetApproval()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var result = await Brain(clock, new(false), (_, i) => Rising(i));
        Assert.Equal(BrainObservationReason.ExtensionNotApproved, result.Reason);
        Assert.Equal(1, result.CompletedWindows);
        Assert.False(result.ExtensionApproved);
        Assert.False(result.AllowsCurrentConfigurationReview);
    }

    [Theory]
    [InlineData(true, BrainObservationReason.NeedSelectedTarget)]
    [InlineData(false, BrainObservationReason.CoverageUnavailable)]
    public async Task RecoverableGapHasOneFollowupWithoutAnIndefiniteRetry(bool recovers, BrainObservationReason reason)
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var result = await Brain(clock, new(true), (w, i) =>
        {
            var s = Sample(53);
            if ((w == 0 || !recovers) && i >= 44)
                s[MonitoringMetric.MemoryPagesInputPerSecond] = MetricReading.Unknown;
            return s;
        });
        Assert.Equal(reason, result.Reason);
        Assert.Equal(2, result.CompletedWindows);
    }

    [Fact]
    public async Task UnsupportedCoreCounterDoesNotTriggerBlindRepeats()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var result = await Brain(clock, new(true), (_, _) =>
        {
            var s = Sample(53);
            s[MonitoringMetric.CpuPercent] = MetricReading.Unavailable;
            return s;
        });
        Assert.Equal(BrainObservationReason.CoverageUnavailable, result.Reason);
        Assert.Equal(1, result.CompletedWindows);
        Assert.False(result.AllowsCurrentConfigurationReview);
    }

    [Fact]
    public async Task RealRequestTimeCannotBeSubstitutedByPreviouslyCompletedWindow()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var old = await Window(clock, Rising);
        var result = await new BrainObservationRunner(clock).RunAsync(new(true), (_, _) => Task.FromResult(old), null, default);
        Assert.Equal(BrainObservationReason.InvalidWindow, result.Reason);
        Assert.Equal(0, result.CompletedWindows);
        Assert.Null(result.LastWindow);
    }

    [Fact]
    public async Task MonotonicBudgetStopsEvenIfAdditionalTrendWindowWouldBeUseful()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var first = await Window(clock, Rising);
        var plan = BrainObservationPlanner.Decide([first], new(true), first.EndedUtc, TimeSpan.FromMinutes(59));
        Assert.False(plan.ContinueObservation);
        Assert.Equal(BrainObservationReason.BudgetReached, plan.Reason);
        Assert.Equal(TimeSpan.FromMinutes(60), new BrainObservationBudget(true).MaximumDuration);
    }

    [Fact]
    public async Task CancelledExtensionCannotPromotePriorCompletedWindowAsFreshReview()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        using var cts = new CancellationTokenSource();
        var result = await Brain(clock, new(true), (w, i) =>
        {
            if (w == 1 && i == 7) cts.Cancel();
            return Rising(i);
        }, cts.Token);
        Assert.Equal(BrainObservationReason.Cancelled, result.Reason);
        Assert.Equal(1, result.CompletedWindows);
        Assert.False(result.AllowsCurrentConfigurationReview);
    }

    private sealed class BrainService(Clock clock, Func<int, MonitoringSample>? sample = null) : IBrainMonitoringService
    {
        public int BrainCalls, LegacyCalls, Windows;
        public BrainObservationBudget? Budget;
        public Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
            CancellationToken cancellationToken = default)
        { LegacyCalls++; throw new InvalidOperationException("Brain must use its single-lease route."); }
        public Task<BrainObservationResult> RunBrainAsync(BrainObservationBudget budget, IProgress<BrainObservationProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            BrainCalls++; Budget = budget;
            return new BrainObservationRunner(clock).RunAsync(budget, (p, ct) =>
            { Windows++; return Window(clock, sample ?? Rising, p, ct); }, progress, cancellationToken);
        }
    }

    private sealed class LegacyService(Clock clock, bool invalid = false, Func<int, MonitoringSample>? sample = null) : IMonitoringService
    {
        public int Calls;
        public async Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            Assert.Equal(MonitoringDuration.Minutes5, duration);
            var result = await Window(clock, sample ?? (_ => Sample(53)), progress, cancellationToken);
            // Old sources don't expose a minute receipt. Keep all independently measured
            // core counters; absence does not mean an invalid or invented minute ledger.
            return result with { CongestionRadar = invalid ? new CongestionRadarSummary([]) : null };
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualLegacyOnlyBrainRunsOnceAndReviewsOnlyValidCurrentConfiguration(bool invalid)
    {
        var dir = Directory.CreateTempSubdirectory("opti-brain-legacy-").FullName;
        try
        {
            var clock = new Clock(DateTimeOffset.UtcNow);
            var service = new LegacyService(clock, invalid);
            var host = new ViewModelTests.FakeServices(dir, "desktop-rtx", _ => 16)
            { SystemMonitoring = service, ReliabilityEvidence = new CompleteEvents(), MonitoringClock = clock };
            host.Profile.Os.Build = 22621;
            host.Profile.Os.PendingReboot = false;
            host.Profile.Thermals.ThrottleObserved = false;
            host.Profile.Device.IsLaptop = false;
            host.Profile.Device.FormFactorUnverified = false;
            host.Profile.Power.OnAcPower = true;
            host.Profile.Graphics.GameModeEnabled = false;
            host.Profile.Graphics.WindowedOptimizationsEnabled = false;
            host.Profile.Graphics.VrrOptimizationsEnabled = true;
            host.Profile.Displays = [new() { DeviceName = "fixture-display", Width = 1920, Height = 1080,
                CurrentHz = 60, MaxHzAtCurrentResolution = 120, VrrSupported = true }];
            TestProfiles.CaptureSyntheticCurrentDisplays(host.Profile);
            host.Profile.CollectorErrors.Clear();
            host.MonitoringAnalysisFixture = _ =>
            {
                host.Profile.CollectedAt = clock.GetUtcNow();
                var a = SystemAnalyzer.FromProfile(host.Profile);
                a.Timings.AddRange(new[] { "Windows", "Видеокарты и экраны", "Графические настройки Windows" }
                    .Select(n => new CollectorTiming(n, TimeSpan.FromMilliseconds(20), null)));
                return Task.FromResult<AnalysisResult?>(a);
            };
            int consent = 0;
            host.Confirm = (_, copy) =>
            {
                consent++;
                Assert.Contains("не поддерживает продление", copy);
                Assert.DoesNotContain("60 минут", copy);
                return Task.FromResult(true);
            };
            var main = new MainViewModel(host);
            await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
            Assert.Equal(1, consent);
            Assert.Equal(1, service.Calls);
            var observed = Assert.IsType<BrainObservationResult>(main.QuickMonitor.BrainObservation);
            Assert.Equal(1, observed.CompletedWindows);
            Assert.False(observed.ExtensionApproved);
            Assert.Empty(observed.PriorWindows);
            Assert.Equal(TimeSpan.FromMinutes(5), observed.Elapsed);
            Assert.Equal(invalid ? BrainObservationReason.InvalidWindow : BrainObservationReason.RadarUnavailable, observed.Reason);
            Assert.Equal(!invalid, observed.AllowsCurrentConfigurationReview);
            Assert.Equal(!invalid, main.QuickMonitor.HasReviewPlan);
            Assert.Equal(invalid ? 0 : 1, host.MonitoringAnalyses);
            if (invalid) Assert.Null(main.Session);
            else
            {
                Assert.True(Assert.IsType<TuneSession>(main.Session).MonitoringReviewOnly);
                Assert.DoesNotContain(FixIds.DisplayMaxHz, main.QuickMonitor.ReviewedDefaultFixIds!);
                Assert.Contains(FixIds.GameModeOn, main.QuickMonitor.ReviewedDefaultFixIds!);
                Assert.DoesNotContain(FixIds.WindowedOptimizations, main.QuickMonitor.ReviewedDefaultFixIds!);
                Assert.Contains("не предоставил сведения о тенденции", main.QuickMonitor.ResultText);
                Assert.Contains("время кадров игры не записано", main.QuickMonitor.ResultText);
            }
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
            main.QuickMonitor.Shutdown();
        }
        finally { Directory.Delete(dir, true); }
    }

    private sealed class CompleteEvents : IReliabilityEvidenceService
    {
        public Task<ReliabilityResult> ReadAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken = default)
            => Task.FromResult(new ReliabilityResult(end, start, end, Enum.GetValues<ReliabilitySource>()
                .Select(s => new ReliabilitySourceSummary(s, ReliabilityQueryState.CompleteRetained, [])).ToArray()));
    }

    private sealed class DnsMetadataEvents(int during) : IReliabilityEvidenceService
    {
        public int Calls;
        public Task<ReliabilityResult> ReadAsync(DateTimeOffset start,DateTimeOffset end,CancellationToken token=default)
        {
            Calls++;
            return Task.FromResult(new ReliabilityResult(end,start,end,Enum.GetValues<ReliabilitySource>().Select(s=>
                new ReliabilitySourceSummary(s,ReliabilityQueryState.CompleteRetained,
                    s==ReliabilitySource.DnsClient?[new(1014,Math.Max(1,during),Math.Max(1,during),during,during>0?end:start.AddMinutes(-1))]:[])).ToArray()));
        }
    }

    [Theory]
    [InlineData(0,false)]
    [InlineData(1,false)]
    [InlineData(2,true)]
    public async Task ActualConsentedBrainShowsRepeatedDnsMetadataWithoutNetworkOrSettingsMutation(int during,bool expected)
    {
        var folder=Directory.CreateTempSubdirectory("opti-dns-metadata-fixture-").FullName;
        var clock=new Clock(DateTimeOffset.UtcNow);
        var monitor=new LegacyService(clock);
        var source=new DnsMetadataEvents(during);
        var host=WorkloadHost(folder,clock,monitor,null!);
        host.ReliabilityEvidence=source;
        int consent=0;host.Confirm=(_,_)=>{consent++;return Task.FromResult(true);};
        var main=new MainViewModel(host);
        try
        {
            await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(1,consent);Assert.Equal(1,source.Calls);Assert.Equal(1,monitor.Calls);
            Assert.Equal(expected,main.QuickMonitor.BrainResolutionCards.Any(c=>c.Title=="DNS: повторные записи Windows"));
            if(expected)Assert.Contains(main.QuickMonitor.HomeBriefCards,c=>c.Title=="DNS: повторные записи Windows");
            Assert.Contains("DNS Client",main.QuickMonitor.DetailText);
            Assert.Empty(host.Journal.GetAll());Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
        }
        finally {main.QuickMonitor.Shutdown();Directory.Delete(folder,true);}
    }

    private sealed class PairedEvents(ReliabilitySource source, bool invalid = false) : IBrainReliabilityEvidenceService
    {
        public int LastOnlyCalls, PairedCalls;
        public (DateTimeOffset First, DateTimeOffset Last, DateTimeOffset End)? Scopes;
        public Task<ReliabilityResult> ReadAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken token = default)
        { LastOnlyCalls++; throw new InvalidOperationException("The whole read must use the single paired query."); }
        public Task<BrainReliabilityResult> ReadBrainAsync(DateTimeOffset overallStart, DateTimeOffset lastStart, DateTimeOffset end,
            CancellationToken token = default)
        {
            PairedCalls++;
            Scopes = (overallStart, lastStart, end);
            int id = source == ReliabilitySource.Hardware ? 17 : 4101;
            var at = lastStart.AddMinutes(-1);
            ReliabilityResult Scope(DateTimeOffset start, int during, DateTimeOffset latest) =>
                new(end, start, end, Enum.GetValues<ReliabilitySource>().Select(s => new ReliabilitySourceSummary(s,
                    ReliabilityQueryState.CompleteRetained, s == source ? [new(id, 1, 1, during, latest)] : [])).ToArray());
            return Task.FromResult(new BrainReliabilityResult(Scope(lastStart, 0, at),
                Scope(overallStart, 1, invalid ? at.AddSeconds(-1) : at)));
        }
    }

    [Theory]
    [InlineData("hardware")]
    [InlineData("display")]
    [InlineData("invalid")]
    public async Task ExtendedBrainReadsBothScopesOnceAndNeverAttributesEarlierRecordsToFinalWindow(string scenario)
    {
        var dir = Directory.CreateTempSubdirectory("opti-brain-whole-log-").FullName;
        try
        {
            var clock = new Clock(DateTimeOffset.UtcNow);
            var service = new BrainService(clock);
            var evidence = new PairedEvents(scenario == "hardware" ? ReliabilitySource.Hardware : ReliabilitySource.Display,
                scenario == "invalid");
            var host = new ViewModelTests.FakeServices(dir, "desktop-rtx", _ => 16)
            { SystemMonitoring = service, ReliabilityEvidence = evidence, MonitoringClock = clock };
            host.Profile.Os.Build = 22621;
            host.Profile.Os.PendingReboot = false;
            host.Profile.Thermals.ThrottleObserved = false;
            host.Profile.Device.IsLaptop = false;
            host.Profile.Device.FormFactorUnverified = false;
            host.Profile.Power.OnAcPower = true;
            host.Profile.Graphics.GameModeEnabled = false;
            host.Profile.Graphics.WindowedOptimizationsEnabled = true;
            host.Profile.Graphics.VrrOptimizationsEnabled = true;
            host.Profile.Displays = [new() { DeviceName = "fixture-display", Width = 1920, Height = 1080,
                CurrentHz = 60, MaxHzAtCurrentResolution = 120, VrrSupported = true }];
            TestProfiles.CaptureSyntheticCurrentDisplays(host.Profile);
            host.Profile.CollectorErrors.Clear();
            if (scenario == "display")
            {
                host.Profile.Device.Manufacturer = "Synthetic desktop";
                host.Profile.Device.IsVirtualMachine = false;
                const string hardware = @"PCI\VEN_10DE&DEV_2206&SUBSYS_123410DE&REV_A1";
                host.Profile.Gpus = [new() { Name = "NVIDIA synthetic", Vendor = Opti.Core.Profile.GpuVendor.Nvidia,
                    Luid = "0000000000000001", DriverVersion = "31.0.15.1234", PnpDeviceId = hardware + @"\PRIVATE-INSTANCE" }];
                host.Profile.Drivers = [new() { DeviceName = "NVIDIA synthetic", Manufacturer = "NVIDIA",
                    Category = Opti.Core.Profile.DriverCategory.Display, HardwareId = hardware, Version = "31.0.15.1234", Provider = "NVIDIA" }];
            }
            host.MonitoringAnalysisFixture = _ =>
            {
                host.Profile.CollectedAt = clock.GetUtcNow();
                var a = SystemAnalyzer.FromProfile(host.Profile);
                a.Timings.AddRange(new[] { "Windows", "Видеокарты и экраны", "Графические настройки Windows", "Драйверы и реестр", "Устройство" }
                    .Select(n => new CollectorTiming(n, TimeSpan.FromMilliseconds(20), null)));
                return Task.FromResult<AnalysisResult?>(a);
            };
            var main = new MainViewModel(host);
            await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
            var brain = Assert.IsType<BrainObservationResult>(main.QuickMonitor.BrainObservation);
            Assert.Equal(2, brain.CompletedWindows);
            Assert.Equal(1, evidence.PairedCalls);
            Assert.Equal(0, evidence.LastOnlyCalls);
            Assert.Equal(brain.OverallStartedUtc, evidence.Scopes!.Value.First);
            Assert.Equal(brain.LastWindow!.StartedUtc, evidence.Scopes.Value.Last);
            Assert.Equal(brain.LastWindow.EndedUtc, evidence.Scopes.Value.End);
            var whole = Assert.IsType<BrainReliabilitySummary>(main.QuickMonitor.BrainOverallReliability);
            Assert.False(main.QuickMonitor.LastBrainDecision!.StabilityStop); // no critical event IN last window
            Assert.DoesNotContain(main.QuickMonitor.LastBrainDecision.NextSteps.SelectMany(s => s.Evidence),
                e => e.Reason is DiagnosticDecisionReason.ContemporaneousStabilityEvent or DiagnosticDecisionReason.DisplayResetClue);
            Assert.Equal(scenario == "display", main.QuickMonitor.HasReviewPlan);
            Assert.Equal(scenario == "display" ? 1 : 0, host.MonitoringAnalyses);
            if (scenario == "invalid")
            {
                Assert.Equal(BrainReliabilityCoverage.Invalid, whole.Coverage);
                Assert.Null(whole.Earlier);
                Assert.Contains("не подтверждена", main.QuickMonitor.DetailText);
            }
            else
            {
                Assert.Equal(BrainReliabilityCoverage.CompleteRetained, whole.Coverage);
                var e = Assert.Single(whole.Earlier!);
                Assert.Equal(1, e.EarlierRecords);
                Assert.Equal(0, e.FinalWindowRecords);
                Assert.Equal(1, e.OverallRecords);
                Assert.Contains("до последнего окна 1, в последнем 0", main.QuickMonitor.DetailText);
                Assert.Equal(scenario == "hardware", whole.HasEarlierStabilityCue);
                if (scenario == "hardware") Assert.Contains("Сначала проверьте стабильность", main.QuickMonitor.DetailText);
            }
            Assert.Equal(scenario == "display", main.QuickMonitor.HasBrainDriverSupport);
            Assert.Empty(host.Opened); // No automatic navigation; the exact paired read already ended.
            if (scenario == "display")
            {
                Assert.Contains("До последнего окна в общем интервале — 1", main.QuickMonitor.DetailText);
                Assert.Contains("в последнем окне — 0", main.QuickMonitor.DetailText);
                Assert.Contains("Проверить графический драйвер", main.QuickMonitor.BrainResolutionCards.Select(c => c.Title));
            }
            else main.QuickMonitor.OpenBrainDriverSupportCommand.Execute(null); // blocked non-display or invalid pair
            Assert.Empty(host.Opened);
            Assert.Empty(host.Journal.GetAll());
            await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
            var reportPath = Assert.Single(host.Opened);
            var html = File.ReadAllText(reportPath);
            Assert.Contains("Opti Brain: весь сеанс наблюдения", html);
            Assert.Contains("00:10:00", html);
            Assert.Contains("Завершено пятиминутных окон", html);
            Assert.Contains("не всей проверки Opti Brain", html);
            if (scenario == "invalid")
            {
                Assert.Contains("Раздельная сводка всего интервала и последнего окна не подтверждена.", html);
                Assert.DoesNotContain("до последнего окна 1, в последнем 0", html);
            }
            else
            {
                Assert.Contains("до последнего окна 1, в последнем 0, во всём интервале 1", html);
                Assert.Contains("не отдельные сбои и не доказательство причины", html);
            }
            if (scenario == "display")
            {
                Assert.True(main.QuickMonitor.OpenBrainDriverSupportCommand.CanExecute(null));
                main.QuickMonitor.OpenBrainDriverSupportCommand.Execute(null);
                Assert.Equal(Opti.Core.Findings.Sources.NvidiaDrivers, host.Opened.Last());
                Assert.Equal(1, evidence.PairedCalls); // no extra reliability query from the click
                Assert.Equal(1, host.MonitoringAnalyses);
                Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
                clock.Advance(TimeSpan.FromMinutes(3));
                Assert.False(main.QuickMonitor.HasBrainDriverSupport);
                main.QuickMonitor.OpenBrainDriverSupportCommand.Execute(null);
                Assert.Equal(2, host.Opened.Count); // expired advice cannot open again
            }
            // No old Brain receipt can attach to the next ordinary monitoring run.
            host.ReliabilityEvidence = new CompleteEvents();
            host.SystemMonitoring = new LegacyService(clock);
            await main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
            await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
            Assert.Equal(scenario == "display" ? 3 : 2, host.Opened.Count);
            Assert.False(main.QuickMonitor.HasBrainDriverSupport);
            var next = File.ReadAllText(host.Opened.Last());
            Assert.DoesNotContain("Opti Brain: весь сеанс наблюдения", next);
            main.QuickMonitor.Shutdown();
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("partial")]
    [InlineData("legacy")]
    [InlineData("stale")]
    [InlineData("wrong-pair")]
    [InlineData("invalid-bounds")]
    public async Task ExactBrainReceiptExportsSeparateBoundedDurationAndRetainedCountsWithoutRawRows(string scenario)
    {
        var clock = new Clock(new(2030, 3, 5, 10, 0, 0, TimeSpan.Zero));
        var observation = await Brain(clock, new(true), (_, i) => Rising(i));
        var final = observation.LastWindow!;
        var paired = await new PairedEvents(ReliabilitySource.Hardware).ReadBrainAsync(
            observation.OverallStartedUtc!.Value, final.StartedUtc, final.EndedUtc);
        if (scenario == "partial")
        {
            ReliabilityResult Partial(ReliabilityResult r) => r with
            { Sources = r.Sources.Select(src => src.Source == ReliabilitySource.Hardware ?
                src with { State = ReliabilityQueryState.PartialLimit } : src).ToArray() };
            paired = new(Partial(paired.LastWindow), Partial(paired.Overall!));
        }
        var whole = scenario == "legacy" ? null : BrainReliabilitySummary.Project(observation, paired, clock.GetUtcNow());
        // A separate otherwise identical object is not the receipt used for the paired read.
        var events = scenario == "wrong-pair" ? paired.LastWindow with { } : paired.LastWindow;
        if (scenario == "invalid-bounds")
            observation = new BrainObservationResult(observation.Reason, observation.CompletedWindows, TimeSpan.FromSeconds(1),
                final, observation.PriorWindows, true, observation.OverallStartedUtc, observation.OverallEndedUtc);
        var captureAt = clock.GetUtcNow() + (scenario == "stale" ? TimeSpan.FromMinutes(3) : TimeSpan.Zero);
        var receipt = Assert.IsType<BrainMonitoringReport>(BrainMonitoringReport.Capture(observation, whole, final, events, captureAt));

        DevShareReport Share(MonitoringResult input, DevShareSections sections = DevShareSections.All, BrainMonitoringReport? supplied = null,
            DevShareStage stage = DevShareStage.MonitoringCompleted) => DevShareReport.Build(null, DevShareBuildIdentity.Unknown,
                captureAt.AddSeconds(1), sections: sections, stage: stage, monitoring: input, reliability: events, brain: supplied);
        var report = Share(final, supplied: receipt);
        using var root = JsonDocument.Parse(report.ToJson());
        var brain = root.RootElement.GetProperty("brainObservation");
        Assert.Equal("lastReturnedWindow", brain.GetProperty("systemCounterScope").GetString());
        Assert.False(brain.GetProperty("continuousCoverageEstablished").GetBoolean());
        Assert.False(brain.GetProperty("targetFrameEvidence").GetBoolean());
        Assert.False(brain.GetProperty("causeEstablished").GetBoolean());
        Assert.Equal(300d, root.RootElement.GetProperty("monitoring").GetProperty("elapsedSeconds").GetDouble());
        var finalSources = root.RootElement.GetProperty("reliabilityEvidence").GetProperty("sources");
        var finalHardware = finalSources.EnumerateArray().Single(r => r.GetProperty("source").GetString() == "hardware");
        Assert.Equal(0, finalHardware.GetProperty("events")[0].GetProperty("countDuring").GetInt32());
        var html = MonitoringHtmlReport.Build(final, events, brain: receipt);
        Assert.Contains("Opti Brain: весь сеанс наблюдения", html);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        var overall = brain.GetProperty("wholeRetainedEventContext");
        if (scenario is "invalid-bounds" or "stale")
        {
            Assert.Equal("unconfirmed", brain.GetProperty("quality").GetString());
            Assert.Equal(JsonValueKind.Null, brain.GetProperty("completedWindows").ValueKind);
            Assert.Equal(JsonValueKind.Null, brain.GetProperty("elapsedSeconds").ValueKind);
            Assert.Equal(JsonValueKind.Null, overall.ValueKind);
            Assert.Contains("Длительность и границы завершённых окон не подтверждены", html);
        }
        else
        {
            Assert.Equal("completedWindowBounds", brain.GetProperty("quality").GetString());
            Assert.Equal(2, brain.GetProperty("completedWindows").GetInt32());
            Assert.Equal(600d, brain.GetProperty("elapsedSeconds").GetDouble());
            Assert.Equal(3600, brain.GetProperty("budgetSeconds").GetInt32());
            Assert.Equal(observation.OverallStartedUtc, brain.GetProperty("overallStartedUtc").GetDateTimeOffset());
            Assert.Equal(final.StartedUtc, brain.GetProperty("finalWindowStartedUtc").GetDateTimeOffset());
            Assert.Contains("00:10:00", html);
            Assert.Equal(scenario switch { "complete" => "completeRetained", "partial" => "partial", "legacy" => "notRecorded", _ => "invalid" },
                overall.GetProperty("coverage").GetString());
            if (scenario is "complete" or "partial")
            {
                var row = Assert.Single(overall.GetProperty("earlier").EnumerateArray());
                Assert.Equal(1, row.GetProperty("earlierRecords").GetInt32());
                Assert.Equal(0, row.GetProperty("finalWindowRecords").GetInt32());
                Assert.Equal(1, row.GetProperty("overallRecords").GetInt32());
                Assert.Equal(17, row.GetProperty("eventId").GetInt32());
                Assert.Equal(scenario == "complete" ? WindowsReliabilityEvidence.MaximumSourceRows : WindowsReliabilityEvidence.MaximumSourceRows - 1, overall.GetProperty("completeSources").GetInt32());
                Assert.Contains("до последнего окна 1, в последнем 0, во всём интервале 1", html);
                Assert.Contains("Сначала проверьте стабильность", html);
            }
            else
            {
                Assert.Equal(JsonValueKind.Null, overall.GetProperty("earlier").ValueKind);
                Assert.Equal(JsonValueKind.Null, overall.GetProperty("completeSources").ValueKind);
                Assert.DoesNotContain("до последнего окна 1", html);
            }
        }
        Assert.True(DevShareReportFile.Prepare(report).IsReady);
        using var monitoringOnly = JsonDocument.Parse(Share(final, DevShareSections.Monitoring, receipt).ToJson());
        Assert.Equal(JsonValueKind.Null, monitoringOnly.RootElement.GetProperty("brainObservation").GetProperty("wholeRetainedEventContext").ValueKind);
        Assert.False(monitoringOnly.RootElement.TryGetProperty("reliabilityEvidence", out _));
        foreach (var old in new[] { Share(final), Share(final with { }, supplied: receipt),
            Share(final, DevShareSections.ReliabilityEvidence, receipt), Share(final, supplied: receipt, stage: DevShareStage.ActionCompleted) })
        {
            using var json = JsonDocument.Parse(old.ToJson());
            Assert.False(json.RootElement.TryGetProperty("brainObservation", out _));
        }
        Assert.DoesNotContain("Opti Brain: весь сеанс наблюдения", MonitoringHtmlReport.Build(final with { }, events, brain: receipt));
    }

    private sealed class WorkloadFixture(Func<CancellationToken, Task<WorkloadResourceEvidence?>> callback) : IWorkloadResourceObservationService
    {
        public int Calls, Build, Revision;
        public CancellationToken LastToken;
        public Task<WorkloadResourceEvidence?> ReadAsync(int osBuild, int osRevision, CancellationToken token)
        {
            Calls++; Build = osBuild; Revision = osRevision; LastToken = token;
            return callback(token);
        }
    }

    private static WorkloadResourceEvidence WorkloadEvidence(Clock clock, string scenario = "measured")
    {
        var start = clock.GetUtcNow();
        clock.Advance(TimeSpan.FromSeconds(2));
        var end = clock.GetUtcNow();
        if (scenario == "overlap") start = start.AddSeconds(-3);
        var rows = Enum.GetValues<WorkloadResourceClass>().Select(kind =>
        {
            bool chrome = kind == WorkloadResourceClass.Chrome;
            var outcomes = Enum.GetValues<WorkloadPairOutcome>().Select(o =>
                new WorkloadResourcePairCount(o, chrome && (o == WorkloadPairOutcome.Paired || o == WorkloadPairOutcome.AccessDenied) ? 1 : 0)).ToArray();
            return new WorkloadResourceGroup(kind, chrome ? scenario == "malformed" ? 1 : 2 : 0, outcomes,
                chrome ? 2000 : null, chrome ? 2000 : null,
                chrome ? new(1, 25.25, false) : new(0, null, false),
                chrome ? new(1, 1024) : new(0, null), chrome ? new(1, 2048) : new(0, null),
                chrome ? new(1, 0) : new(0, null),
                chrome ? new(1, 512L * 1024 * 1024, 600L * 1024 * 1024) : new(0, null, null),
                chrome ? new(1, 1024L * 1024 * 1024, 2L * 1024 * 1024 * 1024) : new(0, null, null));
        }).ToArray();
        return new(WorkloadResourceState.Partial, start, end, 2000, true, false, 8, rows);
    }

    // Self-authored independent paired-cohort fixtures: no real app records/identity or system reads.
    private static WorkloadResourceEvidence PriorityEvidence(Clock clock, string scenario)
    {
        var start = clock.GetUtcNow(); clock.Advance(TimeSpan.FromMilliseconds(2200));
        return PriorityEvidence(start, clock.GetUtcNow(), scenario);
    }

    internal static WorkloadResourceEvidence PriorityEvidence(DateTimeOffset start, DateTimeOffset end, string scenario)
    {
        const long MiB = 1024L * 1024, GiB = 1024 * MiB;
        bool partial = scenario is "partial-pair" or "missing-resident" or "commit-without-resident" or "incomplete" or "limit" or "missing-io";
        var groups = Enum.GetValues<WorkloadResourceClass>().Select(kind =>
        {
            bool chrome = kind == WorkloadResourceClass.Chrome, obs = kind == WorkloadResourceClass.Obs,
                rust = kind == WorkloadResourceClass.RustDesk, steam = kind == WorkloadResourceClass.Steam, spotify = kind == WorkloadResourceClass.Spotify;
            bool present = scenario != "one-group" || chrome;
            int candidates = !present ? 0 : scenario == "partial-pair" && obs ? 2 : 1;
            int paired = present ? 1 : 0;
            var outcomes = Enum.GetValues<WorkloadPairOutcome>().Select(o => new WorkloadResourcePairCount(o,
                o == WorkloadPairOutcome.Paired ? paired : o == WorkloadPairOutcome.AccessDenied ? candidates - paired : 0)).ToArray();
            double cpu = scenario switch
            {
                "cpu-obs" => obs ? 44 : 2,
                "cpu-chrome" => chrome ? 48 : 1,
                "cpu-spotify" => spotify ? 31 : 2,
                "cpu-sum" => obs ? 62 : chrome ? 50 : 2,
                "cpu-skew" => obs ? 44 : 2,
                _ => 3,
            };
            long resident = scenario switch
            {
                "resident" or "partial-pair" or "incomplete" or "limit" => obs ? 7 * GiB : chrome ? 128 * MiB : GiB,
                "tie" => obs || chrome ? 6 * GiB : GiB,
                "tiny-difference" => obs ? 100 * MiB + 1 : 100 * MiB,
                "zero" => 0,
                _ => chrome ? 3 * GiB : GiB,
            };
            long commit = scenario is "commit" or "commit-without-resident" or "missing-resident" ? rust ? 8 * GiB : GiB : 2 * GiB;
            bool residentMissing = obs && scenario is ("missing-resident" or "commit-without-resident");
            long io = scenario is "io" or "missing-io" ? steam ? 32 * MiB : 4 * MiB : 1024;
            // Make the decisive Steam total come from Other I/O; no inference that this is disk/network.
            return new WorkloadResourceGroup(kind, candidates, outcomes, present ? scenario == "cpu-skew" && chrome ? 1600 : 2100 : null,
                present ? scenario == "cpu-skew" && chrome ? 1600 : 2100 : null,
                present ? new(1, cpu, false) : new(0, null, false),
                present ? new(1, 100) : new(0, null), present ? new(1, 200) : new(0, null),
                present && !(scenario == "missing-io" && chrome) ? new(1, io) : new(0, null),
                present && !residentMissing ? new(1, resident, resident) : new(0, null, null),
                present ? new(1, commit, commit) : new(0, null, null));
        }).ToArray();
        return new(partial ? WorkloadResourceState.Partial : WorkloadResourceState.CompleteInitialCohort,
            start, end, 2200, scenario != "incomplete", scenario == "limit", 8, groups);
    }

    private static MonitoringSample PriorityPoll(string scenario) => scenario switch
    {
        "commit" or "commit-without-resident" => Sample(60, 94),
        "cpu-obs" or "cpu-chrome" or "cpu-spotify" or "cpu-sum" or "cpu-skew" => Sample(60, 55, 96),
        "io" or "missing-io" => Sample(60, 55, 45, 0, 20, 32),
        _ => Sample(94, 55, 45),
    };

    [Theory]
    [InlineData("resident", "OBS", "частная резидентная RAM", "неиспользуемый источник")]
    [InlineData("commit", "RustDesk", "private commit (не физическая RAM)", "Не разрывайте удалённое соединение")]
    [InlineData("commit-without-resident", "RustDesk", "private commit (не физическая RAM)", "Не разрывайте удалённое соединение")]
    [InlineData("cpu-obs", "OBS", "приблизительная доля логического времени CPU", "аппаратный кодировщик")]
    [InlineData("cpu-chrome", "Chrome", "приблизительная доля логического времени CPU", "Shift+Esc")]
    [InlineData("cpu-spotify", "Spotify", "приблизительная доля логического времени CPU", "Оставьте музыку включённой")]
    [InlineData("io", "Steam", "суммарные переданные байты", "очередь загрузок Steam")]
    public async Task WorkloadChoiceRanksActualSameMetricCoverageInsteadOfPreferredName(string scenario, string leading, string metric, string instruction)
    {
        var clock = new Clock(new(2030, 4, 9, 10, 0, 0, TimeSpan.Zero));
        var final = await Window(clock, _ => PriorityPoll(scenario));
        var request = clock.GetUtcNow(); var evidence = PriorityEvidence(clock, scenario);
        var r = BrainWorkloadResourceReport.Capture(evidence, final, request, clock.GetUtcNow());
        var decision = DiagnosticDecisionEngine.Evaluate(new(final, null, null, clock.GetUtcNow(), DiagnosticDecisionScope.SystemMonitorAll));
        var card = Assert.IsType<PracticalResolutionCard>(r.CompactCard(decision));
        Assert.Contains("большее значение у " + leading + ":", card.Observed);
        Assert.Contains(metric, card.Observed);
        Assert.Contains(instruction, card.NextTest);
        Assert.Contains("ближайшая группа", card.Observed);
        Assert.Contains("не доказанная причина рывка", card.Tradeoff);
        Assert.Contains("Opti не закрывает приложения", card.Tradeoff);
        Assert.Null(r.CompactCard(decision with { StabilityStop = true }));
        if (scenario == "resident") Assert.DoesNotContain("большее значение у Chrome",card.Observed);
        if (scenario == "commit-without-resident") Assert.Equal(BrainWorkloadResourceReport.Quality.Partial,r.State);
        if (scenario == "io") Assert.Contains("не диск или сеть отдельно",card.Observed);
    }

    [Theory]
    [InlineData("partial-pair")][InlineData("missing-resident")][InlineData("incomplete")][InlineData("limit")]
    [InlineData("tie")][InlineData("tiny-difference")][InlineData("zero")][InlineData("one-group")]
    [InlineData("cpu-sum")][InlineData("cpu-skew")][InlineData("missing-io")]
    public async Task WorkloadChoiceDoesNotPromoteUnknownNonComparableOrTinyDifference(string scenario)
    {
        var clock = new Clock(new(2030, 4, 9, 10, 0, 0, TimeSpan.Zero));
        var final = await Window(clock, _ => PriorityPoll(scenario));
        var requested = clock.GetUtcNow(); var evidence = PriorityEvidence(clock, scenario);
        var report = BrainWorkloadResourceReport.Capture(evidence, final, requested, clock.GetUtcNow());
        var decision = DiagnosticDecisionEngine.Evaluate(new(final, null, null, clock.GetUtcNow(), DiagnosticDecisionScope.SystemMonitorAll));
        var card = Assert.IsType<PracticalResolutionCard>(report.CompactCard(decision));
        Assert.Contains("Нельзя выбрать приложение", card.Observed);
        Assert.DoesNotContain("большее значение у", card.Observed);
        Assert.DoesNotContain("Chrome", card.NextTest);
        Assert.Contains("Не меняйте приложения", card.NextTest);
        Assert.Contains("Opti не закрывает приложения", card.Tradeoff);
    }

    [Fact]
    public async Task ActualBrainWorkloadCardAndHtmlUseSameRankedMeasuredChoiceWithoutNominalDuplicates()
    {
        var dir = Directory.CreateTempSubdirectory("opti-workload-priority-").FullName;
        try
        {
            var clock = new Clock(new(2030, 4, 9, 10, 0, 0, TimeSpan.Zero));
            var probe = new WorkloadFixture(_ => Task.FromResult<WorkloadResourceEvidence?>(PriorityEvidence(clock, "resident")));
            var host = WorkloadHost(dir, clock, new BrainService(clock, _ => PriorityPoll("resident")), probe);
            host.Confirm = (_, _) => Task.FromResult(true);
            var main = new MainViewModel(host);
            await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
            Assert.Equal(1, probe.Calls);
            var cards = main.QuickMonitor.BrainResolutionCards;
            var card = Assert.Single(cards, c => c.Title == "Ресурсы приложений: отдельный замер");
            Assert.Contains("большее значение у OBS: 7 ГиБ", card.Observed);
            Assert.Contains(card.Observed, main.QuickMonitor.DetailText);
            Assert.Contains(card.NextTest, main.QuickMonitor.DetailText);
            Assert.DoesNotContain(cards, c => c.Title is "Память при работающем Chrome" or "Память при работающем браузере" or "Игра и запись OBS" or "Загрузки Steam");
            await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
            string html = System.Net.WebUtility.HtmlDecode(File.ReadAllText(Assert.Single(host.Opened)));
            Assert.Contains(card.Observed, html);
            Assert.Contains(card.NextTest, html);
            Assert.DoesNotContain("<h3>Память при работающем браузере</h3>", html);
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
            Assert.Empty(host.Journal.GetAll());
            main.QuickMonitor.Shutdown();
        }
        finally { Directory.Delete(dir,true); }
    }

    private static ViewModelTests.FakeServices WorkloadHost(string dir, Clock clock, IMonitoringService monitor,
        IWorkloadResourceObservationService workload, bool validAnalysis = true)
    {
        var host = new ViewModelTests.FakeServices(dir, "desktop-rtx", _ => 16)
        { SystemMonitoring = monitor, ReliabilityEvidence = new CompleteEvents(), MonitoringClock = clock, WorkloadResourceObservation = workload };
        host.Profile.Label = "PRIVATE_WORKLOAD_FIXTURE";
        host.Profile.Os.Build = 22621;
        host.Profile.Os.Ubr = 2361;
        host.Profile.Os.PendingReboot = false;
        host.Profile.Thermals.ThrottleObserved = false;
        host.Profile.Device.IsLaptop = false;
        host.Profile.Device.FormFactorUnverified = false;
        host.Profile.Power.OnAcPower = true;
        host.Profile.Graphics.GameModeEnabled = false;
        host.Profile.Graphics.WindowedOptimizationsEnabled = false;
        host.Profile.Graphics.VrrOptimizationsEnabled = true;
        host.Profile.Displays = [new() { DeviceName = "PRIVATE_DISPLAY_FIXTURE", Width = 1920, Height = 1080,
            CurrentHz = 60, MaxHzAtCurrentResolution = 120, VrrSupported = true }];
        TestProfiles.CaptureSyntheticCurrentDisplays(host.Profile);
        host.Profile.CollectorErrors.Clear();
        host.MonitoringAnalysisFixture = _ =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            host.Profile.CollectedAt = clock.GetUtcNow();
            var a = SystemAnalyzer.FromProfile(host.Profile);
            if (validAnalysis)
                a.Timings.AddRange(new[] { "Windows", "Видеокарты и экраны", "Графические настройки Windows" }
                    .Select(n => new CollectorTiming(n, TimeSpan.FromMilliseconds(20), null)));
            return Task.FromResult<AnalysisResult?>(a);
        };
        return host;
    }

    private static MonitoringSample Pressure(int _) => Sample(94, 92, 91, 24, 21, 28);

    [Theory]
    [InlineData("measured")]
    [InlineData("malformed")]
    [InlineData("overlap")]
    [InlineData("unavailable")]
    [InlineData("ordinary")]
    [InlineData("quiet")]
    [InlineData("invalid-analysis")]
    [InlineData("consent-denied")]
    public async Task ActualBrainRouteUsesOneOptionalPostWindowReadAndSafeSameSlotReport(string scenario)
    {
        var dir = Directory.CreateTempSubdirectory("opti-brain-workload-").FullName;
        try
        {
            var clock = new Clock(new(2030, 4, 9, 10, 0, 0, TimeSpan.Zero));
            var probe = new WorkloadFixture(_ => Task.FromResult<WorkloadResourceEvidence?>(
                scenario == "unavailable" ? null : WorkloadEvidence(clock, scenario)));
            IMonitoringService monitor = scenario == "ordinary" ? new LegacyService(clock, sample: Pressure) :
                new BrainService(clock, scenario == "quiet" ? _ => Sample(45) : Pressure);
            var host = WorkloadHost(dir, clock, monitor, probe, scenario != "invalid-analysis");
            int confirmations = 0;
            host.Confirm = (_, copy) =>
            {
                confirmations++;
                Assert.Contains("отдельно прочитаем счётчики известных групп процессов", copy);
                Assert.Contains("до девяти секунд", copy);
                return Task.FromResult(scenario != "consent-denied");
            };
            var main = new MainViewModel(host);
            if (scenario == "ordinary") await main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
            else await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
            bool attempted = scenario is "measured" or "malformed" or "overlap" or "unavailable";
            Assert.Equal(attempted ? 1 : 0, probe.Calls);
            Assert.Equal(scenario == "ordinary" ? 0 : 1, confirmations);
            if (attempted) { Assert.Equal(22621, probe.Build); Assert.Equal(2361, probe.Revision); }
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
            if (scenario == "consent-denied")
            {
                Assert.False(main.QuickMonitor.HasResult);
#if DEV
                Assert.Empty(host.DevMonitoringReceipts);
#endif
                main.QuickMonitor.Shutdown(); return;
            }
            Assert.True(main.QuickMonitor.HasResult);
            bool measured = scenario == "measured";
            Assert.Equal(measured, main.QuickMonitor.BrainResolutionCards.Any(c => c.Title == "Ресурсы приложений: отдельный замер"));
            if (measured)
            {
                Assert.Contains("Отдельный замер после системного окна", main.QuickMonitor.DetailText);
                Assert.Contains("Chrome: первоначальных кандидатов 2, подтверждённых пар 1", main.QuickMonitor.DetailText);
                Assert.Contains("частная резидентная RAM: 512 МиБ → 600 МиБ (1 из 2)", main.QuickMonitor.DetailText);
                Assert.Contains("private commit: 1 ГиБ → 2 ГиБ (1 из 2)", main.QuickMonitor.DetailText);
                Assert.Contains("I/O чтение: 1 КиБ", main.QuickMonitor.DetailText);
                Assert.Contains("не доказанная активность приложения или причина рывка", main.QuickMonitor.DetailText);
            }
            await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
            var html = File.ReadAllText(Assert.Single(host.Opened));
            Assert.Equal(attempted, html.Contains("Отдельный замер ресурсов приложений", StringComparison.Ordinal));
            Assert.DoesNotContain("PRIVATE_WORKLOAD_FIXTURE", html);
            Assert.DoesNotContain("PRIVATE_DISPLAY_FIXTURE", html);
            if (measured)
            {
                Assert.Contains("Chrome: первоначальных кандидатов 2, подтверждённых пар 1", html);
                Assert.Contains("private commit: 1 ГиБ", html);
            }
            else
            {
                Assert.DoesNotContain("первоначальных кандидатов 2", html);
                if (scenario is "malformed" or "overlap") Assert.Contains("Полученная сводка ресурсов приложений не подтверждена", html);
            }
#if DEV
            var dev = Assert.Single(host.DevMonitoringReceipts);
            Assert.Equal(0, host.DevStandaloneAnalyses);
            var built = DevShareReport.Build(dev.Analysis, DevShareBuildIdentity.Unknown, clock.GetUtcNow(), dev.Analysis?.Profile.CollectedAt,
                stage: DevShareStage.MonitoringCompleted, monitoring: dev.Result, reliability: dev.Reliability, brain: dev.Brain);
            using var json = JsonDocument.Parse(built.ToJson());
            Assert.DoesNotContain("PRIVATE_WORKLOAD_FIXTURE", built.ToJson());
            Assert.DoesNotContain("PRIVATE_DISPLAY_FIXTURE", built.ToJson());
            Assert.DoesNotContain("ProcessId", built.ToJson(), StringComparison.OrdinalIgnoreCase);
            bool has = json.RootElement.TryGetProperty("brainObservation", out var brain) && brain.TryGetProperty("workloadResources", out _);
            Assert.Equal(attempted, has);
            if (attempted)
            {
                var saved = brain.GetProperty("workloadResources");
                Assert.True(saved.GetProperty("separateFromMonitoringWindow").GetBoolean());
                Assert.False(saved.GetProperty("causeEstablished").GetBoolean());
                Assert.False(saved.GetProperty("diskOrNetworkAttributionEstablished").GetBoolean());
                Assert.False(saved.GetProperty("appIdentityOrActivityEstablished").GetBoolean());
                Assert.Equal(scenario switch { "measured" => "partial", "unavailable" => "unavailable", _ => "rejected" }, saved.GetProperty("state").GetString());
                if (measured)
                {
                    Assert.True(saved.GetProperty("startedUtc").GetDateTimeOffset() > dev.Result.EndedUtc);
                    Assert.Equal(2000d, saved.GetProperty("elapsedMilliseconds").GetDouble());
                    var row = saved.GetProperty("groups").EnumerateArray().Single(r => r.GetProperty("class").GetString() == "chrome");
                    Assert.Equal(2, row.GetProperty("initialCandidates").GetInt32());
                    Assert.Equal(1, row.GetProperty("pairedProcesses").GetInt32());
                    Assert.Equal(25.25, row.GetProperty("cpu").GetProperty("capacityPercent").GetDouble());
                    Assert.Equal(2L * 1024 * 1024 * 1024, row.GetProperty("privateCommit").GetProperty("lastBytes").GetInt64());
                }
                else Assert.Equal(JsonValueKind.Null, saved.GetProperty("groups").ValueKind);
            }
            var exclude = DevShareReport.Build(dev.Analysis, DevShareBuildIdentity.Unknown, clock.GetUtcNow(),
                sections: DevShareSections.All & ~DevShareSections.WorkloadResources, stage: DevShareStage.MonitoringCompleted,
                monitoring: dev.Result, reliability: dev.Reliability, brain: dev.Brain);
            using var excluded = JsonDocument.Parse(exclude.ToJson());
            if (excluded.RootElement.TryGetProperty("brainObservation", out var excludedBrain))
                Assert.False(excludedBrain.TryGetProperty("workloadResources", out _));
            Assert.True(DevShareReportFile.Prepare(built).IsReady);
#endif
            if (measured)
            {
                // Starting an ordinary run clears the old Brain report, even though its historical file remains.
                host.SystemMonitoring = new LegacyService(clock, sample: Pressure);
                await main.QuickMonitor.StartQuickCommand.ExecuteAsync(null);
                await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
                Assert.Equal(1, probe.Calls);
                Assert.DoesNotContain("Отдельный замер ресурсов приложений", File.ReadAllText(host.Opened.Last()));
            }
            main.QuickMonitor.Shutdown();
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("owner-change")]
    [InlineData("profile-change")]
    [InlineData("cancel")]
    [InlineData("source-change")]
    public async Task FollowupCannotPublishAfterOwnerProfileCancellationOrCapabilityChanges(string scenario)
    {
        var dir = Directory.CreateTempSubdirectory("opti-brain-workload-owner-").FullName;
        try
        {
            var clock = new Clock(new(2030, 4, 9, 10, 0, 0, TimeSpan.Zero));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var late = new TaskCompletionSource<WorkloadResourceEvidence?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var probe = new WorkloadFixture(_ => { entered.TrySetResult(); return late.Task; });
            var host = WorkloadHost(dir, clock, new BrainService(clock, Pressure), probe);
            var main = new MainViewModel(host);
            var run = main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(main.QuickMonitor.IsRunning);
            Assert.Equal(1, probe.Calls);
            switch (scenario)
            {
                case "owner-change": main.Session = null; break;
                case "profile-change": host.Profile.Os.Ubr++; break;
                case "cancel": main.QuickMonitor.StopCommand.Execute(null); break;
                case "source-change": host.WorkloadResourceObservation = null; break;
            }
            bool cancelled = scenario is "owner-change" or "cancel";
            if (cancelled)
            {
                await run.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(probe.LastToken.IsCancellationRequested);
            }
            late.TrySetResult(WorkloadEvidence(clock)); // deliberately late/uncooperative read
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(main.QuickMonitor.IsRunning);
            Assert.True(main.QuickMonitor.HasResult); // independent monitoring remains
            Assert.False(main.QuickMonitor.HasReviewPlan);
            Assert.DoesNotContain(main.QuickMonitor.BrainResolutionCards, c => c.Title == "Ресурсы приложений: отдельный замер");
            Assert.DoesNotContain("первоначальных кандидатов 2", main.QuickMonitor.DetailText);
            await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
            var html = File.ReadAllText(Assert.Single(host.Opened));
            Assert.DoesNotContain("Отдельный замер ресурсов приложений", html);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
#if DEV
            var receipt = Assert.Single(host.DevMonitoringReceipts);
            Assert.Equal(0, host.DevStandaloneAnalyses);
            Assert.Null(receipt.Analysis);
            Assert.Null(receipt.Brain?.WorkloadResources);
#endif
            main.QuickMonitor.Shutdown();
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ActualOneBrainCommandRequiresConsentUsesAdaptiveWindowsAndNarrowRealCandidatePolicy(bool agrees)
    {
        var dir = Directory.CreateTempSubdirectory("opti-brain-route-").FullName;
        try
        {
            var clock = new Clock(DateTimeOffset.UtcNow);
            var service = new BrainService(clock);
            var host = new ViewModelTests.FakeServices(dir, "desktop-rtx", _ => 16)
            { SystemMonitoring = service, ReliabilityEvidence = new CompleteEvents(), MonitoringClock = clock };
            host.Profile.Os.Build = 22621;
            host.Profile.Os.PendingReboot = false;
            host.Profile.Thermals.ThrottleObserved = false;
            host.Profile.Device.IsLaptop = false;
            host.Profile.Device.FormFactorUnverified = false;
            host.Profile.Power.OnAcPower = true;
            host.Profile.Graphics.GameModeEnabled = false;
            host.Profile.Graphics.WindowedOptimizationsEnabled = false;
            host.Profile.Graphics.VrrOptimizationsEnabled = true;
            host.Profile.Displays = [new() { DeviceName = "fixture-display", Width = 1920, Height = 1080,
                CurrentHz = 60, MaxHzAtCurrentResolution = 120, VrrSupported = true }];
            TestProfiles.CaptureSyntheticCurrentDisplays(host.Profile);
            host.Profile.CollectorErrors.Clear();
            host.MonitoringAnalysisFixture = _ =>
            {
                host.Profile.CollectedAt = clock.GetUtcNow();
                var a = SystemAnalyzer.FromProfile(host.Profile);
                a.Timings.AddRange(new[] { "Windows", "Видеокарты и экраны", "Графические настройки Windows" }
                    .Select(name => new CollectorTiming(name, TimeSpan.FromMilliseconds(20), null)));
                return Task.FromResult<AnalysisResult?>(a);
            };
            int consents = 0;
            host.Confirm = (_, copy) =>
            {
                consents++;
                Assert.Contains("пяти минут", copy);
                Assert.Contains("максимум до 60", copy);
                Assert.Contains("отдельного подтверждения", copy);
                Assert.Contains("Без записи кадров игры", copy);
                Assert.InRange(copy.Split('\n').Length, 4, 6);
                Assert.All(copy.Split('\n'), line => Assert.StartsWith("• ", line));
                Assert.Contains("удалённое соединение, звук и запись не будут приостановлены", copy);
                return Task.FromResult(agrees);
            };
            var main = new MainViewModel(host);
            await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
            Assert.Equal(1, consents);
            Assert.Equal(0, service.LegacyCalls);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
            if (!agrees)
            {
                Assert.Equal(0, service.BrainCalls);
                Assert.Null(main.Session);
                Assert.Null(main.QuickMonitor.BrainObservation);
                return;
            }
            Assert.Equal(1, service.BrainCalls);
            Assert.True(service.Budget!.ExtensionApproved);
            Assert.Equal(2, service.Windows);
            Assert.Equal(1, host.MonitoringAnalyses);
            var brain = Assert.IsType<BrainObservationResult>(main.QuickMonitor.BrainObservation);
            Assert.Equal(BrainObservationReason.RepeatedTrendObserved, brain.Reason);
            Assert.Equal(2, brain.CompletedWindows);
            Assert.Contains("Тенденция повторилась", main.QuickMonitor.ResultText);
            Assert.Contains("совместимость конкретной игры", main.QuickMonitor.DetailText);
            Assert.Contains("время кадров игры не записано", main.QuickMonitor.ResultText);
            Assert.InRange(main.QuickMonitor.BrainResolutionCards.Count, 0, 4);
            Assert.All(main.QuickMonitor.BrainResolutionCards, card => Assert.False(string.IsNullOrWhiteSpace(card.NextTest)));
            var s = Assert.IsType<TuneSession>(main.Session);
            Assert.True(s.MonitoringReviewOnly);
            Assert.False(s.AutoMode);
            Assert.True(s.BrainReviewOnly);
            // Ordinary DEC still offers separate display/windowed review. Brain must withhold
            // both until pre-write display topology/depth and game compatibility are established.
            Assert.Contains(host.Workflow.BuildPlan(s).Fixes, p => p.Fix.Id == FixIds.WindowedOptimizations);
            Assert.Contains(host.Workflow.BuildPlan(s).Fixes, p => p.Fix.Id == FixIds.DisplayMaxHz);
            var ids = main.QuickMonitor.ReviewedDefaultFixIds!;
            Assert.DoesNotContain(FixIds.DisplayMaxHz, ids);
            Assert.Contains(FixIds.GameModeOn, ids);
            Assert.DoesNotContain(FixIds.WindowedOptimizations, ids);
            Assert.True(main.QuickMonitor.HasReviewPlan);
            main.QuickMonitor.ReviewPlanCommand.Execute(null);
            Assert.True(ids.SetEquals(main.Strategy.SelectedFixes().Select(f => f.Id)));
            Assert.False(brain.CanApplyAutomatically);
            Assert.Empty(host.Journal.GetAll());
            main.QuickMonitor.Shutdown();
        }
        finally { Directory.Delete(dir, true); }
    }
    [Theory]
    [InlineData("expiry")]
    [InlineData("monitor-source")]
    [InlineData("reliability-source")]
    public async Task BrainPageFilePressureEnrichesExistingMemoryChoiceOnlyWhileOwnerFresh(string loss)
    {
        var dir = Directory.CreateTempSubdirectory("opti-brain-pagefile-context-").FullName;
        try
        {
            var clock = new Clock(DateTimeOffset.UtcNow);
            var service = new LegacyService(clock, sample: _ => Sample(93, 92, 40, 0));
            var host = new ViewModelTests.FakeServices(dir, "desktop-rtx", _ => 16)
            { SystemMonitoring = service, ReliabilityEvidence = new CompleteEvents(), MonitoringClock = clock };
            host.Profile.Os.Build = 22621; host.Profile.Os.PendingReboot = false;
            host.Profile.Device.IsLaptop = false; host.Profile.Device.FormFactorUnverified = false;
            host.Profile.Power.OnAcPower = true; host.Profile.Power.PowerModeOverlay = "Balanced";
            host.Profile.Power.ActiveSchemeGuid = Opti.Analysis.Detectors.PowerSchemes.Balanced;
            host.Profile.Power.AcMaxProcessorState = 100; // Isolate pagefile-only advice, not the desktop fixture CPU cap.
            host.Profile.Graphics.GameDvrEnabled = false;
            host.Profile.Gpus.Clear(); host.Profile.Hybrid = new();
            host.Profile.Thermals = new(); host.Profile.CollectorErrors.Clear();
            host.MonitoringAnalysisFixture = _ =>
            {
                var t = clock.GetUtcNow(); host.Profile.CollectedAt = t;
                host.Profile.Memory.Pressure = new(t, 16L<<30, 2L<<30, 30L<<30, 32L<<30);
                host.Profile.Memory.PageFile = new(t, t, false,
                    new Opti.Core.Profile.PageFileRuntimeSnapshot(1, 8192, 7000, 8000, 1),
                    new Opti.Core.Profile.PageFileSettingsSnapshot(1, 4096, 8192, 0));
                host.Profile.Background.ObservedWorkload = new(t, Opti.Core.Profile.WorkloadObservationCoverage.Complete,
                    Opti.Core.Profile.ObservedWorkloadClass.Chrome);
                var a = SystemAnalyzer.FromProfile(host.Profile);
                a.Timings.AddRange(new[] { "Windows", "Видеокарты и экраны", "Графические настройки Windows", "Питание", "Температуры", "Устройство", "Память", "Игры", "Драйверы и настройки ввода" }
                    .Select(name => new CollectorTiming(name, TimeSpan.FromMilliseconds(20), null)));
                return Task.FromResult<AnalysisResult?>(a);
            };
            var main = new MainViewModel(host);
            await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
            var cards = main.QuickMonitor.BrainResolutionCards;
            var card = Assert.Single(cards, c=>c.Observed.Contains("временном файле подкачки", StringComparison.Ordinal));
            Assert.Contains("Память", card.Title);
            Assert.Contains("Виртуальная память", card.NextTest);
            Assert.Contains("Сохраните намеренно заданные размеры", card.NextTest);
            Assert.InRange(cards.Count, 1, 4);
            Assert.DoesNotContain(cards, c=>c.Title.Contains("подкачк", StringComparison.OrdinalIgnoreCase));
            Assert.Empty(host.Opened);
            var titles = cards.Select(c=>c.Title).ToArray();
            Assert.False(main.QuickMonitor.HasBrainHardwareSettings || main.QuickMonitor.HasBrainDriverSupport || main.QuickMonitor.HasGameDvrSettings);
            // No direct re-read before notification: the existing advice timer must actually
            // refresh the bound WPF collections even when no hardware/driver/GameDVR link exists.
            var notification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var briefNotification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            main.QuickMonitor.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(main.QuickMonitor.BrainResolutionCards)) notification.TrySetResult();
                if (e.PropertyName == nameof(main.QuickMonitor.HomeBriefCards)) briefNotification.TrySetResult();
            };
            var originalReliability = host.ReliabilityEvidence;
            if (loss == "expiry") clock.Advance(TimeSpan.FromMinutes(3));
            else if (loss == "monitor-source") host.SystemMonitoring = new LegacyService(clock);
            else host.ReliabilityEvidence = new CompleteEvents();
            await Task.WhenAll(notification.Task, briefNotification.Task).WaitAsync(TimeSpan.FromSeconds(12));
            var expired = main.QuickMonitor.BrainResolutionCards;
            Assert.Equal(titles, expired.Select(c=>c.Title));
            Assert.DoesNotContain(expired, c=>c.Observed.Contains("временном файле подкачки", StringComparison.Ordinal));
            host.SystemMonitoring = service;
            host.ReliabilityEvidence = originalReliability;
            Assert.DoesNotContain(main.QuickMonitor.BrainResolutionCards, c=>c.Observed.Contains("временном файле подкачки", StringComparison.Ordinal));
            Assert.All(host.Map.Values, backend=>Assert.Empty(backend.Writes));
            Assert.Empty(host.Journal.GetAll());
            main.QuickMonitor.Shutdown();
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("unchanged")]
    [InlineData("plan-drift")]
    [InlineData("readback-unavailable")]
    [InlineData("expired")]
    [InlineData("source-drift")]
    [InlineData("page-roundtrip")]
    [InlineData("baseline-drift")]
    [InlineData("baseline-unavailable")]
    [InlineData("launch-failed")]
    [InlineData("reentrant-read")]
    public async Task BrainExistingPowerLinkReadsOneExplicitCurrentCapWithoutSettingsWrites(string scenario)
    {
        var dir = Directory.CreateTempSubdirectory("opti-brain-power-readback-").FullName;
        try
        {
            var clock = new Clock(DateTimeOffset.UtcNow);
            var service = new LegacyService(clock, sample: _ =>
            {
                var sample = Sample(88, 85, 93);
                sample.PowerSource = PowerSourceReading.Ac;
                return sample;
            });
            var host = new ViewModelTests.FakeServices(dir, "desktop-rtx", _ => 16)
            { SystemMonitoring = service, ReliabilityEvidence = new CompleteEvents(), MonitoringClock = clock };
            var scheme = Guid.Parse(Opti.Analysis.Detectors.PowerSchemes.Balanced);
            var other = Guid.Parse(Opti.Analysis.Detectors.PowerSchemes.PowerSaver);
            host.Profile.Os.Build = 22621;
            host.Profile.Os.PendingReboot = false;
            host.Profile.Device.IsLaptop = false;
            host.Profile.Device.FormFactorUnverified = false;
            host.Profile.Power.OnAcPower = true;
            host.Profile.Power.PowerModeOverlay = "Balanced";
            host.Profile.Power.ActiveSchemeGuid = scheme.ToString();
            host.Profile.Power.AcMaxProcessorState = 70;
            host.Profile.Graphics.GameModeEnabled = true;
            host.Profile.Graphics.GameDvrEnabled = false;
            host.Profile.Gpus.Clear(); host.Profile.Hybrid = new();
            host.Profile.Thermals = new();
            host.Profile.CollectorErrors.Clear();
            host.MonitoringAnalysisFixture = _ =>
            {
                host.Profile.CollectedAt = clock.GetUtcNow();
                var a = SystemAnalyzer.FromProfile(host.Profile);
                a.Timings.AddRange(new[] { "Windows", "Видеокарты и экраны", "Графические настройки Windows",
                    "Питание", "Температуры", "Устройство", "Память", "Игры" }
                    .Select(n => new CollectorTiming(n, TimeSpan.FromMilliseconds(20), null)));
                return Task.FromResult<AnalysisResult?>(a);
            };
            var main = new MainViewModel(host);
            host.AcProcessorMaximumReader = () =>
            {
                if (host.AcProcessorMaximumReads == 1)
                    return scenario == "baseline-unavailable" ? null :
                        new ActiveAcProcessorMaximum(scheme, scenario == "baseline-drift" ? 80 : 70);
                if (scenario == "reentrant-read")
                {
                    var current = main.CurrentPage;
                    main.Navigate(main.History); main.Navigate(current);
                }
                return scenario == "readback-unavailable" ? null :
                    new ActiveAcProcessorMaximum(scenario == "plan-drift" ? other : scheme,
                        scenario == "unchanged" ? 70 : 100);
            };
            if (scenario == "launch-failed") host.BrainSettingsOpenResult = LocalReportOpenResult.Failed;
            await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
            var monitor = main.QuickMonitor;
            Assert.True(monitor.HasBrainHardwareSettings);
            Assert.Equal("Открыть настройки Windows", monitor.BrainHardwareSettingsLinkText);
            Assert.Equal(0, host.AcProcessorMaximumReads);
            Assert.Empty(host.Opened);
            monitor.OpenBrainHardwareSettingsCommand.Execute(null);
            Assert.Equal(1, host.AcProcessorMaximumReads);
            if (scenario == "baseline-drift")
            {
                Assert.Empty(host.Opened);
                Assert.False(monitor.HasBrainHardwareSettings);
                Assert.Contains("уже изменились", main.Toast);
            }
            else if (scenario == "baseline-unavailable")
            {
                Assert.Equal(new[] { "ms-settings:powersleep" }, host.Opened);
                Assert.Equal("Открыть настройки Windows", monitor.BrainHardwareSettingsLinkText);
            }
            else if (scenario == "launch-failed")
            {
                Assert.Empty(host.Opened);
                Assert.False(monitor.HasBrainHardwareSettings);
                Assert.Contains("Не удалось открыть", main.Toast);
            }
            else
            {
                Assert.Equal(new[] { "ms-settings:powersleep" }, host.Opened);
                Assert.Equal("Проверить лимит CPU", monitor.BrainHardwareSettingsLinkText);
                Assert.True(monitor.HasBrainHardwareSettings);
                if (scenario == "expired") clock.Advance(TimeSpan.FromMinutes(3));
                else if (scenario == "source-drift")
                {
                    host.SystemMonitoring = new LegacyService(clock);
                    Assert.False(monitor.HasBrainHardwareSettings); // observe loss
                    host.SystemMonitoring = service;
                }
                else if (scenario == "page-roundtrip")
                {
                    var current = main.CurrentPage;
                    main.Navigate(main.History); main.Navigate(current);
                }
                if (scenario is "expired" or "source-drift" or "page-roundtrip")
                {
                    Assert.False(monitor.HasBrainHardwareSettings);
                    monitor.OpenBrainHardwareSettingsCommand.Execute(null);
                    Assert.Equal(1, host.AcProcessorMaximumReads);
                }
                else
                {
                    var beforeToast = main.Toast;
                    monitor.OpenBrainHardwareSettingsCommand.Execute(null);
                    Assert.Equal(2, host.AcProcessorMaximumReads);
                    Assert.False(monitor.HasBrainHardwareSettings);
                    if (scenario == "changed") Assert.Contains("70% → 100%", main.Toast);
                    else if (scenario == "unchanged") Assert.Contains("остался 70%", main.Toast);
                    else if (scenario == "reentrant-read") Assert.Equal(beforeToast, main.Toast);
                    else Assert.Contains("Не удалось подтвердить", main.Toast);
                    if (scenario == "changed") Assert.Contains("FPS не измерены", main.Toast);
                    monitor.OpenBrainHardwareSettingsCommand.Execute(null);
                    Assert.Equal(2, host.AcProcessorMaximumReads);
                }
                Assert.Single(host.Opened);
            }
            Assert.Equal(70, host.Profile.Power.AcMaxProcessorState);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
            monitor.Shutdown();
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task BrainActualRouteUsesLocalAppContextAndOnlyExplicitFreshHardwareNavigation()
    {
        var dir = Directory.CreateTempSubdirectory("opti-brain-actual-context-").FullName;
        try
        {
            var clock = new Clock(DateTimeOffset.UtcNow);
            var service = new LegacyService(clock, sample: _ => Sample(93, 92, 91, 24, 21, 28));
            var host = new ViewModelTests.FakeServices(dir, "desktop-rtx", _ => 16)
            { SystemMonitoring = service, ReliabilityEvidence = new CompleteEvents(), MonitoringClock = clock };
            host.Profile.Os.Build = 22621;
            host.Profile.Os.PendingReboot = false;
            host.Profile.Device.IsLaptop = false;
            host.Profile.Device.FormFactorUnverified = false;
            host.Profile.Power.OnAcPower = true;
            host.Profile.Power.PowerModeOverlay = "BetterBattery";
            host.Profile.Power.ActiveSchemeGuid = Opti.Analysis.Detectors.PowerSchemes.Balanced;
            host.Profile.Thermals = new();
            host.Profile.CollectorErrors.Clear();
            host.MonitoringAnalysisFixture = _ =>
            {
                host.Profile.CollectedAt = clock.GetUtcNow();
                host.Profile.Background.ObservedWorkload = new(host.Profile.CollectedAt,
                    Opti.Core.Profile.WorkloadObservationCoverage.Complete,
                    Opti.Core.Profile.ObservedWorkloadClass.Chrome | Opti.Core.Profile.ObservedWorkloadClass.Obs |
                    Opti.Core.Profile.ObservedWorkloadClass.RustDesk | Opti.Core.Profile.ObservedWorkloadClass.Steam |
                    Opti.Core.Profile.ObservedWorkloadClass.Spotify);
                var a = SystemAnalyzer.FromProfile(host.Profile);
                a.Timings.AddRange(new[] { "Windows", "Видеокарты и экраны", "Графические настройки Windows", "Питание", "Температуры", "Устройство", "Память", "Игры" }
                    .Select(name => new CollectorTiming(name, TimeSpan.FromMilliseconds(20), null)));
                return Task.FromResult<AnalysisResult?>(a);
            };
            var main = new MainViewModel(host);
            Assert.False(main.QuickMonitor.HasBrainHardwareSettings);
            await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
            Assert.Equal(1, host.MonitoringAnalyses);
            Assert.Contains("Chrome, RustDesk, OBS, Steam, Spotify", main.QuickMonitor.DetailText);
            Assert.Contains("совпадение имени", main.QuickMonitor.DetailText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(main.QuickMonitor.BrainResolutionCards, x => x.Title.Contains("Chrome") && x.NextTest.Contains("Memory Saver"));
            Assert.Contains(main.QuickMonitor.BrainResolutionCards, x => x.Title.Contains("режим питания"));
            Assert.Empty(host.Opened);
            Assert.True(main.QuickMonitor.HasBrainHardwareSettings);
            main.QuickMonitor.OpenBrainHardwareSettingsCommand.Execute(null);
            Assert.Equal(new[]{"ms-settings:powersleep"}, host.Opened);
            host.BrainSettingsOpenResult = LocalReportOpenResult.Failed;
            main.QuickMonitor.OpenBrainHardwareSettingsCommand.Execute(null);
            Assert.Contains("Не удалось открыть параметры Windows", main.Toast);
            Assert.Single(host.Opened);
            clock.Advance(TimeSpan.FromMinutes(3));
            Assert.False(main.QuickMonitor.OpenBrainHardwareSettingsCommand.CanExecute(null));
            main.QuickMonitor.OpenBrainHardwareSettingsCommand.Execute(null);
            Assert.Single(host.Opened);
            main.QuickMonitor.Shutdown();
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("decline")]
    [InlineData("stale")]
    [InlineData("owner-change")]
    [InlineData("navigation-roundtrip")]
    [InlineData("imported")]
    [InlineData("failure")]
    [InlineData("low-pressure")]
    [InlineData("write-pressure")]
    [InlineData("unknown-baseline")]
    [InlineData("changed-baseline")]
    [InlineData("unchanged")]
    [InlineData("broader-change")]
    [InlineData("unknown-readback")]
    [InlineData("readback-roundtrip")]
    [InlineData("preflight-roundtrip")]
    [InlineData("waiting-roundtrip")]
    public async Task GameDvrManualSettingsRequiresCurrentLocalOwnerAndExplicitClipChoice(string scenario)
    {
        var dir = Directory.CreateTempSubdirectory("opti-game-dvr-manual-").FullName;
        try
        {
            var clock = new Clock(DateTimeOffset.UtcNow);
            var service = new LegacyService(clock, sample: _ =>
            {
                var sample = Sample(93,92,scenario is "low-pressure" or "write-pressure" ? 45 : 91,24,21,28);
                if (scenario=="write-pressure")
                {
                    sample[MonitoringMetric.DiskWriteOperationsPerSecond]=MetricReading.Valid(50);
                    sample[MonitoringMetric.DiskAverageWriteLatencyMilliseconds]=MetricReading.Valid(28);
                }
                return sample;
            });
            var host = new ViewModelTests.FakeServices(dir,"desktop-rtx",_=>16)
            { SystemMonitoring=service, ReliabilityEvidence=new CompleteEvents(), MonitoringClock=clock };
            host.Profile.Os.Build=22621;
            host.Profile.Os.PendingReboot=false;
            host.Profile.Device.IsLaptop=false;
            host.Profile.Device.FormFactorUnverified=false;
            host.Profile.Power.OnAcPower=true;
            host.Profile.Power.PowerModeOverlay="BetterBattery";
            host.Profile.Power.ActiveSchemeGuid=Opti.Analysis.Detectors.PowerSchemes.Balanced;
            host.Profile.Thermals=new();
            host.Profile.CollectorErrors.Clear();
            host.MonitoringAnalysisFixture = _ =>
            {
                host.Profile.CollectedAt=clock.GetUtcNow();
                if (scenario=="imported") host.Profile.Graphics.GameDvrEnabled=true;
                else host.Profile.Graphics.CaptureLocalGameDvrSettings(1,1,1);
                var result=SystemAnalyzer.FromProfile(host.Profile);
                result.Timings.AddRange(new[]{"Windows","Видеокарты и экраны","Графические настройки Windows","Питание","Температуры","Устройство","Память","Игры"}
                    .Select(name=>new CollectorTiming(name,TimeSpan.FromMilliseconds(20),null)));
                return Task.FromResult<AnalysisResult?>(result);
            };
            var main=new MainViewModel(host);
            host.GameDvrConfigurationReader=() =>
            {
                if (host.GameDvrConfigurationReads==1)
                {
                    if (scenario=="preflight-roundtrip") { main.Navigate(main.SettingsPage); main.Navigate(main.Home); }
                    if (scenario=="unknown-baseline") return null;
                    if (scenario=="changed-baseline") return new(1,1,0);
                    return new(1,1,1);
                }
                if (scenario=="readback-roundtrip") { main.Navigate(main.SettingsPage); main.Navigate(main.Home); }
                return scenario switch
                {
                    "unknown-readback" => null,
                    "unchanged" => new(1,1,1),
                    "broader-change" => new(0,0,0),
                    _ => new(1,1,0)
                };
            };
            Assert.False(main.QuickMonitor.HasGameDvrSettings);
            await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
            Assert.Empty(host.Opened); Assert.Equal(0,host.GameDvrSettingsRequests);
            Assert.Equal(scenario is not ("imported" or "low-pressure"),main.QuickMonitor.HasGameDvrSettings);
            Assert.DoesNotContain(main.QuickMonitor.ReviewedDefaultFixIds ?? new HashSet<string>(),id=>id==FixIds.GameDvrOff);
            int consentCalls=0;
            host.Confirm = (_, copy) =>
            {
                consentCalls++;
                Assert.Contains("клипы",copy); Assert.Contains("OBS",copy); Assert.Contains("сохранена",copy);
                if (scenario=="stale") clock.Advance(TimeSpan.FromMinutes(3));
                if (scenario=="owner-change") main.Session=null;
                if (scenario=="navigation-roundtrip") { main.Navigate(main.SettingsPage); main.Navigate(main.Home); }
                return Task.FromResult(scenario!="decline");
            };
            if (scenario=="failure") host.GameDvrSettingsOpenResult=LocalReportOpenResult.Failed;
            await main.QuickMonitor.OpenGameDvrSettingsCommand.ExecuteAsync(null);
            Assert.Equal(scenario is "imported" or "low-pressure" ? 0 : 1,consentCalls);
            bool opens=scenario is "accept" or "failure" or "write-pressure" or "unchanged" or "broader-change" or "unknown-readback" or "readback-roundtrip" or "waiting-roundtrip";
            Assert.Equal(opens ? 1 : 0,host.GameDvrSettingsRequests);
            bool waiting=opens && scenario!="failure";
            if (waiting) Assert.Equal(new[]{"ms-settings:gaming-gamedvr"},host.Opened);
            else Assert.Empty(host.Opened);
            if (opens || scenario is "unknown-baseline" or "changed-baseline" or "preflight-roundtrip")
            {
                Assert.Equal(waiting,main.QuickMonitor.OpenGameDvrSettingsCommand.CanExecute(null));
                if (waiting) Assert.Equal("Проверить настройку записи",main.QuickMonitor.GameDvrSettingsLinkText);
                if (scenario=="waiting-roundtrip") { main.Navigate(main.SettingsPage); main.Navigate(main.Home); }
                await main.QuickMonitor.OpenGameDvrSettingsCommand.ExecuteAsync(null);
                Assert.False(main.QuickMonitor.OpenGameDvrSettingsCommand.CanExecute(null));
                Assert.Equal(opens ? 1 : 0,host.GameDvrSettingsRequests);
                Assert.Equal(waiting && scenario!="waiting-roundtrip" ? 2 : 1,host.GameDvrConfigurationReads);
                Assert.Equal(1,consentCalls);
                if (scenario is "accept" or "write-pressure") Assert.Contains("1 → 0",main.Toast);
                else Assert.DoesNotContain("1 → 0",main.Toast ?? "");
                if (scenario=="unchanged") Assert.Contains("осталась включена",main.Toast);
                if (scenario=="broader-change") Assert.Contains("другие значения",main.Toast);
                if (scenario=="unknown-readback") Assert.Contains("Не удалось подтвердить",main.Toast);
                await main.QuickMonitor.OpenGameDvrSettingsCommand.ExecuteAsync(null);
                Assert.Equal(waiting && scenario!="waiting-roundtrip" ? 2 : 1,host.GameDvrConfigurationReads);
            }
            else Assert.Equal(0,host.GameDvrConfigurationReads);
            main.QuickMonitor.Shutdown();
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values,backend=>Assert.Empty(backend.Writes));
            Assert.True(host.Profile.Graphics.GameDvrEnabled); // user setting was not toggled by Opti
        }
        finally { Directory.Delete(dir,true); }
    }

    private static SecurityEvidenceReceipt SecurityAt(DateTimeOffset through, int active = 2)
        => new(through, new(SecurityEvidenceCoverage.Complete, SecurityCenterAntivirusHealth.Good),
            new(SecurityEvidenceCoverage.Complete, true, true, active),
            new(SecurityEvidenceCoverage.CompleteRetained, 3, 1, 0));

    private sealed class ControlledSecurity(Clock clock) : ISecurityEvidenceService
    {
        public int Calls;
        public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<SecurityEvidenceReceipt> ReadAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            Started.TrySetResult(cancellationToken);
            // Intentionally ignores cancellation to test the route's bounded wait and stale publication guards.
            await Release.Task;
            return SecurityAt(clock.GetUtcNow());
        }
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("stop")]
    [InlineData("owner")]
    [InlineData("source")]
    [InlineData("later-owner")]
    [InlineData("later-stop")]
    [InlineData("monitor-source")]
    [InlineData("later-null-owner")]
    [InlineData("clock")]
    public async Task CompletedBrainSecurityPublicationRequiresExactUncancelledOwnerAndSource(string scenario)
    {
        var dir = Directory.CreateTempSubdirectory("opti-brain-security-").FullName;
        var clock = new Clock(DateTimeOffset.UtcNow);
        var monitor = new LegacyService(clock, false);
        var security = new ControlledSecurity(clock);
        var host = new ViewModelTests.FakeServices(dir, "desktop-rtx", _ => 16)
        { SystemMonitoring = monitor, MonitoringClock = clock, ReliabilityEvidence = new CompleteEvents(), SecurityEvidence = security };
        var analysisStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var analysisRelease = new TaskCompletionSource<AnalysisResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (scenario is "later-owner" or "later-stop" or "later-null-owner")
            host.MonitoringAnalysisFixture = _ => { analysisStarted.TrySetResult(); return analysisRelease.Task; };
        var main = new MainViewModel(host);
        if (scenario == "later-null-owner") main.Session = new TuneSession { Profile = host.Profile };
        Task work = main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
        try
        {
            var token = await security.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(1, monitor.Calls);
            Assert.Equal(1, security.Calls);
            Assert.Equal(1, main.QuickMonitor.BrainObservation?.CompletedWindows);
            if (scenario == "stop") main.QuickMonitor.StopCommand.Execute(null);
            if (scenario == "owner") main.Session = new TuneSession();
            if (scenario == "source") host.SecurityEvidence = new ControlledSecurity(clock);
            if (scenario == "monitor-source") host.SystemMonitoring = new LegacyService(clock);
            if (scenario == "clock") host.MonitoringClock = new Clock(clock.GetUtcNow());
            security.Release.TrySetResult();
            if (scenario is "later-owner" or "later-stop" or "later-null-owner")
            {
                await analysisStarted.Task.WaitAsync(TimeSpan.FromSeconds(4));
                if (scenario == "later-owner") main.Session = new TuneSession();
                else if (scenario == "later-null-owner") main.Session = null;
                else main.QuickMonitor.StopCommand.Execute(null);
                analysisRelease.TrySetResult(null);
            }
            await work.WaitAsync(TimeSpan.FromSeconds(4));
            if (scenario == "stop") Assert.True(token.IsCancellationRequested);
            Assert.Equal(scenario == "accepted", main.QuickMonitor.BrainResolutionCards.Any(c => c.Title == "Проверить находки Defender"));
            if (scenario == "accepted")
            {
                Assert.Contains("не доказывает её причину", main.QuickMonitor.DetailText);
                await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
                string html = System.Net.WebUtility.HtmlDecode(File.ReadAllText(Assert.Single(host.Opened)));
                Assert.Contains("Локальная сводка безопасности", html);
                Assert.Contains("не доказывает её причину", html);
            }
            else Assert.DoesNotContain("Defender: активных типов угроз", main.QuickMonitor.DetailText ?? "");
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
        }
        finally
        {
            security.Release.TrySetResult();
            analysisRelease.TrySetResult(null);
            main.QuickMonitor.Shutdown();
            await work.WaitAsync(TimeSpan.FromSeconds(5));
            Directory.Delete(dir,true);
        }
    }

    [Fact]
    public async Task SecurityDevRequiresExplicitAggregateSectionExactReceiptAndAcceptedTime()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var run = await Brain(clock, new BrainObservationBudget(false), (_, _) => Sample(40));
        var window = Assert.IsType<MonitoringResult>(run.LastWindow);
        var report = Assert.IsType<BrainMonitoringReport>(BrainMonitoringReport.Capture(run, null, window, null, clock.GetUtcNow()));
        Assert.Equal(BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds, report.Quality);
        var accepted = clock.GetUtcNow().AddSeconds(2);
        report = report.WithSecurityEvidence(SecurityAt(accepted.AddSeconds(-1)), accepted);
        Assert.NotNull(report.SecurityEvidence);
        const DevShareSections selected = DevShareSections.Monitoring | DevShareSections.SecurityEvidence;
        string Build(DevShareSections sections, DevShareStage stage, MonitoringResult observed, DateTimeOffset created)
            => DevShareReport.Build(null, DevShareBuildIdentity.Unknown, created, sections: sections, stage: stage,
                monitoring: observed, brain: report).ToJson();
        var later = accepted.AddMinutes(20);
        using var present = JsonDocument.Parse(Build(selected, DevShareStage.MonitoringCompleted, window, later));
        var security = present.RootElement.GetProperty("brainObservation").GetProperty("securityEvidence");
        Assert.Equal(accepted, security.GetProperty("acceptedUtc").GetDateTimeOffset());
        Assert.Equal(2, security.GetProperty("defender").GetProperty("activeTypes").GetInt32());
        Assert.Equal(3, security.GetProperty("retainedEvents24h").GetProperty("detectionRecords").GetInt32());
        Assert.Equal(0, security.GetProperty("retainedEvents24h").GetProperty("actionFailureRecords").GetInt32());
        foreach (var claim in new[] { "scanStarted", "remediationEstablished", "causeEstablished" })
            Assert.False(security.GetProperty(claim).GetBoolean());
        foreach (var forbidden in new[] { "threatId", "path", "message", "processName", "raw" })
            Assert.DoesNotContain(forbidden, security.GetRawText(), StringComparison.OrdinalIgnoreCase);
        foreach (var json in new[]
        {
            Build(DevShareSections.Monitoring, DevShareStage.MonitoringCompleted, window, later),
            Build(DevShareSections.SecurityEvidence, DevShareStage.MonitoringCompleted, window, later),
            Build(selected, DevShareStage.AnalysisCompleted, window, later),
            Build(selected, DevShareStage.MonitoringCompleted, window with { }, later),
            Build(selected, DevShareStage.MonitoringCompleted, window, accepted.AddTicks(-1)),
        })
        {
            using var excluded = JsonDocument.Parse(json);
            if (excluded.RootElement.TryGetProperty("brainObservation", out var brain))
                Assert.False(brain.TryGetProperty("securityEvidence", out _));
        }
    }

    private sealed class ControlledHardware(Clock clock,bool critical=false,bool latency=false) : IHardwareBehaviorSnapshotService
    {
        public int Calls;
        public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<Opti.Core.Profile.HardwareBehaviorSnapshot> ReadAsync(CancellationToken token = default)
        {
            Interlocked.Increment(ref Calls);
            var begin = clock.GetUtcNow();
            Started.TrySetResult(token);
            await Release.Task; // deliberate late-return test source
            clock.Advance(TimeSpan.FromMilliseconds(100));
            return new(begin,clock.GetUtcNow(),
                Opti.Core.Profile.HardwareSnapshotCoverage.Available,[new(1,3200,4500)],
                Opti.Core.Profile.HardwareSnapshotCoverage.Partial,[new(1,Opti.Core.Profile.DiskMediaType.Ssd,
                    Opti.Core.Profile.HardwareDiskBus.Nvme,
                    critical||latency?Opti.Core.Profile.HardwareDiskHealth.Healthy:Opti.Core.Profile.HardwareDiskHealth.Warning,
                    [critical?Opti.Core.Profile.HardwareDiskOperation.FailedMedia:Opti.Core.Profile.HardwareDiskOperation.Ok],
                    Opti.Core.Profile.HardwareSnapshotCoverage.Unavailable,null,null,null,LatencyMaxima:latency?new(Opti.Core.Profile.HardwareSnapshotCoverage.Partial,10001,null,0):null)],
                Opti.Core.Profile.HardwareSnapshotCoverage.Unavailable,null,Opti.Core.Profile.HardwareSnapshotCoverage.Unavailable,null,
                Opti.Core.Profile.HardwareSnapshotCoverage.Unavailable,null);
        }
    }

    private sealed class ControlledIdleProcess(Clock clock) : IIdleProcessObservationService
    {
        public int Calls;
        public (int Build,int Revision)? Os;
        public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task WaitUntilIdleAsync(CancellationToken token) => Task.CompletedTask;
        public async Task<IdleProcessAttributionEvidence?> ReadAsync(int osBuild,int osRevision,CancellationToken token)
        {
            Interlocked.Increment(ref Calls); Os=(osBuild,osRevision);
            var begin=clock.GetUtcNow(); Started.TrySetResult(token);
            await Release.Task;
            clock.Advance(TimeSpan.FromSeconds(2));
            return new(WorkloadResourceState.Partial,begin,clock.GetUtcNow(),2000,true,false,8,
                new(1,1,1,1,0,0,0,0,0,Enum.GetValues<WorkloadPairOutcome>()
                    .Select(x=>new WorkloadResourcePairCount(x,x==WorkloadPairOutcome.Paired?1:0)).ToArray()),
                [new(1,"private-fixture.exe",IdleProcessRoleHint.Unknown,IdleProcessPathCategory.Unknown,IdleProcessSignerCategory.Unknown,
                    2000,25,null,null,null,null,1,null,null,null)]);
        }
    }

    private static ViewModelTests.FakeServices HardwareIdleHost(string dir,Clock clock,IMonitoringService monitor)
    {
        var host = WorkloadHost(dir,clock,monitor,null!);
        host.WorkloadResourceObservation = null; // independent process cohort not requested by fixture
        return host;
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("accepted-critical")]
    [InlineData("accepted-critical-loaded")]
    [InlineData("accepted-latency")]
    [InlineData("owner-latency")]
    [InlineData("stop")]
    [InlineData("owner")]
    [InlineData("source")]
    [InlineData("monitor-source")]
    public async Task ManuallyConsentedHardwareFollowupReadsOnceAfterCompletedWindowAndDropsLateContext(string scenario)
    {
        var dir=Directory.CreateTempSubdirectory("opti-hardware-route-").FullName;
        var clock=new Clock(DateTimeOffset.UtcNow);
        bool loaded=scenario=="accepted-critical-loaded";
        bool critical=scenario is "accepted-critical" or "accepted-critical-loaded";
        var monitor=new LegacyService(clock,sample:loaded ? _=>Sample(94,93,89,24,21,28) : null);
        bool latency=scenario is "accepted-latency" or "owner-latency";
        bool accepted=scenario=="accepted"||critical||scenario=="accepted-latency";
        string expectedTitle=latency?"Проверить задержки накопителя":"Проверить накопитель";
        var hardware=new ControlledHardware(clock,critical:critical,latency:latency);
        var host=HardwareIdleHost(dir,clock,monitor);host.HardwareBehaviorSnapshot=hardware;
        int confirmations=0;
        host.Confirm=(_,copy)=>{confirmations++;Assert.Contains("аппаратные датчики",copy);Assert.Equal(0,hardware.Calls);return Task.FromResult(true);};
        var main=new MainViewModel(host);
        Task work=main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
        try
        {
            var token=await hardware.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(1,confirmations);Assert.Equal(1,monitor.Calls);Assert.Equal(1,hardware.Calls);
            Assert.Equal(1,main.QuickMonitor.BrainObservation?.CompletedWindows);
            Assert.Equal(0,host.MonitoringAnalyses);
            if(scenario=="stop")main.QuickMonitor.StopCommand.Execute(null);
            if(scenario is "owner" or "owner-latency")main.Session=new TuneSession();
            if(scenario=="source")host.HardwareBehaviorSnapshot=new ControlledHardware(clock);
            if(scenario=="monitor-source")host.SystemMonitoring=new LegacyService(clock);
            hardware.Release.TrySetResult();
            await work.WaitAsync(TimeSpan.FromSeconds(4));
            if(scenario=="stop")Assert.True(token.IsCancellationRequested);
            Assert.Equal(accepted,main.QuickMonitor.BrainResolutionCards.Any(c=>c.Title==expectedTitle));
            if(accepted)
            {
                var card=Assert.Single(main.QuickMonitor.BrainResolutionCards,c=>c.Title==expectedTitle);
                Assert.Equal(critical?Opti.Core.Findings.Severity.Critical:Opti.Core.Findings.Severity.Important,card.DisplaySeverity);
                Assert.Contains(card,main.QuickMonitor.HomeBriefCards);
                Assert.InRange(main.QuickMonitor.BrainResolutionCards.Count,1,4);
                if(loaded)
                {
                    Assert.Equal(4,main.QuickMonitor.BrainResolutionCards.Count);
                    Assert.Equal(card,main.QuickMonitor.HomeBriefCards[0]);
                }
                if(latency)
                {
                    Assert.Contains("Максимум: 10001 мс",card.BriefObserved);
                    Assert.Contains("резервную копию",card.CompactNextStep);
                    Assert.Contains("не доказывает текущие задержки игры",card.CheckResult);
                }
                else
                {
                    Assert.Contains("Windows:",card.BriefObserved);
                    Assert.Contains("резервная копия",card.CompactNextStep);
                }
            }
            Assert.Equal(accepted,(main.QuickMonitor.DetailText??"").Contains("Отдельный аппаратный снимок после системного окна",StringComparison.Ordinal));
#if DEV
            var dev=Assert.Single(host.DevMonitoringReceipts);
            Assert.Equal(accepted,dev.Brain?.HardwareBehavior is not null);
            if(accepted)Assert.False(dev.Brain!.HardwareBehavior!.CanAuthorizeAction);
#endif
            Assert.Empty(host.Journal.GetAll());Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
        }
        finally {hardware.Release.TrySetResult();main.QuickMonitor.Shutdown();await work.WaitAsync(TimeSpan.FromSeconds(5));Directory.Delete(dir,true);}
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("stop")]
    [InlineData("owner")]
    [InlineData("source")]
    [InlineData("monitor-source")]
    [InlineData("no-idle")]
    [InlineData("no-pressure")]
    [InlineData("no-analysis")]
    [InlineData("invalid-os")]
    [InlineData("idle60")]
    public async Task ManualIdleProcessFollowupNeedsAcceptedFinalIdlePressureAndAnalysisOwner(string scenario)
    {
        var dir=Directory.CreateTempSubdirectory("opti-idle-process-route-").FullName;
        var clock=new Clock(DateTimeOffset.UtcNow);
        var monitor=new LegacyService(clock,false,_=>
        {
            var s=Sample(53,55,scenario=="no-pressure"?5:scenario=="idle60"?60:90);
            s.InputActivity=scenario=="no-idle"?IdleInputReading.Active:IdleInputReading.Idle;
            s.PowerSource=PowerSourceReading.Ac;
            return s;
        });
        var process=new ControlledIdleProcess(clock);
        var host=HardwareIdleHost(dir,clock,monitor);host.IdleProcessObservation=process;
        if(scenario=="no-analysis")host.MonitoringAnalysisFixture=_=>Task.FromResult<AnalysisResult?>(null);
        if(scenario=="invalid-os")host.Profile.Os.Ubr=-1;
        host.Confirm=(_,copy)=>{Assert.Contains("ресурсы фоновых процессов",copy);Assert.Equal(0,process.Calls);return Task.FromResult(true);};
        bool accepted=scenario is "accepted" or "idle60";
        bool attempted=accepted||scenario is "stop" or "owner" or "source" or "monitor-source";
        var main=new MainViewModel(host);
        Task work=main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
        try
        {
            if(attempted)
            {
                var token=await process.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
                Assert.Equal(1,monitor.Calls);Assert.Equal(1,process.Calls);Assert.Equal((22621,2361),process.Os!.Value);
                Assert.Equal(1,host.MonitoringAnalyses);Assert.NotNull(main.Session);
                if(scenario=="stop")main.QuickMonitor.StopCommand.Execute(null);
                if(scenario=="owner")main.Session=new TuneSession();
                if(scenario=="source")host.IdleProcessObservation=new ControlledIdleProcess(clock);
                if(scenario=="monitor-source")host.SystemMonitoring=new LegacyService(clock);
                if(scenario=="stop")Assert.True(token.IsCancellationRequested);
            }
            process.Release.TrySetResult();
            await work.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(attempted?1:0,process.Calls);
            Assert.Equal(accepted,main.QuickMonitor.BrainResolutionCards.Any(c=>c.Title=="Фоновая загрузка процессора" &&
                c.Observed.Contains("Отдельный замер после системного окна",StringComparison.Ordinal)));
            Assert.Equal(accepted,(main.QuickMonitor.DetailText??"").Contains("Отдельный замер после системного окна",StringComparison.Ordinal));
            Assert.DoesNotContain("private-fixture.exe",main.QuickMonitor.DetailText??"");
            if(accepted)
            {
                Assert.Contains(main.QuickMonitor.BrainResolutionCards,c=>c.Observed.Contains("private-fixture.exe",StringComparison.Ordinal));
                await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
                string html=System.Net.WebUtility.HtmlDecode(File.ReadAllText(Assert.Single(host.Opened)));
                Assert.Contains("Отдельные показатели процессов (без имён)",html);
                Assert.DoesNotContain("private-fixture.exe",html);
            }
#if DEV
            var dev=Assert.Single(host.DevMonitoringReceipts);
            Assert.Equal(accepted,dev.Brain?.IdleProcesses is not null);
            if(accepted)Assert.False(dev.Brain!.IdleProcesses!.CanAuthorizeProcessAction);
#endif
            Assert.Empty(host.Journal.GetAll());Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
        }
        finally {process.Release.TrySetResult();main.QuickMonitor.Shutdown();await work.WaitAsync(TimeSpan.FromSeconds(5));Directory.Delete(dir,true);}
    }

    [Theory]
    [InlineData("security","confirm")]
    [InlineData("hardware","confirm")]
    [InlineData("process","confirm")]
    [InlineData("security","mid-window")]
    [InlineData("hardware","mid-window")]
    [InlineData("process","mid-window")]
    public async Task OptionalFollowupCannotInvokeProviderAddedAfterConsentOrReplacedMidWindow(string kind,string timing)
    {
        var dir=Directory.CreateTempSubdirectory("opti-consent-source-").FullName;
        var clock=new Clock(DateTimeOffset.UtcNow);
        var originalSecurity=new ControlledSecurity(clock);var newSecurity=new ControlledSecurity(clock);
        var originalHardware=new ControlledHardware(clock);var newHardware=new ControlledHardware(clock);
        var originalProcess=new ControlledIdleProcess(clock);var newProcess=new ControlledIdleProcess(clock);
        // All fakes return bounded data immediately if a bug invokes them; the assertion
        // then detects the unexpected invocation without waiting for a synthetic timeout.
        originalSecurity.Release.TrySetResult();newSecurity.Release.TrySetResult();
        originalHardware.Release.TrySetResult();newHardware.Release.TrySetResult();
        originalProcess.Release.TrySetResult();newProcess.Release.TrySetResult();
        ViewModelTests.FakeServices? host=null;
        void SetProvider(bool replacement)
        {
            switch(kind)
            {
                case "security": host!.SecurityEvidence=replacement?newSecurity:originalSecurity;break;
                case "hardware": host!.HardwareBehaviorSnapshot=replacement?newHardware:originalHardware;break;
                case "process": host!.IdleProcessObservation=replacement?newProcess:originalProcess;break;
                default: throw new InvalidOperationException();
            }
        }
        var monitor=new LegacyService(clock,false,slot=>
        {
            if(slot==0&&timing=="mid-window")SetProvider(true);
            var s=Sample(53,55,90);s.InputActivity=IdleInputReading.Idle;s.PowerSource=PowerSourceReading.Ac;return s;
        });
        host=HardwareIdleHost(dir,clock,monitor);
        if(timing=="mid-window")SetProvider(false);
        string disclosure=kind switch{"security"=>"сводка защиты","hardware"=>"аппаратные датчики",_=>"ресурсы фоновых процессов"};
        int consent=0;string? actualDisclosure=null;
        host.Confirm=(_,copy)=>
        {
            consent++;actualDisclosure=copy;
            if(timing=="confirm")SetProvider(true);
            return Task.FromResult(true);
        };
        var main=new MainViewModel(host);
        Task work=main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
        try
        {
            await work.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(1,consent);Assert.NotNull(actualDisclosure);
            if(timing=="mid-window"){Assert.Contains(disclosure,actualDisclosure);Assert.Equal(1,monitor.Calls);}
            else {Assert.DoesNotContain(disclosure,actualDisclosure);Assert.InRange(monitor.Calls,0,1);} // reject context or continue without new provider
            Assert.Equal(0,originalSecurity.Calls+newSecurity.Calls);
            Assert.Equal(0,originalHardware.Calls+newHardware.Calls);
            Assert.Equal(0,originalProcess.Calls+newProcess.Calls);
            Assert.Empty(host.Journal.GetAll());Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
        }
        finally {main.QuickMonitor.Shutdown();await work.WaitAsync(TimeSpan.FromSeconds(5));Directory.Delete(dir,true);}
    }

}
