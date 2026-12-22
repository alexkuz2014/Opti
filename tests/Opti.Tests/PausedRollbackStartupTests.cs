using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class PausedRollbackStartupTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-paused-rollback-startup-");
    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public async Task StartupDoesNotAutomaticallyResumePausedRollbackSession()
    {
        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        var s = new TuneSession
        {
            Profile = services.Profile,
            Stage = SessionStage.AwaitingReboot,
            AppliedAt = RebootHelper.LastBootTime.AddMinutes(-3),
            ResumeSuppressedByRollback = true,
        };
        services.Workflow.Store.Save(s);
        var main = new MainViewModel(services);

        await main.InitializeAsync();

        Assert.Equal(s.Id, main.Session!.Id);
        Assert.Equal(SessionStage.AwaitingReboot, main.Session.Stage);
        Assert.Null(main.Session.PostReboot);
        Assert.Same(main.Home, main.CurrentPage);
        Assert.Contains("приостановлено", main.Toast);
        Assert.Empty(services.Journal.GetAll());
    }
}
