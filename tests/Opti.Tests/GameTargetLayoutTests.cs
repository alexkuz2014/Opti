using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Статическая проверка блока «Своя игра», без запуска игры и захвата кадров.</summary>
public sealed class GameTargetLayoutTests
{
    private static readonly XElement Page = Load();
    private static readonly XElement Input = Bound("Text", "ProcessName, UpdateSourceTrigger=PropertyChanged");
    private static readonly XElement Section = Input.Parent!;
    private static readonly XElement Target = Bound("Text", "GameHint");

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "MeasureView.xaml");
            if (File.Exists(file)) return XElement.Load(file);
        }
        throw new FileNotFoundException("MeasureView.xaml");
    }

    private static XElement Bound(string attribute, string name) =>
        Assert.Single(Page.Descendants(), e => (string?)e.Attribute(attribute) == "{Binding " + name + "}");

    private static void Before(XNode first, XNode second) =>
        Assert.True(XNode.DocumentOrderComparer.Compare(first, second) < 0);

    [Fact]
    public void OnlyGameModeOffersOneNameInputAndExplainsWhyPathsDoNotDisambiguate()
    {
        Assert.Equal("{Binding IsGameMode, Converter={StaticResource BoolToVis}}", (string?)Section.Attribute("Visibility"));
        Assert.Equal("{Binding ModeEditable}", (string?)Input.Attribute("IsEnabled"));
        Assert.Same(Input, Assert.Single(Section.Descendants(), e => e.Name.LocalName == "TextBox"));
        Assert.DoesNotContain(Section.Descendants(), e => e.Name.LocalName == "Button" || e.Attribute("Command") is not null);
        var warning = Assert.Single(Input.ElementsBeforeSelf(), e => e.Attribute("Text")?.Value.Contains("Путь не учитывается") == true);
        Assert.Contains("одно имя", warning.Attribute("Text")!.Value);
        Assert.Contains("не путь", (string?)Input.Attribute("AutomationProperties.HelpText"));
        Assert.Equal("Wrap", (string?)Input.Attribute("TextWrapping"));
        Assert.Equal("Disabled", (string?)Input.Attribute("HorizontalScrollBarVisibility"));
        Assert.Equal("Auto", (string?)Input.Attribute("VerticalScrollBarVisibility"));
        Assert.Null(Input.Attribute("MaxLength"));
    }

    [Fact]
    public void SearchHintStaysReadableWhenInputLocksAndDoesNotStandInForRecordedEvidence()
    {
        Assert.Same(Section, Target.Parent);
        Before(Input, Target);
        Assert.DoesNotContain(Target.AncestorsAndSelf(), e => e.Attribute("IsEnabled") is not null ||
            e.Attribute("TextTrimming") is not null || e.Attribute("Width") is not null);
        var check = Assert.Single(Target.ElementsAfterSelf(), e => e.Attribute("Text")?.Value.Contains("После записи") == true);
        Assert.Contains("имя процесса и предупреждения", (string?)check.Attribute("Text"));
        Assert.Contains("не результат", (string?)Target.Attribute("AutomationProperties.HelpText"));
        var runs = Bound("ItemsSource", "Completed");
        Assert.Contains(runs, Bound("Text", "Warning").Ancestors());
        Assert.Contains(runs, Bound("Text", "Text").Ancestors());
        Before(runs, Section);
    }

    [Fact]
    public void SwitchReminderAndKeyboardAccessibleHintPrecedeStartWithoutStealingFocus()
    {
        var reminder = Assert.Single(Section.Descendants(), e => e.Attribute("Text")?.Value.Contains("Alt+Tab") == true);
        Assert.Contains("Перед каждым прогоном у вас 5 секунд", (string?)reminder.Attribute("Text"));
        Assert.Equal("Continue", (string?)Section.Attribute("KeyboardNavigation.TabNavigation"));
        foreach (var label in new[] { Target, reminder })
        {
            Assert.Equal("True", (string?)label.Attribute("Focusable"));
            Assert.Equal("True", (string?)label.Attribute("KeyboardNavigation.IsTabStop"));
            Assert.Equal("{StaticResource FocusRing}", (string?)label.Attribute("FocusVisualStyle"));
            Assert.Equal("Wrap", (string?)label.Attribute("TextWrapping"));
        }
        Before(Target, reminder);
        Before(reminder, Bound("Command", "StartCommand"));
        var status = Bound("Text", "Status");
        Assert.Equal("Polite", (string?)status.Attribute("AutomationProperties.LiveSetting"));
        Assert.Null(status.Attribute("AutomationProperties.Name"));
        Assert.DoesNotContain(Section.DescendantsAndSelf(), e => e.Attribute("FocusManager.FocusedElement") is not null ||
            e.Name.LocalName == "KeyBinding");
    }
}
