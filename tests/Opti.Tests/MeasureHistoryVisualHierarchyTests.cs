using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Source-level presentation guards, not rendered WPF or Windows UI Automation tests.</summary>
public sealed class MeasureHistoryVisualHierarchyTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Measure = Load("MeasureView.xaml");
    private static readonly XElement History = Load("HistoryView.xaml");

    private static XElement Load(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", name);
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException(name);
    }

    private static XElement By(XElement view, XName property, string value) =>
        Assert.Single(view.Descendants(), e => (string?)e.Attribute(property) == value);

    private static void Before(XNode a, XNode b) => Assert.True(XNode.DocumentOrderComparer.Compare(a, b) < 0);

    [Fact]
    public void LiveFramesHaveTheirOwnThemeSurfaceWithoutFabricatingAFpsValue()
    {
        var inset = By(Measure, "Style", "{StaticResource MeasureLiveFrameInset}");
        var insetStyle = By(Measure, X + "Key", "MeasureLiveFrameInset");
        Assert.All(insetStyle.Elements().Where(e => (string?)e.Attribute("Property") is "Background" or "BorderBrush"),
                   e => Assert.StartsWith("{DynamicResource ", (string?)e.Attribute("Value")));
        var fps = By(inset, "Text", "{Binding LiveFps}");
        Assert.Equal("Wrap", (string?)fps.Attribute("TextWrapping"));
        var scopedHeading = By(inset, "Text", "{Binding LiveFramesHeading}");
        Before(scopedHeading, fps);
        var caveat = Assert.Single(inset.Descendants(), e =>
            ((string?)e.Attribute("Text"))?.Contains("поле FPS может быть пустым") == true);
        Before(fps, caveat);
        Before(By(Measure, "Value", "{Binding Progress}"), inset);
        Before(inset, By(Measure, "ItemsSource", "{Binding Completed}"));
        Assert.DoesNotContain(inset.DescendantsAndSelf(), e => e.Attribute("Visibility") is not null
            || e.Attribute("Height") is not null || e.Attribute("Width") is not null
            || e.Attribute("TextTrimming") is not null || e.Attribute("Command") is not null);
    }

    [Fact]
    public void HistoryWarningRemainsFullWidthAndPrecedesFocussableWrappedActions()
    {
        var notice = By(History, "Text", "{Binding RecoveryNotice}");
        Assert.Equal("{StaticResource HistoryWarningText}", (string?)notice.Attribute("Style"));
        Assert.Equal("Polite", (string?)notice.Attribute("AutomationProperties.LiveSetting"));
        Assert.DoesNotContain(notice.AncestorsAndSelf(), e => e.Attribute("Width") is not null
            || e.Attribute("TextTrimming") is not null || e.Attribute("Height") is not null);
        var refresh = By(History, "Command", "{Binding RefreshCommand}");
        var rollback = By(History, "Command", "{Binding RollbackAllCommand}");
        var session = Assert.Single(History.Descendants(), e =>
            ((string?)e.Attribute("Command"))?.StartsWith("{Binding DataContext.RollbackSessionCommand,", StringComparison.Ordinal) == true);
        foreach (var action in new[] { refresh, rollback, session })
        {
            Before(notice, action);
            Assert.Equal("WrapPanel", action.Parent!.Name.LocalName);
            Assert.Equal("{StaticResource FocusRing}", (string?)action.Attribute("FocusVisualStyle"));
            Assert.Equal("40", (string?)action.Attribute("MinHeight"));
            Assert.Null(action.Attribute("Width"));
            Assert.Null(action.Attribute("IsDefault"));
        }
    }
}
