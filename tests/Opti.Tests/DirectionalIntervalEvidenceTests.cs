using Opti.Core.Fixes;
using Opti.Measure.Stats;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class DirectionalIntervalEvidenceTests
{
    private static MeasurementRun Run(string label, int every, double spikeMs) => new()
    {
        Label = label,
        Source = "ETW",
        Conditions = new RunConditions { ProcessName = "fixture", OnAcPower = true },
        FrameTimesMs = Enumerable.Range(0, 6000).Select(i => i % every == 0 ? spikeMs : 10.0).ToList(),
    };

    private static List<MeasurementRun> Baseline() => [Run("A1", 50, 26), Run("A2", 50, 26)];

    // В каждом прогоне худшие 60 кадров в среднем по 25 мс. При объединении в худшие 120
    // попадают 6 кадров по 160 мс и 114 по 25 мс: результат хуже 26 мс, хотя по прогонам лучше.
    private static List<MeasurementRun> MixedTail() => [Run("B1", 33, 25), Run("B2", 1000, 160)];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OppositeIntervalDirection_NeverJustifiesKeepOrRegression(bool reverse)
    {
        var dir = Directory.CreateTempSubdirectory("opti-interval-direction-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 10);
            services.Settings.RollbackWhenNoEffect = true;
            var session = new TuneSession
            {
                Profile = services.Profile,
                Before = reverse ? MixedTail() : Baseline(),
                After = reverse ? Baseline() : MixedTail(),
            };
            var outcome = services.Workflow.Compare(session);
            var result = outcome.Result;
            var low = result.Metrics.Single(m => m.Metric.Id == MetricId.Low1Fps);
            Assert.Equal(0, low.RunSpread);
            Assert.Equal(40, reverse ? low.Before : low.After);
            Assert.Equal(1000d / 26, reverse ? low.After : low.Before);
            Assert.True(reverse ? low.BeforeCi.High < low.AfterCi.Low : low.AfterCi.High < low.BeforeCi.Low);
            Assert.Contains(result.Warnings, w => w.Contains("1 % low") && w.Contains("противоположные"));
            Assert.False(result.Reliable);
            Assert.All(result.Metrics, m => Assert.Equal(Verdict.Insufficient, m.Verdict));
            Assert.Equal(Verdict.Insufficient, result.Overall);
            Assert.Equal(Recommendation.NeedMoreData, outcome.Recommendation);
            Assert.Equal(SessionOutcome.Unknown, services.Workflow.Store.Load(session.Id)!.Outcome);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void MixedTail_TheAbDecisionDoesNotKeepAnUnprovenVariant()
    {
        var dir = Directory.CreateTempSubdirectory("opti-interval-ab-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 10);
            var workflow = services.Workflow;
            var session = new TuneSession { Profile = services.Profile };
            workflow.StartAb(session, FixIds.HagsAb);
            workflow.RecordAbA(session, Baseline());
            workflow.ApplyAbB(session); // Только эмуляция в памяти.
            session.AppliedAt = DateTimeOffset.UnixEpoch;
            Assert.True(workflow.ResumeAbIfRebooted(session));

            var (ab, result, rollback) = workflow.DecideAb(session, MixedTail());
            Assert.Contains(result.Warnings, w => w.Contains("1 % low"));
            Assert.Equal(Verdict.Insufficient, ab.Verdict);
            Assert.False(ab.KeptB);
            Assert.DoesNotContain(FixIds.HagsAb, session.AppliedFixIds);
            Assert.NotEmpty(rollback!.Restored);
            Assert.Empty(rollback.Errors);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void DifferenceInsideRunSpread_RemainsInconclusiveRatherThanDirectional()
    {
        var mixed = new[] { Run("B1", 33, 25), Run("B2", 1000, 170) };
        var result = new Comparer { BootstrapIterations = 200 }.Compare(Baseline(), mixed);
        var low = result.Metrics.Single(m => m.Metric.Id == MetricId.Low1Fps);
        Assert.True(low.After > low.Before && low.After - low.Before < low.RunSpread);
        Assert.True(low.AfterCi.High < low.BeforeCi.Low);
        Assert.Equal(Verdict.NoChange, low.Verdict);
        Assert.True(result.Reliable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameDirection_StillAllowsARepeatableDifference(bool reverse)
    {
        var baseline = Baseline();
        var consistent = new[] { Run("B1", 50, 25), Run("B2", 50, 25) };
        var comparer = new Comparer { BootstrapIterations = 200 };
        var result = reverse ? comparer.Compare(consistent, baseline) : comparer.Compare(baseline, consistent);

        Assert.True(result.Reliable);
        Assert.Empty(result.Warnings);
        Assert.Equal(reverse ? Verdict.Worse : Verdict.Better, result.Overall);
        Assert.Equal(result.Overall, result.Metrics.Single(m => m.Metric.Id == MetricId.Low1Fps).Verdict);
    }
}
