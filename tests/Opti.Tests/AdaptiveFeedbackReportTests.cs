using System.Net;
using System.Text;
using System.Text.Json;
using Opti.Fixes.Services;
using Opti.Core.Fixes;
using Opti.Workflow.Dev;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class AdaptiveFeedbackReportTests
{
    private static readonly DateTimeOffset Start=new(2031,1,1,12,0,0,TimeSpan.Zero), End=Start.AddMinutes(2);
    private static readonly AdaptiveSettingCheck Good=new(AdaptiveSettingKind.GameMode,new(GameModeEnabled:false),new(GameModeEnabled:true),
        new(GameModeEnabled:true),AdaptiveSettingApplyState.ConfirmedWrite,AdaptiveSettingReadbackState.Desired);
    private static AdaptiveRecheckReceipt Receipt(AdaptiveRecheckState state=AdaptiveRecheckState.VerifiedSettingsOnly,
        AdaptiveRecheckReason reason=AdaptiveRecheckReason.None,AdaptiveSettingCheck[]? rows=null,bool warning=false,DateTimeOffset? checkedAt=null)
        =>new(state,reason,Start,checkedAt??End,rows??[Good],warning);
    private static AdaptiveFeedbackReport GoodReport()=>Assert.IsType<AdaptiveFeedbackReport>(AdaptiveFeedbackReport.Capture(Receipt()));

    [Fact]
    public void ActualTypedSettingsNeverBecomeFrameGainOrLearnedProfile()
    {
        var report=GoodReport();
        Assert.True(report.ReceiptAccepted);Assert.False(report.RequiresReview);
        Assert.Equal(1,report.ConfirmedWrites);Assert.Equal(1,report.ConfirmedAtRecheck);
        Assert.Equal(AdaptivePerformanceTrialState.NativeTargetCaptureUnavailable,report.PerformanceTrialState);
        Assert.False(report.CanClaimPerformanceEffect);Assert.False(report.PerformanceProfileRetained);
        Assert.False(report.CanApplyAutomatically);Assert.False(report.CanRollbackAutomatically);
        Assert.Equal(PersonalTuneMemoryDisposition.NotRetainedNativeTargetCaptureUnavailable,report.MemoryDisposition);
        Assert.Contains("профиль производительности не сохранён",report.MemoryText);
        Assert.Contains("Игровой режим Windows",report.SettingsText);
        Assert.Contains("подтверждено",report.SettingsText,StringComparison.OrdinalIgnoreCase);
        var warning=AdaptiveFeedbackReport.Capture(Receipt(warning:true))!;
        Assert.True(warning.RequiresReview);Assert.Equal(1,warning.ConfirmedAtRecheck);
        Assert.Contains("точки восстановления не подтверждено",warning.ActionText);
    }

    [Fact]
    public void DiscordantWindowedRegistryDoesNotInventObservedFlags()
    {
        var row=new AdaptiveSettingCheck(AdaptiveSettingKind.WindowedOptimizations,new(WindowedOptimizationsEnabled:false,VrrOptimizationsEnabled:true),
            new(WindowedOptimizationsEnabled:true,VrrOptimizationsEnabled:true),null,AdaptiveSettingApplyState.ConfirmedWrite,AdaptiveSettingReadbackState.Different);
        var report=AdaptiveFeedbackReport.Capture(Receipt(AdaptiveRecheckState.SettingsDiffer,AdaptiveRecheckReason.DifferentSetting,[row]))!;
        Assert.True(report.ReceiptAccepted);Assert.True(report.RequiresReview);Assert.DoesNotContain(report.Settings,x=>x.Observed is not null);
        Assert.Equal(0,report.ConfirmedAtRecheck);Assert.False(report.PerformanceProfileRetained);
        Assert.Contains("Неизвестно",report.SettingsText);
    }

    [Theory]
    [InlineData(AdaptiveRecheckState.RecheckCancelled,AdaptiveRecheckReason.Cancelled)]
    [InlineData(AdaptiveRecheckState.RecheckTimedOut,AdaptiveRecheckReason.TimedOut)]
    [InlineData(AdaptiveRecheckState.OwnerOrJournalChanged,AdaptiveRecheckReason.OwnerOrJournalChanged)]
    [InlineData(AdaptiveRecheckState.ApplyUnconfirmed,AdaptiveRecheckReason.ReadbackMarkerUnavailable)]
    public void IncompleteTerminalReceiptDoesNotAssertReadback(AdaptiveRecheckState state,AdaptiveRecheckReason reason)
    {
        var receipt=new AdaptiveRecheckReceipt(state,reason,Start,null,[Good with {Observed=null,ApplyState=AdaptiveSettingApplyState.Unconfirmed,ReadbackState=AdaptiveSettingReadbackState.NotChecked}],false);
        var report=AdaptiveFeedbackReport.Capture(receipt)!;
        Assert.True(report.ReceiptAccepted);Assert.True(report.RequiresReview);Assert.Null(report.RecheckedUtc);
        Assert.Equal(0,report.ConfirmedAtRecheck);Assert.False(report.PerformanceProfileRetained);
    }

    [Fact]
    public void MalformedReceiptsFailClosedAndNoHistorySubstitution()
    {
        foreach(var receipt in new[]{
            Receipt(rows:[Good,Good]),
            Receipt(rows:[Good with { Observed=new(GameModeEnabled:false) }]),
            Receipt(rows:[Good with { Before=new(RefreshHz:155,GameModeEnabled:false) }]),
            Receipt(state:(AdaptiveRecheckState)999),
            Receipt(checkedAt:Start.AddMinutes(-1))
        })
        {
            var report=AdaptiveFeedbackReport.Capture(receipt)!;
            Assert.False(report.ReceiptAccepted);Assert.Empty(report.Settings);Assert.True(report.RequiresReview);
            Assert.False(report.CanClaimPerformanceEffect);Assert.False(report.PerformanceProfileRetained);
        }
        Assert.Null(AdaptiveFeedbackReport.Capture(null));
    }

    [Fact]
    public void DevAdaptiveSectionIsOneOptionalTerminalActionSnapshotWithoutIdentity()
    {
        var report=GoodReport(); var apply=new ApplyReport {SessionId="private-session-fixture"};
        apply.Results.Add(new(FixIds.GameModeOn,FixOutcome.Applied,[new ChangeRecord
        {
            Id=1,SessionId=apply.SessionId,FixId=FixIds.GameModeOn,Type=ChangeType.Registry,Target="private-target-fixture",
            Before=StateValue.DWord(0),After=StateValue.DWord(1),
        }]));
        var json=DevShareReport.Build(null,DevShareBuildIdentity.Unknown,End.AddSeconds(1),stage:DevShareStage.ActionCompleted,applyReport:apply,adaptive:report).ToJson();
        using var doc=JsonDocument.Parse(json);var section=doc.RootElement.GetProperty("adaptive");
        Assert.Equal("verifiedSettingsOnly",section.GetProperty("state").GetString());
        Assert.Equal(1,section.GetProperty("confirmedAtRecheck").GetInt32());
        Assert.False(section.GetProperty("performanceProfileRetained").GetBoolean());
        Assert.False(section.GetProperty("canClaimPerformanceEffect").GetBoolean());
        foreach(var forbidden in new[]{"private-session-fixture","private-target-fixture","targetKey","conditionsKey","profileId","mac","processName"})
            Assert.DoesNotContain(forbidden,json,StringComparison.OrdinalIgnoreCase);
        foreach(var absent in new[]{
            DevShareReport.Build(null,DevShareBuildIdentity.Unknown,End,stage:DevShareStage.Startup,adaptive:report),
            DevShareReport.Build(null,DevShareBuildIdentity.Unknown,End,stage:DevShareStage.ActionCompleted,adaptive:report),
            DevShareReport.Build(null,DevShareBuildIdentity.Unknown,End,sections:DevShareSections.Actions,stage:DevShareStage.ActionCompleted,applyReport:apply,adaptive:report)
        })
        {
            using var excluded=JsonDocument.Parse(absent.ToJson());Assert.False(excluded.RootElement.TryGetProperty("adaptive",out _));
        }
        using var mismatch=JsonDocument.Parse(DevShareReport.Build(null,DevShareBuildIdentity.Unknown,End.AddSeconds(1),
            stage:DevShareStage.ActionCompleted,applyReport:new ApplyReport {SessionId="other-fixture"},adaptive:report).ToJson());
        Assert.False(mismatch.RootElement.GetProperty("adaptive").GetProperty("receiptAccepted").GetBoolean());
        using var future=JsonDocument.Parse(DevShareReport.Build(null,DevShareBuildIdentity.Unknown,Start,stage:DevShareStage.ActionCompleted,applyReport:apply,adaptive:report).ToJson());
        Assert.False(future.RootElement.GetProperty("adaptive").GetProperty("receiptAccepted").GetBoolean());
    }

    private static MonitoringResult Monitoring(bool high=true,bool complete=true)
    {
        var rows=Enum.GetValues<MonitoringMetric>().Select(m=>{
            double value=m switch {MonitoringMetric.CpuPercent=>92,MonitoringMetric.MemoryUsedPercent=>94,MonitoringMetric.CommitUsedPercent=>91,
                MonitoringMetric.MemoryPagesInputPerSecond=>11,MonitoringMetric.DiskReadOperationsPerSecond=>20,MonitoringMetric.DiskAverageReadLatencyMilliseconds=>40,
                MonitoringMetric.DiskQueueLength=>5,_=>1};
            if(!high)value=1;
            return m==MonitoringMetric.GpuUtilizationPercent ? new MonitoringMetricSummary(m,MonitoringAvailability.Unavailable,0,60,0,0,null,null,null,0)
                : new MonitoringMetricSummary(m,MonitoringAvailability.Available,60,0,0,0,value,value,value,100);
        }).ToArray();
        return new(MonitoringDuration.Minutes5,Start,Start.AddMinutes(5),TimeSpan.FromMinutes(5),TimeSpan.FromSeconds(5),60,60,0,!complete,rows);
    }

    [Fact]
    public void PracticalCardsUseCoveredObservationAndPreserveActiveWorkloads()
    {
        var cards=PracticalMonitoringResolution.Project(Monitoring());
        Assert.InRange(cards.Count,2,4);
        var text=string.Join(" ",cards.Select(c=>c.Title+" "+c.NextTest+" "+c.CheckResult+" "+c.Tradeoff));
        Assert.Contains("Экономия памяти",text);Assert.Contains("аппаратный кодек",text);
        Assert.Contains("удалённую",text,StringComparison.OrdinalIgnoreCase);
        Assert.Contains("музыку",text,StringComparison.OrdinalIgnoreCase);
        Assert.Contains("физическую память",text,StringComparison.OrdinalIgnoreCase);
        Assert.Empty(PracticalMonitoringResolution.Project(Monitoring(high:false)));
        Assert.Empty(PracticalMonitoringResolution.Project(Monitoring(complete:false)));
    }

    [Fact]
    public void StabilityCardTakesPriorityAndMalformedDuplicateSourceDoesNotBecomeAValidEvent()
    {
        var observation=Monitoring();
        var eventRow=new ReliabilitySourceSummary(ReliabilitySource.Hardware,ReliabilityQueryState.CompleteRetained,
            [new(17,1,1,1,observation.EndedUtc)]);
        var events=new ReliabilityResult(observation.EndedUtc,observation.StartedUtc,observation.EndedUtc,[eventRow]);
        var top=Assert.Single(PracticalMonitoringResolution.Project(observation,events));
        Assert.Equal("Сначала стабильность",top.Title);
        // Preserve the duplicate identity even if the second row has an out-of-contract event collection.
        var duplicate=eventRow with {Events=new ReliabilityEventCount[6]};
        var invalid=events with {Sources=[eventRow,duplicate]};
        Assert.DoesNotContain(PracticalMonitoringResolution.Project(observation,invalid),card=>card.Title=="Сначала стабильность");
    }

    [Fact]
    public void SameSafeRecheckInBothExistingHtmlFormatsAndWithinBudget()
    {
        var report=GoodReport();
        var html=MonitoringHtmlReport.Build(Monitoring(),adaptive:report);
        var plain=WebUtility.HtmlDecode(html);
        Assert.Contains("Повторная проверка настроек",plain);Assert.Contains("профиль производительности не сохранён",plain);
        Assert.Contains("Что можно проверить, не закрывая рабочие приложения",plain);
        Assert.Contains("Экономия памяти",plain);
        Assert.InRange(Encoding.UTF8.GetByteCount(html),1,MonitoringHtmlReport.MaximumUtf8Bytes);
        foreach(var forbidden in new[]{"<script","<iframe","href=","src=","https://","targetKey","conditionsKey","mac="})
            Assert.DoesNotContain(forbidden,html,StringComparison.OrdinalIgnoreCase);
        var data=new ReportData{Session=new TuneSession(),Adaptive=report};
        Assert.Contains("профиль производительности не сохранён",WebUtility.HtmlDecode(HtmlReport.Build(data)));
        var shortCopy=HtmlReport.BuildShortPreview(data);
        Assert.Contains("повторная проверка",shortCopy.IncludedFields,StringComparison.OrdinalIgnoreCase);
        Assert.Contains("профиль производительности не сохранён",WebUtility.HtmlDecode(shortCopy.Html));
    }
}
