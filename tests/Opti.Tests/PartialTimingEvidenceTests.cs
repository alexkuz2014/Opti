using Opti.Core.Fixes;
using Opti.Core.Json;
using Opti.Measure.Stats;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class PartialTimingEvidenceTests
{
    private static List<MeasurementRun> Series(double ms, double? planned, double? warmup,
        int actualSeconds = 10, string source = "ETW") => Enumerable.Range(1, 2).Select(i => new MeasurementRun
    {
        Label = $"run #{i}", Source = source,
        Conditions = new()
        {
            ProcessName = source == "Opti.Bench" ? source : "game", OnAcPower = true,
            RequestedDurationSec = planned, WarmupSec = warmup,
        },
        FrameTimesMs = Enumerable.Repeat(ms, (int)(actualSeconds * 1000 / ms)).ToList(),
    }).ToList();

    [Theory]
    [InlineData("ETW", null, 0d, 5)]
    [InlineData("ETW", 10d, null, 10)]
    [InlineData("PresentMon", null, 5d, 10)]
    [InlineData("PresentMon", 10d, null, 10)]
    [InlineData("Opti.Bench", null, 0d, 10)]
    [InlineData("Opti.Bench", 10d, null, 10)]
    public void RepeatedMissingField_IsNotAnAgreementOnThePlan(
        string source, double? planned, double? warmup, int actualSeconds)
    {
        var original = new TuneSession
        {
            Before = Series(20, planned, warmup, 10, source),
            After = Series(10, planned, warmup, actualSeconds, source),
            MeasureDurationSec = 10, // Пресет сессии не дополняет метаданные записи.
        };
        var json = OptiJson.Serialize(original);
        var saved = OptiJson.Deserialize<TuneSession>(json);
        Assert.All(saved.Before.Concat(saved.After), r => Assert.True(r.IsReliable));
        var result = TuneWorkflow.CompareMeasurements(saved);
        Assert.Equal(Verdict.Insufficient, result.Overall);
        Assert.False(result.Reliable);
        Assert.All(result.Metrics, m => Assert.Equal(Verdict.Insufficient, m.Verdict));
        var fps = Assert.Single(result.Metrics, m => m.Metric.Id == MetricId.AvgFps);
        Assert.Equal(new double[] { 50, 50 }, fps.BeforeRuns);
        Assert.Equal(new double[] { 100, 100 }, fps.AfterRuns);
        Assert.Contains(result.Warnings, w => w.Contains("длительность") && w.Contains("прогрев"));
        Assert.NotEmpty(Comparer.CheckSeries(saved.Before, "A"));
        Assert.Equal(Verdict.Insufficient, new Comparer { BootstrapIterations = 20 }.Compare(saved.After, saved.Before).Overall);
        Assert.Equal(json, OptiJson.Serialize(saved));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(10d, 0d)]
    [InlineData(10d, 5d)]
    public void AllLegacyOrCompletePlans_RemainComparable(double? planned, double? warmup)
    {
        var a = Series(20, planned, warmup);
        var b = Series(10, planned, warmup);
        Assert.Empty(Comparer.CheckSeries(a, "A"));
        Assert.Equal(Verdict.Better, new Comparer { BootstrapIterations = 20 }.Compare(a, b).Overall);
    }

    [Fact]
    public void PartialVariantA_StopsBeforeAnyWrite()
    {
        var dir = Directory.CreateTempSubdirectory("opti-partial-timing-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 10);
            var workflow = services.Workflow;
            var session = new TuneSession { Profile = services.Profile, MeasureMode = MeasureMode.Game };
            workflow.StartAb(session, FixIds.HagsAb);
            workflow.RecordAbA(session, Series(20, 10, null));
            var error = Assert.Throws<InvalidOperationException>(() => workflow.ApplyAbB(session));
            Assert.Contains("прогрев", error.Message);
            Assert.Empty(services.Journal.GetAll());
            Assert.Equal(AbPhase.MeasureA, Assert.Single(session.AbTests).Phase);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void AlreadyAppliedB_IncompleteStoredPlansCannotJustifyKeep()
    {
        var dir = Directory.CreateTempSubdirectory("opti-partial-timing-ab-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 10);
            var workflow = services.Workflow;
            var session = new TuneSession { Profile = services.Profile, MeasureMode = MeasureMode.Game };
            var ab = workflow.StartAb(session, FixIds.HagsAb);
            workflow.RecordAbA(session, Series(20, 10, 0));
            workflow.ApplyAbB(session); // Эмуляция: запись только в памяти.
            ab.Phase = AbPhase.MeasureB;
            ab.RunsA = Series(20, null, 0); // В возобновляемой сессии от плана A сохранился лишь прогрев.
            workflow.Store.Save(session);
            var reopened = workflow.Store.Load(session.Id)!;
            var (decision, comparison, rollback) = workflow.DecideAb(reopened, Series(10, null, 0, 5));
            Assert.False(decision.KeptB);
            Assert.Equal(Verdict.Insufficient, comparison.Overall);
            Assert.Contains(comparison.Warnings, w => w.Contains("длительность"));
            Assert.NotEmpty(rollback!.Restored);
            Assert.Empty(rollback.Errors);
            Assert.DoesNotContain(FixIds.HagsAb, reopened.AppliedFixIds);
        }
        finally { dir.Delete(true); }
    }
}
