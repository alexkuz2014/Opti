using Opti.Core.Fixes;
using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class CompareCoverageGuardTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-compare-coverage-");
    private readonly ViewModelTests.FakeServices _services;
    public CompareCoverageGuardTests() =>
        _services = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8);
    public void Dispose() => _dir.Delete(recursive: true);

    private static MeasurementRun Run(int frames, double ms, string? source = "ETW") => new()
    {
        Label = "прогон", Source = source,
        FrameTimesMs = Enumerable.Repeat(ms, frames).ToList(),
        Conditions = new() { ProcessName = "game", OnAcPower = true },
    };

    private static TuneSession Snapshot(string? before = "ETW", string? after = "ETW", int afterFrames = 1000) => new()
    {
        Stage = SessionStage.Compared,
        Before = [Run(500, 20, before), Run(500, 20, before)],
        After = [Run(afterFrames, 10, after), Run(afterFrames, 10, after)],
    };

    private async Task<CompareViewModel> Reopen(TuneSession session)
    {
        var store = _services.Workflow.Store;
        store.Save(session);
        var original = File.ReadAllBytes(store.PathOf(session.Id));
        var main = new MainViewModel(_services);
        await main.InitializeAsync();
        Assert.Equal("Открыть сравнение", main.Home.ContinueText);
        main.Home.ContinueSessionCommand.Execute(null);
        var page = Assert.IsType<CompareViewModel>(main.CurrentPage);
        Assert.Equal(session.Outcome, main.Session!.Outcome);
        Assert.Equal(original, File.ReadAllBytes(store.PathOf(session.Id)));
        Assert.Empty(_services.Journal.GetAll());
        Assert.Empty(_services.Opened);
        return page;
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("unknown", "unknown")]
    [InlineData("ETW", "PresentMon")]
    public async Task UnknownOrDifferentSources_NeverShowGrowthOrAnActionBasedOnIt(string? before, string? after)
    {
        var page = await Reopen(Snapshot(before, after));
        Assert.False(page.ShowVerdict);
        Assert.False(page.ShowRollbackHint);
        Assert.Equal(Palette.Neutral, page.MessageColor);
        Assert.Contains("источник", page.Message);
        Assert.Contains("один способ", page.NextStep);
        Assert.Contains("только для справки", page.MeasuredSummary);
        var fps = Assert.Single(page.Cards, c => c.Name == "Средний FPS");
        Assert.Equal("50", fps.Before);
        Assert.Equal("100", fps.After);
    }

    [Fact]
    public async Task OneClickDoesNotHideFailedAutomaticRollbackWhenSourceWasNotRecorded()
    {
        bool after = false;
        var services = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", n =>
        {
            after = n >= 2;
            return after ? 11 : 7;
        });
        services.Map[ChangeType.Registry].FailWriteWhen = _ => after;
        var main = new MainViewModel(services);
        await main.Home.MaximumCommand.ExecuteAsync(null);
        var page = await ViewModelTests.WaitForPage<CompareViewModel>(main, 30000);
        Assert.Equal(Verdict.Worse, page.Result.Overall);
        Assert.Equal(SessionOutcome.Unknown, main.Session!.Outcome);
        Assert.Contains(page.AppliedFixes, item => !item.RolledBack);
        Assert.False(page.ShowVerdict);
        Assert.Contains("откат не подтверждён", page.NextStep);
        Assert.False(services.Restarted);
    }

    [Fact]
    public async Task ShorterCaptureDoesNotTurnTheSameFrameCountIntoProofOfImprovement()
    {
        var s = Snapshot(afterFrames: 500);
        s.Outcome = SessionOutcome.Improved;
        var page = await Reopen(s);
        Assert.True(page.HasEvidence); // статистика архива не переписывается
        Assert.False(page.ShowVerdict);
        Assert.Contains("от 5 до 10 с", page.Message);
        Assert.Contains("одинаковую длительность", page.NextStep);
        Assert.Contains("без оценки", page.MetricHeading);
        Assert.True(page.HasCharts);
    }

    [Fact]
    public async Task MatchedRecordedIntervalsRetainVerdict_ButSparseIndependentFlipIsNotAComparison()
    {
        var s = Snapshot("PresentMon", "PresentMon");
        s.Outcome = SessionOutcome.Improved;
        s.MeasureDurationSec = 60; // не подменяем фактическое время пресетом
        s.Before[0].IndependentFlipShare = 0.5;
        s.After[1].IndependentFlipShare = 1;
        var page = await Reopen(s);
        Assert.True(page.ShowVerdict);
        Assert.Equal(Palette.Good, page.MessageColor);
        Assert.Null(page.NextStep);
        Assert.Null(page.FlipText);
        Assert.Contains("20 с без прогрева", page.BeforeDetails);
        Assert.Contains("20 с без прогрева", page.AfterDetails);
    }

    [Fact]
    public async Task MissingSeriesKeepsOnlyTheRecordedValues()
    {
        var s = Snapshot();
        s.Before.Clear();
        var page = await Reopen(s);
        Assert.False(page.ShowVerdict);
        Assert.Contains("два полных прогона", page.NextStep);
        var fps = Assert.Single(page.Cards, c => c.Name == "Средний FPS");
        Assert.Equal("—", fps.Before);
        Assert.Equal("100", fps.After);
        Assert.Empty(page.BeforeFrames);
        Assert.NotEmpty(page.AfterFrames);
    }

    [Fact]
    public async Task CrashReviewTakesPriorityOverRepeatingTheTest()
    {
        var s = Snapshot();
        s.PostReboot = new PostRebootReport { Crashes = [new CrashEvent(DateTimeOffset.Now, 41, "test", "")] };
        var page = await Reopen(s);
        Assert.False(page.ShowVerdict);
        Assert.Contains("сбои", page.Message);
        Assert.Contains("откат", page.NextStep);
        Assert.Contains("Не повторяйте", page.NextStep);
    }

    [Fact]
    public void AbUsesOwnMeasurementsAndKeepsTheDecisionSeparateFromItsProof()
    {
        var s = Snapshot();
        var ab = new AbTestRecord
        {
            FixId = "example", RunsA = [Run(500, 20), Run(500, 20)],
            RunsB = [Run(500, 10), Run(500, 10)], KeptB = true, Summary = "Лучше",
        };
        var result = new Comparer { BootstrapIterations = 10 }.Compare(ab.RunsA, ab.RunsB);
        var page = CompareViewModel.ForAb(new MainViewModel(_services), s, ab, result);
        Assert.False(page.ShowVerdict);
        Assert.Contains("Вариант B оставлен", page.Message);
        Assert.Contains("не подтверждено", page.Message);
        Assert.DoesNotContain("Лучше", page.Message);
    }

    [Fact]
    public void FirstCompletionStillPersists_ButInspectingRolledBackHistoryCannotReopenIt()
    {
        var s = Snapshot();
        s.Stage = SessionStage.MeasuredAfter;
        var main = new MainViewModel(_services) { Session = s };
        main.Home.ContinueSessionCommand.Execute(null);
        Assert.True(Assert.IsType<CompareViewModel>(main.CurrentPage).ShowVerdict);
        Assert.Equal(SessionStage.Compared, _services.Workflow.Store.Load(s.Id)!.Stage);
        Assert.Equal(SessionOutcome.Improved, s.Outcome);
        s.Stage = SessionStage.Closed;
        s.Outcome = SessionOutcome.RolledBack;
        _services.Workflow.Store.Save(s);
        var page = CompareViewModel.ForSession(main, s);
        Assert.False(page.SuggestRollback);
        Assert.Equal(SessionStage.Closed, s.Stage);
        Assert.Equal(SessionOutcome.RolledBack, _services.Workflow.Store.Load(s.Id)!.Outcome);
        Assert.Empty(_services.Journal.GetAll());
    }
}
