using Opti.Core.Json;
using Opti.Measure.Capture;
using Opti.Measure.Stats;
using Opti.Workflow.Measuring;

namespace Opti.Tests;

public sealed class EtwRequestedIdentityEvidenceTests
{
    private const string Target = "game.render.exe";
    private static readonly MeasureRequest Request = new("игра", 10, 0, Target);

    // Только подставные события и ответы уже выполняемых проверок имени.
    private static void Record(PresentEventLog events, int pid, int start, int end, int ms = 10)
    {
        for (int t = start; t <= end; t += ms) events.Record(pid, Guid.Empty, t);
    }

    private static MeasurementRun Finish(PresentEventLog events, Func<int, string> resolve)
    {
        var game = events.GuessGameProcess(GameCaptureEvidence.RequestedExe(Request), resolve, out bool ambiguous);
        Assert.NotNull(game);
        return GameCaptureEvidence.FromEtw(Request, game, events.GetTimestamps(game.Pid),
            (name, scene) => new() { ProcessName = name, Scenario = scene, OnAcPower = true }, ambiguous);
    }

    private static MeasurementRun Baseline()
    {
        var events = new PresentEventLog();
        Record(events, 42, 0, 10000, 20);
        return Finish(events, _ => "game.render");
    }

    private static MeasurementRun Sequential(bool gap)
    {
        var events = new PresentEventLog();
        Record(events, 42, 0, 500);
        int calls = 0;
        var early = events.GuessGameProcess("GAME.RENDER.EXE", _ => { calls++; return "game.render"; }, out var multiple);
        Assert.Equal(42, early!.Pid);
        Assert.False(multiple);
        Assert.Equal(1, calls);

        // Имя первого процесса уже недоступно. Старая метка не может заменить текущую.
        if (gap) Assert.Null(events.GuessGameProcess(Target, _ => "pid 42", out _));
        Record(events, 43, 510, 10000);
        var run = Finish(events, pid => { calls++; return pid == 43 ? "GAME.Render" : "pid 42"; });
        Assert.Equal(3, calls); // один раз на PID в каждом из двух снимков с подсчётом
        Assert.Equal("GAME.Render", run.Conditions.ProcessName);
        Assert.Equal(949, run.FrameTimesMs.Count);
        Assert.Equal(9.49, run.DurationSec);
        return run;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreviouslyObservedGameExited_DifferentPidCannotProveAnImprovement(bool gap)
    {
        var after = Sequential(gap);
        var json = OptiJson.Serialize(after);
        var restored = OptiJson.Deserialize<MeasurementRun>(json);
        var result = new Comparer { BootstrapIterations = 20 }
            .Compare([Baseline(), Baseline()], [restored, Sequential(gap)]);
        Assert.Equal(Verdict.Insufficient, result.Overall);
        Assert.Contains("несколько", Assert.Single(restored.Warnings));
        Assert.DoesNotContain("pid 42", json);
        Assert.False(BaselineEvidence.CanUse([restored]));
        Assert.NotEmpty(Comparer.CheckSeries([restored, Baseline()], "A"));
        var fps = Assert.Single(result.Metrics, m => m.Metric.Id == MetricId.AvgFps);
        Assert.Equal(50, fps.Before);
        Assert.Equal(100, fps.After);
    }

    [Fact]
    public void ConcurrentConflictRemains_WhenOnlyThePreviouslySelectedPidIsStillNamed()
    {
        var events = new PresentEventLog();
        Record(events, 42, 0, 500);
        Record(events, 43, 0, 500, 20);
        var early = events.GuessGameProcess(Target, _ => "game.render", out var multiple);
        Assert.Equal(42, early!.Pid);
        Assert.True(multiple);
        Record(events, 42, 510, 10000);
        var run = Finish(events, pid => pid == 42 ? "game.render" : "pid 43");
        Assert.False(run.IsReliable);
        Assert.Equal(1000, run.FrameTimesMs.Count);
        Assert.Contains("несколько", Assert.Single(run.Warnings));
    }

    [Fact]
    public void SamePidOrOtherRequestedNames_DoNotInheritAConflictOrSubstituteAStaleMatch()
    {
        var events = new PresentEventLog();
        Record(events, 42, 0, 10000);
        Record(events, 43, 0, 10000);
        static string Name(int pid) => pid == 42 ? "game.render" : "game.render.tool";
        Assert.Equal(42, events.GuessGameProcess(Target, Name, out _)!.Pid);
        Assert.Equal(43, events.GuessGameProcess("game.render.tool.exe", Name, out _)!.Pid);
        Assert.Null(events.GuessGameProcess(Target, pid => $"pid {pid}", out _));
        var run = Finish(events, Name);
        Assert.True(run.IsReliable);
        Assert.Empty(run.Warnings);
        Assert.Equal(1000, run.FrameTimesMs.Count);
    }

    [Fact]
    public void UnrequestedNamesAreNotTrackedOrUsedToChangeAutomaticSelection()
    {
        var events = new PresentEventLog();
        Record(events, 42, 0, 500);
        Assert.Equal(42, events.GuessGameProcess(null, _ => "game.render", out _)!.Pid);
        Record(events, 43, 510, 10000);
        static string Name(int pid) => pid == 43 ? "game.render" : "pid 42";
        Assert.Equal(43, events.GuessGameProcess(null, Name, out var multiple)!.Pid);
        Assert.False(multiple);
        Assert.True(Finish(events, Name).IsReliable);
    }
}
