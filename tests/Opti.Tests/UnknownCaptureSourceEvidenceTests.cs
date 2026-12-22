using Opti.Core.Fixes;
using Opti.Core.Json;
using Opti.Measure.Stats;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class UnknownCaptureSourceEvidenceTests
{
    private static List<MeasurementRun> Series(int ms, string? source) =>
        Enumerable.Range(1, 2).Select(i => new MeasurementRun
        {
            Label = $"run #{i}", Source = source,
            Conditions = new()
            {
                ProcessName = source?.Trim().Equals("Opti.Bench", StringComparison.OrdinalIgnoreCase) == true ? "Opti.Bench" : "game",
                OnAcPower = true, RequestedDurationSec = 10, WarmupSec = 0,
            },
            FrameTimesMs = Enumerable.Repeat((double)ms, 10_000 / ms).ToList(),
        }).ToList();

    [Theory]
    [InlineData("unknown")]
    [InlineData("archive CSV")]
    [InlineData("ETW-backup")]
    [InlineData("PresentMon 2")]
    [InlineData("Opti.Bench.exe")]
    public void IdenticalUnsupportedLabelsDoNotProveASharedCaptureMethod(string source)
    {
        var raw = OptiJson.Serialize(new TuneSession { Before = Series(20, source), After = Series(10, source) });
        var saved = OptiJson.Deserialize<TuneSession>(raw);
        Assert.All(saved.Before.Concat(saved.After), run => Assert.True(run.IsReliable));
        var result = TuneWorkflow.CompareMeasurements(saved);
        Assert.Equal(Verdict.Insufficient, result.Overall);
        Assert.False(result.Reliable);
        Assert.All(result.Metrics, m => Assert.Equal(Verdict.Insufficient, m.Verdict));
        Assert.Contains("источник", Assert.Single(result.Warnings));
        Assert.DoesNotContain(source, result.Warnings[0]);
        var fps = Assert.Single(result.Metrics, m => m.Metric.Id == MetricId.AvgFps);
        Assert.Equal(new double[] { 50, 50 }, fps.BeforeRuns);
        Assert.Equal(new double[] { 100, 100 }, fps.AfterRuns);
        Assert.NotEmpty(Comparer.CheckSeries(saved.Before, "A"));
        Assert.Equal(Verdict.Insufficient, new Comparer { BootstrapIterations = 20 }.Compare(saved.After, saved.Before).Overall);
        Assert.Equal(raw, OptiJson.Serialize(saved));
    }

    [Theory]
    [InlineData("ETW", " etw ")]
    [InlineData("PresentMon", "PRESENTMON ")]
    [InlineData("Opti.Bench", " Opti.bench")]
    [InlineData(null, null)]
    [InlineData(null, " ")]
    public void ExistingSourcesAndAllOmittedLegacyDataStayComparable(string? source, string? equivalent)
    {
        var a = Series(20, source);
        var b = Series(10, equivalent);
        Assert.Empty(Comparer.CheckSeries(a, "A"));
        Assert.Empty(Comparer.CheckSeries(b, "B"));
        Assert.Equal(Verdict.Better, new Comparer { BootstrapIterations = 20 }.Compare(a, b).Overall);
    }

    [Fact]
    public void UnsupportedAStopsBeforeWritingB()
    {
        var dir = Directory.CreateTempSubdirectory("opti-unknown-source-a-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 10);
            var wf = services.Workflow;
            var session = new TuneSession { Profile = services.Profile, MeasureMode = MeasureMode.Game };
            var ab = wf.StartAb(session, FixIds.HagsAb);
            wf.RecordAbA(session, Series(20, "unknown"));
            var error = Assert.Throws<InvalidOperationException>(() => wf.ApplyAbB(session));
            Assert.Contains("источник", error.Message);
            Assert.Empty(services.Journal.GetAll());
            Assert.Equal(AbPhase.MeasureA, ab.Phase);
            Assert.Equal(2, ab.RunsA.Count);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void PreviouslyAppliedBDoesNotStayOnTheBasisOfMatchingUnknownLabels()
    {
        var dir = Directory.CreateTempSubdirectory("opti-unknown-source-b-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 10);
            var wf = services.Workflow;
            var session = new TuneSession { Profile = services.Profile, MeasureMode = MeasureMode.Game };
            var ab = wf.StartAb(session, FixIds.HagsAb);
            wf.RecordAbA(session, Series(20, "ETW"));
            wf.ApplyAbB(session); // Только имитация записи в памяти.
            ab.Phase = AbPhase.MeasureB;
            foreach (var run in ab.RunsA) run.Source = "archive CSV";
            wf.Store.Save(session);
            var reopened = wf.Store.Load(session.Id)!;
            var b = Series(10, "archive CSV");
            var (decision, result, rollback) = wf.DecideAb(reopened, b);
            Assert.False(decision.KeptB);
            Assert.Equal(Verdict.Insufficient, result.Overall);
            Assert.Contains(result.Warnings, w => w.Contains("источник"));
            Assert.NotEmpty(rollback!.Restored);
            Assert.Empty(rollback.Errors);
            Assert.DoesNotContain(FixIds.HagsAb, reopened.AppliedFixIds);
            Assert.Equal(OptiJson.Serialize(b), OptiJson.Serialize(decision.RunsB));
        }
        finally { dir.Delete(true); }
    }
}
