using System.Text.Json;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.ViewModels;
using Opti.Workflow.Dev;
using Opti.Native;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Tests;

public sealed class BrainPressureCaptureTests
{
    internal sealed class PressureClock : TimeProvider
    {
        public readonly DateTimeOffset Epoch = new(2031, 5, 6, 9, 0, 0, TimeSpan.Zero);
        private long _ticks, _wallOffset;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => Epoch.AddTicks(GetTimestamp()).AddTicks(Volatile.Read(ref _wallOffset));
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
        public void AdvanceTo(long due)
        {
            long seen;
            do { seen = GetTimestamp(); if (seen >= due) return; }
            while (Interlocked.CompareExchange(ref _ticks, due, seen) != seen);
        }
        public void JumpWall(TimeSpan by) => Interlocked.Add(ref _wallOffset, by.Ticks);
    }
    internal static MonitoringSample Poll(bool high, bool invalid = false)
    {
        var sample = MonitoringSample.Unknown();
        sample[MonitoringMetric.CpuPercent] = invalid ? MetricReading.Unknown : MetricReading.Valid(high ? 96 : 30);
        sample[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(high ? 97.4 : 45);
        sample[MonitoringMetric.CommitUsedPercent] = MetricReading.Valid(high ? 92 : 50);
        sample[MonitoringMetric.MemoryAvailableMiB] = MetricReading.Valid(high ? 736 : 13 * 1024);
        sample[MonitoringMetric.MemoryPagesInputPerSecond] = MetricReading.Valid(high ? 12 : 0);
        sample[MonitoringMetric.DiskReadOperationsPerSecond] = MetricReading.Valid(high ? 20 : 0);
        if (high) sample[MonitoringMetric.DiskAverageReadLatencyMilliseconds] = MetricReading.Valid(25);
        return sample;
    }

    internal static WorkloadResourceEvidence Evidence(PressureClock clock, bool invalidTiming = false)
    {
        var start = clock.GetUtcNow();
        clock.Advance(TimeSpan.FromSeconds(2));
        var end = clock.GetUtcNow();
        if (invalidTiming) start = start.AddSeconds(-3);
        var rows = Enum.GetValues<WorkloadResourceClass>().Select(kind =>
        {
            bool chrome = kind == WorkloadResourceClass.Chrome;
            var outcomes = Enum.GetValues<WorkloadPairOutcome>().Select(o =>
                new WorkloadResourcePairCount(o, chrome && o == WorkloadPairOutcome.Paired ? 1 : 0)).ToArray();
            return new WorkloadResourceGroup(kind, chrome ? 1 : 0, outcomes, chrome ? 2000 : null, chrome ? 2000 : null,
                chrome ? new(1, 37, false) : new(0, null, false),
                chrome ? new(1, 1024) : new(0, null), chrome ? new(1, 2048) : new(0, null), chrome ? new(1, 0) : new(0, null),
                chrome ? new(1, 9L * 1024 * 1024 * 1024, 9L * 1024 * 1024 * 1024) : new(0, null, null),
                chrome ? new(1, 11L * 1024 * 1024 * 1024, 11L * 1024 * 1024 * 1024) : new(0, null, null));
        }).ToArray();
        return new(WorkloadResourceState.CompleteInitialCohort, start, end, 2000, true, false, 8, rows);
    }

    internal sealed class PressureSource(Func<CancellationToken, Task<WorkloadResourceEvidence?>> callback) : IWorkloadResourceObservationService
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public int Build, Revision;
        public CancellationToken LastToken;
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<WorkloadResourceEvidence?> ReadAsync(int osBuild, int osRevision, CancellationToken token)
        {
            Interlocked.Increment(ref _calls);
            Build = osBuild; Revision = osRevision; LastToken = token;
            Entered.TrySetResult();
            return callback(token);
        }
    }

    // Exercise the exact shared production Brain/MonitoringRunner path with synthetic sample and
    // short-workload adapters. These controllable delays only coordinate fake time in tests.
    internal static async Task<BrainObservationResult> RunCore(PressureClock clock, BrainObservationBudget budget,
        BrainPressureCaptureRequest request, Func<int, MonitoringSample?> samples, CancellationToken runToken,
        PressureSource? sourceForWait = null, bool completeProbeInFakeTime = true,
        Func<Task>? whenTriggered = null, IProgress<BrainObservationProgress>? progress = null)
    {
        using var capture = new BrainPressureCaptureCoordinator(clock, request, runToken);
        int polls = 0;
        bool coordinated = false;
        Task<MonitoringSample>? Read()
        {
            var s = samples(polls++);
            return s is null ? null : Task.FromResult(s);
        }
        async Task Delay(TimeSpan by, CancellationToken ct)
        {
            var due = clock.GetTimestamp() + by.Ticks;
            if (!coordinated && capture.PendingCapture is { } task)
            {
                coordinated = true;
                if (sourceForWait is not null) await sourceForWait.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                if (whenTriggered is not null) await whenTriggered();
                if (completeProbeInFakeTime) await task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            ct.ThrowIfCancellationRequested();
            clock.AdvanceTo(due);
        }
        return await WindowsMonitoringService.RunBrainWithCoordinatorAsync(clock, budget, Read, progress, runToken, capture, Delay);
    }

    private sealed class PressureBrainService(PressureClock clock, Func<int, MonitoringSample?> samples, PressureSource source,
        bool complete, Func<Task>? whenTriggered = null) : IBrainPressureMonitoringService
    {
        public int PressureRuns;
        public Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("This fixture expects the pressure Brain route.");
        public Task<BrainObservationResult> RunBrainAsync(BrainObservationBudget budget, IProgress<BrainObservationProgress>? progress = null,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("This fixture expects the pressure Brain capability.");
        public Task<BrainObservationResult> RunBrainWithPressureAsync(BrainObservationBudget budget, BrainPressureCaptureRequest request,
            IProgress<BrainObservationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            PressureRuns++;
            return RunCore(clock, budget, request, samples, cancellationToken, source, complete, whenTriggered, progress);
        }
    }

    private sealed class ClearEvents : IReliabilityEvidenceService
    {
        public Task<ReliabilityResult> ReadAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken token = default) =>
            Task.FromResult(new ReliabilityResult(end, start, end, Enum.GetValues<ReliabilitySource>()
                .Select(s => new ReliabilitySourceSummary(s, ReliabilityQueryState.CompleteRetained, [])).ToArray()));
    }

    private static ViewModelTests.FakeServices Host(string dir, PressureClock clock, PressureBrainService monitor, PressureSource source)
    {
        var host = new ViewModelTests.FakeServices(dir, "desktop-rtx", _ => 16)
        { SystemMonitoring = monitor, ReliabilityEvidence = new ClearEvents(), MonitoringClock = clock, WorkloadResourceObservation = source };
        host.Profile.Label = "PRIVATE_PRESSURE_FIXTURE";
        host.Profile.Os.Build = 22621; host.Profile.Os.Ubr = 2361;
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
            a.Timings.AddRange(new[] { "Windows", "Видеокарты и экраны", "Графические настройки Windows" }
                .Select(n => new CollectorTiming(n, TimeSpan.FromMilliseconds(20), null)));
            return Task.FromResult<AnalysisResult?>(a);
        };
        return host;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ActualConsentedBrainVmCapturesDuringWindowThenNeverRunsDuplicatePostWindowRead(bool complete)
    {
        var dir = Directory.CreateTempSubdirectory("opti-pressure-vm-").FullName;
        try
        {
            var clock = new PressureClock();
            var pending = new TaskCompletionSource<WorkloadResourceEvidence?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new PressureSource(_ => complete ? Task.FromResult<WorkloadResourceEvidence?>(Evidence(clock)) : pending.Task);
            // Positive case peaks early then recovers; late case stays pressured to prove post-run
            // candidate logic cannot silently launch a second resource read.
            var monitor = new PressureBrainService(clock, i => Poll(!complete || i < 3), source, complete);
            var host = Host(dir, clock, monitor, source);
            int confirms = 0;
            host.Confirm = (_, copy) =>
            {
                confirms++;
                Assert.Contains("Если высокие показатели повторяются, в ходе окна", copy);
                Assert.Contains("Одна попытка до девяти секунд", copy);
                return Task.FromResult(true);
            };
            var main = new MainViewModel(host);
            await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(1, confirms);
            Assert.Equal(1, monitor.PressureRuns);
            Assert.Equal(1, source.Calls);
            Assert.Equal(host.OsBuild, source.Build);
            Assert.Equal(0, source.Revision); // accepted static profile revision arrived much later
            Assert.True(main.QuickMonitor.HasResult);
            Assert.Equal(complete ? BrainPressureCaptureState.Accepted : BrainPressureCaptureState.LateDiscarded,
                main.QuickMonitor.BrainObservation!.PressureCapture!.State);
            Assert.Contains("Последний системный опрос: CPU 96", main.QuickMonitor.DetailText);
            Assert.Contains("Доступно 736 МиБ", main.QuickMonitor.DetailText);
            Assert.Contains("не в самом системном опросе и не обязательно в момент максимума нагрузки", main.QuickMonitor.DetailText);
            Assert.Equal(complete, main.QuickMonitor.BrainResolutionCards.Any(c => c.Title == "Ресурсы приложений: отдельный замер"));
            if (complete) Assert.Contains("private commit: 11 ГиБ", main.QuickMonitor.DetailText);
            else Assert.DoesNotContain("private commit: 11 ГиБ", main.QuickMonitor.DetailText);
            await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
            var html = File.ReadAllText(Assert.Single(host.Opened));
            Assert.Contains("после повторных покрытых системных опросов в ходе окна", html);
            Assert.DoesNotContain("Отдельный замер после системного окна", html);
            Assert.DoesNotContain("PRIVATE_PRESSURE_FIXTURE", html);
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
#if DEV
            var dev = Assert.Single(host.DevMonitoringReceipts);
            Assert.Equal(0, host.DevStandaloneAnalyses);
            var report = DevShareReport.Build(dev.Analysis, DevShareBuildIdentity.Unknown, clock.GetUtcNow(), dev.Analysis?.Profile.CollectedAt,
                stage: DevShareStage.MonitoringCompleted, monitoring: dev.Result, reliability: dev.Reliability, brain: dev.Brain);
            using var json = JsonDocument.Parse(report.ToJson());
            var w = json.RootElement.GetProperty("brainObservation").GetProperty("workloadResources");
            Assert.Equal("followingCoveredPressurePolls", w.GetProperty("scope").GetString());
            Assert.False(w.GetProperty("separateFromMonitoringWindow").GetBoolean());
            Assert.True(w.GetProperty("separateFromTriggerPoll").GetBoolean());
            Assert.False(w.GetProperty("causeEstablished").GetBoolean());
            var trigger = w.GetProperty("pressureTrigger");
            Assert.Equal(736d, trigger.GetProperty("availableMemoryMiB").GetDouble());
            Assert.Equal(96d, trigger.GetProperty("cpuPercent").GetDouble());
            Assert.Equal(3, trigger.GetProperty("pageInputCoveredPolls").GetInt32());
            if (complete)
            {
                Assert.True(w.GetProperty("startedUtc").GetDateTimeOffset() >= trigger.GetProperty("triggeredAtUtc").GetDateTimeOffset());
                Assert.True(w.GetProperty("endedUtc").GetDateTimeOffset() < dev.Result.EndedUtc);
                Assert.Equal(11L * 1024 * 1024 * 1024, w.GetProperty("groups").EnumerateArray()
                    .Single(g => g.GetProperty("class").GetString() == "chrome").GetProperty("privateCommit").GetProperty("lastBytes").GetInt64());
            }
            else Assert.Equal(JsonValueKind.Null, w.GetProperty("groups").ValueKind);
            Assert.DoesNotContain("PRIVATE_PRESSURE_FIXTURE", report.ToJson());
            Assert.True(DevShareReportFile.Prepare(report).IsReady);
#endif
            if (!complete) pending.TrySetResult(Evidence(clock));
            Assert.Equal(1, source.Calls);
            main.QuickMonitor.Shutdown();
        }
        finally { Directory.Delete(dir, true); }
    }

    private sealed class GpuSource(PressureClock clock, bool unavailable = false, bool singlePhysical = false, bool paired = false) : IGpuResourceObservationService
    {
        public int Calls;
        public Task<GpuAdapterMemoryObservation> ReadAsync(CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Calls);
            clock.Advance(TimeSpan.FromMilliseconds(100));
            if (unavailable) return Task.FromResult(GpuAdapterMemoryObservation.Unavailable(GpuResourceReason.ApiUnavailable));
            if (singlePhysical)
            {
                var single = new GpuAdapterMemoryRow(1,1,GpuResourceVendor.Nvidia,false,
                    new(GpuResourceAvailability.Available,7L<<30,6L<<30),new(GpuResourceAvailability.Available,2L<<30,1L<<30))
                    { Capacity = new(8L<<30,0,16L<<30) };
                if (paired)
                {
                    var first = clock.GetUtcNow();clock.Advance(TimeSpan.FromMilliseconds(250));
                    single = single with { DedicatedPair = new(first,clock.GetUtcNow(),250,9L<<30,7L<<30), MemoryClock = new(clock.GetUtcNow(),2_000_000_000L) };
                }
                return Task.FromResult(new GpuAdapterMemoryObservation(GpuResourceAvailability.Available,GpuResourceReason.None,
                    clock.GetUtcNow(),new(1,1,0,0,1,1,1),[single]));
            }
            var rows = new[] { new GpuAdapterMemoryRow(1,1,GpuResourceVendor.Amd,true,
                new(GpuResourceAvailability.Available, 1024, 512), new(GpuResourceAvailability.Available,2048,1024)),
                new GpuAdapterMemoryRow(2,1,GpuResourceVendor.Nvidia,false,
                new(GpuResourceAvailability.Available,4096,2048), new(GpuResourceAvailability.Available,8192,4096))
                    { Capacity = new(8L<<30,0,16L<<30) } };
            return Task.FromResult(new GpuAdapterMemoryObservation(GpuResourceAvailability.Available,GpuResourceReason.None,
                clock.GetUtcNow(),new(2,2,0,0,2,2,2),rows));
        }
    }

    [Theory]
    [InlineData("measured")]
    [InlineData("single-physical")]
    [InlineData("paired")]
    [InlineData("unsupported")]
    [InlineData("service-replaced")]
    [InlineData("declined")]
    public async Task ActualBrainConsentOnePressureCohortAndOneSeparateGpuReceiptAcrossOutputs(string scenario)
    {
        var dir = Directory.CreateTempSubdirectory("opti-pressure-gpu-vm-").FullName;
        try
        {
            var clock = new PressureClock();
            var source = new PressureSource(_ => Task.FromResult<WorkloadResourceEvidence?>(Evidence(clock)));
            var monitor = new PressureBrainService(clock, i => Poll(i < 3), source, true);
            var host = Host(dir,clock,monitor,source);
            var gpu = new GpuSource(clock,scenario=="unsupported",scenario is "single-physical" or "paired",scenario=="paired");
            var replacement = new GpuSource(clock);
            host.GpuResourceObservation = gpu;
            host.Profile.Gpus = [new(){ Name="PRIVATE_ADAPTER_1",Vendor=Opti.Core.Profile.GpuVendor.Amd, IsIntegrated=true,Luid="0000000000000041",DedicatedVramMb=128 },
                new(){ Name="PRIVATE_ADAPTER_2",Vendor=Opti.Core.Profile.GpuVendor.Nvidia,Luid="0000000000000042",DedicatedVramMb=8192 }];
            host.Profile.Hybrid.IsHybrid = true;
            var analysis = host.MonitoringAnalysisFixture!;
            host.MonitoringAnalysisFixture = async ct =>
            {
                var result = await analysis(ct);
                result!.Timings.AddRange(new[]{"Питание","Температуры","Устройство"}.Select(n => new CollectorTiming(n,TimeSpan.FromMilliseconds(20),null)));
                return result;
            };
            host.Confirm = (_, copy) =>
            {
                Assert.Contains("в ходе окна",copy);
                Assert.Contains("память видеоадаптеров, одна попытка до четырёх секунд",copy);
                Assert.Contains("возможны два коротких чтения",copy);
                Assert.Contains("проверка частоты его памяти",copy);
                if (scenario=="service-replaced") host.GpuResourceObservation = replacement;
                return Task.FromResult(scenario!="declined");
            };
            var main = new MainViewModel(host);
            await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(8));
            if (scenario=="declined")
            {
                Assert.Equal(0,monitor.PressureRuns);Assert.Equal(0,gpu.Calls);Assert.Equal(0,source.Calls);return;
            }
            Assert.Equal(1,monitor.PressureRuns);Assert.Equal(1,source.Calls);
            Assert.Equal(scenario=="service-replaced"?0:1,gpu.Calls);Assert.Equal(0,replacement.Calls);
            Assert.Contains("после повторных покрытых системных опросов в ходе окна",main.QuickMonitor.DetailText);
            bool expected = scenario!="service-replaced";
            Assert.Equal(expected,main.QuickMonitor.BrainResolutionCards.Any(c=>c.Title=="Память видеоадаптеров: отдельный снимок"));
            if (expected)
            {
                var gpuCard = Assert.Single(main.QuickMonitor.BrainResolutionCards,c=>c.Title=="Память видеоадаптеров: отдельный снимок");
                Assert.Equal("Сверьте память игры в Диспетчере задач.",gpuCard.CompactNextStep);
                if ((scenario is "single-physical" or "paired"))
                {
                    var brief = Assert.Single(main.QuickMonitor.HomeBriefCards,c=>c.Title==gpuCard.Title);
                    Assert.Equal("Выделенная: 6 ГиБ из 8 ГиБ резидентно",brief.BriefObserved);
                    Assert.Equal(gpuCard,brief);
                }
                else Assert.Null(gpuCard.BriefObserved); // no guessed selection among multiple or unavailable rows
            }
            await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
            var html = File.ReadAllText(Assert.Single(host.Opened));
            Assert.Equal(expected,html.Contains("Отдельный снимок памяти видеоадаптеров",StringComparison.Ordinal));
            Assert.DoesNotContain("PRIVATE_ADAPTER",html);
            if (scenario is "measured" or "single-physical" or "paired") Assert.Contains("Номинальная разница ёмкость",html);
            if ((scenario is "single-physical" or "paired"))
            {
                string plain = System.Net.WebUtility.HtmlDecode(html);
                Assert.Contains("commit 7 ГиБ, резидентно 6 ГиБ",plain);
                Assert.Contains("Номинальная разница ёмкость − резидентно: 2 ГиБ",plain);
                Assert.Contains("не свободная или доступная для выделения память",plain);
                Assert.Contains("не бюджет или VRAM игры",plain);
                Assert.DoesNotContain("BriefObserved",html);
                if (scenario=="paired")
                {
                    Assert.Contains("commit 9 ГиБ, резидентно 7 ГиБ",plain);
                    Assert.Contains("не длительная нагрузка или освобождённая память",plain);
                    Assert.True(plain.Split("частота памяти адаптера 2000000000 Гц",StringSplitOptions.None).Length>=3); // detailed receipt and technical passport
                    Assert.Contains("не частота ядра",plain);
                }
            }
            Assert.Empty(host.Journal.GetAll());Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
#if DEV
            var dev = Assert.Single(host.DevMonitoringReceipts);
            var report = DevShareReport.Build(dev.Analysis,DevShareBuildIdentity.Unknown,clock.GetUtcNow(),dev.Analysis?.Profile.CollectedAt,
                stage:DevShareStage.MonitoringCompleted,monitoring:dev.Result,reliability:dev.Reliability,brain:dev.Brain);
            using var json=JsonDocument.Parse(report.ToJson());
            var brain = json.RootElement.GetProperty("brainObservation");
            Assert.True(brain.TryGetProperty("workloadResources",out _));
            Assert.Equal(expected,brain.TryGetProperty("gpuResources",out var receipt));
            if(expected)
            {
                Assert.True(receipt.GetProperty("separateFromMonitoringWindow").GetBoolean());
                Assert.False(receipt.GetProperty("targetAssociated").GetBoolean());Assert.False(receipt.GetProperty("nativeFrameEvidence").GetBoolean());Assert.False(receipt.GetProperty("causeEstablished").GetBoolean());
                Assert.Equal(scenario is "measured" or "single-physical" or "paired"?"completeCompatibleList":"unavailable",receipt.GetProperty("state").GetString());
                if (scenario is "measured" or "single-physical" or "paired")
                {
                    int ordinal = (scenario is "single-physical" or "paired")?1:2;
                    var adapter=receipt.GetProperty("adapters").EnumerateArray().Single(a=>a.GetProperty("logicalOrdinal").GetInt32()==ordinal);
                    Assert.Equal(8L<<30,adapter.GetProperty("capacity").GetProperty("dedicatedAdapterBytes").GetInt64());
                    Assert.Equal((scenario is "single-physical" or "paired")?2L<<30:(8L<<30)-2048,adapter.GetProperty("nominalDedicatedDifferenceBytes").GetInt64());
                    if (scenario=="paired")
                    {
                        var pair = adapter.GetProperty("dedicatedPair");
                        Assert.Equal(7L<<30,pair.GetProperty("secondResidentBytes").GetInt64());
                        Assert.Equal(9L<<30,pair.GetProperty("secondCommittedBytes").GetInt64());
                        Assert.Equal(2_000_000_000L,adapter.GetProperty("memoryClock").GetProperty("frequencyHz").GetInt64());
                    }
                }
            }
            Assert.DoesNotContain("PRIVATE_ADAPTER",report.ToJson());
            var removed = DevShareReport.Build(null,DevShareBuildIdentity.Unknown,clock.GetUtcNow(),sections:DevShareSections.Monitoring,
                stage:DevShareStage.MonitoringCompleted,monitoring:dev.Result,reliability:dev.Reliability,brain:dev.Brain);
            Assert.DoesNotContain("gpuResources\"",removed.ToJson());
            Assert.True(DevShareReportFile.Prepare(report).IsReady);
#endif
            main.QuickMonitor.Shutdown();
        }
        finally { Directory.Delete(dir,true); }
    }

    [Fact]
    public async Task NoPressureTriggerButCoveredStorageQuestionKeepsExactlyOnePostWindowFallback()
    {
        var dir = Directory.CreateTempSubdirectory("opti-pressure-fallback-").FullName;
        try
        {
            var clock = new PressureClock();
            var source = new PressureSource(_ => Task.FromResult<WorkloadResourceEvidence?>(Evidence(clock)));
            MonitoringSample IoOnly(int _)
            {
                var s = Poll(false);
                s[MonitoringMetric.DiskReadOperationsPerSecond] = MetricReading.Valid(30);
                s[MonitoringMetric.DiskAverageReadLatencyMilliseconds] = MetricReading.Valid(40);
                s[MonitoringMetric.DiskQueueLength] = MetricReading.Valid(4);
                return s;
            }
            var monitor = new PressureBrainService(clock, IoOnly, source, true);
            var host = Host(dir, clock, monitor, source);
            var main = new MainViewModel(host);
            await main.QuickMonitor.StartBrainCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(1, monitor.PressureRuns);
            Assert.Equal(BrainPressureCaptureState.NotTriggered, main.QuickMonitor.BrainObservation!.PressureCapture!.State);
            Assert.Equal(1, source.Calls);
            Assert.Equal(22621, source.Build);
            Assert.Equal(2361, source.Revision); // actual accepted late profile, only for this fallback scope
            Assert.Contains("Отдельный замер после системного окна", main.QuickMonitor.DetailText);
            Assert.DoesNotContain("после повторных покрытых системных опросов в ходе окна", main.QuickMonitor.DetailText);
            Assert.Empty(host.Journal.GetAll());
#if DEV
            var dev = Assert.Single(host.DevMonitoringReceipts);
            Assert.Equal(BrainWorkloadResourceReport.ObservationScope.PostWindow, dev.Brain!.WorkloadResources!.Scope);
#endif
            main.QuickMonitor.Shutdown();
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task ActualVmOwnerReplacementDuringPressureReadCancelsItsScopeButKeepsIndependentMonitoring()
    {
        var dir = Directory.CreateTempSubdirectory("opti-pressure-owner-").FullName;
        try
        {
            var clock = new PressureClock();
            var nativeLate = new TaskCompletionSource<WorkloadResourceEvidence?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var ownerChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new PressureSource(_ => nativeLate.Task);
            var monitor = new PressureBrainService(clock, _ => Poll(true), source, false, () => ownerChanged.Task);
            var host = Host(dir, clock, monitor, source);
            var main = new MainViewModel(host);
            var previous = host.Workflow.StartSession(SystemAnalyzer.FromProfile(host.Profile), main.SelectedGoal, monitoringReviewOnly: true);
            main.Session = previous;
            var run = main.QuickMonitor.StartBrainCommand.ExecuteAsync(null);
            await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            main.Session = null;
            ownerChanged.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(source.LastToken.IsCancellationRequested);
            Assert.Equal(1, source.Calls);
            Assert.True(main.QuickMonitor.HasResult);
            Assert.False(main.QuickMonitor.HasReviewPlan);
            Assert.Equal(BrainPressureCaptureState.ContextCancelled, main.QuickMonitor.BrainObservation!.PressureCapture!.State);
            Assert.DoesNotContain("после повторных покрытых системных опросов в ходе окна", main.QuickMonitor.DetailText);
            nativeLate.TrySetResult(Evidence(clock));
            Assert.Null(main.QuickMonitor.BrainObservation.PressureCapture.Evidence);
            Assert.Empty(host.Journal.GetAll());
#if DEV
            var dev = Assert.Single(host.DevMonitoringReceipts);
            Assert.Null(dev.Brain?.WorkloadResources);
            Assert.Null(dev.Analysis);
#endif
            main.QuickMonitor.Shutdown();
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task EarlyRepeatedPressureCapturesOnceWhileLaterWindowIsQuietAndReportsSeparateTimes()
    {
        var clock = new PressureClock();
        var source = new PressureSource(_ => Task.FromResult<WorkloadResourceEvidence?>(Evidence(clock)));
        var result = await RunCore(clock, new(true), new(source, 26100, default), i => Poll(i < 3), default, source);
        Assert.Equal(1, source.Calls);
        Assert.Equal(26100, source.Build);
        Assert.Equal(0, source.Revision); // never infer the late static profile version
        Assert.Equal(1, result.CompletedWindows);
        Assert.Equal(60, result.LastWindow!.AttemptedSamples);
        Assert.Equal(0, result.LastWindow.SkippedSamples);
        Assert.Equal(TimeSpan.FromMinutes(5), result.Elapsed);
        var p = Assert.IsType<BrainPressureCaptureResult>(result.PressureCapture);
        Assert.True(p.AttemptConsumed);
        Assert.Equal(BrainPressureCaptureState.Accepted, p.State);
        var t = Assert.IsType<BrainPressureTrigger>(p.Trigger);
        Assert.Equal(0, t.FirstSlot);
        Assert.Equal(2, t.TriggerSlot);
        Assert.Equal(3, t.CoveredPolls);
        Assert.Equal(3, t.CpuPressurePolls);
        Assert.Equal(3, t.MemoryPressurePolls);
        Assert.Equal(3, t.PressureAndPageInputPolls);
        Assert.Equal(3, t.PageInputCoveredPolls);
        Assert.Equal(96d, t.CpuPercent);
        Assert.Equal(97.4, t.RamUsedPercent);
        Assert.Equal(736d, t.AvailableMemoryMiB);
        Assert.Equal(clock.Epoch.AddSeconds(10), t.TriggeredAtUtc);
        Assert.Equal(result.LastWindow.StartedUtc, t.WindowStartedUtc);
        Assert.Equal(result.LastWindow.EndedUtc, t.WindowEndedUtc);
        var report = BrainMonitoringReport.Capture(result, null, result.LastWindow, null, clock.GetUtcNow())!;
        var workload = Assert.IsType<BrainWorkloadResourceReport>(report.WorkloadResources);
        Assert.Equal(BrainWorkloadResourceReport.ObservationScope.FollowingCoveredPressurePolls, workload.Scope);
        Assert.Equal(BrainWorkloadResourceReport.Quality.CompleteInitialCohort, workload.State);
        Assert.True(workload.StartedUtc >= t.TriggeredAtUtc && workload.EndedUtc < result.LastWindow.EndedUtc);
        var html = MonitoringHtmlReport.Build(result.LastWindow, brain: report);
        Assert.Contains("после повторных покрытых системных опросов в ходе окна", html);
        Assert.Contains("Доступно 736 МиБ", html);
        Assert.Contains("не в самом системном опросе и не обязательно в момент максимума нагрузки", html);
        Assert.Contains("private commit: 11 ГиБ", html);
        Assert.DoesNotContain("Отдельный замер после системного окна", html);
        Assert.NotNull(workload.CompactCard(null)); // useful even if late average/profile is quiet
    }

    [Theory]
    [InlineData("all-missing", 0, 0, null)]
    [InlineData("mixed", 1, 1, null)]
    [InlineData("valid-zero", 3, 0, 0d)]
    [InlineData("terminal-zero", 3, 2, 0d)]
    public async Task OptionalPageInputCoverageCannotHideRepeatedCpuRamCommitPressure(string mode, int covered, int joint, double? last)
    {
        var clock = new PressureClock();
        var source = new PressureSource(_ => Task.FromResult<WorkloadResourceEvidence?>(Evidence(clock)));
        MonitoringSample Sample(int i)
        {
            var sample = Poll(i < 3);
            if (i < 3)
                sample[MonitoringMetric.MemoryPagesInputPerSecond] = mode switch
                {
                    "valid-zero" => MetricReading.Valid(0),
                    "terminal-zero" => MetricReading.Valid(i < 2 ? 12 : 0),
                    "mixed" when i == 0 => MetricReading.Valid(12),
                    _ when i == 0 => MetricReading.Unavailable,
                    _ when i == 1 => MetricReading.Failed,
                    _ => MetricReading.Unknown,
                };
            return sample;
        }
        var result = await RunCore(clock, new(false), new(source, 26100, default), Sample, default, source);
        Assert.Equal(1, source.Calls);
        Assert.Equal(BrainPressureCaptureState.Accepted, result.PressureCapture!.State);
        var t = Assert.IsType<BrainPressureTrigger>(result.PressureCapture.Trigger);
        Assert.Equal(3, t.CoveredPolls);
        Assert.Equal(covered, t.PageInputCoveredPolls);
        Assert.Equal(joint, t.PressureAndPageInputPolls);
        Assert.Equal(last, t.PagesInputPerSecond);
        var final = Assert.IsType<MonitoringResult>(result.LastWindow);
        var report = BrainMonitoringReport.Capture(result, null, final, null, clock.GetUtcNow())!;
        var workload = Assert.IsType<BrainWorkloadResourceReport>(report.WorkloadResources);
        Assert.Equal(BrainWorkloadResourceReport.Quality.CompleteInitialCohort, workload.State);
        var html = System.Net.WebUtility.HtmlDecode(MonitoringHtmlReport.Build(final, brain: report));
        Assert.Contains($"ввод страниц измерен в {covered}/3", html);
        Assert.Contains(last is null ? "ввод страниц не измерен" : "ввод страниц 0/с", html);
        if (last is null) Assert.DoesNotContain("ввод страниц 0/с", html);
#if DEV
        // Monitoring selection alone deliberately excludes the separately opted-in workload
        // receipt. Test the privacy boundary before checking its nullable measurement fields.
        var monitoringOnly = DevShareReport.Build(null, DevShareBuildIdentity.Unknown, clock.GetUtcNow(),
            sections: DevShareSections.Monitoring, stage: DevShareStage.MonitoringCompleted,
            monitoring: final, brain: report);
        using (var omitted = JsonDocument.Parse(monitoringOnly.ToJson()))
        {
            var brainObservation = omitted.RootElement.GetProperty("brainObservation");
            Assert.False(brainObservation.TryGetProperty("workloadResources", out _));
        }
        var dev = DevShareReport.Build(null, DevShareBuildIdentity.Unknown, clock.GetUtcNow(),
            sections: DevShareSections.Monitoring | DevShareSections.WorkloadResources, stage: DevShareStage.MonitoringCompleted,
            monitoring: final, brain: report);
        using var dto = JsonDocument.Parse(dev.ToJson());
        var receipt = dto.RootElement.GetProperty("brainObservation").GetProperty("workloadResources").GetProperty("pressureTrigger");
        Assert.Equal(covered, receipt.GetProperty("pageInputCoveredPolls").GetInt32());
        Assert.Equal(joint, receipt.GetProperty("pressureAndPageInputPolls").GetInt32());
        var value = receipt.GetProperty("pagesInputPerSecond");
        if (last is double actual) Assert.Equal(actual, value.GetDouble());
        else Assert.Equal(JsonValueKind.Null, value.ValueKind);
#endif
        // A missing counter cannot be relabeled as a covered zero or as a positive joint input.
        var forged = t with { PageInputCoveredPolls = 0, PressureAndPageInputPolls = 1 };
        var bad = new BrainPressureCaptureResult(result.PressureCapture.State, true, forged,
            result.PressureCapture.SourceWindow, result.PressureCapture.Evidence,
            result.PressureCapture.RequestedUtc, result.PressureCapture.CompletedUtc);
        var altered = result.WithPressureCapture(bad);
        Assert.Equal(BrainWorkloadResourceReport.Quality.Rejected,
            BrainMonitoringReport.Capture(altered, null, final, null, clock.GetUtcNow())!.WorkloadResources!.State);
        if (mode == "terminal-zero")
        {
            // All three page-input polls are covered, and the window maximum is positive.
            // Nevertheless the terminal zero cannot be counted as a third positive joint poll.
            var impossible = t with { PressureAndPageInputPolls = 3 };
            var impossibleCapture = new BrainPressureCaptureResult(result.PressureCapture.State, true, impossible,
                result.PressureCapture.SourceWindow, result.PressureCapture.Evidence,
                result.PressureCapture.RequestedUtc, result.PressureCapture.CompletedUtc);
            Assert.Equal(BrainWorkloadResourceReport.Quality.Rejected,
                BrainMonitoringReport.Capture(result.WithPressureCapture(impossibleCapture), null, final, null,
                    clock.GetUtcNow())!.WorkloadResources!.State);
        }
    }

    [Fact]
    public async Task EarlierPressurePriorityUsesActualCohortNotQuietFinalMeanOrFixedApp()
    {
        var clock = new PressureClock();
        var source = new PressureSource(_ =>
        {
            var start = clock.GetUtcNow(); clock.Advance(TimeSpan.FromMilliseconds(2200));
            return Task.FromResult<WorkloadResourceEvidence?>(BrainObservationTests.PriorityEvidence(start, clock.GetUtcNow(), "resident"));
        });
        var result = await RunCore(clock, new(false), new(source, 26100, default), i => Poll(i < 3), default, source);
        Assert.Equal(1, source.Calls);
        Assert.Equal(BrainPressureCaptureState.Accepted, result.PressureCapture!.State);
        var final = Assert.IsType<MonitoringResult>(result.LastWindow);
        Assert.True(final.Metrics.Single(m => m.Metric == MonitoringMetric.MemoryUsedPercent).Average < 85);
        var report = BrainMonitoringReport.Capture(result, null, final, null, clock.GetUtcNow())!;
        var card = Assert.IsType<PracticalResolutionCard>(report.WorkloadPracticalCard());
        Assert.Contains("большее значение у OBS: 7 ГиБ", card.Observed);
        Assert.Contains("не тот же опрос",card.Observed);
        Assert.Contains("рабочие вкладки, удалённую сессию, запись и звук включёнными",card.Tradeoff);
        Assert.Contains("не доказанная причина",card.Tradeoff);
        Assert.Contains(card.Observed, report.WorkloadDetailLines());
        Assert.Contains(card.Observed, System.Net.WebUtility.HtmlDecode(MonitoringHtmlReport.Build(final,brain:report)));
    }

    [Theory]
    [InlineData("spike")]
    [InlineData("skipped-gap")]
    [InlineData("invalid-gap")]
    [InlineData("mixed-nonrepeated")]
    [InlineData("pages-only")]
    public async Task OneSpikeOrMissingCoveredSequenceCannotStartTheRead(string scenario)
    {
        var clock = new PressureClock();
        var source = new PressureSource(_ => throw new InvalidOperationException("No pressure capture expected."));
        MonitoringSample? Sample(int i)
        {
            if (scenario == "skipped-gap" && i == 1) return null;
            if (scenario == "invalid-gap" && i == 1) return Poll(true, invalid: true);
            if (scenario == "pages-only")
            { var s = Poll(false); s[MonitoringMetric.MemoryPagesInputPerSecond] = MetricReading.Valid(50); return s; }
            if (scenario == "mixed-nonrepeated" && i < 3)
            {
                var s = Poll(false);
                // one high CPU, one memory, then quiet: neither repeated/current.
                if (i == 0) s[MonitoringMetric.CpuPercent] = MetricReading.Valid(99);
                if (i == 1) s[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(98);
                return s;
            }
            return Poll(scenario == "spike" ? i == 0 : i is 0 or 2);
        }
        var result = await RunCore(clock, new(false), new(source, 26100, default), Sample, default);
        Assert.Equal(0, source.Calls);
        Assert.False(result.PressureCapture!.AttemptConsumed);
        Assert.Equal(BrainPressureCaptureState.NotTriggered, result.PressureCapture.State);
    }

    [Fact]
    public async Task PersistentPressureDoesNotRecaptureInLaterPolls()
    {
        var clock = new PressureClock();
        var source = new PressureSource(_ => Task.FromResult<WorkloadResourceEvidence?>(Evidence(clock)));
        var result = await RunCore(clock, new(true), new(source, 26100, default), _ => Poll(true), default, source);
        Assert.Equal(1, source.Calls);
        Assert.Equal(BrainPressureCaptureState.Accepted, result.PressureCapture!.State);
        Assert.Equal(60, result.LastWindow!.AttemptedSamples);
    }

    [Fact]
    public async Task EarlierConfirmedTriggerWindowSurvivesExtensionWithoutSecondCaptureOrFinalWindowAttribution()
    {
        var clock = new PressureClock();
        var source = new PressureSource(_ => Task.FromResult<WorkloadResourceEvidence?>(Evidence(clock)));
        MonitoringSample Sample(int i)
        {
            if (i < 3 || i >= 60) return Poll(true);
            var s = Poll(false);
            s[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(new[] { 57d, 62, 69, 75, 79 }[i / 12]);
            return s;
        }
        var result = await RunCore(clock, new(true), new(source, 26100, default), i => Sample(i), default, source);
        Assert.Equal(2, result.CompletedWindows);
        Assert.Equal(1, source.Calls);
        var pressure = result.PressureCapture!;
        Assert.Equal(BrainPressureCaptureState.Accepted, pressure.State);
        Assert.Equal(clock.Epoch, pressure.Trigger!.WindowStartedUtc);
        Assert.Equal(clock.Epoch.AddMinutes(5), pressure.Trigger.WindowEndedUtc);
        Assert.Equal(clock.Epoch.AddMinutes(5), result.LastWindow!.StartedUtc);
        var report = BrainMonitoringReport.Capture(result, null, result.LastWindow, null, clock.GetUtcNow())!;
        Assert.Equal(BrainWorkloadResourceReport.ObservationScope.FollowingCoveredPressurePolls, report.WorkloadResources!.Scope);
        Assert.True(report.WorkloadResources.EndedUtc < report.FinalWindowStartedUtc);
        Assert.Equal(result.LastWindow.StartedUtc, report.FinalWindowStartedUtc);
        Assert.Equal(2, report.CompletedWindows);

        // A terminal owner/consent loss must hide only pressure resources. Retained
        // earlier-vs-final event scope stays bound to the exact original observation.
        var final = result.LastWindow;
        var earlierAt = final.StartedUtc.AddSeconds(-10);
        ReliabilityResult Events(DateTimeOffset start, int during) => new(final.EndedUtc, start, final.EndedUtc,
            Enum.GetValues<ReliabilitySource>().Select(s => new ReliabilitySourceSummary(s, ReliabilityQueryState.CompleteRetained,
                s == ReliabilitySource.Hardware ? [new(17, 1, 1, during, earlierAt)] : [])).ToArray());
        var pair = new BrainReliabilityResult(Events(final.StartedUtc, 0), Events(result.OverallStartedUtc!.Value, 1));
        var retained = BrainReliabilitySummary.Project(result, pair, clock.GetUtcNow());
        var excluded = BrainMonitoringReport.Capture(result, retained, final, pair.LastWindow, clock.GetUtcNow(), includePressureResources: false)!;
        Assert.Null(excluded.WorkloadResources);
        Assert.Equal(BrainReliabilityCoverage.CompleteRetained, excluded.RetainedEvents!.Coverage);
        Assert.Equal(1, Assert.Single(excluded.RetainedEvents.Earlier!).EarlierRecords);
    }

    [Fact]
    public async Task UncooperativeLateProviderCannotHoldThePollOrReturnAfterAcceptedWindow()
    {
        var clock = new PressureClock();
        var late = new TaskCompletionSource<WorkloadResourceEvidence?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new PressureSource(_ => late.Task);
        var run = RunCore(clock, new(true), new(source, 26100, default), _ => Poll(true), default, source, completeProbeInFakeTime: false);
        var result = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(late.Task.IsCompleted);
        Assert.Equal(1, source.Calls);
        Assert.Equal(60, result.LastWindow!.AttemptedSamples);
        Assert.Equal(0, result.LastWindow.SkippedSamples);
        Assert.Equal(BrainPressureCaptureState.LateDiscarded, result.PressureCapture!.State);
        Assert.True(result.PressureCapture.AttemptConsumed);
        Assert.Null(result.PressureCapture.Evidence);
        var report = BrainMonitoringReport.Capture(result, null, result.LastWindow, null, clock.GetUtcNow())!;
        Assert.Equal(BrainWorkloadResourceReport.Quality.BudgetExceeded, report.WorkloadResources!.State);
        Assert.Null(report.WorkloadResources.Groups);
        late.TrySetResult(Evidence(clock));
        Assert.Null(result.PressureCapture.Evidence);
        Assert.Null(report.WorkloadResources.Groups);
    }

    [Theory]
    [InlineData("owner-change")]
    [InlineData("run-cancel")]
    [InlineData("clock-invalid")]
    [InlineData("bad-source-time")]
    public async Task ChangeOrInvalidTimeFailsClosedAndNoNewAttempt(string scenario)
    {
        var clock = new PressureClock();
        using var owner = new CancellationTokenSource();
        using var runToken = new CancellationTokenSource();
        var pending = new TaskCompletionSource<WorkloadResourceEvidence?>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool pendingMode = scenario is "owner-change" or "run-cancel";
        var source = new PressureSource(_ => pendingMode ? pending.Task : Task.FromResult<WorkloadResourceEvidence?>(Evidence(clock, scenario == "bad-source-time")));
        Task Change()
        {
            if (scenario == "owner-change") owner.Cancel();
            if (scenario == "run-cancel") runToken.Cancel();
            if (scenario == "clock-invalid") clock.JumpWall(TimeSpan.FromMinutes(2));
            return Task.CompletedTask;
        }
        var result = await RunCore(clock, new(false), new(source, 26100, owner.Token), _ => Poll(true), runToken.Token,
            source, !pendingMode, Change).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, source.Calls);
        Assert.True(result.PressureCapture!.AttemptConsumed);
        Assert.Null(result.PressureCapture.Evidence);
        if (scenario == "bad-source-time") Assert.Equal(BrainPressureCaptureState.Unavailable, result.PressureCapture.State);
        else Assert.Equal(BrainPressureCaptureState.ContextCancelled, result.PressureCapture.State);
        if (pendingMode) pending.TrySetResult(Evidence(clock));
        Assert.Null(result.PressureCapture.Evidence);
    }

    [Fact]
    public async Task LateInFirstWindowHighPollsDoNotCarryAcrossWindowBoundary()
    {
        var clock = new PressureClock();
        var source = new PressureSource(_ => throw new InvalidOperationException("No pressure capture expected."));
        MonitoringSample Sample(int i)
        {
            var s = Poll(i is 58 or 59 or 60);
            if (i < 58)
                s[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(new[] { 57d, 62, 69, 75, 79 }[i / 12]);
            return s;
        }
        var result = await RunCore(clock, new(true), new(source, 26100, default), i => Sample(i), default);
        Assert.True(result.CompletedWindows >= 2); // first rising trend justifies extension
        Assert.Equal(0, source.Calls);
        Assert.False(result.PressureCapture!.AttemptConsumed);
    }
}
