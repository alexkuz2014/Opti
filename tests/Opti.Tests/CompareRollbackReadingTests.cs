using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Чтение условий и журнала по разметке, без запуска отката или чтения данных сессии.</summary>
public sealed class CompareRollbackReadingTests
{
    private static readonly XElement Page = Load();

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "CompareView.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("CompareView.xaml");
    }

    private static XElement Bound(string attribute, string path) =>
        Assert.Single(Page.Descendants(), e => (string?)e.Attribute(attribute) == "{Binding " + path + "}");

    [Fact]
    public void RollbackSuggestionRemainsReadableOnlyWhenTheViewModelAllowsIt()
    {
        var hint = Bound("Text", "RollbackHint");
        Assert.Equal("{StaticResource ComparisonReading}", (string?)hint.Attribute("Style"));
        Assert.Equal("{Binding ShowRollbackHint, Converter={StaticResource BoolToVis}}", (string?)hint.Attribute("Visibility"));
        Assert.DoesNotContain(hint.AncestorsAndSelf(), e => e.Attribute("Command") != null ||
            (string?)e.Attribute("Style") == "{StaticResource ComparisonActions}");
    }

    [Fact]
    public void ExpandedValuesHaveTheirOwnReadingStopOutsideTheRollbackGuard()
    {
        var rows = Bound("ItemsSource", "AppliedFixes");
        var values = Bound("Text", "Changes");
        Assert.Equal("TextBlock", values.Name.LocalName);
        Assert.Equal("{StaticResource ComparisonReading}", (string?)values.Attribute("Style"));
        Assert.Equal("{StaticResource MonoFont}", (string?)values.Attribute("FontFamily"));
        Assert.Equal("Wrap", (string?)values.Attribute("TextWrapping"));
        Assert.Null(values.Attribute("FontSize"));
        Assert.Null(values.Attribute("Foreground"));
        var expander = Assert.Single(rows.Descendants(), e => e.Name.LocalName == "Expander");
        Assert.Same(expander, values.Parent);
        Assert.Null(expander.Attribute("IsExpanded"));
        var undo = Assert.Single(rows.Descendants(), e => e.Attribute("Command") != null);
        Assert.StartsWith("{Binding DataContext.RollbackFixCommand,", (string?)undo.Attribute("Command"));
        Assert.Equal("{Binding}", (string?)undo.Attribute("CommandParameter"));
        var guard = undo.Parent!;
        Assert.Same(expander.Parent, guard.Parent);
        Assert.True(XNode.DocumentOrderComparer.Compare(expander, guard) < 0);
        Assert.Equal("{StaticResource ComparisonActions}", (string?)guard.Attribute("Style"));
        Assert.Equal("{Binding RolledBack, Converter={StaticResource InvBoolToVis}}", (string?)guard.Attribute("Visibility"));
    }
}
