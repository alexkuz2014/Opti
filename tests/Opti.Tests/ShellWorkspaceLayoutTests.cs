using System.Xml.Linq;

namespace Opti.Tests;

public sealed class ShellWorkspaceLayoutTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Window = Load("MainWindow.xaml");
    private static readonly XElement App = Load("App.xaml");

    [Fact]
    public void HeaderOnlyReportsActualOperationsAndKeepsNavigationKeyboardGroupsIntact()
    {
        var header = Assert.Single(Window.Descendants(), e =>
            (string?)e.Attribute("AutomationProperties.AutomationId") == "WorkspaceHeader");
        Assert.DoesNotContain(header.Descendants(), e => (string?)e.Attribute("Text") is "{Binding CurrentPage.Title}" or "РАЗДЕЛ" or "Проверка и оптимизация");
        Assert.Contains(header.Descendants(), e => (string?)e.Attribute("Property") == "AutomationProperties.LiveSetting" ||
            (string?)e.Attribute("Style") == "{StaticResource StepCaption}");
        Assert.Equal(new[] { "{Binding QuickMonitor.StopCommand}", "{Binding QuickMonitor.OpenResultCommand}" },
            header.Descendants().Where(e => e.Attribute("Command") is not null).Select(e => (string?)e.Attribute("Command")));
        Assert.DoesNotContain(header.DescendantsAndSelf(), e => (string?)e.Attribute("Focusable") == "True");
        var page = Assert.Single(Window.Descendants(), e =>
            (string?)e.Attribute("AutomationProperties.AutomationId") == "CurrentPage");
        Assert.Equal("Once", (string?)page.Attribute("KeyboardNavigation.ControlTabNavigation"));
        Assert.Equal("{Binding CurrentPage.Title}", (string?)page.Attribute("AutomationProperties.Name"));
        Assert.True(XNode.DocumentOrderComparer.Compare(header, page) < 0);
    }

    [Theory]
    [InlineData("OptiRailBrush")]
    [InlineData("OptiWorkspaceBrush")]
    [InlineData("OptiShellHeaderBrush")]
    [InlineData("OptiRailSelectionBrush")]
    [InlineData("OptiRailSelectionStrokeBrush")]
    public void ShellSurfaceHasAnEarlyFallbackAndUsesLiveThemeResources(string key)
    {
        var resource = Assert.Single(App.Descendants(), e => (string?)e.Attribute(X + "Key") == key);
        Assert.Equal("SolidColorBrush", resource.Name.LocalName);
        Assert.Matches("^#[0-9A-F]{6}$", (string)resource.Attribute("Color")!);
        Assert.Contains(Window.DescendantsAndSelf(), e => e.Attributes().Any(a =>
            a.Value == "{DynamicResource " + key + "}"));
    }

    private static XElement Load(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", name);
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException(name);
    }
}
