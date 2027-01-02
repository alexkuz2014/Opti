using Opti.ViewModels;
using Opti.Core.Software;

namespace Opti.Tests;

public sealed class SoftwareViewportOwnedScenario : IDisposable
{
    private readonly DirectoryInfo _directory;
    private readonly ViewModelTests.FakeServices _host;
    public MainViewModel Main { get; }

    private SoftwareViewportOwnedScenario(DirectoryInfo directory, ViewModelTests.FakeServices host, MainViewModel main)
    { _directory=directory; _host=host; Main=main; }

    public static SoftwareViewportOwnedScenario Create()
    {
        var dir=Directory.CreateTempSubdirectory("opti-software-viewport-owned-");
        MainViewModel? main=null;
        try
        {
            var host=new ViewModelTests.FakeServices(dir.FullName,"desktop-rtx",_=>16)
            {
                Confirm=(_,_)=>throw new InvalidOperationException("Visual fixture must not consent or apply."),
                AppVersion="fixture"
            };
            host.Settings.CheckForUpdates=false;
            host.Settings.StartupPassiveObservation=false;
            main=new MainViewModel(host);
            Assert.Same(main.Home,main.CurrentPage);
            return new(dir,host,main);
        }
        catch
        {
            main?.QuickMonitor.Shutdown(); main?.Game.Shutdown();
            dir.Delete(recursive:true);
            throw;
        }
    }

    public void Verify()
    {
        Assert.Same(Main.Software,Main.CurrentPage);
        Assert.True(Main.Nav.Single(n=>n.Title=="Софт").IsActive);
        Assert.Null(Main.Session);
        Assert.False(Main.QuickMonitor.IsRunning);
        Assert.False(Main.QuickMonitor.IsStartupObservationRunning);
        Assert.False(Main.Software.IsChecking);
        Assert.False(Main.Software.IsCheckingExecutable);
        Assert.Empty(_host.Journal.GetAll());
        Assert.All(_host.Map.Values,b=>Assert.Empty(b.Writes));
        Assert.Empty(_host.Opened);
        Assert.False(_host.Restarted);
        Assert.Equal(0,_host.KeepAwakeCalls);
        foreach(var entry in Main.Software.Categories.SelectMany(c=>c.Items))
        {
            Assert.True(Main.Software.OpenCommand.CanExecute(entry));
            Assert.Equal(entry.HasDirectDownload,Main.Software.DownloadCommand.CanExecute(entry));
            Assert.False(Main.Software.DownloadCommand.CanExecute(entry with {}));
        }
    }

    public void Dispose()
    {
        Main.QuickMonitor.Shutdown(); Main.Game.Shutdown();
        _directory.Delete(recursive:true);
    }
}

public sealed class SoftwareViewportOwnedScenarioTests
{
    [Fact]
    public void OwnedSoftwareNavigationAndBrowserOfferRemainReadOnly()
    {
        using var scenario=SoftwareViewportOwnedScenario.Create();
        var nav=scenario.Main.Nav.Single(n=>n.Title=="Софт");
        scenario.Main.NavigateToCommand.Execute(nav);
        scenario.Verify();
    }
}
