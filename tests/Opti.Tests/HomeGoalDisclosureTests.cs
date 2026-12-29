using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Только структура WPF и порядок чтения. Без запуска проверки, оптимизации или перезагрузки.</summary>
public sealed class HomeGoalDisclosureTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Page = Load(Path.Combine("Views", "HomeView.xaml"));
    private static readonly XElement Choices = Bound("ItemsSource", "Goals");
    private static readonly XElement Selector = Choices.Ancestors().First(e => e.Name.LocalName == "Expander");

    private static XElement Load(string file)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", file);
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException(file);
    }

    private static XElement Bound(string attribute, string path) =>
        Assert.Single(Page.Descendants(), e => (string?)e.Attribute(attribute) == "{Binding " + path + "}");

    private static XElement VisibleWhen(string path) => Bound("Visibility", path + ", Converter={StaticResource BoolToVis}");
    private static void Before(XNode a, XNode b) => Assert.True(XNode.DocumentOrderComparer.Compare(a, b) < 0);

    [Fact]
    public void ScopedGoalAndAllLaunchCaveatsRemainReadableWithChoicesCollapsed()
    {
        var launch = Bound("Command", "MaximumCommand");
        var goal = Bound("Text", "GoalText");
        var card = VisibleWhen("CanStartNewSession");
        Assert.Contains(card, goal.Ancestors());
        Assert.Contains(card, Selector.Ancestors());
        Assert.Equal("Polite", (string?)goal.Attribute("AutomationProperties.LiveSetting"));
        var disclosure = Assert.Single(launch.Ancestors(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "HomeLegacyChecks");
        Assert.Equal("False", (string?)disclosure.Attribute("IsExpanded"));
        Assert.DoesNotContain(disclosure, goal.Ancestors());
        // The optional branch is collapsed on a normal Brain first launch. Once opened,
        // the committed goal remains readable before both separate actions, without
        // requiring the goal selector or the legacy optimization disclosure to open.
        var optional = Assert.Single(Page.Descendants(), e =>
            (string?)e.Attribute("AutomationProperties.AutomationId") == "HomeOptionalParameters");
        Assert.Same(optional, Assert.Single(goal.Ancestors(), e => e.Name.LocalName == "Expander"));
        Assert.Contains(optional, Selector.Ancestors());
        Assert.Contains(optional, disclosure.Ancestors());
        Before(goal, Bound("Command", "AnalyzeCommand"));
        Assert.DoesNotContain(goal.AncestorsAndSelf().TakeWhile(e => e != card), e =>
            e.Attribute("TextTrimming") != null || e.Attribute("Width") != null);
        Before(goal, launch);
        Assert.Equal("False", (string?)Selector.Attribute("IsExpanded"));
        Assert.DoesNotContain(Selector.DescendantsAndSelf(), e => e.Attribute("Command") != null);
        foreach (var start in new[] { "В один клик", "Без удаления файлов", "3D-тест:", "Оценить эффект" })
        {
            var note = Assert.Single(card.Descendants(), e => e.Attribute("Text")?.Value.StartsWith(start, StringComparison.Ordinal) is true);
            Before(note, launch);
            Assert.Same(disclosure, note.Ancestors().First(e => e.Name.LocalName == "Expander"));
        }
        Before(Bound("Command", "CancelAnalysisCommand"), Selector);
        Before(Bound("Text", "DriftText"), Selector);
    }

    [Fact]
    public void KeyboardCanOpenTheNamedSelectorAndReachTheListInTheSameScrollArea()
    {
        var scroll = Assert.Single(Page.Descendants(), e => e.Name.LocalName == "ScrollViewer");
        Assert.Contains(scroll, Selector.Ancestors());
        Assert.Equal("Auto", (string?)scroll.Attribute("VerticalScrollBarVisibility"));
        Assert.Equal("Disabled", (string?)scroll.Attribute("HorizontalScrollBarVisibility"));
        Assert.Equal("Continue", (string?)scroll.Attribute("KeyboardNavigation.TabNavigation"));
        Assert.Equal("Continue", (string?)Selector.Attribute("KeyboardNavigation.TabNavigation"));
        Assert.Equal("{Binding IsIdle}", (string?)Selector.Attribute("IsEnabled"));
        Assert.Equal("{Binding GoalText}", (string?)Selector.Attribute("AutomationProperties.ItemStatus"));
        Assert.Contains("Сменить цель", (string?)Selector.Attribute("AutomationProperties.Name"));
        var header = Assert.Single(Selector.Elements(), e => e.Name.LocalName == "Expander.Header");
        Assert.Contains(header.Descendants(), e => (string?)e.Attribute("Text") == "Сменить цель");
        Assert.Contains(header.Descendants(), e => ((string?)e.Attribute("Text"))?.Contains("«Стрим» и «Тихо» доступны в настройках") is true);
        Assert.Contains(Choices.ElementsBeforeSelf(), e => ((string?)e.Attribute("Text"))?.Contains("не запускает оптимизацию") is true);
        Assert.DoesNotContain(Page.Descendants(), e => e.Attribute("TabIndex") != null ||
            e.Attribute("KeyboardNavigation.TabIndex") != null || e.Name.LocalName == "KeyBinding");

        var style = Assert.Single(Load("App.xaml").Descendants(), e =>
            e.Name.LocalName == "Style" && (string?)e.Attribute("TargetType") == "Expander" && e.Attribute(X + "Key") == null);
        var toggle = Assert.Single(style.Descendants(), e => e.Name.LocalName == "ToggleButton");
        Assert.Equal("{StaticResource FocusRing}", (string?)toggle.Attribute("FocusVisualStyle"));
        Assert.Equal("{Binding IsExpanded, RelativeSource={RelativeSource TemplatedParent}, Mode=TwoWay}", (string?)toggle.Attribute("IsChecked"));
        Assert.Null(toggle.Attribute("Command"));
    }

    [Fact]
    public void PresetsUseWrappingRowsAndOnlyTheSelectedContainerGetsTheVisibleMarker()
    {
        Assert.Equal("{Binding SelectedGoal}", (string?)Choices.Attribute("SelectedItem"));
        Assert.Equal("{Binding IsIdle}", (string?)Choices.Attribute("IsEnabled"));
        Assert.Equal("Once", (string?)Choices.Attribute("KeyboardNavigation.TabNavigation"));
        Assert.Equal("Contained", (string?)Choices.Attribute("KeyboardNavigation.DirectionalNavigation"));
        var panel = Assert.Single(Choices.Descendants(), e => e.Name.LocalName == "ItemsPanelTemplate");
        var rows = Assert.Single(panel.Elements());
        Assert.Equal("StackPanel", rows.Name.LocalName);
        Assert.Equal("Vertical", (string?)rows.Attribute("Orientation"));
        Assert.DoesNotContain(Choices.DescendantsAndSelf(), e => e.Attribute("Width") != null ||
            e.Attribute("Height") != null || e.Attribute("TextTrimming") != null || e.Attribute("SelectedIndex") != null);
        foreach (string property in new[] { "Title", "Description" })
        {
            var label = Assert.Single(Choices.Descendants(), e => (string?)e.Attribute("Text") == "{Binding " + property + "}");
            Assert.Equal("Wrap", (string?)label.Attribute("TextWrapping"));
        }
        var chosen = Assert.Single(Choices.Descendants(), e => (string?)e.Attribute("Text") == "Выбрано");
        Assert.Equal("Collapsed", (string?)chosen.Attribute("Visibility"));
        var trigger = Assert.Single(Choices.Descendants(), e => e.Name.LocalName == "DataTrigger");
        Assert.Equal("{Binding IsSelected, RelativeSource={RelativeSource AncestorType=ListBoxItem}}", (string?)trigger.Attribute("Binding"));
        Assert.Equal("True", (string?)trigger.Attribute("Value"));
        var setter = Assert.Single(trigger.Elements());
        Assert.Equal(chosen.Attribute(X + "Name")!.Value, (string?)setter.Attribute("TargetName"));
        Assert.Equal("Visibility", (string?)setter.Attribute("Property"));
        Assert.Equal("Visible", (string?)setter.Attribute("Value"));
    }

    [Fact]
    public void TheRestartNoticeIsAReadingStopOnlyInsideTheExistingPendingSession()
    {
        var panel = VisibleWhen("WaitingForReboot");
        var recovery = VisibleWhen("ShowSession");
        var resume = Bound("Command", "ContinueSessionCommand");
        Assert.Contains(recovery, panel.Ancestors());
        Assert.DoesNotContain(VisibleWhen("CanStartNewSession"), panel.Ancestors());
        Before(Bound("Text", "OpenSessionText"), panel);
        Before(panel, resume);
        var note = Assert.Single(panel.Elements());
        Assert.Equal("TextBlock", note.Name.LocalName);
        Assert.Contains("«Как продолжить» не перезагрузит ПК", (string?)note.Attribute("Text"));
        Assert.Contains("отдельное подтверждение", (string?)note.Attribute("Text"));
        Assert.Equal("True", (string?)note.Attribute("Focusable"));
        Assert.Equal("True", (string?)note.Attribute("KeyboardNavigation.IsTabStop"));
        Assert.Equal("{StaticResource FocusRing}", (string?)note.Attribute("FocusVisualStyle"));
        Assert.Equal("Wrap", (string?)note.Attribute("TextWrapping"));
        Assert.DoesNotContain(panel.DescendantsAndSelf(), e => e.Attribute("Command") != null);
        Assert.DoesNotContain(Page.Descendants(), e => ((string?)e.Attribute("Command"))?.Contains("Reboot") is true);
    }
}
