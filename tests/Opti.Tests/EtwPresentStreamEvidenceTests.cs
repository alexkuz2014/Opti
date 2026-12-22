using Opti.Core.Json;
using Opti.Measure.Capture;
using Opti.Measure.Stats;
using Opti.Workflow.Measuring;

namespace Opti.Tests;

public sealed class EtwPresentStreamEvidenceTests
{
    // Только подставные события. ETW, системные процессы и датчики не запускаются.
    private static readonly Guid First = new("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Second = new("00000000-0000-0000-0000-000000000002");
    private const string Game = "game.render";

    private static string Name(int pid) => pid switch
    {
        42 => Game, 43 => "GAME.Render", 44 => "game.render.tool", 45 => "dwm",
        _ => throw new ArgumentOutOfRangeException(nameof(pid)),
    };

    private static void Add(PresentEventLog events, int pid, Guid provider, int ms, int duration = 10_000, int start = 0)
    {
        for (int i = 0; i <= duration; i += ms) events.Record(pid, provider, start + i);
    }

    private static MeasurementRun Read(PresentEventLog events, string? game = Game)
    {
        var request = new MeasureRequest("игра", 10, 0, game);
        var process = events.GuessGameProcess(GameCaptureEvidence.RequestedExe(request), Name, out bool ambiguous);
        Assert.NotNull(process);
        var timestamps = events.GetTimestamps(process.Pid);
        Assert.Equal(process.Presents, timestamps.Count);
        return GameCaptureEvidence.FromEtw(request, process, timestamps,
            (name, scene) => new() { ProcessName = name, Scenario = scene, OnAcPower = true }, ambiguous);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("game.render.exe")]
    public void InterleavedProviders_DoNotDoubleTheFrameRate(string? game)
    {
        var events = new PresentEventLog();
        // 501 и 500 событий с шагом 20 мс; вместе казались одной серией 100 FPS.
        for (int t = 0; t <= 10_000; t += 10)
            events.Record(42, t % 20 == 0 ? First : Second, t);

        var run = Read(events, game);
        Assert.Equal(10, run.DurationSec);
        Assert.Equal(500, run.FrameTimesMs.Count);
        Assert.All(run.FrameTimesMs, ms => Assert.Equal(20, ms));
        Assert.False(run.IsReliable);
        Assert.Contains(run.Warnings, w => w.Contains("несколько") && w.Contains("ETW"));
        Assert.DoesNotContain(First.ToString(), OptiJson.Serialize(run));
        Assert.False(OptiJson.Deserialize<MeasurementRun>(OptiJson.Serialize(run)).IsReliable);
    }

    [Fact]
    public void SeparatedIntervalsFromDifferentProviders_DoNotFillTheRequestedWindow()
    {
        var events = new PresentEventLog();
        Add(events, 42, Second, 10, 5_000);
        Add(events, 42, First, 20, 4_980, 5_020);
        var run = Read(events);
        Assert.Equal(5, run.DurationSec);
        Assert.Equal(500, run.FrameTimesMs.Count);
        Assert.Contains(run.Warnings, w => w.Contains("вместо 10 с"));
        Assert.False(run.IsReliable);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("GAME.RENDER")]
    public void DistinctPidsWithTheSameName_NeverApproveAnApparentImprovement(string? game)
    {
        var baseline = new PresentEventLog();
        Add(baseline, 42, First, 20);
        var events = new PresentEventLog();
        Add(events, 43, First, 20);
        Add(events, 42, First, 10);

        var after = Read(events, game);
        Assert.Equal(10, after.DurationSec);
        Assert.Equal(1000, after.FrameTimesMs.Count);
        Assert.False(after.IsReliable);
        Assert.Contains(after.Warnings, w => w.Contains("несколько") && w.Contains("ETW"));
        Assert.NotEmpty(Comparer.CheckSeries([after, Read(events)], "B"));
        var comparison = new Comparer { BootstrapIterations = 20 }
            .Compare([Read(baseline), Read(baseline)], [after, Read(events)]);
        Assert.Equal(Verdict.Insufficient, comparison.Overall);
        var fps = Assert.Single(comparison.Metrics, m => m.Metric.Id == MetricId.AvgFps);
        Assert.Equal(50, fps.Before);
        Assert.Equal(100, fps.After);
    }

    [Fact]
    public void AutoRanksByProcessActivity_ButOnlyReportsOneStream()
    {
        var events = new PresentEventLog();
        Add(events, 45, First, 5);
        Add(events, 44, First, 12);
        Add(events, 42, First, 20);
        Add(events, 42, Second, 25);
        var run = Read(events, null);
        Assert.Equal(Game, run.Conditions.ProcessName);
        Assert.Equal(500, run.FrameTimesMs.Count);
        Assert.False(run.IsReliable);
        // Конфликт в другом процессе со схожим именем не портит выбранную игру.
        var other = Read(events, "game.render.tool");
        Assert.True(other.IsReliable);
        Assert.Equal(833, other.FrameTimesMs.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("game.render")]
    public void OneProviderPerProcess_PreservesOrderAndReturnsIndependentSnapshots(string? game)
    {
        var events = new PresentEventLog();
        Add(events, 45, First, 4);
        Add(events, 44, First, 25);
        events.Record(42, Second, 0);
        for (int t = 0; t < 10_000; t += 20)
        {
            events.Record(42, Second, t + 9);
            events.Record(42, Second, t + 20);
        }

        events.GetTimestamps(42).Clear();
        var run = Read(events, game);
        Assert.True(run.IsReliable);
        Assert.Equal(Game, run.Conditions.ProcessName);
        Assert.Equal(Enumerable.Range(0, 1000).Select(i => i % 2 == 0 ? 9d : 11d), run.FrameTimesMs);
        Assert.Null(events.GuessGameProcess("missing.exe", Name, out _));
        Assert.Empty(events.GetTimestamps(77));
    }
}
