using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Доступность предупреждения по разметке, без опроса устройств или открытия ссылок.</summary>
public sealed class DriverCoverageFocusTests
{
    private static readonly XElement Page = Load();
    private static readonly XElement Gap = Page.Descendants().Single(e => (string?)e.Attribute("Text") == "{Binding CoverageText}");

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "DriversView.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("DriversView.xaml");
    }

    [Fact]
    public void APreexistingCoverageWarningCanBeRevisitedWithoutActivatingAnything()
    {
        Assert.Equal("TextBlock", Gap.Name.LocalName);
        Assert.Equal("Polite", (string?)Gap.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("True", (string?)Gap.Attribute("Focusable"));
        Assert.Equal("True", (string?)Gap.Attribute("KeyboardNavigation.IsTabStop"));
        Assert.Equal("{StaticResource FocusRing}", (string?)Gap.Attribute("FocusVisualStyle"));
        Assert.DoesNotContain(Gap.AncestorsAndSelf(), e => e.Attribute("Command") is not null ||
            e.Attribute("IsEnabled") is not null || e.Name.LocalName is "Button" or "Expander" ||
            (string?)e.Attribute("KeyboardNavigation.TabNavigation") == "None");
        var guard = Assert.Single(Gap.AncestorsAndSelf(), e => e.Attribute("Visibility") is not null);
        Assert.Equal("{Binding CoverageText, Converter={StaticResource StrToVis}}", (string?)guard.Attribute("Visibility"));
    }

    [Fact]
    public void CoveragePrecedesSupportOptionsAndTheFilterThatHidesUnratedRows()
    {
        var support = Assert.Single(Page.Descendants(), e => e.Name.LocalName == "Expander");
        var filter = Assert.Single(Page.Descendants(), e => (string?)e.Attribute("IsChecked") == "{Binding OnlyAttention}");
        var links = Page.Descendants().Where(e => e.Attribute("Command") is not null).ToList();
        Assert.NotEmpty(links);
        foreach (var control in links.Append(support).Append(filter))
        {
            Assert.True(XNode.DocumentOrderComparer.Compare(Gap, control) < 0);
            Assert.Null(control.Attribute("KeyboardNavigation.TabIndex"));
            Assert.Null(control.Attribute("TabIndex"));
        }
    }
}
