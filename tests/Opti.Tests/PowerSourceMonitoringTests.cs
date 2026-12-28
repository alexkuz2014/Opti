using System.Net;
using System.Text.Json;
using Opti.Native;
using Opti.Workflow.Dev;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Tests;

public sealed class PowerSourceMonitoringTests
{
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        private static readonly DateTimeOffset Epoch = new(2031, 2, 3, 4, 5, 0, TimeSpan.Zero);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => Epoch.AddTicks(_ticks);
        internal void Advance(TimeSpan by) => _ticks += by.Ticks;
        internal Task Delay(TimeSpan by, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Advance(by); return Task.CompletedTask; }
    }

    private static MonitoringSample Sample(PowerSourceReading reading) => new(MetricReading.Unknown) { PowerSource = reading };
    private static Task<MonitoringResult> Window(ManualClock clock, PowerSourceReading reading) =>
        new MonitoringRunner(clock, clock.Delay).RunAsync(MonitoringDuration.Minutes5,
            () => Task.FromResult(Sample(reading)), null, default);

    [Theory]
    [InlineData(true, 1, 255, true, false, false, false)]
    [InlineData(true, 0, 0, true, false, true, true)]
    [InlineData(true, 0, 8, true, false, true, true)]
    [InlineData(true, 0, 128, true, true, false, false)]
    [InlineData(true, 0, 255, true, false, false, false)]
    [InlineData(true, 0, 16, true, false, false, true)] // preserve legacy HasBattery, not source evidence
    [InlineData(true, 0, 129, true, false, false, false)]
    [InlineData(true, 255, 0, false, false, true, true)]
    [InlineData(false, 0, 0, false, false, false, false)]
    public void Strict_battery_flag_uses_same_read_without_changing_legacy_status(bool ok, int ac, int flag,
        bool acKnown, bool noBattery, bool batteryConfirmed, bool legacyHasBattery)
    {
        int calls = 0;
        var status = PowerNative.ReadStatus(() => { calls++; return (ok,(byte)ac,(byte)flag,(byte)255); },
            out bool absent, out bool present);
        Assert.Equal(1, calls);
        Assert.Equal(acKnown, status.OnAc.HasValue); Assert.Equal(noBattery, absent);
        Assert.Equal(batteryConfirmed, present); Assert.Equal(legacyHasBattery, status.HasBattery);
        Assert.Null(status.Percent);
        var old = PowerNative.ReadStatus(() => (ok,(byte)ac,(byte)flag,(byte)255), out bool oldAbsent);
        Assert.Equal(status, old); Assert.Equal(absent, oldAbsent);
    }

    [Fact]
    public void Passive_probe_maps_once_and_offline_without_confirmed_battery_is_not_battery()
    {
        foreach (var item in new (bool? Ac,bool Present,bool Absent,PowerSourceReading Expected)[]
        {
            (true,false,false,PowerSourceReading.Ac), (true,false,true,PowerSourceReading.Ac),
            (false,true,false,PowerSourceReading.Battery), (false,false,true,PowerSourceReading.AcOfflineBatteryUnconfirmed),
            (false,false,false,PowerSourceReading.AcOfflineBatteryUnconfirmed), (false,true,true,PowerSourceReading.AcOfflineBatteryUnconfirmed),
            (null,true,false,PowerSourceReading.Unknown), (null,false,false,PowerSourceReading.Unknown),
        })
        {
            int calls = 0;
            Assert.Equal(item.Expected, WindowsMonitoringProbe.ReadPowerSource(() => { calls++; return (item.Ac,item.Present,item.Absent); }));
            Assert.Equal(1, calls);
        }
        Assert.Equal(PowerSourceReading.Unknown, WindowsMonitoringProbe.ReadPowerSource(() => throw new PlatformNotSupportedException("not exposed")));
    }

    [Fact]
    public async Task Runner_counts_adjacent_valid_pairs_but_breaks_on_unknown_offline_and_skipped_slots()
    {
        var clock = new ManualClock(); int request = -1;
        var result = await new MonitoringRunner(clock,clock.Delay).RunAsync(MonitoringDuration.Minutes5, () =>
        {
            request++;
            if (request == 4) return null;
            var reading = request switch
            {
                0 or 3 or 7 => PowerSourceReading.Ac, 1 or 5 or 8 => PowerSourceReading.Battery,
                6 => PowerSourceReading.AcOfflineBatteryUnconfirmed, _ => PowerSourceReading.Unknown,
            };
            return Task.FromResult(Sample(reading));
        }, null, default);
        var expected = new PowerSourceSlotSummary(3,3,53,1,2,2,0);
        Assert.Equal(expected, result.PowerSourceSlots);
        var assessment = PowerSourceEvidence.Assess(result);
        Assert.Equal(PowerSourceCoverage.Partial, assessment.Coverage);
        Assert.Equal(6, assessment.KnownSamples); Assert.Equal(2, assessment.ObservedChanges);
        Assert.Equal(1, assessment.SkippedSlots); Assert.Equal(0, assessment.UnscheduledSlots);
        Assert.Equal(59, result.AttemptedSamples);
    }

    [Fact]
    public async Task Complete_same_source_has_observed_zero_changes_not_continuous_power()
    {
        var clock = new ManualClock(); var result = await Window(clock,PowerSourceReading.Ac);
        var a = PowerSourceEvidence.Assess(result);
        Assert.Equal(PowerSourceCoverage.Complete,a.Coverage);
        Assert.Equal(new PowerSourceSlotSummary(60,0,0,0,59,0,0),a.Counts);
        Assert.Equal(0,a.ObservedChanges);
        var text=string.Join("\n",PowerSourceEvidence.DetailLines(a,true));
        Assert.Contains("59 пар",text); Assert.Contains("не длительность",text); Assert.DoesNotContain("штатным адаптером",text);
    }

    [Fact]
    public async Task Unknown_only_and_cancel_before_read_are_not_zero_transitions()
    {
        var clock = new ManualClock(); var result = await Window(clock,PowerSourceReading.Unknown);
        var a = PowerSourceEvidence.Assess(result);
        Assert.Equal(PowerSourceCoverage.Partial,a.Coverage); Assert.Equal(0,a.KnownSamples); Assert.Null(a.ObservedChanges);
        Assert.Contains("Нет пригодных соседних пар",string.Join("\n",PowerSourceEvidence.DetailLines(a,true)));
        using var cts = new CancellationTokenSource(); cts.Cancel(); bool requested = false;
        var cancelled = await new MonitoringRunner(clock,clock.Delay).RunAsync(MonitoringDuration.Minutes5,
            () => { requested=true; return Task.FromResult(Sample(PowerSourceReading.Ac)); },null,cts.Token);
        Assert.False(requested); var stopped=PowerSourceEvidence.Assess(cancelled);
        Assert.Equal(60,stopped.UnscheduledSlots); Assert.Equal(0,stopped.AttemptedSlots); Assert.Null(stopped.ObservedChanges);
        Assert.Equal(PowerSourceCoverage.Partial,stopped.Coverage); Assert.True(stopped.Cancelled);
    }

    [Fact]
    public async Task Late_and_cancelled_samples_cannot_invent_source_or_transition()
    {
        var clock=new ManualClock(); int calls=0;
        var runner = new MonitoringRunner(clock,clock.Delay,(task,_,_) => { if (calls==1) clock.Advance(TimeSpan.FromSeconds(16)); return task; });
        var late=await runner.RunAsync(MonitoringDuration.Minutes5,() => Task.FromResult(Sample(++calls==1 ? PowerSourceReading.Ac : PowerSourceReading.Battery)),null,default);
        var a=PowerSourceEvidence.Assess(late);
        Assert.Equal(new PowerSourceSlotSummary(0,57,1,0,56,0,0),a.Counts);
        Assert.Equal(2,a.SkippedSlots); Assert.Equal(PowerSourceCoverage.Partial,a.Coverage);
        using var cts=new CancellationTokenSource(); clock=new ManualClock(); calls=0;
        var stoppedRunner=new MonitoringRunner(clock,clock.Delay,(task,_,_) => { if (calls==2) cts.Cancel(); return task; });
        var stopped=await stoppedRunner.RunAsync(MonitoringDuration.Minutes5,() => Task.FromResult(Sample(++calls==1 ? PowerSourceReading.Ac : PowerSourceReading.Battery)),null,cts.Token);
        var b=PowerSourceEvidence.Assess(stopped);
        Assert.Equal(new PowerSourceSlotSummary(1,0,1,0,0,0,0),b.Counts);Assert.Null(b.ObservedChanges);
        Assert.True(b.Cancelled); Assert.Equal(58,b.UnscheduledSlots);
    }

    [Fact]
    public async Task Malformed_receipts_and_unrecorded_legacy_do_not_project_counts()
    {
        var result=await Window(new ManualClock(),PowerSourceReading.Ac);
        Assert.Equal(PowerSourceCoverage.NotRecorded,PowerSourceEvidence.Assess(result with { PowerSourceSlots=null }).Coverage);
        foreach (var bad in new[]
        {
            new PowerSourceSlotSummary(-1,61,0,0,59,1,1), new(60,1,0,0,59,0,0),
            new(60,0,0,1,59,0,0), new(60,0,0,0,58,0,0), new(30,30,0,0,59,0,0),
            new(30,30,0,0,59,5,0), new(60,0,0,0,60,0,0), new(int.MaxValue,0,0,0,0,0,0),
        })
        {
            var a=PowerSourceEvidence.Assess(result with { PowerSourceSlots=bad });
            Assert.Equal(PowerSourceCoverage.Invalid,a.Coverage); Assert.Null(a.Counts); Assert.Null(a.ObservedChanges);
        }
        Assert.Equal(PowerSourceCoverage.Invalid,PowerSourceEvidence.Assess(result, result.EndedUtc.AddSeconds(-1)).Coverage);
        Assert.Equal(PowerSourceCoverage.Invalid,PowerSourceEvidence.Assess(result with { ExpectedSamples=61 }).Coverage);
    }

    [Fact]
    public async Task Historical_brain_comparison_uses_exact_retained_windows_not_post_scan_snapshot()
    {
        var clock=new ManualClock(); var ac=await Window(clock,PowerSourceReading.Ac);
        var battery=await Window(clock,PowerSourceReading.Battery);
        var anotherBattery=await Window(clock,PowerSourceReading.Battery);
        Assert.Equal(PowerSourceComparisonContext.DifferentOrMixedObservedSources,
            PowerSourceEvidence.CompareRetained([ac],battery,clock.GetUtcNow())?.Context);
        Assert.Equal(PowerSourceComparisonContext.SameObservedSource,
            PowerSourceEvidence.CompareRetained([battery],anotherBattery,clock.GetUtcNow())?.Context);
        Assert.Equal(PowerSourceComparisonContext.Unconfirmed,
            PowerSourceEvidence.CompareRetained([battery with { PowerSourceSlots=null }],anotherBattery,clock.GetUtcNow())?.Context);
        Assert.Null(PowerSourceEvidence.CompareRetained([anotherBattery],battery,clock.GetUtcNow()));
        var observation=new BrainObservationResult(BrainObservationReason.RepeatedTrendObserved,2,TimeSpan.FromMinutes(10),
            battery,[ac],true,ac.StartedUtc,battery.EndedUtc);
        var report=Assert.IsType<BrainMonitoringReport>(BrainMonitoringReport.Capture(observation,null,battery,null,battery.EndedUtc));
        Assert.Equal(BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds,report.Quality);
        Assert.Equal(PowerSourceComparisonContext.DifferentOrMixedObservedSources,report.PowerComparison?.Context);
        Assert.Null(BrainMonitoringReport.Capture(observation,null,battery with { },null,battery.EndedUtc));
        string html=WebUtility.HtmlDecode(MonitoringHtmlReport.Build(battery,brain:report));
        Assert.Contains("одинаковые условия сравнения не подтверждены",html);
        Assert.DoesNotContain("одинаковые условия сравнения не подтверждены",WebUtility.HtmlDecode(MonitoringHtmlReport.Build(battery with { },brain:report)));
    }

    [Fact]
    public async Task Local_HTML_and_DEV_project_only_validated_counts_with_no_fake_transition_zero()
    {
        var clock=new ManualClock(); var result=await Window(clock,PowerSourceReading.Battery);
        var a=PowerSourceEvidence.Assess(result);
        Assert.Single(PowerSourceEvidence.DetailLines(a,true),s => s.Contains("штатным адаптером",StringComparison.Ordinal));
        Assert.DoesNotContain(PowerSourceEvidence.DetailLines(a,false),s => s.Contains("штатным адаптером",StringComparison.Ordinal));
        var html=WebUtility.HtmlDecode(MonitoringHtmlReport.Build(result));
        Assert.Contains("Источник подтверждён в 60 из 60",html); Assert.Contains("не точное время переключения и не причина рывков",html);
        var unknown=await Window(clock,PowerSourceReading.Unknown);
        Assert.Contains("Нет пригодных соседних пар",WebUtility.HtmlDecode(MonitoringHtmlReport.Build(unknown)));
        JsonElement Project(MonitoringResult r)
        {
            using var doc=JsonDocument.Parse(DevShareReport.Build(null,DevShareBuildIdentity.Unknown,clock.GetUtcNow(),
                stage:DevShareStage.MonitoringCompleted,monitoring:r).ToJson());
            return doc.RootElement.GetProperty("monitoring").Clone();
        }
        var power=Project(result).GetProperty("powerSourceSlots");
        Assert.Equal("complete",power.GetProperty("coverage").GetString());Assert.Equal(60,power.GetProperty("batterySamples").GetInt32());
        Assert.Equal(59,power.GetProperty("adjacentKnownPairs").GetInt32());Assert.Equal(0,power.GetProperty("acToBatteryObservations").GetInt32());
        var partial=Project(unknown).GetProperty("powerSourceSlots");
        Assert.Equal("partial",partial.GetProperty("coverage").GetString());Assert.Equal(JsonValueKind.Null,partial.GetProperty("acToBatteryObservations").ValueKind);
        Assert.Equal(new[]{"coverage","acSamples","batterySamples","unknownSamples","offlineBatteryUnconfirmedSamples","adjacentKnownPairs","acToBatteryObservations","batteryToAcObservations"}.Order(),power.EnumerateObject().Select(p=>p.Name).Order());
        Assert.False(Project(result with { PowerSourceSlots=null }).TryGetProperty("powerSourceSlots",out _));
        Assert.False(Project(result with { PowerSourceSlots=new(60,0,1,0,59,0,0) }).TryGetProperty("powerSourceSlots",out _));
    }
}
