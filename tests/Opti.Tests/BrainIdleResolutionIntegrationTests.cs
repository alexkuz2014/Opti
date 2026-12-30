using System.Net;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Tests;

public sealed class BrainIdleResolutionIntegrationTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        public override long GetTimestamp()=>_ticks;
        public override DateTimeOffset GetUtcNow()=>new DateTimeOffset(2031,3,4,0,0,0,TimeSpan.Zero).AddTicks(_ticks);
        internal Task Delay(TimeSpan span,CancellationToken token){token.ThrowIfCancellationRequested();_ticks+=span.Ticks;return Task.CompletedTask;}
    }
    private static MonitoringSample Sample(IdleInputReading input,bool high,bool latencyOnly=false)
    {
        var s=MonitoringSample.Unknown();
        s.InputActivity=input;s.PowerSource=PowerSourceReading.Ac;
        s[MonitoringMetric.CpuPercent]=MetricReading.Valid(high?60:5);
        s[MonitoringMetric.MemoryUsedPercent]=MetricReading.Valid(80);
        s[MonitoringMetric.MemoryAvailableMiB]=MetricReading.Valid(736);
        s[MonitoringMetric.CommitUsedPercent]=MetricReading.Valid(high?95:50);
        s[MonitoringMetric.DiskQueueLength]=MetricReading.Valid(high||latencyOnly?2:0);
        s[MonitoringMetric.DiskReadOperationsPerSecond]=MetricReading.Valid(high?5:0);
        s[MonitoringMetric.DiskWriteOperationsPerSecond]=MetricReading.Valid(0);
        s[MonitoringMetric.DiskAverageReadLatencyMilliseconds]=MetricReading.Valid(high||latencyOnly?30:0);
        s[MonitoringMetric.NetworkReceivedBytesPerSecond]=MetricReading.Valid(300);
        s[MonitoringMetric.NetworkSentBytesPerSecond]=MetricReading.Valid(200);
        return s;
    }
    private static Task<MonitoringResult> Window(Clock clock,Func<int,MonitoringSample> sample)
    {
        int i=-1;
        return new MonitoringRunner(clock,clock.Delay).RunAsync(MonitoringDuration.Minutes5,
            ()=>Task.FromResult(sample(++i)),null,default);
    }

    [Fact]
    public async Task ActualAcceptedIdlePressureProducesThreeBoundedDiagnosticCards()
    {
        var result=await Window(new Clock(),_=>Sample(IdleInputReading.Idle,true));
        var assessment=IdleHardwareTrendEvidence.Assess(result);
        var cards=BrainIdleResolution.Project(assessment);
        Assert.Equal(3,cards.Count);
        Assert.Equal(new[]{"Давление памяти в простое","Задержка накопителей в простое","Фоновая загрузка процессора"},cards.Select(c=>c.Title));
        Assert.Contains("Не менее 90% лимита выделенной памяти в 60 соседних опросах без недавнего локального ввода Windows",cards[0].Observed);
        Assert.Contains("736 МиБ (60/60)",cards[0].Observed);
        Assert.Contains("Лимит учитывает ОЗУ и файл подкачки; это не процент занятой ОЗУ",cards[0].CheckResult);
        Assert.Contains("Причина и активность подкачки не установлены",cards[0].CheckResult);
        Assert.Contains("Диспетчер задач → Подробности",cards[0].NextTest);
        Assert.Contains("Commit size",cards[0].NextTest);
        Assert.Contains("Файл подкачки и приложения не менялись",cards[0].Tradeoff);
        Assert.Contains("конкретный SSD и процесс ещё не установлены",cards[1].CheckResult);
        Assert.Contains("не доказательство вируса",cards[2].CheckResult);
        Assert.Contains("Ни один процесс не остановлен",cards[2].Tradeoff);
        Assert.False(assessment.CanAuthorizeAction);
        Assert.Equal(cards[0].Observed,BrainIdleResolution.CompactSummary(assessment));
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("unknown")]
    [InlineData("latency-only")]
    [InlineData("active")]
    [InlineData("isolated")]
    public async Task NoCardForUnqualifiedIdleOrLatencyOnly(string mode)
    {
        var result=await Window(new Clock(),i=>mode switch
        {
            "partial"=>Sample(i<20?IdleInputReading.Unknown:IdleInputReading.Idle,true),
            "unknown"=>Sample(IdleInputReading.Unknown,true),
            "latency-only"=>Sample(IdleInputReading.Idle,false,true),
            "active"=>Sample(IdleInputReading.Active,true),
            _=>Sample(IdleInputReading.Idle,i%3==0), // isolated high polls never form a sustained run
        });
        var assessment=IdleHardwareTrendEvidence.Assess(result);
        Assert.Empty(BrainIdleResolution.Project(assessment));
        Assert.Null(BrainIdleResolution.CompactSummary(assessment));
        Assert.False(assessment.CanAuthorizeAction);
    }

    private static BrainObservationResult Observation(IReadOnlyList<MonitoringResult> windows,BrainIdleHardwareTrendSummary? aggregate)
    {
        var final=windows[^1];
        return new(BrainObservationReason.BudgetReached,windows.Count,TimeSpan.FromMinutes(5*windows.Count),
            final,windows.Take(windows.Count-1).TakeLast(3).ToArray(),true,windows[0].StartedUtc,final.EndedUtc,
            overallIdleHardwareTrend:aggregate);
    }

    [Fact]
    public async Task BoundSixtyMinuteReportKeepsRelativeBucketsAndNeverJoinsAcrossWindows()
    {
        var clock=new Clock();var windows=new List<MonitoringResult>();
        for(int i=0;i<12;i++)
            windows.Add(await Window(clock,_=>Sample(IdleInputReading.Idle,true)));
        var aggregate=Assert.IsType<BrainIdleHardwareTrendSummary>(IdleHardwareTrendEvidence.Combine(windows,clock.GetUtcNow()));
        var final=windows[^1];var observation=Observation(windows,aggregate);
        var report=Assert.IsType<BrainMonitoringReport>(BrainMonitoringReport.Capture(observation,null,final,null,final.EndedUtc));
        Assert.Equal(BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds,report.Quality);
        var trend=Assert.IsType<IdleHardwareTrendSummary>(report.IdleTrend!.Summary);
        Assert.Equal(60,trend.Minutes.Count);Assert.Equal(720,trend.IdleSlots);Assert.Equal(60,trend.LongestIdleHighCpuRun);
        var html=WebUtility.HtmlDecode(MonitoringHtmlReport.Build(final,brain:report));
        var sectionStart=html.IndexOf("<h3>Нагрузка и локальный ввод Windows</h3>",StringComparison.Ordinal);
        Assert.True(sectionStart>=0);
        var section=html[sectionStart..html.IndexOf("</table>",sectionStart,StringComparison.Ordinal)];
        Assert.Contains("Относительная минута",section);Assert.Contains("<td>1</td>",section);Assert.Contains("<td>60</td>",section);
        Assert.DoesNotContain("UTC",section);Assert.DoesNotContain("PID",section);Assert.DoesNotContain("InputTick",section,StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Простой / активность / неизвестно",section);
        Assert.Contains("Минуты между отдельными окнами не включены",html);
    }

    [Fact]
    public async Task PublicRawSummaryCannotManufactureAQualifiedAssessment()
    {
        Assert.Empty(typeof(IdleHardwareTrendAssessment).GetConstructors());
        Assert.Empty(typeof(BrainIdleHardwareTrendSummary).GetConstructors());
        var result=await Window(new Clock(),_=>Sample(IdleInputReading.Idle,true));
        var raw=result.IdleHardwareTrend! with {LongestIdleHighCpuRun=61};
        var forged=IdleHardwareTrendEvidence.Assess(result with{IdleHardwareTrend=raw});
        Assert.Equal(IdleHardwareTrendCoverage.Invalid,forged.Coverage);
        Assert.Null(forged.Summary);Assert.Empty(BrainIdleResolution.Project(forged));
        Assert.False(forged.CanAuthorizeAction);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnrelatedOverallReceiptCannotReplaceExactFinalWindow(bool replaceFinal)
    {
        var clock=new Clock();var windows=new[]{
            await Window(clock,_=>Sample(IdleInputReading.Idle,true)),
            await Window(clock,_=>Sample(IdleInputReading.Active,false))};
        var alternate=new[]{windows[0] with {},replaceFinal?(windows[1] with {}):windows[1]};
        var unrelated=Assert.IsType<BrainIdleHardwareTrendSummary>(IdleHardwareTrendEvidence.Combine(alternate,clock.GetUtcNow()));
        var observation=Observation(windows,unrelated);var final=windows[^1];
        var report=Assert.IsType<BrainMonitoringReport>(BrainMonitoringReport.Capture(observation,null,final,null,final.EndedUtc));
        var trend=Assert.IsType<IdleHardwareTrendSummary>(report.IdleTrend!.Summary);
        Assert.Equal(5,trend.Minutes.Count);Assert.Equal(0,trend.IdleSlots);
        Assert.Empty(BrainIdleResolution.Project(report.IdleTrend));
    }
}
