using Opti.Core.Fixes;
using Opti.Core.Json;
using Opti.Measure.Capture;
using Opti.Measure.Stats;
using Opti.Workflow;
using Opti.Workflow.Measuring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class CapturePlanEvidenceTests
{
    // В обоих вариантах записано ровно десять секунд после прогрева.
    // Это укладывается в допуск ±10 % и для запроса на 10 с, и для запроса на 11 с.
    private static MeasurementRun Record(string source, int ms, int duration, int warmup)
    {
        if (source == "Opti.Bench") return Synthetic(ms, duration, warmup);
        var request = new MeasureRequest("прогон", duration, warmup, "game", "эпизод");
        int frames = (10 + warmup) * 1000 / ms;
        static RunConditions Capture(string game, string scene) =>
            new() { ProcessName = game, Scenario = scene, OnAcPower = true };
        if (source == "ETW")
        {
            var stamps = Enumerable.Range(0, frames + 1).Select(i => (double)i * ms).ToArray();
            return GameCaptureEvidence.FromEtw(request, new(12, "game", stamps.Length), stamps, Capture);
        }
        var csv = "Application,ProcessID,MsBetweenPresents\n" + string.Concat(Enumerable.Repeat($"game.exe,12,{ms}\n", frames));
        return GameCaptureEvidence.FromPresentMon(request, PresentMonCsv.Parse(new StringReader(csv)), Capture);
    }

    // Модель результата синтетического исполнителя, без запуска D3D11.
    private static MeasurementRun Synthetic(int ms, double? duration, double? warmup) => new()
    {
        Label = "тест",
        Source = "Opti.Bench",
        Conditions = new()
        {
            ProcessName = "Opti.Bench", Scenario = "синтетика", OnAcPower = true,
            RequestedDurationSec = duration, WarmupSec = warmup,
        },
        FrameTimesMs = Enumerable.Repeat((double)ms, 10000 / ms).ToList(),
    };

    private static List<MeasurementRun> Series(string source, int ms, int duration = 10, int warmup = 0) =>
        Enumerable.Range(1, 2).Select(_ => Record(source, ms, duration, warmup)).ToList();

    [Theory]
    [InlineData("ETW", 10, 5, "прогрев")]
    [InlineData("ETW", 11, 0, "длительность")]
    [InlineData("PresentMon", 10, 5, "прогрев")]
    [InlineData("PresentMon", 11, 0, "длительность")]
    [InlineData("Opti.Bench", 10, 5, "прогрев")]
    [InlineData("Opti.Bench", 11, 0, "длительность")]
    public void DifferentPlans_DontBecomeComparableWhenMeasuredWindowsHappenToMatch(
        string source, int duration, int warmup, string reason)
    {
        var before = Series(source, 20);
        var after = OptiJson.Deserialize<List<MeasurementRun>>(OptiJson.Serialize(Series(source, 10, duration, warmup)));
        Assert.All(before.Concat(after), r => { Assert.True(r.IsReliable); Assert.Equal(10, r.DurationSec); });
        var comparer = new Comparer { BootstrapIterations = 20 };
        var result = comparer.Compare(before, after);
        Assert.Equal(Verdict.Insufficient, result.Overall);
        Assert.All(result.Metrics, m => Assert.Equal(Verdict.Insufficient, m.Verdict));
        Assert.Contains(result.Warnings, w => w.Contains(reason));
        var fps = Assert.Single(result.Metrics, m => m.Metric.Id == MetricId.AvgFps);
        Assert.Equal(50, fps.Before);
        Assert.Equal(100, fps.After);
        Assert.Equal(Verdict.Insufficient, comparer.Compare(after, before).Overall);
        Assert.Contains(Comparer.CheckSeries([before[0], after[0]], "A"), w => w.Contains(reason));
    }

    [Theory]
    [InlineData("ETW")]
    [InlineData("PresentMon")]
    [InlineData("Opti.Bench")]
    public void EqualPlans_AllowDifferentFrameCounts(string source)
    {
        var session = new TuneSession { Before = Series(source, 20, 10, 5), After = Series(source, 10, 10, 5) };
        Assert.All(session.Before.Concat(session.After), run =>
        {
            Assert.Equal(10, run.Conditions.RequestedDurationSec);
            Assert.Equal(5, run.Conditions.WarmupSec);
        });
        var result = TuneWorkflow.CompareMeasurements(session);
        Assert.Empty(result.Warnings);
        Assert.Equal(Verdict.Better, result.Overall);
    }

    [Fact]
    public void OldRecords_AreNotGuessedFromCurrentSettings_OrTreatedAsZeroWarmup()
    {
        var old = new[] { Synthetic(20, null, null), Synthetic(20, null, null) };
        string json = OptiJson.Serialize(old);
        Assert.DoesNotContain("requestedDurationSec", json);
        Assert.DoesNotContain("warmupSec", json);
        old = OptiJson.Deserialize<MeasurementRun[]>(json);
        var comparer = new Comparer { BootstrapIterations = 20 };
        Assert.Equal(Verdict.Better, comparer.Compare(old, [Synthetic(10, null, null), Synthetic(10, null, null)]).Overall);
        var mixed = comparer.Compare(old, Series("Opti.Bench", 10));
        Assert.Equal(Verdict.Insufficient, mixed.Overall);
        Assert.Contains(mixed.Warnings, w => w.Contains("прогрев") && w.Contains("нет данных"));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(double.NaN, 0)]
    [InlineData(double.PositiveInfinity, 0)]
    [InlineData(10, -1)]
    [InlineData(10, double.NegativeInfinity)]
    [InlineData(10, double.NaN)]
    public void IdenticalInvalidPlans_DoNotMakeAValidBaseline(double duration, double warmup)
    {
        var issues = Comparer.CheckSeries([Synthetic(20, duration, warmup), Synthetic(20, duration, warmup)], "A");
        Assert.Contains(issues, w => w.Contains("Некорректные условия"));
    }

    [Theory]
    [InlineData(899, false)]
    [InlineData(900, true)]
    [InlineData(1100, true)]
    [InlineData(1101, false)]
    public void SyntheticWindow_MustBeCoveredEvenWhenTheStoredPlanMatches(int frames, bool valid)
    {
        var before = Series("Opti.Bench", 20);
        var after = Series("Opti.Bench", 10);
        after[0].FrameTimesMs.Clear();
        after[0].FrameTimesMs.AddRange(Enumerable.Repeat(10d, frames));
        var result = new Comparer { BootstrapIterations = 20 }.Compare(before, after);
        Assert.Equal(valid ? Verdict.Better : Verdict.Insufficient, result.Overall);
        if (!valid)
        {
            Assert.Contains(result.Warnings, w => w.Contains("длительность записи"));
            Assert.NotEmpty(Comparer.CheckSeries(after, "A"));
        }
    }

    [Fact]
    public void Ab_ChangedWarmupCannotJustifyKeepingTheSettingAfterReopen()
    {
        var dir = Directory.CreateTempSubdirectory("opti-plan-ab-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 10);
            var workflow = services.Workflow;
            var session = new TuneSession { Profile = services.Profile };
            workflow.StartAb(session, FixIds.HagsAb);
            workflow.RecordAbA(session, Series("Opti.Bench", 20));
            workflow.ApplyAbB(session); // Только эмуляция в памяти.
            session = workflow.Store.Load(session.Id)!;
            session.AppliedAt = DateTimeOffset.UnixEpoch;
            Assert.True(workflow.ResumeAbIfRebooted(session));

            var (ab, result, rollback) = workflow.DecideAb(session, Series("Opti.Bench", 10, warmup: 5));
            Assert.Equal(Verdict.Insufficient, ab.Verdict);
            Assert.Contains(result.Warnings, w => w.Contains("прогрев"));
            Assert.False(ab.KeptB);
            Assert.NotEmpty(rollback!.Restored);
            Assert.Empty(rollback.Errors);
        }
        finally { dir.Delete(true); }
    }
}
