using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class HomeBenefitAndRecoveryTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-home-benefit-");
    private readonly ViewModelTests.FakeServices _svc;
    private SessionStore Store => _svc.Workflow.Store;

    public HomeBenefitAndRecoveryTests() =>
        _svc = new(_dir.FullName, "laptop-optimus", n => n < 2 ? 8.5 : 7);
    public void Dispose() => _dir.Delete(recursive: true);

    private static MeasurementRun Run(string? source, bool after) => new()
    {
        Label = after ? "после" : "до", Source = source,
        Conditions = new() { ProcessName = source == "Opti.Bench" ? "Opti.Bench" : "game", OnAcPower = true },
        FrameTimesMs = Enumerable.Repeat(after ? 10.0 : 20.0, after ? 1000 : 500).ToList(),
    };

    private static TuneSession Saved(string? source = "Opti.Bench") => new()
    {
        Stage = SessionStage.Compared, Outcome = SessionOutcome.Improved,
        MeasureMode = source == "Opti.Bench" ? MeasureMode.Synthetic : MeasureMode.Game,
        Before = [Run(source, false), Run(source, false)],
        After = [Run(source, true), Run(source, true)],
    };

    [Theory]
    [InlineData("Opti.Bench", "3D-тесте")]
    [InlineData("ETW", "игровом отрезке")]
    public async Task SavedLabelDoesNotBecomeAClaimUntilTheMatchingComparisonIsChecked(string source, string scope)
    {
        var s = Saved(source);
        Store.Save(s);
        var original = File.ReadAllBytes(Store.PathOf(s.Id));
        var main = new MainViewModel(_svc);
        await main.InitializeAsync();
        Assert.Equal(Palette.Neutral, main.Home.SessionTone);
        Assert.Contains("Замеры сохранены", main.Home.OpenSessionText);
        Assert.DoesNotContain("улучшил", main.Home.OpenSessionText);
        main.Home.ContinueSessionCommand.Execute(null);
        Assert.True(Assert.IsType<CompareViewModel>(main.CurrentPage).ShowVerdict);
        main.Navigate(main.Home);
        Assert.Equal(Palette.Good, main.Home.SessionTone);
        Assert.Contains("улучшил", main.Home.OpenSessionText);
        Assert.Contains(scope, main.Home.OpenSessionText);
        Assert.Equal(original, File.ReadAllBytes(Store.PathOf(s.Id)));
        Assert.Empty(_svc.Journal.GetAll());
    }

    [Theory]
    [InlineData("missing-source")]
    [InlineData("different-duration")]
    [InlineData("one-run")]
    [InlineData("failed-apply")]
    public async Task ArchivedImprovementCannotOverrideMissingEvidence(string problem)
    {
        var s = Saved();
        switch (problem)
        {
            case "missing-source": s.Before[0].Source = null; break;
            case "different-duration": s.After[0].FrameTimesMs.RemoveRange(500, 500); break;
            case "one-run": s.After.RemoveAt(1); break;
            case "failed-apply": s.FailedFixes.Add("test"); break;
        }
        Store.Save(s);
        var main = new MainViewModel(_svc);
        await main.InitializeAsync();
        main.Home.ContinueSessionCommand.Execute(null);
        Assert.False(Assert.IsType<CompareViewModel>(main.CurrentPage).ShowVerdict);
        main.Navigate(main.Home);
        Assert.NotEqual(Palette.Good, main.Home.SessionTone);
        Assert.DoesNotContain("улучшил", main.Home.OpenSessionText);
        Assert.Equal("Открыть сравнение", main.Home.ContinueText);
        Assert.Equal(SessionOutcome.Improved, Store.Load(s.Id)!.Outcome);
        Assert.Equal(problem == "failed-apply", main.Home.OfferHistory);
    }

    [Fact]
    public async Task RealOneClickKeepsJournalChangesSeparateFromUnverifiedFrameSource()
    {
        var main = new MainViewModel(_svc);
        await main.Home.MaximumCommand.ExecuteAsync(null);
        var comparison = await ViewModelTests.WaitForPage<CompareViewModel>(main, 30000);
        Assert.False(comparison.ShowVerdict); // the fixture does not supply a recorded source
        Assert.NotEmpty(_svc.Journal.GetAll());
        main.Navigate(main.Home);
        Assert.Contains("Эффект не подтверждён", main.Home.OpenSessionText);
        Assert.Contains("В журнале", main.Home.ActiveChangesText);
        Assert.True(main.Home.MaximumCommand.CanExecute(null));
        Assert.True(main.Home.AnalyzeCommand.CanExecute(null));
        Assert.False(_svc.Restarted);
    }

    [Fact]
    public async Task HomeDoesNotFinalizeAnUnreviewedMeasurementOrReplaceAnUnavailableSource()
    {
        var s = Saved();
        s.Stage = SessionStage.MeasuredAfter;
        s.Outcome = SessionOutcome.Unknown;
        Store.Save(s);
        var original = File.ReadAllBytes(Store.PathOf(s.Id));
        var main = new MainViewModel(_svc);
        await main.InitializeAsync();
        main.Home.Refresh();
        Assert.Null(main.Compare);
        Assert.Equal(original, File.ReadAllBytes(Store.PathOf(s.Id)));

        main.Session!.Stage = SessionStage.Applied;
        _svc.ModeAvailable = m => m == MeasureMode.Game;
        main.Navigate(main.Home);
        Assert.True(main.Home.OfferHistory);
        Assert.Contains("недоступен", main.Home.OpenSessionText);
        main.Home.ContinueSessionCommand.Execute(null);
        Assert.Same(main.Home, main.CurrentPage);
        Assert.Contains("недоступен", main.Toast);
        main.Home.OpenHistoryCommand.Execute(null);
        Assert.Same(main.History, main.CurrentPage);
        Assert.Empty(_svc.Journal.GetAll());
    }

    [Theory]
    [InlineData("temporary-file")]
    [InlineData("temporary-directory")]
    [InlineData("corrupt")]
    public async Task InterruptedStartupOffersInspectionAndReadOnlyRetryWithoutExposingPrivatePaths(string problem)
    {
        var known = Saved();
        Store.Save(known);
        var original = File.ReadAllBytes(Store.PathOf(known.Id));
        const string marker = "private-marker-123";
        var path = Store.PathOf(marker) + (problem == "corrupt" ? "" : ".tmp");
        if (problem == "temporary-directory") Directory.CreateDirectory(path);
        else File.WriteAllText(path, "{ interrupted test data");
        var main = new MainViewModel(_svc);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => main.InitializeAsync());
        Assert.DoesNotContain(marker, failure.Message);
        Assert.NotNull(main.Home.HistoryIssue);
        Assert.DoesNotContain(marker, main.Home.HistoryIssue);
        Assert.True(main.Home.AnalyzeCommand.CanExecute(null));
        Assert.False(main.Home.MaximumCommand.CanExecute(null));
        Assert.False(main.Home.OptimizeCommand.CanExecute(null));
        await main.Home.MaximumCommand.ExecuteAsync(null);
        Assert.Null(main.Session);
        Assert.Same(main.Home, main.CurrentPage);
        main.Home.OpenHistoryCommand.Execute(null);
        Assert.Same(main.History, main.CurrentPage);
        Assert.Equal(known.Id, Assert.Single(main.History.Sessions).Session.Id);
        main.Navigate(main.Home);
        main.Home.RecheckHistoryCommand.Execute(null);
        Assert.NotNull(main.Home.HistoryIssue);
        Assert.DoesNotContain(marker, main.Home.HistoryIssue + main.Toast);
        Assert.Null(main.Session);

        // Only the test removes its own marker, never the recovery action.
        if (problem == "temporary-directory") Directory.Delete(path);
        else File.Delete(path);
        main.Home.RecheckHistoryCommand.Execute(null);
        Assert.Null(main.Home.HistoryIssue);
        Assert.True(main.Home.MaximumCommand.CanExecute(null));
        Assert.Same(main.Home, main.CurrentPage);
        Assert.Null(main.Compare);
        Assert.Equal(original, File.ReadAllBytes(Store.PathOf(known.Id)));
        Assert.Empty(_svc.Journal.GetAll());
        Assert.False(_svc.Restarted);
    }

    [Fact]
    public async Task PendingSaveAppearingDuringAnalysisCannotCreateANewAutomaticSessionOrMaskRestoration()
    {
        var known = new TuneSession { Stage = SessionStage.AwaitingReboot, RebootRequired = true, Profile = _svc.Profile };
        Store.Save(known);
        var marker = Store.PathOf("another-instance") + ".tmp";
        var main = new MainViewModel(_svc);
        main.Home.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(main.Home.IsAnalyzing) && main.Home.IsAnalyzing)
                File.WriteAllText(marker, "pending test work");
        };
        await main.Home.MaximumCommand.ExecuteAsync(null);
        Assert.Null(main.Session);
        Assert.False(_svc.Awake);
        Assert.NotNull(main.Home.HistoryIssue);
        Assert.True(main.Home.AnalyzeCommand.CanExecute(null));
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        Assert.Same(main.Analysis, main.CurrentPage);
        Assert.False(main.Analysis.AutoFixCommand.CanExecute(null));
        Assert.Equal(SessionStage.Closed, main.Session!.Stage);
        Assert.False(File.Exists(Store.PathOf(main.Session.Id)));
        Assert.Equal(known.Id, Assert.Single(Store.All()).Id);
        main.Navigate(main.Home);
        File.Delete(marker);
        main.Home.RecheckHistoryCommand.Execute(null);
        Assert.Contains("незавершённая проверка", main.Home.HistoryIssue);
        Assert.False(main.Home.MaximumCommand.CanExecute(null));
        Assert.Equal(known.Id, Store.LatestOpen()!.Id);
        Assert.Same(main.Home, main.CurrentPage);
        Assert.Empty(_svc.Journal.GetAll());
        Assert.False(_svc.Restarted);
    }
}
