using Opti.ViewModels;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class BrainPersistentPressureTests
{
    private const string Detail = "Повышенное среднее повторилось в двух соседних пятиминутных окнах одного наблюдения";
    private sealed class Clock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddYears(55).AddTicks(GetTimestamp());
        internal void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
        internal Task Delay(TimeSpan by, CancellationToken token) { token.ThrowIfCancellationRequested(); Advance(by); return Task.CompletedTask; }
    }

    private static MonitoringSample Sample(int slot, double cpu, bool missing)
    {
        var r = MonitoringSample.Unknown();
        r[MonitoringMetric.CpuPercent] = missing ? MetricReading.Unknown : MetricReading.Valid(cpu);
        r[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(new[]{57d,62,69,75,79}[slot / 12]);
        r[MonitoringMetric.CommitUsedPercent] = MetricReading.Valid(55);
        r[MonitoringMetric.MemoryPagesInputPerSecond] = MetricReading.Valid(0);
        r[MonitoringMetric.DiskReadOperationsPerSecond] = MetricReading.Valid(0);
        return r;
    }

    private static Task<BrainObservationResult> Run(Clock clock, BrainObservationBudget budget,
        double previousCpu = 90, bool missingPrevious = false, TimeSpan? gap = null,
        CancellationToken token = default, IProgress<BrainObservationProgress>? progress = null)
    {
        int windows = 0;
        return new BrainObservationRunner(clock).RunAsync(budget, (p, ct) =>
        {
            int window = windows++, slot = 0;
            if (window == 1 && gap is { } elapsed) clock.Advance(elapsed);
            return new MonitoringRunner(clock, clock.Delay).RunAsync(MonitoringDuration.Minutes5,
                () =>
                {
                    int i=slot++;
                    var sample=Sample(i,window==0?previousCpu:96,missingPrevious&&window==0&&i<13);
                    // A qualified memory-pressure second window ends the run; otherwise the real
                    // planner may legitimately take a third window and find a new valid pair.
                    if(missingPrevious&&window==1) sample[MonitoringMetric.MemoryUsedPercent]=MetricReading.Valid(94);
                    return Task.FromResult(sample);
                }, p, ct);
        }, progress, token);
    }

    [Theory]
    [InlineData("positive")]
    [InlineData("not-repeated")]
    [InlineData("coverage-gap")]
    [InlineData("handoff-gap")]
    [InlineData("single-window")]
    public async Task OnlyExactAdjacentQualifiedPairEnrichesExistingCard(string scenario)
    {
        var clock = new Clock();
        // Both normal windows have an emerging RAM trend below the pressure threshold;
        // the actual planner approves the second window to verify that trend.
        var outcome = await Run(clock, new(scenario != "single-window"), scenario == "not-repeated" ? 70 : 90,
            missingPrevious: scenario == "coverage-gap", gap: scenario == "handoff-gap" ? TimeSpan.FromSeconds(6) : null);
        var final = Assert.IsType<MonitoringResult>(outcome.LastWindow);
        var report = Assert.IsType<BrainMonitoringReport>(BrainMonitoringReport.Capture(outcome,null,final,null,clock.GetUtcNow()));
        var basic = PracticalMonitoringResolution.Project(final);
        var cards = PracticalMonitoringResolution.Project(final,brain:report);
        Assert.Equal(basic.Select(c=>c.Title),cards.Select(c=>c.Title));
        bool qualified = scenario == "positive";
        Assert.Equal(qualified,cards.Any(c=>c.Observed.Contains(Detail,StringComparison.Ordinal)));
        if (qualified)
        {
            var cpu = Assert.Single(cards,c=>c.Title=="Игра и запись: нагрузка CPU");
            Assert.Contains("CPU: 90 → 96 %",cpu.Observed);
            Assert.Contains("охват 60/60 и 60/60",cpu.Observed);
            Assert.Contains("не непрерывная нагрузка или доказанная деградация",cpu.Observed);
            Assert.Equal("CPU: повышено в обоих окнах",cpu.BriefObserved);
            Assert.Equal(Assert.Single(basic,c=>c.Title==cpu.Title).NextTest,cpu.NextTest);
            Assert.Contains(Detail,System.Net.WebUtility.HtmlDecode(MonitoringHtmlReport.Build(final,brain:report)));
            Assert.DoesNotContain(Detail,System.Net.WebUtility.HtmlDecode(MonitoringHtmlReport.Build(final with { },brain:report)));
            Assert.DoesNotContain(PracticalMonitoringResolution.Project(final,brain:report.DiscardPersistentPressure()),c=>c.Observed.Contains(Detail));
            Assert.DoesNotContain(PracticalMonitoringResolution.Project(final,includeGenericResourceChoices:false,brain:report),c=>c.Observed.Contains(Detail));
            // A current stability event outranks all resource suggestions. A different
            // reliability object also cannot receive the exact historical receipt.
            var events=new ReliabilityResult(final.EndedUtc,final.StartedUtc,final.EndedUtc,
                [new(ReliabilitySource.Hardware,ReliabilityQueryState.CompleteRetained,[new(17,1,1,1,final.EndedUtc)])]);
            var stable=BrainMonitoringReport.Capture(outcome,null,final,events,clock.GetUtcNow());
            Assert.DoesNotContain(PracticalMonitoringResolution.Project(final,events,brain:stable),c=>c.Observed.Contains(Detail));
            Assert.DoesNotContain(PracticalMonitoringResolution.Project(final,events,brain:report),c=>c.Observed.Contains(Detail));
        }
        else Assert.DoesNotContain(Detail,System.Net.WebUtility.HtmlDecode(MonitoringHtmlReport.Build(final,brain:report)));
    }

    private sealed class HomeBrain(Clock clock) : IBrainMonitoringService
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal BrainObservationResult? Outcome;
        public Task<MonitoringResult> RunAsync(MonitoringDuration duration,IProgress<MonitoringProgress>? progress=null,CancellationToken cancellationToken=default) =>
            throw new InvalidOperationException("Only actual Brain command expected.");
        public async Task<BrainObservationResult> RunBrainAsync(BrainObservationBudget budget,IProgress<BrainObservationProgress>? progress=null,CancellationToken cancellationToken=default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(5),cancellationToken);
            return Outcome=await Run(clock,budget,token:cancellationToken,progress:progress);
        }
    }

    [Theory]
    [InlineData("current")]
    [InlineData("roundtrip")]
    [InlineData("terminal-drift")]
    public async Task ActualHomeButtonAndHtmlUseSameOwnedPairWithoutWritingSettings(string scenario)
    {
        string dir=Directory.CreateTempSubdirectory("opti-persistent-pressure-").FullName;
        try
        {
            var clock=new Clock(); var service=new HomeBrain(clock);
            var host=new ViewModelTests.FakeServices(dir,"desktop-rtx",_=>16)
                { SystemMonitoring=service,MonitoringClock=clock };
            var main=new MainViewModel(host);
            bool ownerCurrent=scenario=="current";
            if(scenario=="terminal-drift") main.QuickMonitor.PropertyChanged+=(_,e)=>
            {
                if(e.PropertyName==nameof(main.QuickMonitor.ResultText) && main.QuickMonitor.HasResult)
                { var original=main.Session;main.Session=new TuneSession();main.Session=original; }
            };
            var primary=main.Home.PrimaryAction;
            Assert.NotNull(primary);
            Assert.True(main.Home.ExecutePrimaryCommand.CanExecute(primary));
            var task=main.Home.ExecutePrimaryCommand.ExecuteAsync(primary);
            await service.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (scenario=="roundtrip") { main.Session=new TuneSession();main.Session=null; }
            service.Release.TrySetResult();
            await task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(main.QuickMonitor.HasResult);
            Assert.Equal(2,service.Outcome!.CompletedWindows);
            Assert.Equal(ownerCurrent,main.QuickMonitor.BrainResolutionCards.Any(c=>c.Observed.Contains(Detail)));
            if(ownerCurrent) Assert.Contains(main.QuickMonitor.HomeBriefCards,c=>c.BriefObserved=="CPU: повышено в обоих окнах");
            await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
            var html=System.Net.WebUtility.HtmlDecode(File.ReadAllText(Assert.Single(host.Opened)));
            Assert.Equal(ownerCurrent,html.Contains(Detail));
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
            main.QuickMonitor.Shutdown();
        }
        finally { Directory.Delete(dir,true); }
    }
}
