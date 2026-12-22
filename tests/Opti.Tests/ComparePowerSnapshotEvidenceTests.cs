using Opti.Core.Json;
using Opti.Measure.Capture;
using Opti.Measure.Stats;
using Opti.Workflow.Measuring;

namespace Opti.Tests;

public sealed class ComparePowerSnapshotEvidenceTests
{
    private static MeasurementRun Capture(string source, int ms, bool? onAc)
    {
        var request = new MeasureRequest("игра", 10, 0, "game");
        int samples = 0;
        RunConditions Snapshot(string process, string scenario)
        {
            samples++;
            return new() { ProcessName = process, Scenario = scenario, OnAcPower = onAc };
        }

        int frames = 10_000 / ms;
        MeasurementRun run;
        if (source == "ETW")
        {
            var stamps = Enumerable.Range(0, frames + 1).Select(i => (double)i * ms).ToArray();
            run = GameCaptureEvidence.FromEtw(request, new(12, "game", stamps.Length), stamps, Snapshot);
        }
        else
        {
            var csv = "Application,ProcessID,MsBetweenPresents\n" + string.Concat(Enumerable.Repeat($"game.exe,12,{ms}\n", frames));
            run = GameCaptureEvidence.FromPresentMon(request, PresentMonCsv.Parse(new StringReader(csv)), Snapshot);
        }
        Assert.Equal(1, samples);
        Assert.True(run.IsReliable);
        return OptiJson.Deserialize<MeasurementRun>(OptiJson.Serialize(run));
    }

    [Theory]
    [InlineData("ETW")]
    [InlineData("PresentMon")]
    public void OneOfflineSnapshotWithholdsTheVerdictWithoutDiagnosingAWholeRun(string source)
    {
        var before = new[] { Capture(source, 20, true), Capture(source, 20, true) };
        var after = new[] { Capture(source, 10, true), Capture(source, 10, false) };
        var result = new Comparer { BootstrapIterations = 10 }.Compare(before, after);
        Assert.Equal(Verdict.Insufficient, result.Overall);
        Assert.All(result.Metrics, m => Assert.Equal(Verdict.Insufficient, m.Verdict));
        var fps = Assert.Single(result.Metrics, m => m.Metric.Id == MetricId.AvgFps);
        Assert.Equal(50, fps.Before);
        Assert.Equal(100, fps.After);
        Assert.Equal(2, result.Warnings.Count);
        Assert.Contains(result.Warnings, w => w.Contains("есть / нет"));
        Assert.Contains(result.Warnings, w => w.Contains("нельзя судить о наличии батареи")
            && w.Contains("питании в остальное время") && w.Contains("влиянии на кадры"));
        Assert.All(result.Warnings, w =>
        {
            Assert.Contains("в момент проверки", w);
            Assert.DoesNotContain("от батареи", w);
            Assert.DoesNotContain("занижены", w);
        });
        Assert.Equal(result.Warnings, Comparer.CheckSeries(after, "B"));
    }

    [Theory]
    [InlineData(true, true, 0)]
    [InlineData(false, false, 1)]
    [InlineData(null, null, 1)]
    [InlineData(true, null, 1)]
    [InlineData(false, null, 2)]
    public void OfflineAndMissingRemainDistinct(bool? first, bool? second, int expectedWarnings)
    {
        var series = new[] { Capture("ETW", 20, first), Capture("ETW", 20, second) };
        var result = new Comparer { BootstrapIterations = 10 }.Compare(series, series);
        Assert.Equal(expectedWarnings, result.Warnings.Count);
        Assert.Equal(expectedWarnings == 0 ? Verdict.NoChange : Verdict.Insufficient, result.Overall);
        Assert.All(result.Warnings, w => Assert.Contains("в момент проверки", w));
        Assert.Equal(first == false, result.Warnings.Any(w => w.Contains("наличии батареи")));
        if (first is not null && second is null)
            Assert.Contains(result.Warnings, w => w.Contains("нет данных"));
    }
}
