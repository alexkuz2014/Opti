using Opti.Core.Json;
using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ZeroBaselineDeltaTests
{
    // Два прогона по 10 секунд: переменное время кадра при одинаковом среднем FPS.
    private static List<MeasurementRun> Series(int spread) =>
        Enumerable.Range(1, 2).Select(i => new MeasurementRun
        {
            Label = $"run #{i}", Source = "ETW",
            Conditions = new() { ProcessName = "game", OnAcPower = true, RequestedDurationSec = 10, WarmupSec = 0 },
            FrameTimesMs = Enumerable.Range(0, 1000).Select(n => 10d + (n % 2 == 0 ? spread : -spread)).ToList(),
        }).ToList();

    [Theory]
    [InlineData(0, Verdict.NoChange, "в пределах шума")]
    [InlineData(2, Verdict.Worse, "хуже, достоверно")]
    public void ZeroDeviationHasNoRelativeDeltaButKeepsAbsoluteValuesAndDecision(int spread, Verdict expected, string word)
    {
        var dir = Directory.CreateTempSubdirectory("opti-zero-delta-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 10);
            var wf = services.Workflow;
            var session = new TuneSession
            {
                Stage = SessionStage.MeasuredAfter, MeasureMode = MeasureMode.Game,
                Before = Series(0), After = Series(spread),
            };
            var before = OptiJson.Serialize(session.Before);
            var after = OptiJson.Serialize(session.After);
            var outcome = wf.Compare(session);
            Assert.Equal(expected, outcome.Result.Overall);
            var m = Assert.Single(outcome.Result.Metrics, x => x.Metric.Id == MetricId.FrameTimeStdDev);
            Assert.Equal(expected, m.Verdict);
            Assert.Equal(0, m.Before);
            Assert.Equal(spread * Math.Sqrt(1000d / 999), m.After, 12);
            Assert.True(double.IsNaN(m.DeltaPercent));
            Assert.Contains($"0 → {spread} мс ({word})", m.Format());
            Assert.DoesNotContain("%", m.Format());

            // В JSON сессии хранятся исходные данные и решение, а не вычисляемый процент.
            var json = File.ReadAllText(wf.Store.PathOf(session.Id));
            Assert.DoesNotContain("NaN", json);
            Assert.DoesNotContain("deltaPercent", json);
            var saved = wf.Store.Load(session.Id)!;
            Assert.Equal(spread == 0 ? SessionOutcome.NoEffect : SessionOutcome.Worse, saved.Outcome);
            Assert.Equal(before, OptiJson.Serialize(saved.Before));
            Assert.Equal(after, OptiJson.Serialize(saved.After));

            var page = CompareViewModel.ForSession(new MainViewModel(services), saved);
            Assert.True(page.ShowVerdict);
            var card = Assert.Single(page.Cards, c => c.Name == m.Metric.Name);
            Assert.Equal("0", card.Before);
            Assert.Equal(spread.ToString(), card.After);
            Assert.Equal(word, card.VerdictText);
            Assert.Empty(card.Delta);
            foreach (var redact in new[] { false, true })
            {
                var html = HtmlReport.Build(new() { Session = saved, Comparison = page.Result, RedactPersonalData = redact });
                Assert.Contains($"0 → <b>{spread}</b> <small>мс</small></div><div class=\"delta\">{word}</div>", html);
                Assert.DoesNotContain("NaN", html);
            }
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(2, 0, -100d, "-100 %", Verdict.Better)]
    [InlineData(2, 2, 0d, "+0 %", Verdict.NoChange)]
    [InlineData(1, 2, 100d, "+100 %", Verdict.Worse)]
    public void NonzeroDeviationStillProducesANumericPercentage(int before, int after, double delta, string text, Verdict verdict)
    {
        var result = new Comparer { BootstrapIterations = 20 }.Compare(Series(before), Series(after));
        Assert.Equal(verdict, result.Overall);
        var m = Assert.Single(result.Metrics, x => x.Metric.Id == MetricId.FrameTimeStdDev);
        Assert.Equal(verdict, m.Verdict);
        Assert.Equal(delta, m.DeltaPercent, 12);
        Assert.Equal(text, new MetricCard(m).Delta);
        Assert.Contains(delta == 0 ? "(0 %," : $"({text},", m.Format());
    }
}
