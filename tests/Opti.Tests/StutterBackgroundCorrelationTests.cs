using Opti.Analysis.Collectors;
using Opti.Analysis.Detectors;
using Opti.Core.Findings;
using Opti.Core.Json;
using Opti.Core.Profile;
using Opti.Core.Stutter;
using Opti.ViewModels;
using Opti.Workflow.Game;

namespace Opti.Tests;

public sealed class StutterBackgroundCorrelationTests
{
    private const string Mode = "Приглушать нагруженный фон";
    private const long Frequency = 1000;

    // Опросы начинаются в 0, 1000, ... мс. Первая сотня миллисекунд уходит на чтение.
    private sealed class Clock(int period = 1000, int read = 100) : TimeProvider
    {
        private int _i;
        public override long TimestampFrequency => Frequency;
        public override long GetTimestamp()
        {
            int k = _i++;
            return (k / 2) * period + k % 2 * read;
        }
    }

    private sealed class Sampler(Func<int, StutterSample> sample) : IStutterSampler
    {
        public int Calls;
        public StutterSample Sample() => sample(Calls++);
    }

    private sealed class Probe(StallSummary summary) : IStallProbe
    {
        public StallSummary Run(TimeSpan duration, CancellationToken ct) => summary;
    }

    private static StutterSample Busy(string name = "chrome", double share = 22) =>
        new(98, 1, 1, 5, 0, 10, 8000, name, share, null, 0);

    private static StallSummary Gaps(IEnumerable<int> starts, int ms = 20, long frequency = Frequency)
    {
        var tracker = new StallTracker(frequency);
        tracker.Skip(0);
        foreach (int start in starts)
        {
            tracker.Skip(start);
            tracker.Observe(start + ms);
        }
        return tracker.Summary(60);
    }

    private static Task<StutterResult> Observe(IStutterSampler sampler, StallSummary gaps,
        int count = 5, Clock? clock = null, Func<string, bool>? game = null, CancellationToken ct = default) =>
        StutterCheck.RunAsync(sampler, null, count, game ?? (name => name == "GTA5"), 16000, null, ct,
            TimeSpan.Zero, new Probe(gaps), clock ?? new Clock());

    private static void NoBackgroundAdvice(StutterResult result)
    {
        Assert.All(result.Info.Causes, row => Assert.Null(row.Background));
        Assert.DoesNotContain(result.Findings, f => f.Id == "STUTTER_CPU_BG" && f.Severity != Severity.Advice);
        Assert.DoesNotContain(result.Findings.SelectMany(f => f.ManualSteps), s => s.Contains(Mode));
        Assert.All(result.Findings, f => Assert.Empty(f.FixIds));
    }

    [Fact]
    public async Task RepeatedBracketedPausesSupportOnlyAnOptionalComparison_NotAFrameDiagnosis()
    {
        int calls = 0;
#pragma warning disable CA1416 // Все четыре источника синтетические. Запросов WMI нет.
        var sampler = new WmiStutterSampler(4, () => (++calls == 5 ? 35 : 98, 1, 1),
            () => (15, 8000), () => (5, 0), () => [("chrome#1", calls == 2 ? 50 : 88, 0), ("GTA5", 48, 0)]);
#pragma warning restore CA1416
        var result = await Observe(sampler, Gaps([300, 450, 1300, 1420, 1510, 2370, 3370]));
        Assert.Equal(5, calls);
        var row = Assert.Single(result.Info.Causes, c => c.Kind == "cpu-background");
        Assert.Equal(new BackgroundCpuOverlap("chrome", 3, 4, 12.5), row.Background);
        var finding = Assert.Single(result.Findings, f => f.Id == "STUTTER_CPU_BG");
        Assert.Equal(Severity.Important, finding.Severity);
        Assert.Contains("тестового потока", finding.Title);
        Assert.Contains(finding.Evidence, e => e.Contains("3 из 4") && e.Contains("chrome") && e.Contains($"{12.5:0.#} %"));
        Assert.Contains("не доказывает", finding.Explanation);
        Assert.Contains("не время кадров", finding.Explanation);
        Assert.DoesNotContain(finding.ManualSteps, s => s.Contains(Mode));
        Assert.Contains(finding.ManualSteps, s => s.Contains("По одному имени") && s.Contains("не меняет"));
        Assert.Empty(finding.FixIds);
        Assert.False(finding.IsHardwareLimitation);
        Assert.Contains(result.Findings, f => f.Id == "STUTTER_STALLS");

        // Ни абсолютные метки, ни совет из прежнего запуска не переносятся через снимок.
        string json = OptiJson.Serialize(result.Info);
        Assert.DoesNotContain("\"pauses\"", json);
        Assert.DoesNotContain("\"background\"", json);
        var profile = new SystemProfile { Stutter = OptiJson.Deserialize<StutterInfo>(json) };
        var replay = DetectorCatalog.RunAll(profile, [new StutterCauseDetector()]);
        Assert.Equal(Severity.Advice, Assert.Single(replay, f => f.Id == finding.Id).Severity);
        Assert.DoesNotContain(replay.SelectMany(f => f.ManualSteps), s => s.Contains(Mode));
    }

    [Theory]
    [InlineData("chrome", 0.1)]
    [InlineData("chrome", 9.9)]
    [InlineData("chrome", 99)] // Доля выше общей нагрузки.
    [InlineData("chrome", double.NaN)]
    [InlineData("unknown", 55)]
    [InlineData("MsMpEng", 55)]
    [InlineData("obs64", 55)]
    [InlineData("GTA5", 55)]
    public async Task LowInconsistentOrUnsupportedLeaderNeverUnlocksBackgroundAdvice(string name, double share)
    {
        var result = await Observe(new Sampler(_ => Busy(name, share)), Gaps([400, 1400, 2400]));
        NoBackgroundAdvice(result);
        Assert.Contains(result.Findings, f => f.Id == "STUTTER_STALLS");
    }

    [Fact]
    public async Task ARecognizedGameTakesPriorityOverTheOptionalBackgroundList()
    {
        var result = await Observe(new Sampler(_ => Busy()), Gaps([400, 1400, 2400]), game: name => name == "chrome");
        NoBackgroundAdvice(result);
        Assert.Contains(result.Findings, f => f.Id == "STUTTER_CPU_GAME");
    }

    [Fact]
    public async Task DuplicateUnalignedOrOutOfWindowPausesCannotBeCountedAsIndependentMatches()
    {
        var sampler = new Sampler(_ => Busy());
        NoBackgroundAdvice(await Observe(sampler, Gaps([200, 300, 400, 1200, 1400])));
        NoBackgroundAdvice(await Observe(sampler, Gaps([99, 1099, 2099, 3099])));
        NoBackgroundAdvice(await Observe(sampler, Gaps([981, 1981, 2981, 3981])));
        NoBackgroundAdvice(await Observe(sampler, Gaps([5000, 6000, 7000])));
        NoBackgroundAdvice(await Observe(sampler, Gaps([400, 1400, 2400], frequency: 2000)));
        NoBackgroundAdvice(await Observe(sampler, Gaps([400, 2400, 4400]), clock: new Clock(period: 2000)));
        NoBackgroundAdvice(await Observe(sampler, Gaps([800, 1800, 2800]), clock: new Clock(read: 700)));
        NoBackgroundAdvice(await Observe(sampler, new StallSummary
        {
            Seconds = 60, MaxMs = 20, Over4Ms = 5, Over16Ms = 5, Worst = [(0.4, 20), (1.4, 20), (2.4, 20)],
        }));
    }

    [Fact]
    public async Task MissingSamplesChangedNamesAndAnEqualSplitOfPausesDoNotSupportAttribution()
    {
        var gaps = Gaps([300, 1300, 2300, 3300, 4300, 5300]);
        NoBackgroundAdvice(await Observe(new Sampler(i => i == 2 ? throw new IOException() : Busy()), gaps));
        NoBackgroundAdvice(await Observe(new Sampler(i => i == 2 ? Busy("Dropbox") : Busy()), gaps));
        NoBackgroundAdvice(await Observe(new Sampler(i => i < 4 ? Busy() : Busy() with { CpuPercent = 40 }), gaps, 7));
        NoBackgroundAdvice(await Observe(new Sampler(i => i < 4 ? Busy() : Busy(share: 1)), gaps, 9));
        NoBackgroundAdvice(await Observe(new Sampler(_ => Busy()), gaps, 121));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SparseCpuOrProcessCoverageKeepsTheObservationButDoesNotOfferTheMode(bool failPoll)
    {
        var gaps = Gaps([300, 1300, 2300, 3300, 4300, 5300]);
        var result = await Observe(new Sampler(i => i < 7 ? Busy()
            : failPoll ? throw new IOException()
            : Busy() with { CpuPercent = 20, TopCpuProcess = null, TopCpuProcessPercent = null }), gaps, 120);
        Assert.NotEmpty(result.Info.CoverageNotes);
        Assert.Contains(result.Findings, f => f.Id == "STUTTER_CPU_BG");
        NoBackgroundAdvice(result);
    }

    [Fact]
    public void BoundedTrackerKeepsTheFiveLargestWithStableTiesInTimeOrder()
    {
        var tracker = new StallTracker(Frequency);
        int[] lengths = [4, 25, 28, 21, 30, 27, 25, 31];
        for (int i = 0; i < lengths.Length; i++)
        {
            long start = 1_000_000 + i * Frequency;
            tracker.Skip(start);
            tracker.Observe(start + lengths[i]);
        }
        var summary = tracker.Summary(8);
        Assert.Equal(8, summary.Over4Ms);
        Assert.Equal(7, summary.Over16Ms);
        Assert.Equal(new[] { (1d, 25d), (2d, 28d), (4d, 30d), (5d, 27d), (7d, 31d) }, summary.Worst);
    }

    [Fact]
    public async Task CancellationAndTimelineOverflowKeepTheSummaryButDoNotSuggestTheMode()
    {
        using var cts = new CancellationTokenSource();
        var stopped = await Observe(new Sampler(i =>
        {
            if (i == 4) cts.Cancel();
            return Busy();
        }), Gaps([300, 1300, 2300]), ct: cts.Token);
        NoBackgroundAdvice(stopped);

        var overflow = Gaps(Enumerable.Range(0, 5000).Select(i => 10 * i), 4);
        Assert.Equal(5000, overflow.Over4Ms);
        Assert.Equal(5, overflow.Worst.Count);
        NoBackgroundAdvice(await Observe(new Sampler(_ => Busy()), overflow, 60));
    }

    [Fact]
    public async Task StutterPageWithoutLiveProbeShowsOnlyCpuObservationAndNeverChangesSettings()
    {
        var dir = Directory.CreateTempSubdirectory("opti-stutter-cpu-");
        try
        {
            var sampler = new Sampler(_ => Busy());
            var svc = new ViewModelTests.FakeServices(dir.FullName, "gta-majestic-pc", _ => 8) { StutterSampler = sampler };
            var main = new MainViewModel(svc);
            main.Navigate(main.Stutter);
            main.Stutter.Seconds = 3;
            await main.Stutter.StartCommand.ExecuteAsync(null);

            Assert.Equal(3, sampler.Calls);
            var f = Assert.Single(main.Stutter.Findings).Finding;
            Assert.Equal("STUTTER_CPU_BG", f.Id);
            Assert.Equal(Severity.Advice, f.Severity);
            Assert.Contains("роль программы неизвестна", f.Title);
            Assert.Contains("недостаточно", f.Explanation);
            Assert.DoesNotContain(f.ManualSteps, step => step.Contains(Mode));
            Assert.Empty(f.FixIds);
            Assert.False(svc.Settings.ThrottleBackground);
            Assert.Empty(svc.Journal.GetAll());
            Assert.Empty(svc.Opened);
        }
        finally { dir.Delete(true); }
    }
}
