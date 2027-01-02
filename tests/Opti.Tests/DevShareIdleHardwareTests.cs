using System.Text;
using System.Text.Json;
using Opti.Core.Profile;
using Opti.Workflow.Dev;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Tests;

public sealed class DevShareIdleHardwareTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        public override long GetTimestamp()=>_ticks;
        public override DateTimeOffset GetUtcNow()=>new DateTimeOffset(2031,3,4,0,0,0,TimeSpan.Zero).AddTicks(_ticks);
        internal Task Delay(TimeSpan span,CancellationToken token){token.ThrowIfCancellationRequested();_ticks+=span.Ticks;return Task.CompletedTask;}
    }
    private static MonitoringSample Sample()
    {
        var s=MonitoringSample.Unknown();
        s.InputActivity=IdleInputReading.Idle;s.PowerSource=PowerSourceReading.Ac;
        s[MonitoringMetric.CpuPercent]=MetricReading.Valid(60);
        s[MonitoringMetric.MemoryUsedPercent]=MetricReading.Valid(80);
        s[MonitoringMetric.MemoryAvailableMiB]=MetricReading.Valid(736);
        s[MonitoringMetric.CommitUsedPercent]=MetricReading.Valid(95);
        s[MonitoringMetric.DiskQueueLength]=MetricReading.Valid(2);
        s[MonitoringMetric.DiskReadOperationsPerSecond]=MetricReading.Valid(5);
        s[MonitoringMetric.DiskWriteOperationsPerSecond]=MetricReading.Valid(0);
        s[MonitoringMetric.DiskAverageReadLatencyMilliseconds]=MetricReading.Valid(30);
        s[MonitoringMetric.NetworkReceivedBytesPerSecond]=MetricReading.Valid(300);
        s[MonitoringMetric.NetworkSentBytesPerSecond]=MetricReading.Valid(200);
        return s;
    }
    private static async Task<(MonitoringResult Final,BrainMonitoringReport Report,DateTimeOffset Accepted)> Report(int count=1,bool withUncorrectedCounters=false)
    {
        var clock=new Clock();var windows=new List<MonitoringResult>();
        for(int i=0;i<count;i++)
            windows.Add(await new MonitoringRunner(clock,clock.Delay).RunAsync(MonitoringDuration.Minutes5,
                ()=>Task.FromResult(Sample()),null,default));
        var final=windows[^1];
        var observation=new BrainObservationResult(BrainObservationReason.BudgetReached,count,TimeSpan.FromMinutes(count*5),
            final,windows.Take(count-1).TakeLast(3).ToArray(),true,windows[0].StartedUtc,final.EndedUtc,
            overallIdleHardwareTrend:IdleHardwareTrendEvidence.Combine(windows,clock.GetUtcNow()));
        var report=Assert.IsType<BrainMonitoringReport>(BrainMonitoringReport.Capture(observation,null,final,null,final.EndedUtc));
        var accepted=final.EndedUtc.AddSeconds(3);
        const long GiB=1L<<30;
        var hardware=new HardwareBehaviorSnapshot(final.EndedUtc.AddSeconds(1),final.EndedUtc.AddSeconds(2),
            HardwareSnapshotCoverage.Available,[new(1,4200,4000)],HardwareSnapshotCoverage.Available,
            [new(1,DiskMediaType.Ssd,HardwareDiskBus.Nvme,HardwareDiskHealth.Healthy,[HardwareDiskOperation.Ok],
                HardwareSnapshotCoverage.Available,40,70,0,withUncorrectedCounters?new(HardwareSnapshotCoverage.Available,ulong.MaxValue-1,0):null)],
            HardwareSnapshotCoverage.Available,new(32*GiB,0,20*GiB,40*GiB),HardwareSnapshotCoverage.Available,new(true,true,0),
            HardwareSnapshotCoverage.Available,47);
        var receipt=BrainHardwareBehaviorResolution.Capture(hardware,final,final.EndedUtc,accepted);
        Assert.Equal(BrainHardwareBehaviorResolution.Quality.Accepted,receipt.State);
        Assert.Equal(accepted,receipt.AcceptedUtc);
        return(final,report.WithHardwareBehavior(receipt),accepted);
    }

    private const DevShareSections Selected=DevShareSections.Monitoring|DevShareSections.IdleHardwareEvidence;
    private static DevShareReport Build(MonitoringResult monitoring,BrainMonitoringReport report,DateTimeOffset created,
        DevShareSections sections=Selected,DevShareStage stage=DevShareStage.MonitoringCompleted)=>
        DevShareReport.Build(null,DevShareBuildIdentity.Unknown,created,sections:sections,stage:stage,monitoring:monitoring,brain:report);

    [Fact]
    public void CheckboxChangesOnlyFutureLocalReportSelectionAndDefaultsOff()
    {
        static string ReadSource(string relative)
        {
            for(var dir=new DirectoryInfo(AppContext.BaseDirectory);dir is not null;dir=dir.Parent)
            {
                var path=Path.Combine(dir.FullName,relative);
                if(File.Exists(path))return File.ReadAllText(path);
            }
            throw new FileNotFoundException("DEV source fixture");
        }
        var ui=ReadSource("src/Opti.App/MainWindow.DevShare.cs");
        var session=ReadSource("src/Opti.App/Services/DevShareSession.cs");
        Assert.Contains("public bool IncludeIdleHardwareEvidence { get; set; }",session);
        Assert.Contains("IncludeIdleHardwareEvidence ? DevShareSections.IdleHardwareEvidence : DevShareSections.None",session);
        Assert.Contains("IsChecked = session.IncludeIdleHardwareEvidence",ui);
        Assert.Contains("idleHardware.Checked += (_, _) => session.IncludeIdleHardwareEvidence = true;",ui);
        Assert.Contains("idleHardware.Unchecked += (_, _) => session.IncludeIdleHardwareEvidence = false;",ui);
        Assert.Contains("Сбор не запускается. Прежние снимки не меняются.",ui);
    }

    [Fact]
    public async Task LegacyAllAndMonitoringOnlyOmitActivityWithoutExplicitSelection()
    {
        var p=await Report();
        Assert.Equal(0,(int)(DevShareSections.All&DevShareSections.IdleHardwareEvidence));
        foreach(var sections in new[]{DevShareSections.All,DevShareSections.Monitoring,DevShareSections.IdleHardwareEvidence})
        {
            using var dto=JsonDocument.Parse(Build(p.Final,p.Report,p.Accepted,sections).ToJson());
            if(dto.RootElement.TryGetProperty("brainObservation",out var brain))
                Assert.False(brain.TryGetProperty("idleHardwareEvidence",out _));
        }
        var defaultReport=DevShareReport.Build(null,DevShareBuildIdentity.Unknown,p.Accepted,
            stage:DevShareStage.MonitoringCompleted,monitoring:p.Final,brain:p.Report);
        using var root=JsonDocument.Parse(defaultReport.ToJson());
        Assert.Equal("all",root.RootElement.GetProperty("includedSections").GetString());
        Assert.False(root.RootElement.GetProperty("brainObservation").TryGetProperty("idleHardwareEvidence",out _));
    }

    [Fact]
    public async Task ExplicitHistoricalSelectionProjectsOnlyAcceptedRelativeAndHardwareFacts()
    {
        var p=await Report();
        var report=Build(p.Final,p.Report,p.Accepted.AddHours(1)); // exact historical export, not a new scan
        using var dto=JsonDocument.Parse(report.ToJson());
        var section=dto.RootElement.GetProperty("brainObservation").GetProperty("idleHardwareEvidence");
        var trend=section.GetProperty("idleTrend");var hardware=section.GetProperty("hardwareBehavior");
        Assert.Equal("lastReturnedWindow",trend.GetProperty("scope").GetString());
        Assert.Equal("covered",trend.GetProperty("coverage").GetString());Assert.Equal(60,trend.GetProperty("idleSlots").GetInt32());
        Assert.Equal(0,trend.GetProperty("minutes")[0].GetProperty("relativeMinuteIndex").GetInt32());
        Assert.Equal(5,trend.GetProperty("minutes").GetArrayLength());
        Assert.Equal(12,trend.GetProperty("minutes")[0].GetProperty("idleCommitCoveredSlots").GetInt32());
        Assert.Equal(95d,trend.GetProperty("minutes")[0].GetProperty("idleCommitAverage").GetDouble());
        Assert.False(trend.GetProperty("humanPresenceEstablished").GetBoolean());
        Assert.False(trend.GetProperty("causeEstablished").GetBoolean());
        Assert.Equal(p.Accepted,hardware.GetProperty("acceptedUtc").GetDateTimeOffset());
        Assert.Equal(4200,hardware.GetProperty("cpuClocks")[0].GetProperty("reportedCurrentMhz").GetInt32());
        Assert.Equal(0,hardware.GetProperty("memory").GetProperty("physicalAvailableBytes").GetInt64());
        Assert.Equal(0,hardware.GetProperty("power").GetProperty("batteryChargePercent").GetInt32());
        Assert.Equal("unavailable",hardware.GetProperty("gpuPowerCoverage").GetString());
        Assert.False(hardware.GetProperty("throttleEstablished").GetBoolean());
        Assert.True(hardware.GetProperty("separateFromMonitoringWindow").GetBoolean());
        string emitted=section.GetRawText();
        foreach(var forbidden in new[]{"inputTick","lastInput","sessionId","processId","localSafeBasename","model","serial","path","driverName","pid","signer","raw"})
            Assert.DoesNotContain(forbidden,emitted,StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NewCumulativeCountersRemainOutsideUnchangedDevShareSchema()
    {
        var p=await Report(withUncorrectedCounters:true);
        var counter=Assert.Single(p.Report.HardwareBehavior!.Snapshot!.Disks!).UncorrectedErrors!;
        Assert.Equal(ulong.MaxValue-1,counter.Reads);Assert.Equal(0UL,counter.Writes);
        using var dto=JsonDocument.Parse(Build(p.Final,p.Report,p.Accepted).ToJson());
        var disk=dto.RootElement.GetProperty("brainObservation").GetProperty("idleHardwareEvidence")
            .GetProperty("hardwareBehavior").GetProperty("disks")[0];
        Assert.Equal(40,disk.GetProperty("temperatureC").GetInt32());
        Assert.False(disk.TryGetProperty("uncorrectedErrors",out _));
        Assert.DoesNotContain("18446744073709551614",dto.RootElement.GetRawText());
    }

    [Fact]
    public async Task WrongStageReferenceOrBeforeAcceptanceCannotPublishNewSection()
    {
        var p=await Report();
        foreach(var dto in new[]{
            Build(p.Final with{},p.Report,p.Accepted),
            Build(p.Final,p.Report,p.Final.EndedUtc.AddTicks(-1)),
            Build(p.Final,p.Report,p.Accepted,stage:DevShareStage.ManualPreview)})
        {
            using var root=JsonDocument.Parse(dto.ToJson());
            Assert.False(root.RootElement.TryGetProperty("brainObservation",out _));
        }
        // Hardware source has returned its data but the follow-up Capture acknowledgement
        // is not yet true at this historical timestamp. Only the completed idle window exists.
        using var beforeHardware=JsonDocument.Parse(Build(p.Final,p.Report,p.Accepted.AddTicks(-1)).ToJson());
        var section=beforeHardware.RootElement.GetProperty("brainObservation").GetProperty("idleHardwareEvidence");
        Assert.True(section.TryGetProperty("idleTrend",out _));
        Assert.False(section.TryGetProperty("hardwareBehavior",out _));
    }

    [Fact]
    public async Task CompleteSixtyMinuteOptInStaysBoundedAndNeverJoinsAcrossWindowHandoff()
    {
        var p=await Report(12);
        var report=Build(p.Final,p.Report,p.Accepted,DevShareSections.All|DevShareSections.IdleHardwareEvidence);
        using var dto=JsonDocument.Parse(report.ToJson());
        var trend=dto.RootElement.GetProperty("brainObservation").GetProperty("idleHardwareEvidence").GetProperty("idleTrend");
        Assert.Equal("completedWindows",trend.GetProperty("scope").GetString());
        Assert.Equal(720,trend.GetProperty("idleSlots").GetInt32());Assert.Equal(60,trend.GetProperty("minutes").GetArrayLength());
        Assert.Equal(59,trend.GetProperty("minutes")[59].GetProperty("relativeMinuteIndex").GetInt32());
        Assert.Equal(60,trend.GetProperty("longestIdleRun").GetInt32());
        Assert.InRange(Encoding.UTF8.GetByteCount(report.ToJson()),1,DevShareReport.MaximumUtf8Bytes);
        Assert.True(DevShareReportFile.Prepare(report).IsReady);
    }
}
