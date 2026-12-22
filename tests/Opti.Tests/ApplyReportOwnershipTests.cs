using Opti.Fixes.Services;
using Opti.ViewModels;
using Opti.Workflow.Maximum;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ApplyReportOwnershipTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-apply-display-scope-");
    public void Dispose() => _root.Delete(true);

    private (MainViewModel Main, ViewModelTests.FakeServices Services) Create()
    {
        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(services)
        {
            Session = new TuneSession
            {
                Profile = services.Profile, Maximum = true,
                MaxSteps = [new MaxStep { Title = "Шаг текущей сессии", Status = "выполнен", Tone = Palette.Good }],
            },
        };
        return (main, services);
    }

    [Fact]
    public void AnOlderReportDoesNotClaimSuccessFromTheCurrentSession()
    {
        var (main, services) = Create();
        var report = new ApplyReport { SessionId = "older", RebootRequired = true };
        var page = new ApplyViewModel(main, report);
        main.Navigate(page);

        Assert.Empty(page.Log);
        Assert.DoesNotContain("Изменения записаны", page.Headline);
        Assert.Contains("другой сессии", page.NextText);
        Assert.False(page.RebootNowCommand.CanExecute(null));
        Assert.False(page.RollbackCommand.CanExecute(null));
        Assert.False(services.Restarted);
        Assert.Empty(services.Journal.GetAll());
    }

    [Fact]
    public void OnlyTheMatchingNonAbReportIncludesMaximumSteps()
    {
        var (main, _) = Create();
        var matching = new ApplyReport { SessionId = main.Session!.Id };
        var ordinary = new ApplyViewModel(main, matching);
        var ab = new ApplyViewModel(main, matching, abMode: true);
        Assert.Equal("Шаг текущей сессии", Assert.Single(ordinary.Log).Title);
        Assert.Empty(ab.Log);
    }
}
