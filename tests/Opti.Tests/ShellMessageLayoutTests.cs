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
        var heading = Bound("Text", "Header");
        var top = Bound("ItemsSource", "NavTop");
        var bottom = Bound("ItemsSource", "NavBottom");
        Assert.Equal("{Binding Header, Converter={StaticResource StrToVis}}", (string?)heading.Attribute("Visibility"));
        Assert.Equal("ScrollViewer", top.Parent!.Name.LocalName);
        Assert.Equal("Disabled", (string?)top.Parent.Attribute("HorizontalScrollBarVisibility"));
        Assert.DoesNotContain(bottom.Ancestors(), e => e.Name.LocalName == "ScrollViewer");
        Assert.Equal("2", (string?)bottom.Parent!.Attribute("Grid.Row"));
        var group = bottom.Parent.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.HeadingLevel") == "Level2");
        Assert.True(XNode.DocumentOrderComparer.Compare(group, bottom) < 0);
        foreach (var title in new[] { heading, group })
        {
            Assert.Equal("Level2", (string?)title.Attribute("AutomationProperties.HeadingLevel"));
            Assert.Equal("Wrap", (string?)title.Attribute("TextWrapping"));
        }
        Assert.Contains(bottom.ElementsAfterSelf().SelectMany(e => e.DescendantsAndSelf()),
            e => e.Attribute("Text")?.Value.Contains("Tab: кнопки и сообщения") == true);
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
}
