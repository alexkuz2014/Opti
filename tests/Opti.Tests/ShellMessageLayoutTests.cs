using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Контракты разметки оболочки без запуска окна, переключения страниц или открытия ссылок.</summary>
public sealed class ShellMessageLayoutTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Window = Load();

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "MainWindow.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("MainWindow.xaml");
    }

    private static XElement Resource(string key) => Window.Descendants().Single(e => (string?)e.Attribute(X + "Key") == key);

    private static XElement Bound(string attr, string name) =>
        Window.Descendants().Single(e => (string?)e.Attribute(attr) == "{Binding " + name + "}");

    private static string? Setter(XElement scope, string property) =>
        (string?)scope.Elements().Single(e => (string?)e.Attribute("Property") == property).Attribute("Value");

    [Fact]
    public void KeyboardFocusMarksOnlyTheTitleAndDoesNotSelectOrActivateTheRoute()
    {
        var nav = Resource("NavItemTemplate");
        var button = nav.Descendants().Single(e => (string?)e.Attribute(X + "Name") == "NavBtn");
        Assert.Equal("{Binding DataContext.NavigateToCommand, RelativeSource={RelativeSource AncestorType=Window}}", (string?)button.Attribute("Command"));
        Assert.Equal("{Binding}", (string?)button.Attribute("CommandParameter"));
        Assert.Equal("{Binding IsEnabled}", (string?)button.Attribute("IsEnabled"));
        var focus = nav.Descendants().Single(e => (string?)e.Attribute("Property") == "IsKeyboardFocused");
        Assert.Equal("NavBtn", (string?)focus.Attribute("SourceName"));
        Assert.Equal("True", (string?)focus.Attribute("Value"));
        var marker = Assert.Single(focus.Elements());
        Assert.Equal("NavTitle", (string?)marker.Attribute("TargetName"));
        Assert.Equal("Underline", Setter(focus, "TextDecorations"));
        Assert.DoesNotContain(nav.Descendants(), e => e.Name.LocalName == "EventTrigger" || e.Attribute("IsDefault") != null);
    }

    [Fact]
    public void MenuHeadingsWrapAndManagementRemainsOutsideTheScrollableSections()
    {
        var top = Bound("ItemsSource", "NavPrimary");
        var tools = Bound("ItemsSource", "NavTools");
        var bottom = Bound("ItemsSource", "NavBottom");
        var scroll = Assert.Single(top.Ancestors(), e => e.Name.LocalName == "ScrollViewer");
        Assert.Equal("Disabled", (string?)scroll.Attribute("HorizontalScrollBarVisibility"));
        Assert.Contains(scroll, tools.Ancestors());
        var disclosure = Assert.Single(tools.Ancestors(), e => e.Name.LocalName == "Expander");
        Assert.Equal("False", (string?)disclosure.Attribute("IsExpanded"));
        Assert.Equal("Инструменты", (string?)disclosure.Attribute("Header"));
        Assert.DoesNotContain(bottom.Ancestors(), e => e.Name.LocalName == "ScrollViewer");
        Assert.Equal("2", (string?)bottom.Parent!.Attribute("Grid.Row"));
        Assert.DoesNotContain(Window.Descendants(), e => (string?)e.Attribute("Text") == "Оптимизация ПК" ||
            ((string?)e.Attribute("Text"))?.Contains("Tab: кнопки и сообщения") == true);
    }

    [Fact]
    public void ActiveToolRevealTargetsOnlyTheGeneratedToolContainerWithoutFocusOrNavigation()
    {
        var tools = Bound("ItemsSource", "NavTools");
        var disclosure = Assert.Single(tools.Ancestors(), e => e.Name.LocalName == "Expander");
        Assert.Same(tools, Assert.Single(disclosure.Elements()));
        Assert.Equal("ToolsMenu", (string?)disclosure.Attribute(X + "Name"));
        Assert.Equal("False", (string?)disclosure.Attribute("IsExpanded"));
        Assert.Null(tools.Attribute("VirtualizingStackPanel.IsVirtualizing"));
        Assert.Null(tools.Attribute("ItemsPanel"));
        Assert.DoesNotContain(tools.Elements(), e => e.Name.LocalName == "ItemsControl.ItemsPanel");
        string? code = null;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.App", "MainWindow.xaml.cs");
            if (File.Exists(file)) { code = File.ReadAllText(file); break; }
        }
        Assert.NotNull(code);
        var method = code[code.IndexOf("private void RevealActiveTool()", StringComparison.Ordinal)..
            code.IndexOf("private void OnMonitorResultRequested", StringComparison.Ordinal)];
        Assert.Contains("long request = ++_toolRevealRequest", method);
        Assert.Contains("var navigationPage = expected.NavigationOwnerFor(page)", method);
        Assert.Contains("expected.NavTools.FirstOrDefault(item => ReferenceEquals(item.Page(), navigationPage))", method);
        Assert.Contains("ReferenceEquals(expected.NavigationOwnerFor(expected.CurrentPage), navigationPage)", method);
        Assert.Contains("ToolsMenu.IsExpanded = true", method);
        Assert.Contains("DispatcherPriority.Loaded", method);
        Assert.Contains("request != _toolRevealRequest", method);
        Assert.Contains("ReferenceEquals(_navigationOwner, expected)", method);
        Assert.Contains("ReferenceEquals(expected.CurrentPage, page)", method);
        Assert.Contains("!selected.IsEnabled || !selected.IsActive || !ToolsMenu.IsExpanded", method);
        Assert.Contains("ToolsMenu.Content is not ItemsControl tools", method);
        Assert.Contains("ContainerFromItem(selected)", method);
        Assert.Contains("ReferenceEquals(tools.ItemContainerGenerator.ItemFromContainer(container), selected)", method);
        Assert.Contains("container.BringIntoView()", method);
        Assert.DoesNotContain(".Focus(", method);
        Assert.DoesNotContain(".Execute(", method);
        Assert.DoesNotContain(".Navigate(", method);
        Assert.DoesNotContain("UpdateLayout(", method);
        Assert.Contains("Loaded += OnWindowLoaded", code);
        Assert.Contains("Loaded -= OnWindowLoaded", code);
        Assert.Contains("OnWindowLoaded(object sender, RoutedEventArgs e) => RevealActiveTool()", code);
        Assert.Contains("BindNavigationOwner(null)", code);
    }

    [Fact]
    public void ErrorHasATextLabelAndTheReadoutPrecedesItsIndependentCloseButton()
    {
        var style = Resource("MessageHeading");
        Assert.Equal("Сообщение", Setter(style, "Text"));
        var error = Bound("Binding", "ToastColor");
        Assert.Equal("{x:Static vm:Palette.Bad}", (string?)error.Attribute("Value"));
        Assert.Equal("Ошибка", Setter(error, "Text"));
        var heading = Window.Descendants().Single(e => (string?)e.Attribute("Style") == "{StaticResource MessageHeading}");
        var text = Bound("Text", "Toast");
        var close = Bound("Command", "CloseToastCommand");
        Assert.Equal("Wrap", (string?)text.Attribute("TextWrapping"));
        Assert.Equal("Polite", (string?)text.Attribute("AutomationProperties.LiveSetting"));
        Assert.True(XNode.DocumentOrderComparer.Compare(heading, text) < 0);
        Assert.True(XNode.DocumentOrderComparer.Compare(text, close) < 0);
        Assert.Equal("1", (string?)close.Attribute("Grid.Column"));
        Assert.Contains(close.Parent!, text.Ancestors());
        Assert.DoesNotContain(close.Ancestors(), e => e.Name.LocalName == "ScrollViewer");
        Assert.NotNull(close.Attribute("FocusVisualStyle"));
        Assert.Equal("Закрыть сообщение", (string?)close.Attribute("AutomationProperties.Name"));
    }

    [Fact]
    public void OnlyAnOverflowingMessageAddsATabStopForKeyboardScrolling()
    {
        var viewer = Bound("Text", "Toast").Parent!;
        Assert.Equal("{StaticResource MessageScroll}", (string?)viewer.Attribute("Style"));
        Assert.Equal("Auto", (string?)viewer.Attribute("VerticalScrollBarVisibility"));
        Assert.Equal("Disabled", (string?)viewer.Attribute("HorizontalScrollBarVisibility"));
        Assert.NotNull(viewer.Attribute("MaxHeight"));
        var style = Resource("MessageScroll");
        var overflow = style.Descendants().Single(e => (string?)e.Attribute("Property") == "ComputedVerticalScrollBarVisibility");
        Assert.Equal("Visible", (string?)overflow.Attribute("Value"));
        foreach (var property in new[] { "Focusable", "KeyboardNavigation.IsTabStop" })
        {
            Assert.Null(viewer.Attribute(property));
            Assert.Equal("False", Setter(style, property));
            Assert.Equal("True", Setter(overflow, property));
        }
        Assert.Equal("{StaticResource FocusRing}", Setter(style, "FocusVisualStyle"));
        Assert.Contains(viewer.Ancestors(), e => (string?)e.Attribute("KeyboardNavigation.ControlTabNavigation") == "None");
    }

    [Fact]
    public void GlobalCompletedDuplicateCollapsesOnlyItsOwnBandAndKeepsIndependentControls()
    {
        var band = Window.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "GlobalMonitorStatus");
        var triggers = band.Descendants().Where(e => e.Name.LocalName == "DataTrigger").ToArray();
        Assert.Equal(3, triggers.Length);
        Assert.Equal("{Binding QuickMonitor.HideDuplicateCompletedStatusOnHome}", (string?)triggers[0].Attribute("Binding"));
        Assert.Equal("True", (string?)triggers[0].Attribute("Value"));
        Assert.Equal("Collapsed", Setter(triggers[0], "Visibility"));
        Assert.Equal("{Binding QuickMonitor.IsAdaptiveRechecking}", (string?)triggers[1].Attribute("Binding"));
        Assert.Equal("Visible", Setter(triggers[1], "Visibility"));
        Assert.Equal("{Binding QuickMonitor.IsTrialActive}", (string?)triggers[2].Attribute("Binding"));
        Assert.Equal("Collapsed", Setter(triggers[2], "Visibility"));
        var stop = band.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "StopMonitor");
        Assert.Equal("{Binding QuickMonitor.StopCommand}", (string?)stop.Attribute("Command"));
        var link = band.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "OpenMonitorResult");
        Assert.Equal("{Binding QuickMonitor.OpenResultCommand}", (string?)link.Attribute("Command"));
        var globalTrial = Window.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "GlobalClosedLoopTrial");
        Assert.DoesNotContain(band, globalTrial.Ancestors());
        Assert.Equal("{Binding QuickMonitor.ShowGlobalTrialStatus, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}", (string?)globalTrial.Attribute("Visibility"));
        Assert.Contains(globalTrial.Descendants(), e => (string?)e.Attribute("Command") == "{Binding QuickMonitor.StopClosedLoopTrialCommand}");
        var startup = Window.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "StartupObservationStatusCard");
        Assert.DoesNotContain(band, startup.Ancestors());
        XElement? home = null;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "HomeView.xaml");
            if (File.Exists(path)) { home = XElement.Load(path); break; }
        }
        Assert.NotNull(home);
        var result = home.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "MonitorResult");
        Assert.Equal("{Binding Main.QuickMonitor.HasResult, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}", (string?)result.Attribute("Visibility"));
        var reading = result.Descendants().Single(e => (string?)e.Attribute(X + "Name") == "MonitorResultReading");
        Assert.Contains(reading.Descendants(), e => (string?)e.Attribute("Property") == "Text" &&
            (string?)e.Attribute("Value") == "{Binding Main.QuickMonitor.HomeObservationSummary}");
        Assert.Equal(2, reading.Descendants().Count(e => (string?)e.Attribute("Property") == "Text" &&
            (string?)e.Attribute("Value") == "{Binding Main.QuickMonitor.ResultText}"));
        Assert.Contains(reading.Descendants(), e => (string?)e.Attribute("Binding") == "{Binding ElementName=BrainResolutionList, Path=HasItems}" &&
            (string?)e.Attribute("Value") == "False");
        Assert.Contains(reading.Descendants(), e => (string?)e.Attribute("Binding") == "{Binding Main.QuickMonitor.HomeObservationSummary}" &&
            (string?)e.Attribute("Value") == "{x:Null}");
        var details = result.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "MonitorDetails");
        Assert.Contains(details.Descendants(), e => (string?)e.Attribute("Text") == "{Binding Main.QuickMonitor.ResultText}");
    }

}
