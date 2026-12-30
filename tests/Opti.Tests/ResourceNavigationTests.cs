using Opti.ViewModels;

namespace Opti.Tests;

public sealed class ResourceNavigationTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-resource-navigation-");
    public void Dispose() => _dir.Delete(recursive: true);

    internal static void Open(MainViewModel main)
    {
        var nav = Assert.Single(main.Nav, n => ReferenceEquals(n.Page(), main.Tweaks));
        Assert.DoesNotContain(main.Nav, n => ReferenceEquals(n.Page(), main.Resources));
        if (!ReferenceEquals(main.CurrentPage, main.Tweaks)) main.NavigateToCommand.Execute(nav);
        Assert.Same(main.Tweaks, main.CurrentPage);
        Assert.True(main.Tweaks.OpenResourceControlsCommand.CanExecute(null));
        main.Tweaks.OpenResourceControlsCommand.Execute(null);
        Assert.Same(main.Resources, main.CurrentPage);
        Assert.Same(main.Tweaks, main.NavigationOwnerFor(main.Resources));
        Assert.Same(nav, Assert.Single(main.Nav, n => n.IsActive));
    }

    [Fact]
    public void SingleCanonicalToolRouteAndStaleOrBusyCommandsCannotNavigate()
    {
        var services = new ViewModelTests.FakeServices(_dir.FullName, "fresh-install",
            _ => throw new InvalidOperationException("No benchmark"));
        services.Confirm = (_, _) => throw new InvalidOperationException("Navigation must not request setting changes");
        var main = new MainViewModel(services);
        try
        {
            Assert.False(main.Tweaks.OpenResourceControlsCommand.CanExecute(null));
            main.Tweaks.OpenResourceControlsCommand.Execute(null);
            Assert.Same(main.Home, main.CurrentPage);
            Open(main);
            Assert.False(main.Tweaks.OpenResourceControlsCommand.CanExecute(null));
            Assert.True(main.Resources.BackToTweaksCommand.CanExecute(null));
            main.Resources.BackToTweaksCommand.Execute(null);
            Assert.Same(main.Tweaks, main.CurrentPage);
            Assert.False(main.Resources.BackToTweaksCommand.CanExecute(null));
            Assert.Same(main.Tweaks, Assert.Single(main.Nav, n => n.IsActive).Page());
            main.Tweaks.IsBusy = true;
            Assert.False(main.Tweaks.OpenResourceControlsCommand.CanExecute(null));
            main.Tweaks.OpenResourceControlsCommand.Execute(null);
            Assert.Same(main.Tweaks, main.CurrentPage);
            main.Tweaks.IsBusy = false;
            Open(main);
            main.NavigateToCommand.Execute(Assert.Single(main.Nav, n => n.IsEnabled && ReferenceEquals(n.Page(), main.Home)));
            main.Resources.BackToTweaksCommand.Execute(null);
            Assert.Same(main.Home, main.CurrentPage);
            Assert.All(services.Map.Values, backend => Assert.Empty(backend.Writes));
            Assert.Empty(services.Journal.GetAll());
        }
        finally { main.QuickMonitor.Shutdown(); }
    }
}
