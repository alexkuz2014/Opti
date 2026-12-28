using Opti.Core.Json;
using Opti.Measure.Capture;
using Opti.Measure.Stats;
using Opti.Workflow.Measuring;

namespace Opti.Tests;

public sealed class PresentMonStreamEvidenceTests
{
    private const string Header = "Application,ProcessID,SwapChainAddress,MsBetweenPresents,PresentMode,MsPCLatency,DisplayLatency\n";
    private const string Target = "game.render";
    private const string First = "game.render.exe,42,0xABCDE,10,Hardware: Independent Flip,12,7\n";
    private const string Second = "game.render.exe,42,0xBEEF,20,Composed: Flip,80,40\n";
    private static string Repeat(int n, string row) => string.Concat(Enumerable.Repeat(row, n));
    private static List<PresentMonProcessData> Parse(string rows) => PresentMonCsv.Parse(new StringReader(Header + rows));

    private static MeasurementRun Measure(IReadOnlyList<PresentMonProcessData> streams, string? target = Target) =>
        GameCaptureEvidence.FromPresentMon(new MeasureRequest("игра", 10, 0, target), streams,
            (name, scene) => new() { ProcessName = name, Scenario = scene, OnAcPower = true });

    [Theory]
    [InlineData(null)]
    [InlineData("game.render")]
    public void InterleavedHalfWindows_DoNotAddUpToAFullCapture(string? target)
    {
        // 500 × 10 мс и 250 × 20 мс: обе цепочки по 5 с, а не одна на 10 с.
        var streams = Parse(Repeat(250, First + Second + First));
        var run = Measure(streams, target);
        Assert.False(run.IsReliable);
        Assert.Equal(5, run.DurationSec);
        Assert.Equal(500, run.FrameTimesMs.Count);
        Assert.All(run.FrameTimesMs, ms => Assert.Equal(10, ms));
        Assert.Contains(run.Warnings, w => w.Contains("вместо 10 с"));
        Assert.Equal(2, streams.Count);
        Assert.Equal(250, streams[1].FrameTimesMs.Count);
        Assert.All(streams[1].FrameTimesMs, ms => Assert.Equal(20, ms));
        Assert.Equal(80, streams[1].PcLatencyMs[0]);
        Assert.Equal(500, Assert.Single(run.PresentModes).Value);
        Assert.Equal(1, run.IndependentFlipShare);
        Assert.Equal(12, run.AvgPcLatencyMs);
        Assert.Equal(7, run.AvgFrameStartToDisplayMs);
    }

    [Theory]
    [InlineData("game.render.exe,42,0xBEEF")]
    [InlineData("game.render.exe,42,")]
    [InlineData("game.render.exe,43,0xABCDE")]
    [InlineData(@"C:\PrivateFixture\Game.Render.EXE,43,0xABCDE")]
    public void MultipleFullStreams_WithTheSameGameName_AreOnlyDescriptive(string other)
    {
        var streams = Parse(Repeat(500, First + other + ",20,Composed: Flip,80,40\n" + First));
        var after = new[] { Measure(streams), Measure(streams, null) };
        foreach (var run in after)
        {
            Assert.False(run.IsReliable);
            Assert.Equal(10, run.DurationSec);
            Assert.Equal(1000, run.FrameTimesMs.Count);
            Assert.Contains(run.Warnings, w => w.Contains("несколько") && w.Contains("PresentMon"));
            Assert.Equal(1, run.IndependentFlipShare);
            Assert.Equal(12, run.AvgPcLatencyMs);
            Assert.Equal(7, run.AvgFrameStartToDisplayMs);
            var json = OptiJson.Serialize(run);
            Assert.DoesNotContain("PrivateFixture", json);
            Assert.DoesNotContain("0xABCDE", json);
            Assert.DoesNotContain("0xBEEF", json);
        }
        Assert.NotEmpty(Comparer.CheckSeries(after, "A"));
        var baseline = Parse(Repeat(500, Second));
        var result = new Comparer { BootstrapIterations = 20 }.Compare([Measure(baseline), Measure(baseline)], after);
        Assert.Equal(Verdict.Insufficient, result.Overall);
        var fps = Assert.Single(result.Metrics, m => m.Metric.Id == MetricId.AvgFps);
        Assert.Equal(50, fps.Before);
        Assert.Equal(100, fps.After);
    }

    [Fact]
    public void AutoSelection_KeepsProcessRankingButNeverPoolsStreamsForDuration()
    {
        // Изначально у игры 1000 интервалов, у другой программы 800.
        // После разделения цепочек нельзя молча переключиться на другую программу.
        var streams = Parse(Repeat(500, First + Second) + Repeat(800, "other.exe,98,0xABCDE,12.5,Flip,5,4\n"));
        var run = Measure(streams, null);
        Assert.Equal(Target, run.Conditions.ProcessName);
        Assert.Equal(500, run.FrameTimesMs.Count);
        Assert.False(run.IsReliable);
        var other = Measure(streams, "other");
        Assert.True(other.IsReliable);
        Assert.Equal(800, other.FrameTimesMs.Count);
        Assert.Equal(5, other.AvgPcLatencyMs);
    }

    [Fact]
    public void SameAddress_IgnoresCaseAndPadding_AndPreservesRowOrder()
    {
        var streams = PresentMonCsv.Parse(new StringReader(
            "Application,ProcessID, swapchainaddress ,msBetweenPresents\n" +
            Repeat(500, "game.render.exe,42,0xabcd,9\ngame.render.exe,42, 0XABCD ,11\n")));
        var run = Measure(streams);
        Assert.Single(streams);
        Assert.True(run.IsReliable);
        Assert.Equal(RepeatFrames(), run.FrameTimesMs);

        static IEnumerable<double> RepeatFrames() => Enumerable.Range(0, 1000).Select(i => i % 2 == 0 ? 9d : 11d);
    }

    [Fact]
    public void AbsentChainColumn_KeepsLegacyApplicationAndPidGrouping()
    {
        var streams = PresentMonCsv.Parse(new StringReader(
            "Application,ProcessID,msBetweenPresents\n" +
            Repeat(500, "game.render.exe,42,10\ngame.render.exe,42,10\nother.exe,43,20\n")));
        Assert.Equal(2, streams.Count);
        Assert.Equal(42, streams[0].ProcessId);
        Assert.Equal(1000, streams[0].FrameTimesMs.Count);
        Assert.True(Measure(streams).IsReliable);
    }
}
