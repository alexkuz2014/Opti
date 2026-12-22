using Opti.Analysis;
using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ManualNoChangeEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-manual-nochange-");
    private readonly ViewModelTests.FakeServices _services;
    public ManualNoChangeEvidenceTests() =>
        _services = new(_dir.FullName, "laptop-optimus", _ => throw new NotSupportedException());
    public void Dispose() => _dir.Delete(true);

    private static List<MeasurementRun> Series(int ms) => [Run(1, ms), Run(2, ms)];
    private static MeasurementRun Run(int index, int ms) => new()
    {
        Label = $"Прогон №{index}", Source = "Opti.Bench",
        Conditions = new() { ProcessName = "Opti.Bench", OnAcPower = true, RequestedDurationSec = 10, WarmupSec = 5 },
        FrameTimesMs = Enumerable.Repeat((double)ms, 10000 / ms).ToList(),
    };

    private async Task<TuneSession> ApplyDisplay(bool alreadySet)
    {
        var wf = _services.Workflow;
        var s = wf.StartSession(SystemAnalyzer.FromProfile(_services.Profile), UserGoal.MaxFps);
        // После анализа экран уже мог перейти на максимальную частоту вне Opti.
        var screen = Assert.Single(_services.Profile.Displays);
        if (alreadySet) _services.Map[ChangeType.Display].Seed(Targets.DisplayRefresh(screen.DeviceName),
            StateValue.Str(screen.MaxHzAtCurrentResolution.ToString()));
        wf.RecordBefore(s, Series(20));
        var main = new MainViewModel(_services) { Session = s };
        main.Navigate(main.Strategy);
        foreach (var item in main.Strategy.Fixes) item.IsSelected = item.Id == FixIds.DisplayMaxHz;
        Assert.True(main.Strategy.ApplyCommand.CanExecute(null));
        await main.Strategy.ApplyCommand.ExecuteAsync(null);
        var apply = Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.False(apply.RebootRequired);
        Assert.Equal(FixIds.DisplayMaxHz, Assert.Single(s.SelectedFixIds));
        Assert.NotNull(s.AppliedAt);
        Assert.Empty(s.FailedFixes);
        apply.ContinueCommand.Execute(null);
        Assert.Equal(MeasurePhase.After, Assert.IsType<MeasureViewModel>(main.CurrentPage).Phase);
        return s;
    }

    [Theory]
    [InlineData(10, Verdict.Better)]
    [InlineData(20, Verdict.NoChange)]
    [InlineData(25, Verdict.Worse)]
    public async Task AlreadySet_DoesNotAttributeRepeatedRunsToAChange(int afterMs, Verdict observed)
    {
        var wf = _services.Workflow;
        var s = await ApplyDisplay(alreadySet: true);
        Assert.Empty(s.AppliedFixIds);
        Assert.Empty(_services.Journal.GetAll());
        wf.RecordAfter(s, Series(afterMs));
        Assert.Equal(observed, new Comparer { BootstrapIterations = 10 }.Compare(s.Before, s.After).Overall);

        var decision = wf.Compare(s);
        Assert.Equal(Recommendation.NeedMoreData, decision.Recommendation);
        Assert.Contains("Нет подтверждённых изменений", decision.Message);
        Assert.All(decision.Result.Metrics, m => Assert.Equal(Verdict.Insufficient, m.Verdict));
        var fps = Assert.Single(decision.Result.Metrics, m => m.Metric.Id == MetricId.AvgFps);
        Assert.Equal(50, fps.Before);
        Assert.Equal(1000d / afterMs, fps.After);

        var saved = wf.Store.Load(s.Id)!;
        Assert.Equal(SessionOutcome.Unknown, saved.Outcome);
        Assert.Equal(SessionStage.Compared, saved.Stage);
        Assert.Equal(2, saved.Before.Count);
        Assert.Equal(2, saved.After.Count);
        Assert.All(saved.Before, r => Assert.Equal(500, r.FrameTimesMs.Count));
        Assert.All(saved.After, r => Assert.Equal(10000 / afterMs, r.FrameTimesMs.Count));
        var reopened = CompareViewModel.ForSession(new MainViewModel(_services), saved);
        Assert.False(reopened.ShowVerdict);
        Assert.False(reopened.SuggestRollback);
        Assert.Equal(decision.Result.Warnings, reopened.Result.Warnings);
        Assert.True(reopened.HasCharts);
    }

    [Theory]
    [InlineData(10, Recommendation.Keep)]
    [InlineData(25, Recommendation.SuggestRollback)]
    public async Task ConfirmedDisplayWrite_PreservesTheMeasuredDecision(int afterMs, Recommendation expected)
    {
        var s = await ApplyDisplay(alreadySet: false);
        Assert.Equal(FixIds.DisplayMaxHz, Assert.Single(s.AppliedFixIds));
        Assert.Single(_services.Journal.GetAll());
        _services.Workflow.RecordAfter(s, Series(afterMs));
        Assert.Equal(expected, _services.Workflow.Compare(s).Recommendation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoRecordedPlan_SkipFlagAloneDoesNotInvalidateExplicitlyRecordedSeries(bool skip)
    {
        var s = new TuneSession { SkipMeasure = skip, Before = Series(20), AppliedAt = DateTimeOffset.Now, After = Series(10) };
        Assert.Equal(Verdict.Better, TuneWorkflow.CompareMeasurements(s).Overall);
    }
}
