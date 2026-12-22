using Opti.Analysis.Detectors;
using Opti.Core.Findings;
using Opti.Core.Profile;
using Opti.Core.Stutter;
using Opti.Measure.Capture;
using Opti.Workflow.Game;

namespace Opti.Tests;

public sealed class DpcTraceEvidenceTests
{
    // Вместо ETW управляем потоком событий, моментом остановки и окончанием чтения.
    private static DpcLatencyInfo Complete(DpcEventLog events, int lost = 0, bool drained = true, bool stopped = true)
    {
        var pump = new TaskCompletionSource<bool>();
        return events.Complete(Task.CompletedTask, pump.Task, () =>
        {
            Assert.False(pump.Task.IsCompleted);
            return lost;
        }, () =>
        {
            pump.SetResult(drained);
            return stopped;
        }, () => TimeSpan.FromMilliseconds(20), TimeSpan.Zero, CancellationToken.None);
    }

    private static IReadOnlyList<Finding> Detect(DpcLatencyInfo? trace)
    {
        var profile = new SystemProfile { Dpc = trace };
        var findings = DetectorCatalog.RunAll(profile, [new DpcLatencyDetector()], TestProfiles.Now);
        Assert.Empty(profile.CollectorErrors);
        return findings;
    }

    private sealed class QuietSampler : IStutterSampler
    {
        public StutterSample Sample() => new(20, 1, 1, 10, 0, 20, 8000, "idleApp", 10, null, 0);
    }

    [Fact]
    public async Task MultipleRoutines_AreRankedByModuleAndReachTheStutterCheckAsPeaksNotGameLatency()
    {
        var events = new DpcEventLog();
        events.Image(0x1000, 0x100, @"C:\Fake\alpha.sys", true);
        events.Image(0x1100, 0x100, "beta.sys", true);
        events.Image(0x1200, 0x100, "gamma.sys", true);
        events.Record(0x1001, 1740, false);
        events.Record(0x1001, 21, true);
        events.Record(0x1010, 2370, false);
        events.Record(0x1100, 3500, true);
        events.Record(0x1210, 1000, false);
        var trace = Complete(events);
        Assert.Equal(0.02, trace.DurationSec);
        Assert.Equal(new[] { "beta.sys", "alpha.sys", "gamma.sys" }, trace.Drivers.Select(d => d.Driver));
        Assert.Equal(3, trace.Drivers[1].DpcCount);

        var result = await StutterCheck.RunAsync(new QuietSampler(), (_, _) => Task.FromResult<DpcLatencyInfo?>(trace),
            4, _ => false, 16000, null, CancellationToken.None, TimeSpan.FromMilliseconds(5));
        var finding = Assert.Single(result.Findings);
        Assert.Equal("DPC_LATENCY_HIGH", finding.Id);
        Assert.Equal(new[] { "beta.sys: ISR 3500 мкс", "alpha.sys: DPC 2370 мкс, ISR 21 мкс" }, finding.Evidence);
        Assert.Contains("не задержка ввода", finding.Explanation);
        Assert.Contains("не доказывает", finding.Explanation);
        Assert.DoesNotContain(finding.ManualSteps, s => s.StartsWith("Отключите") || s.StartsWith("Обновите"));
        Assert.Empty(finding.FixIds);
        Assert.False(finding.IsHardwareLimitation);
    }

    [Fact]
    public void LateOrAmbiguousImages_DoNotIdentifyADriver()
    {
        var events = new DpcEventLog();
        events.Record(0x1100, 2200, false);
        events.Image(0x1000, 0x200, "late.sys", false);
        events.Image(0x2000, 0x100, "first.sys", true);
        events.Image(0x2030, 0x100, "second.sys", false);
        events.Record(0x2050, 2400, true);
        events.Record(0x3030, 1500, false);
        events.Image(0x3000, 0x100, "initial.sys", true);
        events.Image(0x3000, 0x100, "INITIAL.sys", true);
        var trace = Complete(events);
        Assert.Equal(2, trace.Drivers.Count);
        var ev = Assert.Single(Detect(trace)).Evidence;
        Assert.StartsWith("Модуль не определён", ev[0]);
        Assert.Contains("2400", ev[0]);
        Assert.StartsWith("initial.sys", ev[1]);
        Assert.DoesNotContain(ev, s => s.Contains("first.sys") || s.Contains("second.sys") || s.Contains("late.sys"));
    }

    [Fact]
    public void InvalidIntervalsAndPeaksLongerThanTrace_AreNotEvidence()
    {
        var events = new DpcEventLog();
        events.Image(100, 100, "fixture.sys", true);
        foreach (double invalid in new[] { double.PositiveInfinity, double.NegativeInfinity, double.NaN, -1, 1000001 })
            events.Record(101, invalid, false);
        events.Record(101, 1480, false);
        events.Record(102, 20001, false);
        var row = Assert.Single(Complete(events).Drivers);
        Assert.Equal(1, row.DpcCount);
        Assert.Equal(1480, row.MaxDpcUs);
        Assert.Empty(Detect(null));
        Assert.Empty(Detect(Complete(new DpcEventLog())));
    }

    [Theory]
    [InlineData(0, 1, 4000, 0)]
    [InlineData(-5, 1, 4000, 0)]
    [InlineData(double.NaN, 1, 4000, 0)]
    [InlineData(double.PositiveInfinity, 1, 4000, 0)]
    [InlineData(0.001, 1, 4000, 0)]
    [InlineData(1, 0, 4000, 0)]
    [InlineData(1, 1, double.PositiveInfinity, 0)]
    [InlineData(1, 1, 4000, double.NaN)]
    [InlineData(1, 1, 4000, -10)]
    [InlineData(2, 1, 1000001, 0)]
    [InlineData(1, 1, 1000, 0)]
    public void IncompleteOrCorruptProfile_DoesNotProduceAFinding(double seconds, long count, double dpc, double isr)
    {
        var trace = new DpcLatencyInfo
        {
            DurationSec = seconds,
            Drivers = { new DriverLatency { Driver = "fixture.sys", DpcCount = count, MaxDpcUs = dpc, MaxIsrUs = isr } },
        };
        Assert.Empty(Detect(trace));
    }

    [Fact]
    public void OnlyFiveLargestPeaksAreShown_TiesAreStableAndUnknownCompanionIsNotZero()
    {
        var events = new DpcEventLog();
        foreach (int i in new[] { 6, 2, 4, 1, 5, 3 })
        {
            events.Image((ulong)i, 1, $"driver{i}.sys", true);
            events.Record((ulong)i, i <= 2 ? 1000.0001 : 2300, false);
        }
        var ev = Assert.Single(Detect(Complete(events))).Evidence;
        Assert.Equal(new[] { 3, 4, 5, 6, 1 }, ev.Select(s => s["driver".Length] - '0'));
        Assert.Contains("> 1000", ev[^1]);
        Assert.DoesNotContain(ev, s => s.Contains("ISR"));
    }

    [Theory]
    [InlineData(1, true, true)]
    [InlineData(0, false, true)]
    [InlineData(0, true, false)]
    public void LostEventsOrIncompleteDrain_RejectEvenAValidLookingPeak(int lost, bool drained, bool stopped)
    {
        var events = new DpcEventLog();
        events.Record(100, 5000, false);
        Assert.Throws<InvalidDataException>(() => Complete(events, lost, drained, stopped));
    }

    [Fact]
    public void InterruptedReaderAndTimeout_AreNotAFullTrace()
    {
        var events = new DpcEventLog();
        events.Record(100, 5000, false);
        var pending = new TaskCompletionSource<bool>();
        int stops = 0;
        bool Stop() { stops++; return true; }
        Assert.Throws<InvalidDataException>(() => events.Complete(pending.Task, Task.FromResult(true), () => 0,
            Stop, () => TimeSpan.FromSeconds(1), TimeSpan.Zero, CancellationToken.None));
        Assert.Throws<TimeoutException>(() => events.Complete(Task.CompletedTask, pending.Task, () => 0,
            Stop, () => TimeSpan.FromSeconds(1), TimeSpan.Zero, CancellationToken.None));
        pending.SetResult(true);
        Assert.Equal(2, stops);
    }

    [Fact]
    public void CancellationAndUnavailableLossCounter_BothStopCaptureAndRejectPartialResults()
    {
        var events = new DpcEventLog();
        events.Record(100, 5000, false);
        var ct = new CancellationToken(true);
        var pump = new TaskCompletionSource<bool>();
        bool Stop() => pump.TrySetResult(true);
        Assert.ThrowsAny<OperationCanceledException>(() => events.Complete(Task.FromCanceled(ct), pump.Task,
            () => throw new InvalidOperationException(), Stop, () => TimeSpan.FromSeconds(1), TimeSpan.Zero, ct));
        Assert.True(pump.Task.IsCompletedSuccessfully);
        pump = new TaskCompletionSource<bool>();
        Assert.Throws<IOException>(() => events.Complete(Task.CompletedTask, pump.Task, () => throw new IOException(),
            Stop, () => TimeSpan.FromSeconds(1), TimeSpan.Zero, CancellationToken.None));
        Assert.True(pump.Task.IsCompletedSuccessfully);
    }
}
