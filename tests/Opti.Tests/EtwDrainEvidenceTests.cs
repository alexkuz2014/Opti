using Opti.Core.Json;
using Opti.Measure.Capture;
using Opti.Measure.Stats;
using Opti.Workflow.Measuring;

namespace Opti.Tests;

public sealed class EtwDrainEvidenceTests
{
    // Подставные метки одной игры и одного источника. Ни ETW, ни датчики не запускаются.
    private static MeasurementRun Read(int ms, int frames, bool drained)
    {
        var timestamps = Enumerable.Range(0, frames + 1).Select(i => 525d + i * ms).ToArray();
        return GameCaptureEvidence.FromEtw(new("игра", 10, 0, "game"), new(2, "game", timestamps.Length),
            timestamps, (name, scene) => new() { ProcessName = name, Scenario = scene, OnAcPower = true },
            traceDrained: drained);
    }

    private static ComparisonResult Compare(int frames, bool drained) =>
        new Comparer { BootstrapIterations = 20 }.Compare(
            [Read(20, 500, true), Read(20, 500, true)],
            [Read(10, frames, drained), Read(10, frames, drained)]);

    [Theory]
    [InlineData(950)]
    [InlineData(1000)]
    public void WithinDurationTolerance_StillRequiresAFinishedReader(int frames)
    {
        var pending = new TaskCompletionSource<bool>();
        bool drained = PresentEventLog.StopAndDrain(pending.Task, () => true, TimeSpan.Zero);
        Assert.False(drained);
        pending.SetResult(true); // Поздний ответ не меняет сохранённый статус.

        Assert.Equal(Verdict.Better, Compare(frames, true).Overall);
        var result = Compare(frames, drained);
        Assert.Equal(Verdict.Insufficient, result.Overall);
        Assert.All(result.Metrics, m => Assert.Equal(Verdict.Insufficient, m.Verdict));
        var fps = Assert.Single(result.Metrics, m => m.Metric.Id == MetricId.AvgFps);
        Assert.Equal(new double[] { 50, 50 }, fps.BeforeRuns);
        Assert.Equal(new double[] { 100, 100 }, fps.AfterRuns);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    public void StopAndPumpMustBothConfirm(bool stopOk, bool pumpOk, bool complete)
    {
        var reader = new TaskCompletionSource<bool>();
        int stops = 0;
        bool confirmed = PresentEventLog.StopAndDrain(reader.Task, () =>
        {
            stops++;
            reader.SetResult(pumpOk);
            return stopOk;
        }, TimeSpan.Zero);
        Assert.Equal(1, stops);
        Assert.Equal(complete, confirmed);

        var run = Read(10, 950, confirmed);
        var restored = OptiJson.Deserialize<MeasurementRun>(OptiJson.Serialize(run));
        Assert.Equal(9.5, restored.DurationSec);
        Assert.Equal(950, restored.FrameTimesMs.Count);
        Assert.All(restored.FrameTimesMs, ms => Assert.Equal(10, ms));
        Assert.Equal(complete, restored.IsReliable);
        var issues = Comparer.CheckSeries([Read(10, 950, true), restored], "A");
        if (complete)
        {
            Assert.Empty(restored.Warnings);
            Assert.Empty(issues);
        }
        else
        {
            Assert.Contains("ETW", Assert.Single(restored.Warnings));
            Assert.Contains(issues, w => w.Contains("завершение записи"));
            Assert.Equal(Verdict.Insufficient, Compare(950, confirmed).Overall);
        }
    }

    [Fact]
    public void MissingReaderStillStopsAndCannotCreateFrames()
    {
        int stops = 0;
        bool drained = PresentEventLog.StopAndDrain(null, () => { stops++; return true; }, TimeSpan.Zero);
        Assert.Equal(1, stops);
        Assert.False(drained);
        Assert.False(Read(10, 1000, drained).IsReliable);
        var error = Assert.Throws<InvalidOperationException>(() => Read(10, 0, drained));
        Assert.Contains("нет пригодных кадров", error.Message);
    }

    [Fact]
    public void AlreadyCompletedReaderDoesNotImplyAnInterruption() =>
        Assert.True(PresentEventLog.StopAndDrain(Task.FromResult(true), () => true, TimeSpan.Zero));

    [Fact]
    public void ReaderFailuresAndCancellationAreNotTurnedIntoSuccessfulSnapshots()
    {
        int stops = 0;
        bool Stop() { stops++; return false; }
        var fault = new InvalidOperationException("fixture");
        var failed = Assert.Throws<AggregateException>(() =>
            PresentEventLog.StopAndDrain(Task.FromException<bool>(fault), Stop, TimeSpan.Zero));
        Assert.Same(fault, failed.InnerException);
        var canceled = Assert.Throws<AggregateException>(() =>
            PresentEventLog.StopAndDrain(Task.FromCanceled<bool>(new CancellationToken(true)), Stop, TimeSpan.Zero));
        Assert.IsAssignableFrom<OperationCanceledException>(canceled.InnerException);
        Assert.Equal(2, stops);
        Assert.Same(fault, Assert.Throws<InvalidOperationException>(() =>
            PresentEventLog.StopAndDrain(Task.FromResult(true), () => throw fault, TimeSpan.Zero)));
    }
}
