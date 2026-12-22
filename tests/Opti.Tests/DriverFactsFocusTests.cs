using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Чтение карточки с клавиатуры по разметке, без запросов к устройствам и сайтам.</summary>
public sealed class DriverFactsFocusTests
{
    private static readonly XElement Rows = LoadRows();
    private static readonly XElement Facts = Text("Details");

    private static XElement LoadRows()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "DriversView.xaml");
            if (File.Exists(path))
                return XElement.Load(path).Descendants().Single(e => (string?)e.Attribute("ItemsSource") == "{Binding Rows}");
        }
        throw new FileNotFoundException("DriversView.xaml");
    }

    private static XElement Text(string field) =>
        Assert.Single(Rows.Descendants(), e => (string?)e.Attribute("Text") == "{Binding " + field + "}");

    [Fact]
    public void EachRowHasOneNonActionStopBeforeItsGuardedSupportButton()
    {
        Assert.Equal("TextBlock", Facts.Name.LocalName);
        Assert.Same(Facts, Assert.Single(Rows.Descendants(), e => (string?)e.Attribute("KeyboardNavigation.IsTabStop") == "True"));
        Assert.Equal("True", (string?)Facts.Attribute("Focusable"));
        Assert.Equal("{StaticResource FocusRing}", (string?)Facts.Attribute("FocusVisualStyle"));
        Assert.Equal("Wrap", (string?)Facts.Attribute("TextWrapping"));
        Assert.DoesNotContain(Facts.AncestorsAndSelf(), e => e.Attribute("IsEnabled") != null || e.Attribute("Visibility") != null);
        var link = Assert.Single(Rows.Descendants(), e => e.Attribute("Command") != null);
        Assert.True(XNode.DocumentOrderComparer.Compare(Facts, link) < 0);
        Assert.Equal("Button", link.Name.LocalName);
        Assert.StartsWith("{Binding DataContext.OpenLinkCommand,", (string?)link.Attribute("Command"));
        Assert.Equal("{Binding Url}", (string?)link.Attribute("CommandParameter"));
    }

    [Fact]
    public void AccessibleEvidenceUsesOnlyDisplayedFieldsEvenWhenThereIsNoCaveat()
    {
        var name = Assert.Single(Facts.Elements(), e => e.Name.LocalName == "AutomationProperties.Name");
        var labels = Assert.Single(name.Elements(), e => e.Name.LocalName == "MultiBinding");
        Assert.Equal(new[] { "Name", "Details" }, labels.Elements().Select(e => (string?)e.Attribute("Path")));
        Assert.Contains("{0}", (string?)labels.Attribute("StringFormat"));
        Assert.Contains("{1}", (string?)labels.Attribute("StringFormat"));
        Assert.Equal(Text("StatusText").Attribute("Text")!.Value, (string?)Facts.Attribute("AutomationProperties.ItemStatus"));
        Assert.Equal("{Binding Hint, TargetNullValue=''}", (string?)Facts.Attribute("AutomationProperties.HelpText"));
        Assert.Equal("{Binding Hint, Converter={StaticResource StrToVis}}", (string?)Text("Hint").Attribute("Visibility"));
    }
}
