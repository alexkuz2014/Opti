using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Только разметка плана: порядок чтения, фокус и состояние выбора без запуска команд.</summary>
public sealed class StrategyCardReadingTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement View = Load();
    private static readonly XElement Card = Find(View, X + "Key", "FixCard");
    private static readonly XElement Facts = Find(View, X + "Key", "StrategyEvidence");
    private static readonly XElement Choice = Find(Card, X + "Name", "BatchChoice");

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "StrategyView.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("StrategyView.xaml");
    }

    private static XElement Find(XElement root, XName key, string value) =>
        Assert.Single(root.Descendants(), e => (string?)e.Attribute(key) == value);

    [Fact]
    public void TitleGetsFullWidthAndReviewPrecedesTheOnlySelection()
    {
        var title = Find(Card, "Text", "{Binding Title}");
        var panel = title.Parent!;
        Assert.Equal("StackPanel", panel.Name.LocalName);
        Assert.NotEqual("Horizontal", (string?)panel.Attribute("Orientation"));
        Assert.Equal("Continue", (string?)panel.Attribute("KeyboardNavigation.TabNavigation"));
        Assert.Equal("Level3", (string?)title.Attribute("AutomationProperties.HeadingLevel"));
        Assert.Equal("Wrap", (string?)title.Attribute("TextWrapping"));
        Assert.DoesNotContain(Card.Descendants(), e => e.Attribute("Width") != null || e.Attribute("TextTrimming") != null);
        var explanation = Find(Card, "Text", "{Binding Explanation}");
        var restart = Find(Card, "Visibility", "{Binding RequiresReboot, Converter={StaticResource BoolToVis}}");
        var facts = Find(Card, "ContentTemplate", "{StaticResource StrategyEvidence}");
        var registry = Find(Card, "AutomationProperties.AutomationId", "RegistryRuleReview");
        Assert.Equal(new[] { title, explanation, restart, facts, Choice, registry }, panel.Elements());
        Assert.Equal("Stretch", (string?)facts.Attribute("HorizontalContentAlignment"));
        Assert.Equal("False", (string?)facts.Attribute("IsTabStop"));
        Assert.Same(Choice, Assert.Single(Card.Descendants(), e => e.Name.LocalName == "CheckBox"));
        Assert.Equal("{Binding IsRegistryGroup, Converter={StaticResource BoolToVis}}", (string?)registry.Attribute("Visibility"));
        var gate = Find(Card, "Binding", "{Binding IsRegistryGroup}");
        Assert.Equal("True", (string?)gate.Attribute("Value"));
        var hidden = Assert.Single(gate.Elements());
        Assert.Equal("BatchChoice", (string?)hidden.Attribute("TargetName"));
        Assert.Equal("Visibility", (string?)hidden.Attribute("Property"));
        Assert.Equal("Collapsed", (string?)hidden.Attribute("Value"));
        var rows = Find(registry, "ItemsSource", "{Binding RegistryChoices}");
        Assert.Equal("{StaticResource RegistryRuleChoiceCard}", (string?)rows.Attribute("ItemTemplate"));
        var template = Find(View, X + "Key", "RegistryRuleChoiceCard");
        var transition = Find(template, "Text", "{Binding Transition}");
        var rowChoice = Assert.Single(template.Descendants(), e => e.Name.LocalName == "CheckBox");
        Assert.True(XNode.DocumentOrderComparer.Compare(transition, rowChoice) < 0);
        Assert.Equal("{Binding IsRuleSelected}", (string?)rowChoice.Attribute("IsChecked"));
        Assert.Equal("{Binding Transition}", (string?)rowChoice.Attribute("AutomationProperties.HelpText"));
        Assert.Equal("{Binding Title, StringFormat='Изменить: {0}'}", (string?)rowChoice.Attribute("AutomationProperties.Name"));
        Assert.Equal("{StaticResource FocusRing}", (string?)rowChoice.Attribute("FocusVisualStyle"));
        Assert.Equal("{Binding IsSelected}", (string?)Choice.Attribute("IsChecked"));
        Assert.Equal("{Binding Explanation}", (string?)Choice.Attribute("AutomationProperties.HelpText"));
        Assert.Contains("RiskText", Choice.Attribute("AutomationProperties.ItemStatus")!.Value);
        Assert.Same(Choice, Find(Card, X + "Name", "ChoiceState").Parent);
        Assert.DoesNotContain(Card.Descendants(), e => e.Attribute("Command") != null || e.Name.LocalName == "KeyBinding");
    }

    [Fact]
    public void OnlyVisibleUncertaintyAndActualWarningsAddReadingStops()
    {
        var tag = Find(Facts, "Visibility", "{Binding ShowEvidence, Converter={StaticResource BoolToVis}}");
        var effect = Find(tag, "Text", "{Binding EvidenceText, StringFormat='Доказательность: {0}'}");
        var notes = Find(Facts, "ItemsSource", "{Binding Notes}");
        var note = Find(notes, "Text", "{Binding}");
        Assert.Equal("Continue", (string?)notes.Attribute("KeyboardNavigation.TabNavigation"));
        Assert.DoesNotContain(note.AncestorsAndSelf(), e => e.Attribute("Visibility") != null || e.Attribute("IsEnabled") != null);
        Assert.Equal("{Binding Title}", (string?)effect.Attribute("AutomationProperties.ItemStatus"));
        Assert.Equal("{Binding DataContext.Title, RelativeSource={RelativeSource AncestorType=ItemsControl}}",
            (string?)note.Attribute("AutomationProperties.ItemStatus"));
        var stops = Facts.Descendants().Concat(Card.Descendants()).Where(e => (string?)e.Attribute("Focusable") == "True");
        Assert.Equal(new[] { effect, note }, stops);
        foreach (var stop in stops)
        {
            Assert.Equal("Wrap", (string?)stop.Attribute("TextWrapping"));
            Assert.Equal("True", (string?)stop.Attribute("KeyboardNavigation.IsTabStop"));
            Assert.Equal("{StaticResource FocusRing}", (string?)stop.Attribute("FocusVisualStyle"));
        }
        Assert.DoesNotContain(Facts.Descendants(), e => e.Attribute("Command") != null || e.Attribute("IsChecked") != null);
    }

    [Theory]
    [InlineData("False", "Отметить")]
    [InlineData("True", "Снять отметку")]
    public void EnabledChoiceNamesItsActionAndFixButNeverChangesSelection(string state, string verb)
    {
        Assert.Equal("{Binding Title}", (string?)Choice.Attribute("AutomationProperties.Name"));
        var setter = Find(Card, "Value", "{Binding Title, StringFormat='" + verb + ": {0}'}");
        Assert.Equal("BatchChoice", (string?)setter.Attribute("TargetName"));
        Assert.Equal("AutomationProperties.Name", (string?)setter.Attribute("Property"));
        var trigger = setter.Parent!;
        Assert.Equal("MultiTrigger", trigger.Name.LocalName);
        Assert.Single(trigger.Elements(), e => e.Name.LocalName == "Setter");
        var conditions = trigger.Descendants().Where(e => e.Name.LocalName == "Condition").ToList();
        Assert.Equal(2, conditions.Count);
        Assert.All(conditions, e => Assert.Equal("BatchChoice", (string?)e.Attribute("SourceName")));
        Assert.Contains(conditions, e => (string?)e.Attribute("Property") == "IsEnabled" && (string?)e.Attribute("Value") == "True");
        Assert.Contains(conditions, e => (string?)e.Attribute("Property") == "IsChecked" && (string?)e.Attribute("Value") == state);
    }
}
