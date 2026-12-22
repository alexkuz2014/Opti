using Opti.ViewModels;

namespace Opti.Tests;

public class FrameChartDataTests
{
    [Fact]
    public void RepaintReusesSnapshotAndResizeDecimatesOriginalFramesWithSpikes()
    {
        var frames = Enumerable.Repeat(7d, 20_000).ToList();
        frames[12_345] = 80;
        frames[12_346] = 1;
        var original = frames.ToArray();
        var chart = FrameChartData.Refresh(null, frames, null)!;
        var trace = Assert.Single(chart.Series);
        var narrow = trace.Points(100);

        Assert.Same(chart, FrameChartData.Refresh(chart, frames, null));
        Assert.Same(narrow, trace.Points(100));
        Assert.Same(trace.Percentages, trace.Percentages);
        Assert.True(chart.ClipsPeaks);
        Assert.Equal(15, chart.LimitMs);
        Assert.Equal(frames.Sum() / 1000, chart.DurationSec);
        Assert.InRange(narrow.Count, 1, 200);
        Assert.Contains(narrow, p => p.Ms == 80);
        Assert.Contains(narrow, p => p.Ms == 1);
        var wide = trace.Points(500);
        Assert.True(wide.Count > narrow.Count);
        Assert.Contains(wide, p => p.Ms == 80);
        Assert.True(wide.Zip(wide.Skip(1)).All(pair => pair.First.Sec <= pair.Second.Sec));
        Assert.Equal(original, frames);
    }

    [Fact]
    public void SameLengthAndSumCannotHideMutationsInEitherSeries()
    {
        var before = new List<double> { 10, 20, 30 };
        double[] after = [6, 5, 4];
        var first = FrameChartData.Refresh(null, before, after)!;
        (before[0], before[1]) = (before[1], before[0]);
        var next = FrameChartData.Refresh(first, before, after)!;
        Assert.NotSame(first, next);
        Assert.Equal(10, first.Series[0].Points(10)[0].Ms);
        Assert.Equal(20, next.Series[0].Points(10)[0].Ms);
        (after[1], after[2]) = (after[2], after[1]);
        var changed = FrameChartData.Refresh(next, before, after)!;
        Assert.NotSame(next, changed);
        Assert.Equal(4, changed.Series[1].Points(10)[1].Ms);
        before.Clear();
        var onlyAfter = FrameChartData.Refresh(changed, before, after)!;
        Assert.True(Assert.Single(onlyAfter.Series).IsSecondary);
        Assert.Null(FrameChartData.Refresh(onlyAfter, before, [1]));
    }

    [Fact]
    public void HistogramIncludesExactUpperEdgeButNotOutliersAndUsesFullDenominator()
    {
        var values = Enumerable.Repeat(10d, 10_000).ToArray();
        values[0] = 9.95; // меньше нижней границы менее чем на один столбец
        Array.Fill(values, 14d, 9701, 298);
        values[^1] = 100;
        var chart = FrameChartData.Refresh(null, values, null)!;
        Assert.Equal(10, chart.LowMs);
        Assert.Equal(14, chart.HighMs);
        var bins = chart.Series[0].Percentages;
        Assert.Equal(97, bins[0]);
        Assert.Equal(2.98, bins[^1], 6);
        Assert.Equal(99.98, bins.Sum(), 6);
    }

    [Fact]
    public void MissingOrInvalidDataNeverReusesOldGraph()
    {
        var previous = FrameChartData.Refresh(null, [1, 2], null);
        Assert.Null(FrameChartData.Refresh(previous, null, null));
        Assert.Null(FrameChartData.Refresh(previous, [0, 0], null));
        Assert.Null(FrameChartData.Refresh(previous, [1, double.NaN], null));
        Assert.Null(FrameChartData.Refresh(previous, [1, double.PositiveInfinity], null));
    }
}
