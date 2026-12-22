using System.Globalization;
using Opti.Measure.Capture;
using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow.Measuring;

namespace Opti.Tests;

public sealed class FrameWarmupBoundaryTests
{
    [Theory]
    [InlineData(60, 1)]
    [InlineData(61, 1)]
    [InlineData(120, 5)]
    [InlineData(144, 5)]
    [InlineData(165, 10)]
    [InlineData(240, 10)]
    public void FractionalCadence_DoesNotLoseTheFirstMeasuredHitch(int hz, int seconds)
    {
        double[] measured = [500, 11.5, 12];
        var frames = Enumerable.Repeat(1000d / hz, hz * seconds).Concat(measured).ToList();
        var original = frames.ToArray();

        var active = MeasurementRun.TrimWarmup(frames, seconds);

        Assert.Equal(measured, active);
        Assert.Equal(original, frames);
    }

    [Theory]
    [InlineData(990)]
    [InlineData(999.999999)]
    public void IntervalBeginningBeforeCutoff_IsNotSplitOrIncluded(double beforeBoundary)
    {
        var active = MeasurementRun.TrimWarmup([beforeBoundary, 500, 11.5, 12], 1);
        Assert.Equal(new[] { 11.5, 12 }, active);
    }

    [Fact]
    public void NoWarmupIsAnIndependentCopy_AndNoActiveFramesRemainEmpty()
    {
        var raw = new List<double> { 10, 20, 30 };
        var active = MeasurementRun.TrimWarmup(raw, 0);
        Assert.Equal(raw, active);
        active.Clear();
        Assert.Equal(3, raw.Count);
        Assert.Empty(MeasurementRun.TrimWarmup(raw, 0.06));
        Assert.Empty(MeasurementRun.TrimWarmup(raw, 1));
    }

    [Fact]
    public void PresentMonCsv_FirstMeasuredHitchCountsInDurationAndDisplayedLowFps()
    {
        // Из тех же строк CSV, которые читает исполнитель. Без паузы получалось 9,5 с,
        // что укладывается в допуск проверки длительности, и ошибочные 100 FPS для 1 % low.
        var frames = Enumerable.Repeat(1000d / 60, 60).Append(500).Concat(Enumerable.Repeat(10d, 950));
        var csv = "Application,ProcessID,MsBetweenPresents\n" + string.Concat(frames.Select(ms =>
            "fixture.exe,42," + ms.ToString("R", CultureInfo.InvariantCulture) + "\n"));
        var data = PresentMonCsv.Parse(new StringReader(csv));
        var run = GameCaptureEvidence.FromPresentMon(new MeasureRequest("тест", 10, 1, "fixture", "повтор"),
            data, (name, scene) => new RunConditions { ProcessName = name, Scenario = scene, OnAcPower = true });
        var summary = new RunSummary(run);

        Assert.True(summary.Reliable);
        Assert.Equal(10, run.DurationSec);
        Assert.Equal(951, run.FrameTimesMs.Count);
        Assert.Equal(500, run.FrameTimesMs[0]);
        Assert.Equal(95.1, summary.AvgFps, 8);
        Assert.Equal(1000d / 59, summary.Low1, 8);
        Assert.Equal(2, Metrics.Compute(MetricId.Low01Fps, run.FrameTimesMs));
        Assert.Equal(1011, Assert.Single(data).FrameTimesMs.Count);
    }
}
