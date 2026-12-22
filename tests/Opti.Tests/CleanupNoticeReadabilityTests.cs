using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Статическая проверка доступности предупреждений и результата. Файловые операции не запускаются.</summary>
public sealed class CleanupNoticeReadabilityTests
{
    private static readonly XElement Rows = LoadRows();
    private static readonly XElement Check = Assert.Single(Rows.Descendants(), e => e.Name.LocalName == "CheckBox");

    private static XElement LoadRows()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "CleanupView.xaml");
            if (File.Exists(path))
                return XElement.Load(path).Descendants().Single(e => (string?)e.Attribute("ItemsSource") == "{Binding AutoItems}");
        }
        throw new FileNotFoundException("CleanupView.xaml");
    }

    private static XElement Text(string field) =>
        Assert.Single(Rows.Descendants(), e => (string?)e.Attribute("Text") == "{Binding " + field + "}");

    [Theory]
    [InlineData("Caution")]
    [InlineData("LastResult")]
    public void OnlyPresentNoticesAreTabStopsIndependentOfCategoryEligibility(string field)
    {
        var label = Text(field);
        Assert.Equal("True", (string?)label.Attribute("Focusable"));
        Assert.Equal("True", (string?)label.Attribute("KeyboardNavigation.IsTabStop"));
        Assert.Equal("{StaticResource FocusRing}", (string?)label.Attribute("FocusVisualStyle"));
        Assert.Equal("{Binding Title}", (string?)label.Attribute("AutomationProperties.ItemStatus"));
        Assert.Equal("{Binding " + field + ", Converter={StaticResource StrToVis}}", (string?)label.Attribute("Visibility"));
        Assert.Equal("Wrap", (string?)label.Attribute("TextWrapping"));
        Assert.Null(label.Attribute("Foreground"));
        Assert.Equal("Continue", (string?)label.Parent!.Attribute("KeyboardNavigation.TabNavigation"));
        Assert.DoesNotContain(label.AncestorsAndSelf().TakeWhile(e => e != Rows), e =>
            e.Name.LocalName is "CheckBox" or "DockPanel" || e.Attribute("IsEnabled") != null ||
            e.Attribute("Width") != null || e.Attribute("MaxWidth") != null || e.Attribute("TextTrimming") != null);
        Assert.DoesNotContain(label.Ancestors(), e => e.Attribute("Visibility") != null);
    }

    [Fact]
    public void CautionComesBeforeToggleAndPreviousResultIsSeparateFromCurrentEstimate()
    {
        Assert.Equal("{Binding IsIdle}", (string?)Rows.Attribute("IsEnabled"));
        Assert.Equal("{Binding CanSelect}", (string?)Check.Attribute("IsEnabled"));
        Assert.Equal("{Binding IsChecked}", (string?)Check.Attribute("IsChecked"));
        Assert.True(XNode.DocumentOrderComparer.Compare(Text("Caution"), Check) < 0);
        var current = Text("SizeText").Parent!;
        Assert.Equal("WrapPanel", current.Name.LocalName);
        Assert.Same(current, Text("CountText").Parent);
        Assert.Same(Check.Parent, current.Parent);
        Assert.True(XNode.DocumentOrderComparer.Compare(current, Text("LastResult")) < 0);
        Assert.DoesNotContain(Rows.Descendants(), e => e.Attribute("Command") != null || e.Name.LocalName == "KeyBinding");
    }
}
