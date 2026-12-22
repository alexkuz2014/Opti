using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Source-level presentation guards, not rendered WPF, UIA or Windows theme tests.</summary>
public sealed class HomeVisualHierarchyTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Resources = Load("App.xaml");
    private static readonly XElement Home = Load("Views/HomeView.xaml");
    private static readonly XElement Analysis = Load("Views/AnalysisView.xaml");

    private static XElement Load(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", relative);
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException(relative);
    }

    private static XElement Style(string key) =>
        Assert.Single(Resources.Descendants(), e => (string?)e.Attribute(X + "Key") == key);

    private static XElement By(XElement view, string property, string value) =>
        Assert.Single(view.Descendants(), e => (string?)e.Attribute(property) == value);

    [Fact]
    public void SharedHierarchyIsOptInAndInheritsThemeAndHeadingSemantics()
    {
        foreach (var (key, basis) in new[]
                 {
                     ("WorkspacePageTitle", "PageTitle"),
                     ("WorkspaceCardTitle", "SectionTitle"),
                     ("WorkspaceSurface", "Card"),
                 })
        {
            var style = Style(key);
            Assert.Equal($"{{StaticResource {basis}}}", (string?)style.Attribute("BasedOn"));
            Assert.DoesNotContain(style.Descendants(), e => (string?)e.Attribute("Property")
                is "Foreground" or "Background" or "FocusVisualStyle" or "Template"
                or "AutomationProperties.HeadingLevel" or "TextWrapping");
        }

        Assert.Equal("{StaticResource WorkspacePageTitle}", (string?)By(Home, "Text", "Оптимизация ПК").Attribute("Style"));
        Assert.Equal("{StaticResource WorkspacePageTitle}", (string?)By(Analysis, "Text", "Результаты анализа").Attribute("Style"));
        Assert.Equal("{StaticResource WorkspaceCardTitle}", (string?)By(Analysis, "Text", "Снимок ПК и цель отчёта").Attribute("Style"));
    }

    [Fact]
    public void LaunchHeadingGetsTheWideColumnAndOrnamentCannotBecomeAnAction()
    {
        var launch = By(Home, "AutomationProperties.AutomationId", "HomeLaunch");
        var heading = By(launch, "Text", "{Binding GoalText}");
        var art = Assert.Single(launch.Descendants(), e => e.Name.LocalName == "Viewbox");
        var grid = art.Parent!;
        var columns = Assert.Single(grid.Elements(), e => e.Name.LocalName == "Grid.ColumnDefinitions");
        Assert.Equal(new[] { "4*", "*" }, columns.Elements().Select(c => (string?)c.Attribute("Width")));
        Assert.Contains(grid, heading.Ancestors());
        Assert.Null(art.Attribute("Width"));
        Assert.Equal("DownOnly", (string?)art.Attribute("StretchDirection"));
        Assert.Equal("1", (string?)art.Attribute("Grid.Column"));
        Assert.Equal("False", (string?)art.Attribute("IsHitTestVisible"));
        Assert.Equal("False", (string?)art.Attribute("Focusable"));
        Assert.DoesNotContain(art.Descendants(), e => e.Attribute("Command") is not null || e.Attribute("Text") is not null);
        Assert.Equal("Wrap", (string?)heading.Attribute("TextWrapping"));
        Assert.Equal("Polite", (string?)heading.Attribute("AutomationProperties.LiveSetting"));
    }

    [Fact]
    public void BothLaunchChoicesCanWrapAsWholeEqualGroupsWithoutMovingTheirConsent()
    {
        var launch = By(Home, "AutomationProperties.AutomationId", "HomeLaunch");
        var apply = By(launch, "AutomationProperties.AutomationId", "OptimizePc");
        var inspect = By(launch, "AutomationProperties.AutomationId", "AnalyzeOnly");
        var parent = apply.Parent!.Parent!;
        Assert.Same(parent, inspect.Parent!.Parent);
        Assert.Equal("WrapPanel", parent.Name.LocalName);
        Assert.Equal(apply.Parent!.Attribute("MinWidth")!.Value, inspect.Parent!.Attribute("MinWidth")!.Value);
        Assert.Equal(apply.Attribute("MinHeight")!.Value, inspect.Attribute("MinHeight")!.Value);
        foreach (var button in new[] { apply, inspect })
        {
            Assert.Null(button.Parent!.Attribute("Width"));
            Assert.Equal("{StaticResource FocusRing}", (string?)button.Attribute("FocusVisualStyle"));
            Assert.Null(button.Attribute("IsDefault"));
        }
        var consent = By(launch, "AutomationProperties.AutomationId", "HomeDeletionConsent");
        Assert.True(XNode.DocumentOrderComparer.Compare(consent, parent) < 0);
    }
}
