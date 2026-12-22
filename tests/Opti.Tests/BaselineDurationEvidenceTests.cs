using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class BaselineDurationEvidenceTests
{
    private static MeasurementRun Run(List<double> active, double? duration = 10, double? warmup = 5) => new()
    {
        Label = "до", Source = "Opti.Bench", FrameTimesMs = active,
        Conditions = new()
        {
            ProcessName = "Opti.Bench", OnAcPower = true,
            RequestedDurationSec = duration, WarmupSec = warmup,
        },
    };

    [Theory]
    [InlineData(899, false)]
    [InlineData(900, true)]
    [InlineData(1000, true)]
    [InlineData(1100, true)]
    [InlineData(1101, false)]
    public void ActiveWindow_UsesSameInclusiveToleranceAsComparison(int frames, bool allowed)
    {
        var run = Run(Enumerable.Repeat(10d, frames).ToList());
        Assert.True(run.IsReliable);
        Assert.Equal(allowed, !Comparer.CheckConditions([run], []).Any());
        Assert.Equal(allowed, BaselineEvidence.IsUsable(run));
        Assert.Equal(allowed, BaselineEvidence.CanUse([run]));
        Assert.Equal(allowed, BaselineEvidence.CanUse([Run(Enumerable.Repeat(20d, 500).ToList()), run]));
        Assert.Empty(run.Warnings);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidExplicitDuration_IsNotLegacy(double duration)
    {
        var run = Run(Enumerable.Repeat(10d, 1000).ToList(), duration);
        Assert.False(BaselineEvidence.IsUsable(run));
        Assert.NotEmpty(Comparer.CheckConditions([run], []));
    }

    [Fact]
    public void LegacySingleRun_WithNoPlan_DoesNotAcquireAnAssumedDuration()
    {
        var run = Run(Enumerable.Repeat(10d, 300).ToList(), null, null);
        Assert.True(BaselineEvidence.CanUse([run]));
        Assert.Null(run.Conditions.RequestedDurationSec);
    }

    [Fact]
    public void LongFrameCrossingWarmup_FullTimerDoesNotProveTheActiveWindowWasRecorded()
    {
        // Таймер дошёл до 15 с, но кадр с 4,9 до 6,5 с пересекает конец прогрева.
        List<double> raw = [.. Enumerable.Repeat(10d, 490), 1600, .. Enumerable.Repeat(10d, 850)];
        Assert.Equal(15000, raw.Sum());
        var run = Run(MeasurementRun.TrimWarmup(raw, 5));
        Assert.True(run.IsReliable);
        Assert.Equal(8.5, run.DurationSec);
        Assert.False(BaselineEvidence.CanUse([run]));
        Assert.Equal(850, run.FrameTimesMs.Count);
        Assert.Empty(run.Warnings);
    }

    [Fact]
    public async Task SavedEarlyClosePrefix_BlocksAutomaticWritesWithoutErasingFrames()
    {
        var dir = Directory.CreateTempSubdirectory("opti-short-baseline-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "laptop-optimus", _ => 8);
            var main = new MainViewModel(services);
            await main.Home.AnalyzeCommand.ExecuteAsync(null);
            var session = Assert.IsType<TuneSession>(main.Session);
            var prefix = Run(Enumerable.Repeat(10d, 600).ToList());
            services.Workflow.RecordBefore(session, [prefix]);

            var saved = Assert.IsType<TuneSession>(services.Workflow.Store.Load(session.Id));
            main.Session = saved;
            await main.StartAutoFlowAsync();
            var plan = Assert.IsType<AutoSetupViewModel>(main.CurrentPage);
            Assert.Contains("Исходный замер непригоден", plan.Notice);
            Assert.False(plan.StartCommand.CanExecute(null));
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => main.RunAutoFlowAsync(saved));
            Assert.Contains("Исходный замер непригоден", error.Message);
            Assert.False(saved.AutoMode);
            Assert.Empty(services.Journal.GetAll());
            var retained = Assert.Single(services.Workflow.Store.Load(session.Id)!.Before);
            Assert.Equal(prefix.FrameTimesMs, retained.FrameTimesMs);
            Assert.Equal(prefix.Conditions, retained.Conditions);
            Assert.Empty(retained.Warnings);
            plan.SelectedLevel = Assert.Single(plan.Levels, level => level.Level == TestLevel.None);
            Assert.True(plan.StartCommand.CanExecute(null));
        }
        finally { dir.Delete(true); }
    }
}
