using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Только разметка общей карточки автоплана. Исправления не запускаются.</summary>
public sealed class AutoSetupCardReadingTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Card = Load();
    private static readonly XElement Choice = Named("SetupChoice");

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "AutoSetupView.xaml");
            if (File.Exists(path))
                return XElement.Load(path).Descendants().Single(e => (string?)e.Attribute(X + "Key") == "SetupFixCard");
        }
        throw new FileNotFoundException("AutoSetupView.xaml");
    }

    private static XElement Named(string name) => Assert.Single(Card.Descendants(), e => (string?)e.Attribute(X + "Name") == name);
    private static XElement Text(string name) => Assert.Single(Card.Descendants(), e => (string?)e.Attribute("Text") == "{Binding " + name + "}");

    [Fact]
    public void WholeWidthTitleAndConsequencesComeBeforeSelection()
    {
        var title = Text("Title");
        Assert.Equal("StackPanel", title.Parent!.Name.LocalName);
        Assert.Equal("Wrap", (string?)title.Attribute("TextWrapping"));
        Assert.Equal("Level4", (string?)title.Attribute("AutomationProperties.HeadingLevel"));
        Assert.DoesNotContain(Card.Descendants(), e => e.Attribute("Width") != null || e.Attribute("TextTrimming") != null);
        foreach (var detail in new[] { title, Text("Explanation"), Text("RiskText"), Named("SetupReboot"), Text("EvidenceText") })
            Assert.True(XNode.DocumentOrderComparer.Compare(detail, Choice) < 0);
        Assert.Equal("{Binding RequiresReboot, Converter={StaticResource BoolToVis}}", (string?)Named("SetupReboot").Attribute("Visibility"));
        Assert.Equal("{Binding ShowEvidence, Converter={StaticResource BoolToVis}}", (string?)Text("EvidenceText").Attribute("Visibility"));
    }

    [Fact]
    public void EachCautionIsFocusableBeforeTheCheckboxEvenWhenNotYetSelected()
    {
        var notes = Assert.Single(Card.Descendants(), e => (string?)e.Attribute("ItemsSource") == "{Binding Notes}");
        var note = Assert.Single(notes.Descendants(), e => (string?)e.Attribute("Text") == "{Binding}");
        Assert.Equal("Continue", (string?)notes.Attribute("KeyboardNavigation.TabNavigation"));
        Assert.Equal("Wrap", (string?)note.Attribute("TextWrapping"));
        Assert.Equal("True", (string?)note.Attribute("Focusable"));
        Assert.Equal("True", (string?)note.Attribute("KeyboardNavigation.IsTabStop"));
        Assert.Equal("{StaticResource FocusRing}", (string?)note.Attribute("FocusVisualStyle"));
        Assert.DoesNotContain(note.AncestorsAndSelf(), e => e.Attribute("Visibility") != null || e.Attribute("IsEnabled") != null);
        Assert.True(XNode.DocumentOrderComparer.Compare(note, Choice) < 0);
    }

    [Fact]
    public void OnlyTheCheckboxTogglesAndTheStateRemainsBesideIt()
    {
        Assert.Same(Choice, Assert.Single(Card.Descendants(), e => e.Name.LocalName == "CheckBox"));
        Assert.Equal("{Binding IsSelected}", (string?)Choice.Attribute("IsChecked"));
        Assert.Equal("{Binding Title}", (string?)Choice.Attribute("AutomationProperties.Name"));
        Assert.Equal("{Binding Explanation}", (string?)Choice.Attribute("AutomationProperties.HelpText"));
        Assert.Equal("{StaticResource FocusRing}", (string?)Choice.Attribute("FocusVisualStyle"));
        Assert.Same(Choice.Parent, Named("SetupState").Parent);
        Assert.Empty(Choice.Elements());
        Assert.DoesNotContain(Card.Descendants(), e => e.Attribute("Command") != null || e.Name.LocalName == "KeyBinding");
    }
}
