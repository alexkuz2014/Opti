using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Static WPF contracts; no browser, installer, Windows Settings or renderer is invoked.</summary>
public sealed class DriversDestinationLayoutTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Page = Load();

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "DriversView.xaml");
            if (File.Exists(file)) return XElement.Load(file);
        }
        throw new FileNotFoundException("DriversView.xaml");
    }

    private static XElement Match(XElement root, XName attribute, string value) =>
        Assert.Single(root.Descendants(), e => (string?)e.Attribute(attribute) == value);
    private static XElement Text(XElement root, string path) => Match(root, "Text", "{Binding " + path + "}");

    [Fact]
    public void SnapshotGapsAndUnknownRowsDoNotDisappearIntoTheSupportSection()
    {
        var scroll = Assert.Single(Page.Descendants(), e => e.Name.LocalName == "ScrollViewer");
        Assert.Equal("Disabled", (string?)scroll.Attribute("HorizontalScrollBarVisibility"));
        foreach (var field in new[] { "Summary", "SnapshotText", "BoardText", "CoverageText", "EmptyText" })
            Assert.DoesNotContain(Text(scroll, field).Ancestors(), a => a.Name.LocalName == "Expander");
        Assert.Equal("Polite", (string?)Text(scroll, "CoverageText").Attribute("AutomationProperties.LiveSetting"));
        Match(scroll, "IsChecked", "{Binding OnlyAttention}");
        Assert.Contains(scroll.Descendants(), e => ((string?)e.Attribute("Visibility"))?.StartsWith("{Binding OnlyAttention,") is true &&
            ((string?)e.Attribute("Text"))?.Contains("без оценки") is true);
    }

    [Fact]
    public void AudioScopeAndOrdinaryAttentionFilterHaveDistinctAccessiblePaths()
    {
        var exit = Match(Page, "Command", "{Binding ClearAudioReviewCommand}");
        Assert.Equal("DriversClearAudioReview", (string?)exit.Attribute("AutomationProperties.AutomationId"));
        Assert.Equal("{StaticResource FocusRing}", (string?)exit.Attribute("FocusVisualStyle"));
        Assert.Contains(exit.Ancestors(), e => ((string?)e.Attribute("Visibility"))?.StartsWith("{Binding AudioReviewActive,") is true);
        var filter = Match(Page, "IsChecked", "{Binding OnlyAttention}");
        Assert.Contains(filter.Ancestors(), e => ((string?)e.Attribute("Visibility"))?.StartsWith("{Binding ShowAttentionFilter,") is true);
        Assert.Null(exit.Attribute("CommandParameter"));
    }

    [Fact]
    public void LongDeviceNameAndStatusCanWrap_AndReasonsPrecedeTheDestination()
    {
        var rows = Match(Page, "ItemsSource", "{Binding Rows}");
        var title = Text(rows, "Name");
        Assert.Equal("Level3", (string?)title.Attribute("AutomationProperties.HeadingLevel"));
        Assert.Equal("WrapPanel", title.Parent!.Name.LocalName);
        var status = Text(rows, "StatusText");
        Assert.Contains(title.Parent, status.Ancestors());
        Assert.Equal("Wrap", (string?)status.Attribute("TextWrapping"));
        foreach (var field in new[] { "Name", "StatusText", "Details", "Hint" })
            Assert.True(XNode.DocumentOrderComparer.Compare(Text(rows, field), Text(rows, "LinkTitle")) < 0);
        Assert.DoesNotContain(rows.Descendants(), e => e.Attribute("MaxHeight") is not null ||
            e.Attribute("Width") is not null || e.Attribute("TextTrimming") is not null);
    }

    [Theory]
    [InlineData("OpenOemCommand", "OemUrl")]
    [InlineData("OpenOptionalUpdatesCommand", "OptionalUrl")]
    [InlineData("DataContext.OpenLinkCommand", "Url")]
    public void EachGuardedLinkShowsItsFullAddressOnASeparateWrappingLine(string command, string path)
    {
        var button = Assert.Single(Page.Descendants(), e => ((string?)e.Attribute("Command"))?.StartsWith("{Binding " + command) is true);
        Assert.Equal("Button", button.Name.LocalName);
        Assert.Null(button.Attribute("IsEnabled"));
        Assert.Equal("{Binding " + path + "}", (string?)button.Attribute("AutomationProperties.HelpText"));
        Assert.Equal("{Binding " + path + "}", (string?)button.Attribute("ToolTip"));
        var row = button.Parent!;
        Assert.Equal("WrapPanel", row.Name.LocalName);
        var address = Text(Page, path);
        Assert.Same(address, row.ElementsAfterSelf().First());
        Assert.Equal("StackPanel", address.Parent!.Name.LocalName);
        Assert.Equal("{StaticResource DestinationAddress}", (string?)address.Attribute("Style"));
        var format = Match(Page, X + "Key", "DestinationAddress");
        Assert.Equal("Wrap", (string?)Match(format, "Property", "TextWrapping").Attribute("Value"));
        if (path == "OemUrl") Assert.StartsWith("{Binding HasOem,", (string?)address.Parent.Attribute("Visibility"));
        if (path == "Url")
        {
            Assert.Equal("{Binding Url}", (string?)button.Attribute("CommandParameter"));
            Assert.Contains("AncestorType=UserControl", (string?)button.Attribute("Command"));
        }
        else Assert.Null(button.Attribute("CommandParameter"));
    }

    [Fact]
    public void VendorTitlesAreNotInstallerButtons_WindowsFallbackNamesTheActualDestination()
    {
        var support = Match(Page, X + "Key", "OpenSupportPage");
        var label = (string?)Match(support, "Property", "Content").Attribute("Value");
        Assert.Equal("Открыть страницу поддержки", label);
        var device = Match(Page, X + "Key", "OpenDriverDestination");
        Assert.Equal("{StaticResource OpenSupportPage}", (string?)device.Attribute("BasedOn"));
        var name = Assert.Single(device.Descendants(), e => e.Name.LocalName == "MultiBinding");
        Assert.StartsWith(label!, (string?)name.Attribute("StringFormat"));
        Assert.Equal(new[] { "LinkTitle", "Name" }, name.Elements().Select(e => (string?)e.Attribute("Path")));
        var windows = Match(device, "Binding", "{Binding Url}");
        Assert.Equal("{x:Static sources:Sources.WindowsOptionalUpdates}", (string?)windows.Attribute("Value"));
        const string settings = "Открыть параметры Windows";
        Assert.Equal(settings, (string?)Match(windows, "Property", "Content").Attribute("Value"));
        Assert.Contains(settings, (string?)Match(windows, "Property", "AutomationProperties.Name").Attribute("Value"));
        Assert.Equal(settings, (string?)Match(Page, "Command", "{Binding OpenOptionalUpdatesCommand}").Attribute("Content"));
        Assert.DoesNotContain(Page.Descendants(), e => e.Attribute("NavigateUri") is not null ||
            (string?)e.Attribute("Content") is "{Binding LinkTitle}" or "{Binding OemTitle}");
    }
}
