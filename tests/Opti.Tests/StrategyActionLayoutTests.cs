using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Статические границы просмотра, выбора и подтверждения в StrategyView. Команды не выполняются.</summary>
public sealed class StrategyActionLayoutTests
{
    private static readonly XDocument View = Load();

    private static XDocument Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "StrategyView.xaml");
            if (File.Exists(path)) return XDocument.Load(path);
        }
        throw new FileNotFoundException("StrategyView.xaml");
    }

    private static XElement Template(string name) => View.Descendants().Single(e =>
        e.Attribute(XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml"))?.Value == name);

    private static XElement Bound(string property, string name) =>
        View.Descendants().Single(e => e.Attribute(property)?.Value == "{Binding " + name + "}");

    private static bool VisibleFor(XElement e, string name) =>
        e.Attribute("Visibility")?.Value == "{Binding " + name + ", Converter={StaticResource BoolToVis}}";

    [Fact]
    public void BatchHighlightFollowsTheCurrentCheckNotTheDefaultGroup()
    {
        foreach (var group in new[] { "AutomaticFixes", "OptionalFixes" })
        {
            var list = Bound("ItemsSource", group);
            Assert.Equal("{Binding CanEdit}", list.Attribute("IsEnabled")?.Value);
            Assert.Equal("{StaticResource FixCard}", list.Attribute("ItemTemplate")?.Value);
            Assert.NotNull(list.Attribute("AutomationProperties.Name"));
        }
        var choice = Bound("IsChecked", "IsSelected");
        Assert.Contains(Template("FixCard"), choice.Ancestors());
        Assert.Equal("{Binding Title}", choice.Attribute("AutomationProperties.Name")?.Value);
        Assert.NotNull(choice.Attribute("FocusVisualStyle"));
        var trigger = Bound("Binding", "IsSelected");
        Assert.Equal("True", trigger.Attribute("Value")?.Value);
        Assert.Contains(trigger.Elements(), e => e.Attribute("Property")?.Value == "Text" && e.Attribute("Value")?.Value == "Выбрано");
        Assert.DoesNotContain(trigger.Elements(), e => e.Attribute("Property")?.Value is "IsChecked" or "IsEnabled");
    }

    [Fact]
    public void EvidenceAndRestartAreVisibleForBothKindsOfReviewBeforeTheSeparateAbButton()
    {
        var facts = Template("StrategyEvidence");
        Assert.Contains(facts, Bound("ItemsSource", "Notes").Ancestors());
        Assert.Contains(facts.Descendants(), e => e.Attribute("Text")?.Value.Contains("RiskText") == true);
        var evidence = facts.Descendants().Single(e => e.Attribute("Text")?.Value.Contains("EvidenceText") == true);
        Assert.Contains(evidence.Ancestors(), e => VisibleFor(e, "ShowEvidence"));
        Assert.DoesNotContain(facts.Descendants(), e => e.Name.LocalName is "Expander" or "CheckBox" or "Button");
        var ab = Bound("ItemsSource", "AbFixes");
        Assert.Equal("{Binding CanEdit}", ab.Attribute("IsEnabled")?.Value);
        Assert.DoesNotContain(ab.Descendants(), e => e.Name.LocalName == "CheckBox");
        var start = ab.Descendants().Single(e => e.Name.LocalName == "Button");
        Assert.Contains("DataContext.StartAbCommand", start.Attribute("Command")!.Value);
        Assert.Equal("{Binding}", start.Attribute("CommandParameter")?.Value);
        Assert.NotNull(start.Attribute("FocusVisualStyle"));
        foreach (var scope in new[] { Template("FixCard"), ab })
        {
            var row = scope.Descendants().Single(e => e.Attribute("ContentTemplate")?.Value == "{StaticResource StrategyEvidence}");
            Assert.Equal("{Binding}", row.Attribute("Content")?.Value);
            var restart = scope.Descendants().Single(e => VisibleFor(e, "RequiresReboot"));
            Assert.True(XNode.DocumentOrderComparer.Compare(restart, start) < 0);
            Assert.True(XNode.DocumentOrderComparer.Compare(row, start) < 0);
            Assert.Contains(scope.Descendants(), e => e.Attribute("Property")?.Value == "AutomationProperties.ItemStatus"
                && e.Attribute("Value")?.Value.Contains("перезагрузка") == true);
        }
    }

    [Fact]
    public void ExclusionsAreAnExplicitDisclosureAndDoNotOfferSelectionOrActions()
    {
        var excluded = Bound("ItemsSource", "Excluded");
        var group = excluded.Ancestors().Single(e => e.Name.LocalName == "Expander");
        Assert.Equal("False", group.Attribute("IsExpanded")?.Value);
        Assert.Equal("{Binding Excluded.Count, Converter={StaticResource CountToVis}}", group.Attribute("Visibility")?.Value);
        Assert.DoesNotContain(group.Descendants(), e => e.Attribute("Command") is not null || e.Attribute("IsChecked") is not null);
        Assert.Contains(excluded.Descendants(), e => e.Attribute("Text")?.Value == "{Binding}" && e.Attribute("TextWrapping")?.Value == "Wrap");
    }

    [Fact]
    public void PinnedBatchActionFollowsConfirmationPrerequisitesInTheLogicalOrder()
    {
        var apply = Bound("Command", "ApplyCommand");
        var bar = apply.Ancestors().Single(e => e.Attribute("Style")?.Value == "{StaticResource ActionBar}");
        Assert.True(VisibleFor(bar, "ShowBatch"));
        Assert.Contains(bar, Bound("Text", "SelectionText").Ancestors());
        Assert.Equal("{Binding SelectionText}", apply.Attribute("AutomationProperties.HelpText")?.Value);
        Assert.DoesNotContain(bar.Ancestors(), e => e.Name.LocalName == "ScrollViewer");
        foreach (var (binding, gate) in new[] { ("BitLockerAcknowledged", "NeedsBitLockerAck"), ("IsChecked", "ShowStartupChoices") })
        {
            var check = Bound("IsChecked", binding);
            Assert.NotNull(check.Attribute("FocusVisualStyle"));
            Assert.Contains(check.Ancestors(), e => VisibleFor(e, gate) && e.Attribute("IsEnabled")?.Value == "{Binding CanEdit}");
            Assert.True(XNode.DocumentOrderComparer.Compare(check, apply) < 0);
        }
        Assert.True(XNode.DocumentOrderComparer.Compare(Bound("Text", "Notice"), apply) < 0);
        Assert.True(XNode.DocumentOrderComparer.Compare(Bound("Text", "MeasurementText"), apply) < 0);
        Assert.DoesNotContain(View.Descendants(), e => e.Attribute("IsDefault")?.Value == "True" || e.Name.LocalName == "KeyBinding");
    }
}
