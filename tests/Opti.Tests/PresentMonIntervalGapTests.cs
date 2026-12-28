using Opti.Core.Json;
using Opti.Measure.Capture;
using Opti.Measure.Stats;
using Opti.Workflow.Measuring;

namespace Opti.Tests;

public sealed class PresentMonIntervalGapTests
{
    private const string Header = "Application,ProcessID,msBetweenPresents\n";
    private const string Missing = "game.exe,42,NA\n";

    private static string Rows(int count, string values = "10") =>
        string.Concat(Enumerable.Repeat($"game.exe,42,{values}\n", count));

    private static MeasurementRun Read(string rows, string header = Header) =>
        GameCaptureEvidence.FromPresentMon(new MeasureRequest("тест", 10, 1, "game"),
            PresentMonCsv.Parse(new StringReader(header + rows)),
            (name, scene) => new() { ProcessName = name, Scenario = scene, OnAcPower = true });

    [Theory]
    [InlineData("")]
    [InlineData("NA")]
    [InlineData("bad")]
    [InlineData("0")]
    [InlineData("-0.1")]
    [InlineData("NaN")]
    [InlineData("-Infinity")]
    [InlineData(null)]
    public void InteriorBadInterval_WithEnoughOtherFrames_RemainsDescriptiveOnly(string? value)
    {
        var gap = value is null ? "game.exe,42\n" : Rows(1, value);
        var run = Read(Rows(600) + gap + Rows(500));
        Assert.False(run.IsReliable);
        Assert.Contains(run.Warnings, w => w.Contains("MsBetweenPresents") && w.Contains("после прогрева"));
        Assert.Equal(10, run.DurationSec);
        Assert.Equal(1000, run.FrameTimesMs.Count);
        Assert.All(run.FrameTimesMs, ms => Assert.Equal(10, ms));
        var saved = OptiJson.Deserialize<MeasurementRun>(OptiJson.Serialize(run));
        Assert.False(saved.IsReliable);
        Assert.NotEmpty(Comparer.CheckSeries([run, saved], "A"));
        var result = new Comparer { BootstrapIterations = 15 }.Compare([Read(Rows(550, "20")), Read(Rows(550, "20"))], [run, saved]);
        Assert.Equal(Verdict.Insufficient, result.Overall);
        var fps = Assert.Single(result.Metrics, m => m.Metric.Id == MetricId.AvgFps);
        Assert.Equal(50, fps.Before);
        Assert.Equal(100, fps.After);
    }

    [Theory]
    [InlineData(0, false)]    // До первого интервала нет предыдущего кадра.
    [InlineData(50, false)]   // В прогреве.
    [InlineData(100, false)]  // На границе нет сохранённого интервала слева.
    [InlineData(101, true)]
    [InlineData(1099, true)]
    [InlineData(1100, false)] // Справа больше нет интервалов для привязки.
    public void OnlyRowsBracketedByTwoRetainedIntervalsIdentifyAnActiveGap(int before, bool gap)
    {
        var run = Read(Rows(before) + Missing + Rows(1100 - before));
        Assert.Equal(!gap, run.IsReliable);
        Assert.Equal(gap, run.Warnings.Any(w => w.Contains("MsBetweenPresents")));
    }

    [Fact]
    public void CrossedWarmupBoundary_DoesNotCountTheDiscardedIntervalAsActive()
    {
        var run = Read(Rows(95) + Rows(1, "100") + Missing + Rows(1000));
        Assert.True(run.IsReliable);
        Assert.Equal(1000, run.FrameTimesMs.Count);
    }

    [Fact]
    public void RepeatedAndTrailingInvalidRows_DoNotHideAnEarlierGapOrShiftTheRecordedMetadata()
    {
        const string header = "Application,ProcessID,MsBetweenPresents,PresentMode,MsPCLatency,DisplayLatency\n";
        const string good = "10,Hardware: Independent Flip,12,7";
        const string bad = "NA,Composed: Flip,400,300";
        var run = Read(Rows(100, "10,NA,NA,NA") + Rows(250, good) + Rows(2, bad) + Rows(750, good) + Rows(1, bad), header);
        Assert.False(run.IsReliable);
        Assert.Single(run.Warnings, w => w.Contains("MsBetweenPresents"));
        Assert.Equal(1000, Assert.Single(run.PresentModes).Value);
        Assert.Equal(1, run.IndependentFlipShare);
        Assert.Equal(12, run.AvgPcLatencyMs);
        Assert.Equal(7, run.AvgFrameStartToDisplayMs);
    }

    [Fact]
    public void InvalidRowsWithoutTheSelectedStreamIdentity_DoNotContaminateThatStream()
    {
        const string header = "Application,ProcessID,SwapChainAddress,MsBetweenPresents\n";
        const string other = "other.exe,18,0xA,NA\ngame.exe,43,0xA,NA\ngame.exe,42,0xB,NA\n\n";
        var run = Read(Rows(600, "0xA,10") + other + Rows(500, "0xA,10"), header);
        Assert.True(run.IsReliable);
        Assert.Empty(run.Warnings);
    }
}
