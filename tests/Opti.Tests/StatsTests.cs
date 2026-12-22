using Opti.Measure.Stats;

namespace Opti.Tests;

public class StatsTests
{
    /// <summary>Синтетический прогон: фреймтайм ~ base мс с шумом и редкими провалами (детерминированно).</summary>
    private static MeasurementRun Run(string label, double baseMs, double noise, double spikeMs, int seed, int frames = 6000, bool throttled = false, double spikeRate = 0.02)
    {
        var rng = new Random(seed);
        var list = new List<double>(frames);
        for (int i = 0; i < frames; i++)
        {
            double ft = baseMs + (rng.NextDouble() - 0.5) * 2 * noise;
            if (rng.NextDouble() < spikeRate) ft += spikeMs;
            list.Add(ft);
        }
        return new MeasurementRun { Label = label, FrameTimesMs = list, ThermalThrottled = throttled, Conditions = new RunConditions { ProcessName = "game", Width = 1920, Height = 1080, OnAcPower = true } };
    }

    [Fact]
    public void Metrics_OnKnownData()
    {
        var ft = Enumerable.Repeat(10.0, 990).Concat(Enumerable.Repeat(50.0, 10)).ToList();
        Assert.Equal(1000.0 * 1000 / (990 * 10 + 10 * 50), Metrics.Compute(MetricId.AvgFps, ft), 6);
        Assert.Equal(20.0, Metrics.Compute(MetricId.Low1Fps, ft), 6);    // худшие 1 % = 10 кадров по 50 мс
        Assert.Equal(20.0, Metrics.Compute(MetricId.Low01Fps, ft), 6);
        Assert.Equal(10.0, Metrics.Compute(MetricId.FrameTimeMedian, ft), 6);
        Assert.Equal(10.0, Metrics.Compute(MetricId.FrameTimeP95, ft), 6);
    }

    [Fact]
    public void Percentile_Interpolates()
    {
        var v = new double[] { 1, 2, 3, 4 };
        Assert.Equal(2.5, Metrics.Percentile(v, 50), 6);
        Assert.Equal(4, Metrics.Percentile(v, 100), 6);
        Assert.Equal(1, Metrics.Percentile(v, 0), 6);
    }

    [Fact]
    public void TrimWarmup_DropsFirstSeconds()
    {
        var ft = Enumerable.Repeat(10.0, 3000).ToList(); // 30 с
        var trimmed = MeasurementRun.TrimWarmup(ft, 10);
        Assert.Equal(2000, trimmed.Count);
    }

    [Fact]
    public void FromTimestamps_ComputesIntervals()
    {
        var ft = MeasurementRun.FromTimestamps(new[] { 0.0, 16.6, 33.3, 33.3, 50.0 });
        Assert.Equal(3, ft.Count); // нулевой интервал отброшен
        Assert.Equal(16.6, ft[0], 6);
    }

    [Fact]
    public void SameDistribution_IsNoChange()
    {
        var before = new[] { Run("b1", 8.0, 1.0, 10, 1), Run("b2", 8.0, 1.0, 10, 2), Run("b3", 8.0, 1.0, 10, 3) };
        var after = new[] { Run("a1", 8.0, 1.0, 10, 4), Run("a2", 8.0, 1.0, 10, 5), Run("a3", 8.0, 1.0, 10, 6) };
        var r = new Comparer().Compare(before, after);
        Assert.All(r.Metrics.Where(m => m.Metric.Id is MetricId.AvgFps or MetricId.FrameTimeMedian), m => Assert.Equal(Verdict.NoChange, m.Verdict));
        Assert.NotEqual(Verdict.Better, r.Overall);
        Assert.NotEqual(Verdict.Worse, r.Overall);
    }

    [Fact]
    public void ClearImprovement_IsBetter()
    {
        // до: 8,5 мс и провалы +25 мс; после: 7 мс и провалы +8 мс
        var before = new[] { Run("b1", 8.5, 1.0, 25, 1), Run("b2", 8.5, 1.0, 25, 2), Run("b3", 8.5, 1.0, 25, 3) };
        var after = new[] { Run("a1", 7.0, 1.0, 8, 4), Run("a2", 7.0, 1.0, 8, 5), Run("a3", 7.0, 1.0, 8, 6) };
        var r = new Comparer().Compare(before, after);
        Assert.Equal(Verdict.Better, r.Overall);
        Assert.Equal(Verdict.Better, r.Metrics.Single(m => m.Metric.Id == MetricId.AvgFps).Verdict);
        Assert.Equal(Verdict.Better, r.Metrics.Single(m => m.Metric.Id == MetricId.Low1Fps).Verdict);
        Assert.Equal(Verdict.Better, r.Metrics.Single(m => m.Metric.Id == MetricId.FrameTimeP99).Verdict);
        Assert.True(r.Metrics.Single(m => m.Metric.Id == MetricId.AvgFps).DeltaPercent > 15);
        Assert.True(r.Reliable);
    }

    [Fact]
    public void ClearRegression_IsWorse()
    {
        var before = new[] { Run("b1", 7.0, 1.0, 8, 1), Run("b2", 7.0, 1.0, 8, 2), Run("b3", 7.0, 1.0, 8, 3) };
        var after = new[] { Run("a1", 8.5, 1.0, 25, 4), Run("a2", 8.5, 1.0, 25, 5), Run("a3", 8.5, 1.0, 25, 6) };
        Assert.Equal(Verdict.Worse, new Comparer().Compare(before, after).Overall);
    }

    [Fact]
    public void SmallDifferenceWithinRunSpread_IsNoChange()
    {
        // Прогоны «до» сильно различаются между собой — небольшая разница не должна считаться улучшением
        var before = new[] { Run("b1", 8.0, 1.0, 10, 1), Run("b2", 8.6, 1.0, 10, 2), Run("b3", 7.4, 1.0, 10, 3) };
        var after = new[] { Run("a1", 7.8, 1.0, 10, 4), Run("a2", 7.9, 1.0, 10, 5), Run("a3", 7.7, 1.0, 10, 6) };
        var avg = new Comparer().Compare(before, after).Metrics.Single(m => m.Metric.Id == MetricId.AvgFps);
        Assert.Equal(Verdict.NoChange, avg.Verdict);
    }

    [Fact]
    public void ThrottledRun_IsExcludedAndFlagged()
    {
        var before = new[] { Run("b1", 8.0, 1.0, 10, 1), Run("b2", 8.0, 1.0, 10, 2), Run("b3", 14.0, 1.0, 40, 3, throttled: true) };
        var after = new[] { Run("a1", 8.0, 1.0, 10, 4), Run("a2", 8.0, 1.0, 10, 5) };
        var r = new Comparer().Compare(before, after);
        Assert.False(r.Reliable);
        Assert.Contains(r.Warnings, w => w.Contains("b3") && w.Contains("троттлинг"));
        Assert.Equal(2, r.Metrics.First().BeforeRuns.Length);
        Assert.Equal(Verdict.Insufficient, r.Overall);
        Assert.All(r.Metrics, m => Assert.Equal(Verdict.Insufficient, m.Verdict));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void OneRunOrAllThrottled_IsDescriptiveOnly(int count, bool throttled)
    {
        var before = Enumerable.Range(1, count).Select(i => Run($"b{i}", 20, 0, 0, i, 400, throttled)).ToList();
        var after = new[] { Run("a1", 10, 0, 0, 3, 400), Run("a2", 10, 0, 0, 4, 400) };
        var r = new Comparer { BootstrapIterations = 25 }.Compare(before, after);

        Assert.False(r.Reliable);
        Assert.Equal(Verdict.Insufficient, r.Overall);
        Assert.Contains(r.Warnings, w => w.Contains("до") && w.Contains("меньше двух надёжных"));
        Assert.All(r.Metrics, m => Assert.Equal(Verdict.Insufficient, m.Verdict));
        var avg = r.Metrics.Single(m => m.Metric.Id == MetricId.AvgFps);
        Assert.Equal(50, avg.Before);
        Assert.Equal(100, avg.After);
        Assert.Equal(100, avg.DeltaPercent);
        Assert.DoesNotContain("достоверно", avg.Format());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidFrameIntervals_DoNotCountTowardMinimum(double invalid)
    {
        var before = new[] { Run("b1", 20, 0, 0, 1, 400), Run("b2", 20, 0, 0, 2, 400) };
        before[1].FrameTimesMs[0] = invalid;
        var after = new[] { Run("a1", 10, 0, 0, 3, 400), Run("a2", 10, 0, 0, 4, 400) };
        var r = new Comparer { BootstrapIterations = 25 }.Compare(before, after);

        Assert.False(r.Reliable);
        Assert.Equal(Verdict.Insufficient, r.Overall);
        Assert.Contains(r.Warnings, w => w.Contains("b2") && w.Contains("интервалы"));
        Assert.Contains(r.Warnings, w => w.Contains("меньше двух надёжных"));
        Assert.Equal(50, Assert.Single(r.Metrics.First().BeforeRuns));
    }

    [Fact]
    public void EmptySeries_PreservesAvailableSide()
    {
        var after = new[] { Run("a1", 10, 0, 0, 3, 400), Run("a2", 10, 0, 0, 4, 400) };
        var r = new Comparer { BootstrapIterations = 25 }.Compare([], after);
        Assert.False(r.Reliable);
        Assert.Equal(Verdict.Insufficient, r.Overall);
        var avg = r.Metrics.Single(m => m.Metric.Id == MetricId.AvgFps);
        Assert.True(double.IsNaN(avg.Before));
        Assert.Equal(100, avg.After);
        Assert.DoesNotContain("NaN", avg.Format());
    }

    [Fact]
    public void MismatchedConditionsOrCaptureWarnings_PreventPositiveVerdicts()
    {
        var before = new[] { Run("b1", 20, 0, 0, 1, 400), Run("b2", 20, 0, 0, 2, 400) };
        var after = new[] { Run("a1", 10, 0, 0, 3, 400), Run("a2", 10, 0, 0, 4, 400) };
        var c = new Comparer { BootstrapIterations = 25 };
        Assert.Empty(Comparer.CheckSeries(after, "A"));
        Assert.Equal(Verdict.Better, c.Compare(before, after).Overall);
        after[0].Source = "ETW";
        after[1].Source = "PresentMon";
        Assert.Contains(Comparer.CheckSeries(after, "A"), w => w.Contains("источник"));
        var mixed = c.Compare(before, after);
        Assert.Contains(mixed.Warnings, w => w.Contains("источник"));
        Assert.Equal(Verdict.Insufficient, mixed.Overall);
        Assert.All(mixed.Metrics, m => Assert.Equal(Verdict.Insufficient, m.Verdict));

        after[0].Source = after[1].Source = null;
        after[0].Warnings.Add("FPS ограничен частотой экрана");
        Assert.Contains(Comparer.CheckSeries(after, "A"), w => w.Contains("ограничен"));
        var capped = c.Compare(before, after);
        Assert.Contains(capped.Warnings, w => w.Contains("ограничен"));
        Assert.Equal(Verdict.Insufficient, capped.Overall);
        Assert.Single(capped.Metrics.First().AfterRuns);
    }

    [Fact]
    public void MissingPowerOrChangedDisplayAndPowerScheme_AreNotEquivalent()
    {
        var before = new MeasurementRun { Label = "b", Conditions = new RunConditions { ProcessName = "game", RefreshHz = 60, PowerScheme = "1", OnAcPower = true } };
        var after = new MeasurementRun { Label = "a", Conditions = before.Conditions with { RefreshHz = 144, PowerScheme = "2", OnAcPower = null } };
        var warnings = Comparer.CheckConditions([before], [after]).ToList();
        Assert.Contains(warnings, w => w.Contains("частота"));
        Assert.Contains(warnings, w => w.Contains("схема"));
        Assert.Contains(warnings, w => w.Contains("питание") && w.Contains("нет данных"));
    }

    [Fact]
    public void DifferentConditions_AreWarned()
    {
        var b = Run("b1", 8, 1, 10, 1);
        var a = new MeasurementRun { Label = "a1", FrameTimesMs = Run("x", 8, 1, 10, 2).FrameTimesMs, Conditions = new RunConditions { ProcessName = "game", Width = 2560, Height = 1440, OnAcPower = false } };
        var r = new Comparer().Compare(new[] { b }, new[] { a });
        Assert.Contains(r.Warnings, w => w.Contains("разрешение"));
        Assert.Contains(r.Warnings, w => w.Contains("батаре"));
        Assert.False(r.Reliable);
    }

    [Fact]
    public void Bootstrap_IsDeterministic()
    {
        var runs = new[] { Run("b1", 8.0, 1.0, 10, 1) };
        var c = new Comparer();
        Assert.Equal(c.BootstrapCi(MetricId.Low1Fps, runs), c.BootstrapCi(MetricId.Low1Fps, runs));
    }
}
