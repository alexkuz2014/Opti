using Opti.Core.Fixes;
using Opti.Core.Json;
using Opti.Measure.Stats;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class IncompleteSeriesEvidenceTests
{
    private static List<MeasurementRun> Series(double ms, int count = 2) =>
        Enumerable.Range(1, count).Select(i => new MeasurementRun
        {
            Label = $"private test #{i}", Source = "ETW",
            Conditions = new() { ProcessName = "game", OnAcPower = true, RequestedDurationSec = 10, WarmupSec = 0 },
            FrameTimesMs = Enumerable.Repeat(ms, (int)(10_000 / ms)).ToList(),
        }).ToList();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DeclinedThirdRun_BlocksVerdictWithoutDiscardingEitherCompletedRun(bool before)
    {
        var s = new TuneSession { Before = Series(20), After = Series(10) };
        var prefix = before ? s.Before : s.After;
        Assert.True(BaselineEvidence.CanUse(prefix));
        Assert.Equal(Verdict.Better, TuneWorkflow.CompareMeasurements(s).Overall);

        var captured = OptiJson.Serialize(prefix);
        var marker = BaselineEvidence.MarkIncomplete(prefix, 3);
        Assert.NotNull(marker);
        Assert.Contains("2 из 3", marker);
        Assert.DoesNotContain("private", marker);
        Assert.False(BaselineEvidence.CanUse(prefix));
        Assert.Contains(Comparer.CheckSeries(prefix, "A"), w => w.Contains(marker));
        var saved = OptiJson.Deserialize<TuneSession>(OptiJson.Serialize(s));
        var result = TuneWorkflow.CompareMeasurements(saved);
        Assert.False(result.Reliable);
        Assert.Equal(Verdict.Insufficient, result.Overall);
        Assert.All(result.Metrics, m => Assert.Equal(Verdict.Insufficient, m.Verdict));
        var fps = Assert.Single(result.Metrics, m => m.Metric.Id == MetricId.AvgFps);
        Assert.Equal(new double[] { 50, 50 }, fps.BeforeRuns);
        Assert.Equal(new double[] { 100, 100 }, fps.AfterRuns);
        var reopened = before ? saved.Before : saved.After;
        Assert.All(reopened, r =>
        {
            Assert.Equal(marker, Assert.Single(r.Warnings));
            r.Warnings.Clear();
        });
        Assert.Equal(captured, OptiJson.Serialize(reopened)); // Сохранились все интервалы и условия съёмки.
    }

    [Fact]
    public void OneMarkerPerRun_PreservesOtherWarnings()
    {
        var prefix = Series(10, 1);
        prefix[0].Warnings.Add("Предупреждение измерителя");
        var marker = BaselineEvidence.MarkIncomplete(prefix, 2);
        Assert.NotNull(marker);
        Assert.Equal(marker, BaselineEvidence.MarkIncomplete(prefix, 2));
        Assert.Equal(new[] { "Предупреждение измерителя", marker }, prefix[0].Warnings);
    }

    [Fact]
    public void EmptyResultAddsNoPlaceholder_AndACompleteRetryKeepsAllRunsUsable()
    {
        var complete = Series(20, 0);
        Assert.Null(BaselineEvidence.MarkIncomplete(complete, 3));
        Assert.Empty(complete);
        Assert.False(BaselineEvidence.CanUse(complete));

        complete.AddRange(Series(20, 3));
        Assert.Null(BaselineEvidence.MarkIncomplete(complete, 3));
        Assert.All(complete, r => Assert.Empty(r.Warnings));
        Assert.True(BaselineEvidence.CanUse(complete));
        Assert.Empty(Comparer.CheckSeries(complete, "A"));
        Assert.Equal(Verdict.Better, new Comparer().Compare(complete, Series(10)).Overall);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PartialSeriesCannotAuthorizeAbWriteOrKeepVariantB(bool partialA)
    {
        var dir = Directory.CreateTempSubdirectory("opti-series-decline-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 10);
            var workflow = services.Workflow;
            var session = new TuneSession { Profile = services.Profile };
            var a = Series(20);
            var b = Series(10);
            BaselineEvidence.MarkIncomplete(partialA ? a : b, 3);
            workflow.StartAb(session, FixIds.HagsAb);
            workflow.RecordAbA(session, a);
            if (partialA)
            {
                var error = Assert.Throws<InvalidOperationException>(() => workflow.ApplyAbB(session));
                Assert.Contains("2 из 3", error.Message);
                Assert.Equal(AbPhase.MeasureA, Assert.Single(session.AbTests).Phase);
                Assert.Empty(services.Journal.GetAll());
                return;
            }

            workflow.ApplyAbB(session); // Эмуляция в памяти.
            session.AppliedAt = DateTimeOffset.UnixEpoch;
            Assert.True(workflow.ResumeAbIfRebooted(session));
            var (ab, comparison, rollback) = workflow.DecideAb(session, b);
            Assert.False(ab.KeptB);
            Assert.Equal(Verdict.Insufficient, comparison.Overall);
            Assert.DoesNotContain(FixIds.HagsAb, session.AppliedFixIds);
            Assert.NotEmpty(rollback!.Restored);
            Assert.Empty(rollback.Errors);
            var saved = Assert.Single(workflow.Store.Load(session.Id)!.AbTests);
            Assert.Equal(Verdict.Insufficient, saved.Verdict);
            Assert.All(saved.RunsB, r => Assert.Contains("2 из 3", Assert.Single(r.Warnings)));
        }
        finally { dir.Delete(true); }
    }
}
