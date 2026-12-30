using System.Text.Json;
using Opti.Native;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Tests;

/// <summary>Presentation only: compact Home text must not mint findings, alter full guidance or identify an app by name alone.</summary>
public sealed class CompactBrainCardTests
{
    private static readonly DateTimeOffset End = new(2031, 3, 5, 10, 0, 0, TimeSpan.Zero);
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        public override long GetTimestamp()=>_ticks;
        public override DateTimeOffset GetUtcNow()=>End.AddMinutes(-5).AddTicks(_ticks);
        internal Task Delay(TimeSpan t, CancellationToken c){c.ThrowIfCancellationRequested();_ticks+=t.Ticks;return Task.CompletedTask;}
    }
    private static async Task<MonitoringResult> Window(bool high=true)
    {
        var clock=new Clock();
        return await new MonitoringRunner(clock,clock.Delay).RunAsync(MonitoringDuration.Minutes5,()=>
        {
            var s=MonitoringSample.Unknown();
            s.InputActivity=IdleInputReading.Idle;s.PowerSource=PowerSourceReading.Ac;
            s[MonitoringMetric.CpuPercent]=MetricReading.Valid(high?92:10);
            s[MonitoringMetric.MemoryUsedPercent]=MetricReading.Valid(high?94:20);
            s[MonitoringMetric.CommitUsedPercent]=MetricReading.Valid(high?95:30);
            s[MonitoringMetric.MemoryAvailableMiB]=MetricReading.Valid(736);
            s[MonitoringMetric.MemoryPagesInputPerSecond]=MetricReading.Valid(high?24:0);
            s[MonitoringMetric.DiskQueueLength]=MetricReading.Valid(high?2:0);
            s[MonitoringMetric.DiskReadOperationsPerSecond]=MetricReading.Valid(high?5:0);
            s[MonitoringMetric.DiskWriteOperationsPerSecond]=MetricReading.Valid(0);
            s[MonitoringMetric.DiskAverageReadLatencyMilliseconds]=MetricReading.Valid(high?30:0);
            s[MonitoringMetric.DiskAverageWriteLatencyMilliseconds]=MetricReading.Valid(0);
            return Task.FromResult(s);
        },null,default);
    }
    private static void Short(PracticalResolutionCard c)
    {
        Assert.False(string.IsNullOrWhiteSpace(c.CompactNextStep));
        Assert.InRange(c.CompactNextStep!.Length,1,100); // no run-time clipping; source projection design budget
        Assert.False(string.IsNullOrWhiteSpace(c.Observed));
        Assert.False(string.IsNullOrWhiteSpace(c.NextTest));
        Assert.False(string.IsNullOrWhiteSpace(c.CheckResult));
        Assert.False(string.IsNullOrWhiteSpace(c.Tradeoff));
    }
    [Fact]
    public async Task ActualAcceptedIdleCardsKeepTypedFactsOriginalIdentityAndFullDetail()
    {
        var w=await Window();var assessed=IdleHardwareTrendEvidence.Assess(w,w.EndedUtc);
        var cards=BrainIdleResolution.Project(assessed);
        Assert.Equal(new[]{"Давление памяти в простое","Задержка накопителей в простое","Фоновая загрузка процессора"},cards.Select(c=>c.Title));
        Assert.All(cards,Short);
        Assert.Equal(new[]{"≥90% лимита выделяемой памяти","≥20 мс","ЦП ≥40%"},cards.Select(c=>c.BriefObserved));
        Assert.DoesNotContain("BriefObserved",JsonSerializer.Serialize(cards));
        Assert.Equal(cards[0].BriefObserved,(cards[0] with { Observed="Дополнено измерением" }).BriefObserved);
        Assert.Contains("≥90% лимита памяти Windows, 60 опросов",cards[0].CompactNextStep!);
        Assert.Contains("736 МиБ (60/60)",cards[0].Observed);
        Assert.Contains("не процент занятой ОЗУ",cards[0].CheckResult);
        Assert.Contains("≥20 мс; 60 опросов",cards[1].CompactNextStep!);
        Assert.Contains("конкретный SSD и процесс ещё не установлены",cards[1].CheckResult);
        Assert.Contains("ЦП ≥40%, 60 опросов",cards[2].CompactNextStep!);
        Assert.Contains("не доказательство вируса",cards[2].CheckResult);
        Assert.False(assessed.CanAuthorizeAction);
        var quiet=await Window(false);
        Assert.Empty(BrainIdleResolution.Project(IdleHardwareTrendEvidence.Assess(quiet,quiet.EndedUtc)));
    }
    [Fact]
    public async Task GenericCardsOnlyAfterActualCoveredDecisionAndNoCompactReportField()
    {
        var w=await Window();var cards=PracticalMonitoringResolution.Project(w);
        Assert.InRange(cards.Count,2,4);Assert.All(cards,Short);
        Assert.All(cards,c=>Assert.Null(c.BriefObserved));
        Assert.Contains(cards,c=>c.CompactNextStep!.Contains("Если используете Chrome",StringComparison.Ordinal));
        Assert.Contains(cards,c=>c.CompactNextStep!.Contains("Если работает OBS",StringComparison.Ordinal));
        var json=JsonSerializer.Serialize(cards);
        Assert.DoesNotContain("CompactNextStep",json);
        Assert.Contains("NextTest",json);Assert.Contains("CheckResult",json);Assert.Contains("Tradeoff",json);
        var untyped=new PracticalResolutionCard("Тема","Наблюдение","Действие","Проверка","Граница");
        Assert.Null(untyped.BriefObserved);Assert.Null((untyped with { Title="Давление памяти в простое" }).BriefObserved);
        Assert.Null(untyped.CompactNextStep);Assert.Null((untyped with { Title="Давление памяти в простое" }).CompactNextStep);
        Assert.Empty(PracticalMonitoringResolution.Project(await Window(false)));
        Assert.Empty(PracticalMonitoringResolution.Project(w with {Cancelled=true}));
    }
    [Fact]
    public async Task RetainedStabilityCardDoesNotMaskRequiredReview()
    {
        var w=await Window();
        var events=new ReliabilityResult(w.EndedUtc,w.StartedUtc,w.EndedUtc,[new ReliabilitySourceSummary(
            ReliabilitySource.Hardware,ReliabilityQueryState.CompleteRetained,[new(17,1,1,1,w.EndedUtc)])]);
        var card=Assert.Single(PracticalMonitoringResolution.Project(w,events));
        Assert.Equal("Сначала стабильность",card.Title);Short(card);
        Assert.Contains("до изменения настроек",card.CompactNextStep!);
        Assert.Contains("причина не установлена",card.Observed);
    }
    [Fact]
    public async Task MissingProcessMeasurementLeavesCompactFallbackNull()
    {
        var w=await Window(); var requested=w.EndedUtc.AddSeconds(35);var start=requested.AddSeconds(1);var end=start.AddSeconds(3);
        var coverage=new IdleProcessCoverage(5,2,1,0,0,0,0,0,0,Enum.GetValues<WorkloadPairOutcome>().Select(o=>new WorkloadResourcePairCount(o,o switch
            {WorkloadPairOutcome.Paired=>1,WorkloadPairOutcome.AccessDenied=>1,WorkloadPairOutcome.LimitSkipped=>3,_=>0})).ToArray());
        var evidence=new IdleProcessAttributionEvidence(WorkloadResourceState.Partial,start,end,3000,true,true,4,coverage,[]);
        var result=Assert.IsType<BrainIdleProcessResolution>(BrainIdleProcessResolution.Capture(evidence,w,requested,end.AddSeconds(1)));
        Assert.NotEmpty(result.Cards());
        Assert.All(result.Cards(true),card=>{Assert.Null(card.CompactNextStep);Assert.Contains("Нет подтверждённых показаний",card.Observed);Assert.NotEmpty(card.NextTest);});
        Assert.False(result.CanAuthorizeProcessAction);
    }
    private static IdleProcessCoverage CompleteCoverage()=>new(4,4,4,4,4,4,4,4,4,
        Enum.GetValues<WorkloadPairOutcome>().Select(o=>new WorkloadResourcePairCount(o,o==WorkloadPairOutcome.Paired?4:0)).ToArray());
    private static IdleProcessAttributionRow Row(string name,IdleProcessRoleHint role)=>new(1,name,role,
        IdleProcessPathCategory.UserTempText,IdleProcessSignerCategory.Unknown,2000,12.5,new(500*1048576L,512*1048576L),new(250*1048576L,256*1048576L),30*1048576L,40*1048576L,1,1,1,1);
    private static BrainIdleProcessResolution? Capture(MonitoringResult w,IdleProcessAttributionRow row)
    {
        var requested=w.EndedUtc.AddSeconds(35);var start=requested.AddSeconds(1);var end=start.AddSeconds(3);
        var evidence=new IdleProcessAttributionEvidence(WorkloadResourceState.CompleteInitialCohort,start,end,3000,true,false,4,CompleteCoverage(),[row]);
        return BrainIdleProcessResolution.Capture(evidence,w,requested,end.AddSeconds(1));
    }
    [Theory]
    [InlineData("steam.exe",IdleProcessRoleHint.SteamNameMatch,true)]
    [InlineData("unrelated.exe",IdleProcessRoleHint.SteamNameMatch,false)]
    public async Task ProcessCompactActionConditionalAndRedactedByDefault(string name,IdleProcessRoleHint role,bool named)
    {
        var w=await Window();var result=Assert.IsType<BrainIdleProcessResolution>(Capture(w,Row(name,role)));
        Assert.False(result.CanAuthorizeProcessAction||result.CauseEstablished||result.PhysicalDiskAttribution);
        var transfer=Assert.Single(result.CategorizedCards(true).Where(c=>c.Category==BrainIdleProcessResolution.PressureCategory.Transfer)).Card;
        Short(transfer);Assert.Equal(named,transfer.CompactNextStep!.Contains("Если это Steam",StringComparison.Ordinal));
        var redacted=Assert.Single(result.CategorizedCards().Where(c=>c.Category==BrainIdleProcessResolution.PressureCategory.Transfer)).Card;
        Short(redacted);Assert.DoesNotContain("Steam",redacted.CompactNextStep!);Assert.DoesNotContain(name,JsonSerializer.Serialize(redacted));
        Assert.Contains("не конкретный SSD",transfer.Observed);Assert.Contains("не доказанная причина",transfer.Tradeoff);
        Assert.DoesNotContain("CompactNextStep",JsonSerializer.Serialize(transfer));
    }
}
