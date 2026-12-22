using Opti.Core.Profile;
using Opti.Core.Stutter;
using Opti.Measure.Capture;
using Opti.ViewModels;
using Opti.Workflow.Game;

namespace Opti.Tests;

public sealed class StallProbeEvidenceTests
{
    private const long Frequency = 1_000_000; // 1 тик = 1 мкс
    private sealed class Clock(params long[] ticks) : TimeProvider
    {
        private readonly Queue<long> _ticks = new(ticks);
        public override long TimestampFrequency => Frequency;
        public override long GetTimestamp() => _ticks.Dequeue();
        public int Remaining => _ticks.Count;
    }

    [Theory]
    [InlineData(500, 0, 0)]
    [InlineData(3999, 0, 0)]
    [InlineData(4000, 1, 0)]
    [InlineData(15999, 1, 0)]
    [InlineData(16000, 1, 1)]
    public void FirstTickAtOrBeyondSpinDeadline_IsObservedExactlyOnce(long gap, int over4, int over16)
    {
        var clock = new Clock(0, gap);
        var tracker = new StallTracker(Frequency);
        SpinStallProbe.ObserveBurst(tracker, clock);
        var summary = tracker.Summary(1);
        Assert.Equal(0, clock.Remaining);
        Assert.Equal(over4, summary.Over4Ms);
        Assert.Equal(over16, summary.Over16Ms);
        Assert.Equal(gap >= 2000 ? 1 : 0, summary.Worst.Count);
    }

    [Fact]
    public void BetweenBursts_SleepDoesNotCount_AndTimeOriginStaysAtTickZero()
    {
        var tracker = new StallTracker(Frequency);
        var clock = new Clock(0, 100, 499, 500, 1_000_000, 1_000_150, 1_020_150);
        SpinStallProbe.ObserveBurst(tracker, clock);
        SpinStallProbe.ObserveBurst(tracker, clock);
        Assert.Equal(0, clock.Remaining);
        var summary = tracker.Summary(2);
        Assert.Equal(1, summary.Over4Ms);
        Assert.Equal(1, summary.Over16Ms);
        Assert.Equal(20, summary.MaxMs);
        Assert.Equal((1.0, 20.0), Assert.Single(summary.Worst));
    }

    [Fact]
    public void UnknownClockScaleOrCancelledRun_NeverFabricatesAnObservation()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new StallTracker(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StallTracker(Frequency, double.NaN));
        var cancelled = new SpinStallProbe().Run(TimeSpan.FromMinutes(1), new CancellationToken(true));
        Assert.Equal(0, cancelled.Seconds);
        Assert.Empty(cancelled.Worst);
    }

    [Theory]
    [InlineData(0, 22)]
    [InlineData(double.NaN, 22)]
    [InlineData(60, double.PositiveInfinity)]
    [InlineData(60, 1)]
    [InlineData(1, 3000)]
    public void InvalidProbeSummary_IsUnavailable_NotProofOfAFreeze(double seconds, double maximum)
    {
        var info = StutterAnalyzer.Analyze([], _ => false,
            stalls: new StallSummary { Seconds = seconds, MaxMs = maximum, Over4Ms = 5, Over16Ms = 1 });
        Assert.Null(info.Stalls);
        Assert.Empty(info.Causes);
    }

    [Fact]
    public async Task StutterCheck_ShowsRecordedPauses_NotContinuousSystemWideFreezing()
    {
        var result = await StutterCheck.RunAsync(new QuietSampler(), null, 4, _ => false, 0, null,
            CancellationToken.None, TimeSpan.FromMilliseconds(1), new ScriptedProbe());
        var finding = Assert.Single(result.Findings);
        Assert.Equal("STUTTER_STALLS", finding.Id);
        Assert.Contains("тестового потока", finding.Title);
        Assert.Contains("не измеряет время кадров", finding.Explanation);
        var text = Assert.Single(finding.Evidence);
        Assert.Contains("За 60 с наблюдения", text);
        Assert.Contains("5 раз", text);
        Assert.Contains("38 мс", text);
        Assert.DoesNotContain("из 4 с", text);
        Assert.DoesNotContain("(5 мс)", text); // Хронологически первая пауза не входит в три самые длинные.
        Assert.Contains("(24 мс)", text);
        Assert.Contains("(30 мс)", text);
    }

    private sealed class ScriptedProbe : IStallProbe
    {
        public StallSummary Run(TimeSpan duration, CancellationToken ct)
        {
            var tracker = new StallTracker(Frequency);
            long start = 0;
            foreach (long ms in new long[] { 5, 6, 38, 24, 30 })
            {
                SpinStallProbe.ObserveBurst(tracker, new Clock(start, start + 100, start + 100 + ms * 1000));
                start += Frequency;
            }
            return tracker.Summary(60);
        }
    }

    private sealed class QuietSampler(bool fail = false) : IStutterSampler
    {
        public StutterSample Sample() => fail
            ? throw new InvalidOperationException("нет счётчиков")
            : new StutterSample(10, 0, 0, 10, 0, 100, 8192, null, 0, null, 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Page_CancelledOrUnavailableCounters_DoNotGiveFalseReassurance(bool cancel)
    {
        var dir = Directory.CreateTempSubdirectory("opti-stall-view-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 10)
            {
                StutterSampler = new QuietSampler(fail: !cancel),
                Dpc = cancel ? new DpcLatencyInfo { Drivers = { new DriverLatency { Driver = "fixture.sys", MaxDpcUs = 2000 } } } : null,
            };
            var page = new MainViewModel(services).Stutter;
            page.Seconds = cancel ? 60 : 1;
            page.OnShown();
            var task = page.StartCommand.ExecuteAsync(null);
            if (cancel) page.CancelCommand.Execute(null);
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(page.Findings);
            Assert.False(page.HasResult);
            Assert.False(page.IsRunning);
            Assert.Contains(cancel ? "остановлена" : "Недостаточно данных", page.Summary);
            Assert.DoesNotContain("перегрузок системы не нашли", page.Summary);
        }
        finally { dir.Delete(true); }
    }
}
