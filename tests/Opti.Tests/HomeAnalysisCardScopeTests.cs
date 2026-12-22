using Opti.Core.Findings;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class HomeAnalysisCardScopeTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-analysis-card-");
    public void Dispose() => _dir.Delete(recursive: true);

    [Fact]
    public async Task NewerClosedSessionDoesNotMakeTheOpenProfileTheLatestAnalysis()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8);
        var store = svc.Workflow.Store;
        var open = new TuneSession
        {
            CreatedAt = TestProfiles.Now, Profile = svc.Profile,
            Findings = [new() { Id = "TEST", Title = "Проверка экрана", Severity = Severity.Advice, Explanation = "Пример" }],
        };
        var newer = new TuneSession
        {
            CreatedAt = TestProfiles.Now.AddHours(1), Stage = SessionStage.Closed, Profile = TestProfiles.Load("laptop-optimus"),
        };
        store.Save(open);
        store.Save(newer);
        var original = File.ReadAllBytes(store.PathOf(open.Id));
        var closed = File.ReadAllBytes(store.PathOf(newer.Id));
        var main = new MainViewModel(svc);
        await main.InitializeAsync();
        main.Navigate(main.History);
        Assert.Equal(newer.Id, main.History.Sessions.First().Session.Id);
        main.Navigate(main.Home);

        var selected = main.Session!;
        Assert.Equal(open.Id, selected.Id);
        Assert.Equal("Анализ этой сессии: 1 совет", main.Home.LastAnalysisText);
        Assert.Equal("Главное: Проверка экрана", main.Home.LastAnalysisHint);
        main.Home.OpenLastReportCommand.Execute(null);
        Assert.Same(main.Analysis, main.CurrentPage);
        Assert.Same(selected, main.Session);
        Assert.Same(Assert.Single(selected.Findings), Assert.Single(main.Analysis.Findings).Finding);
        Assert.Equal(original, File.ReadAllBytes(store.PathOf(open.Id)));
        Assert.Equal(closed, File.ReadAllBytes(store.PathOf(newer.Id)));
        Assert.Empty(svc.Journal.GetAll());
        Assert.Empty(svc.Opened);
    }

    [Fact]
    public void NoRecordedFindingsDoesNotMeanThatAnIncompleteProfileHasNoProblems()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8);
        svc.Profile.Displays.Clear();
        Assert.Empty(svc.Profile.CollectorErrors);
        var main = new MainViewModel(svc) { Session = new TuneSession { Profile = svc.Profile } };

        Assert.Equal("Анализ этой сессии: находок не записано", main.Home.LastAnalysisText);
        main.Home.OpenLastReportCommand.Execute(null);
        Assert.Same(main.Analysis, main.CurrentPage);
        Assert.Empty(main.Analysis.Findings);
        Assert.Contains(main.Analysis.Errors, e => e.StartsWith("Экран:"));
        Assert.Empty(svc.Workflow.Store.All());
        Assert.Empty(svc.Journal.GetAll());
    }
}
