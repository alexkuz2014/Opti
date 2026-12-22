using System.Windows.Input;
using System.Xml.Linq;
using CommunityToolkit.Mvvm.Input;
using Opti.Core.Stutter;
using Opti.ViewModels;
using Opti.Workflow.Cleanup;
using Opti.Workflow.Game;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

/// <summary>Разметка и реальные команды на эмуляции. Без WPF-окна, WMI, сети или управления процессами.</summary>
public sealed class HomeRepairRouteTests : IDisposable
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Page = Load();
    private static readonly XElement Routes = Page.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "RepairRoutes");
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-routes-");
    public void Dispose() => _dir.Delete(recursive: true);

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "HomeView.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("HomeView.xaml");
    }

    private static XElement Details(string route) => Assert.Single(Routes.Elements(), e =>
        e.Attribute("Visibility")?.Value == "{Binding ElementName=" + route +
            ", Path=IsSelected, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}");

    [Fact]
    public void FourUnselectedCardsOnlyRevealHelpAndLeaveLaunchAndRecoveryFirst()
    {
        Assert.Contains("IsIdle", (string?)Routes.Attribute("Visibility"));
        Assert.Contains("CanStartNewSession", (string?)Routes.Parent!.Attribute("Visibility"));
        Assert.Equal("Continue", (string?)Routes.Attribute("KeyboardNavigation.TabNavigation"));
        foreach (var name in new[] { "ContinueSessionCommand", "RecheckHistoryCommand", "MaximumCommand", "AnalyzeCommand", "CancelAnalysisCommand" })
        {
            var button = Assert.Single(Page.Descendants(), e => (string?)e.Attribute("Command") == "{Binding " + name + "}");
            Assert.True(XNode.DocumentOrderComparer.Compare(button, Routes) < 0);
        }
        var list = Assert.Single(Routes.Elements(), e => e.Name.LocalName == "ListBox");
        Assert.Equal("{StaticResource ChoiceList}", (string?)list.Attribute("Style"));
        Assert.Equal("Once", (string?)list.Attribute("KeyboardNavigation.TabNavigation"));
        Assert.Equal("Contained", (string?)list.Attribute("KeyboardNavigation.DirectionalNavigation"));
        Assert.Equal("Single", (string?)list.Attribute("SelectionMode"));
        Assert.Equal("False", (string?)list.Attribute("IsSynchronizedWithCurrentItem"));
        Assert.DoesNotContain(list.DescendantsAndSelf().Attributes(), a =>
            a.Name.LocalName is "Command" or "IsSelected" or "SelectedIndex" or "SelectedItem" or "SelectionChanged");
        var cards = list.Elements().Where(e => e.Name.LocalName == "ListBoxItem").ToList();
        Assert.Equal(new[] { "FreshWindows", "RecentSlowdown", "Maintenance", "GameLag" }, cards.Select(c => c.Attribute(X + "Name")!.Value));
        Assert.Equal(4, Routes.Elements().Count(e => e.Name.LocalName == "Border"));
        Assert.Equal(6, Routes.Descendants().Count(e => e.Attribute("Command") != null));
        foreach (var card in cards)
        {
            var pane = Details(card.Attribute(X + "Name")!.Value);
            Assert.True(XNode.DocumentOrderComparer.Compare(list, pane) < 0);
            var labels = card.Descendants().Where(e => e.Name.LocalName == "TextBlock").Select(e => e.Attribute("Text")!.Value).ToArray();
            Assert.Equal(labels[0], (string?)card.Attribute("AutomationProperties.Name"));
            Assert.Equal(labels[1], (string?)card.Attribute("AutomationProperties.HelpText"));
            Assert.Contains(pane.Descendants(), e => e.Attribute("Text")?.Value == labels[0]);
        }
    }

    [Fact]
    public void SafetyNotesAreReadingStopsBeforeTheExplicitActions()
    {
        foreach (var key in new[] { "RouteNote", "RouteAction" })
        {
            var style = Assert.Single(Routes.Descendants(), e => (string?)e.Attribute(X + "Key") == key);
            string? Setter(string p) => (string?)Assert.Single(style.Elements(), e => (string?)e.Attribute("Property") == p).Attribute("Value");
            Assert.Equal("{StaticResource FocusRing}", Setter("FocusVisualStyle"));
            if (key == "RouteNote")
            {
                Assert.Equal("True", Setter("Focusable"));
                Assert.Equal("True", Setter("KeyboardNavigation.IsTabStop"));
            }
        }
        foreach (var (name, text) in new[] { ("FreshWindows", "локальной истории"), ("RecentSlowdown", "не доказывает"),
            ("Maintenance", "требует подтверждения"), ("GameLag", "не замер FPS") })
        {
            var pane = Details(name);
            var note = Assert.Single(pane.Descendants(), e => (string?)e.Attribute("Style") == "{StaticResource RouteNote}");
            Assert.Contains(text, (string?)note.Attribute("Text"));
            foreach (var button in pane.Descendants().Where(e => e.Name.LocalName == "Button"))
            {
                Assert.True(XNode.DocumentOrderComparer.Compare(note, button) < 0);
                Assert.Equal("WrapPanel", button.Parent!.Name.LocalName);
                Assert.Equal("{StaticResource RouteAction}", (string?)button.Attribute("Style"));
                Assert.NotNull(button.Attribute("AutomationProperties.HelpText"));
            }
        }
        var setup = Details("FreshWindows");
        var status = Assert.Single(setup.Descendants(), e => (string?)e.Attribute("Text") == "{Binding Main.SettingsPage.ActiveChecks}");
        var check = Assert.Single(setup.Descendants(), e => e.Name.LocalName == "Button");
        Assert.Equal("FreshWindowsSetup", (string?)check.Attribute("AutomationProperties.AutomationId"));
        Assert.Equal(status.Attribute("Text")!.Value, (string?)check.Attribute("AutomationProperties.ItemStatus"));
        Assert.Contains("сетевые тесты включены", (string?)check.Attribute("AutomationProperties.HelpText"));
        Assert.True(XNode.DocumentOrderComparer.Compare(status, check) < 0);
        Assert.DoesNotContain(Routes.DescendantsAndSelf(), e => e.Attribute("Width") != null || e.Attribute("Height") != null ||
            e.Attribute("IsDefault") != null || e.Name.LocalName is "KeyBinding" or "Hyperlink");
    }

    [Theory]
    [InlineData("FreshWindows", 0, "WindowsSetupCommand", null, "WindowsSetupViewModel")]
    [InlineData("RecentSlowdown", 0, "OpenSoftwareCommand", null, "SoftwareViewModel")]
    [InlineData("RecentSlowdown", 1, "OpenHistoryCommand", null, "HistoryViewModel")]
    [InlineData("Maintenance", 0, "OpenCleanupCommand", null, "CleanupViewModel")]
    [InlineData("GameLag", 0, "OpenGameToolCommand", "Stutter", "StutterViewModel")]
    [InlineData("GameLag", 1, "OpenGameToolCommand", "Game", "GameViewModel")]
    public async Task EachExplicitButtonOpensOnlyItsReview(string route, int index, string name, string? target, string expected)
    {
        var probe = new Probe();
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "fresh-install", _ => throw new InvalidOperationException())
            { Processes = probe, StutterSampler = probe, Confirm = (_, _) => { probe.Actions++; return Task.FromResult(false); } };
        svc.Cleanup.Add(probe);
        var main = new MainViewModel(svc);
        main.Cleanup.SpacePath = _dir.FullName;
        var goal = main.SelectedGoal;
        Assert.Same(main.Home, main.CurrentPage);
        var button = Details(route).Descendants().Where(e => e.Name.LocalName == "Button").ElementAt(index);
        Assert.Equal("{Binding " + name + "}", (string?)button.Attribute("Command"));
        Assert.Equal(target is null ? null : "{Binding Main." + target + "}", (string?)button.Attribute("CommandParameter"));
        var command = Assert.IsAssignableFrom<ICommand>(typeof(HomeViewModel).GetProperty(name)?.GetValue(main.Home));
        object? parameter = target is null ? null : typeof(MainViewModel).GetProperty(target)!.GetValue(main);
        Assert.True(command.CanExecute(parameter));
        if (command is IAsyncRelayCommand run) await run.ExecuteAsync(parameter);
        else command.Execute(parameter);

        Assert.Equal(expected, main.CurrentPage.GetType().Name);
        if (route == "FreshWindows")
        {
            var session = Assert.IsType<TuneSession>(main.Session);
            Assert.Equal(SessionStage.Analyzed, session.Stage);
            Assert.Empty(session.Before);
            Assert.False(session.AutoMode);
        }
        else Assert.Null(main.Session);
        Assert.Equal(goal, main.SelectedGoal);
        Assert.Equal(route == "Maintenance" ? 1 : 0, probe.Estimates);
        Assert.Equal(0, probe.Actions);
        Assert.False(main.Stutter.IsRunning);
        Assert.False(main.Game.IsPreparing);
        Assert.Empty(svc.Journal.GetAll());
        Assert.Empty(svc.Opened);
        Assert.False(svc.Restarted);
        Assert.Equal(0, svc.KeepAwakeCalls);
    }

    [Fact]
    public void GameLinksRespectTheCurrentPagePendingSessionAndSidebarGuards()
    {
        var main = new MainViewModel(new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8));
        var link = main.Home.OpenGameToolCommand;
        link.Execute(null);
        link.Execute(main.Tweaks);
        main.Home.IsAnalyzing = true;
        link.Execute(main.Game);
        main.Home.IsAnalyzing = false;
        main.Session = new TuneSession { Stage = SessionStage.AwaitingReboot };
        link.Execute(main.Stutter);
        main.Session = null;
        Assert.Same(main.Home, main.CurrentPage);

        var item = main.Nav.Single(n => n.Page() == main.Game);
        item.IsEnabled = false;
        link.Execute(main.Game);
        main.Nav.Remove(item);
        item.IsEnabled = true;
        link.Execute(main.Game);
        main.Nav.Add(item);
        main.Stutter.IsRunning = true;
        link.Execute(main.Game);
        Assert.Same(main.Home, main.CurrentPage);
        main.Stutter.IsRunning = false;
        link.Execute(main.Game);
        Assert.Same(main.Game, main.CurrentPage);
        link.Execute(main.Stutter);
        Assert.Same(main.Game, main.CurrentPage);
    }

    // Чтение доступно; любая попытка подтвердить, измерить фризы, удалить или управлять процессом будет учтена.
    private sealed class Probe : ICleanupTarget, IProcessControl, IStutterSampler
    {
        public int Estimates, Actions;
        public string Id => "cache";
        public string Title => "Кэш";
        public string Description => "";
        public bool DefaultSelected => true;
        public string? Caution => null;
        public string? ManualUri => null;
        public Task<CleanupEstimate> EstimateAsync(CancellationToken ct = default)
        {
            Estimates++;
            return Task.FromResult(new CleanupEstimate(100, 1));
        }
        public Task<CleanupResult> CleanAsync(CancellationToken ct = default) { Actions++; return Task.FromResult(new CleanupResult()); }
        public IReadOnlyList<ProcInfo> List() => [new(123456789, "notes", 200000000, ProcPriority.Normal, true) { StartedAtUtcTicks = 1 }];
        public bool TrySetPriority(int pid, ProcPriority priority) { Actions++; return false; }
        public bool TryClose(int pid, TimeSpan grace) { Actions++; return false; }
        public bool TrySetEfficiency(int pid, bool on) { Actions++; return false; }
        public StutterSample Sample() { Actions++; throw new InvalidOperationException(); }
    }
}
