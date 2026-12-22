using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Проверка разметки страницы просмотра; не запускает приложение и не обращается к Windows.</summary>
public sealed class ResourcesPageLayoutTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Page = Load();
    private static readonly (string Id, string Summary, string Scope)[] Sections =
    [
        ("ResourceCpu", "CpuSummary", "CpuScope"),
        ("ResourceMemory", "MemorySummary", "MemoryScope"),
        ("ResourceBackground", "BackgroundSummary", "BackgroundScope"),
    ];

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "ResourcesView.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("ResourcesView.xaml");
    }

    private static string? Attr(XElement e, string key) => (string?)e.Attribute(key);
    private static XElement Match(string key, string value) =>
        Assert.Single(Page.Descendants(), e => Attr(e, key) == value);
    private static void Before(XElement a, XElement b) =>
        Assert.True(XNode.DocumentOrderComparer.Compare(a, b) < 0);

    [Fact]
    public void OneVerticalFlowShowsSnapshotBeforeAnyResourceAndKeepsUnknownReachableByKeyboard()
    {
        var scroll = Assert.Single(Page.Elements(), e => e.Name.LocalName == "ScrollViewer");
        Assert.Equal("Auto", Attr(scroll, "VerticalScrollBarVisibility"));
        Assert.Equal("Disabled", Attr(scroll, "HorizontalScrollBarVisibility"));
        Assert.Equal("Continue", Attr(scroll, "KeyboardNavigation.TabNavigation"));
        Assert.Contains("не меняет настройки", Attr(Match("Style", "{StaticResource PageTitle}").ElementsAfterSelf().First(), "Text"));
        var sample = Assert.Single(scroll.Descendants(), e => e.Name.LocalName == "ResourceSampleStatus");
        Assert.All(sample.AncestorsAndSelf(), e =>
        {
            Assert.Null(e.Attribute("Visibility"));
            Assert.Null(e.Attribute("IsEnabled"));
        });
        Assert.Null(sample.Attribute("DataContext"));
        var sectionCards = Sections.Select(s => Match("AutomationProperties.AutomationId", s.Id)).ToList();
        Before(sample, sectionCards[0]);
        Assert.Same(sample.Parent, sectionCards[0].Parent);
        for (int i = 1; i < sectionCards.Count; i++)
        {
            Assert.Same(sectionCards[0].Parent, sectionCards[i].Parent);
            Before(sectionCards[i - 1], sectionCards[i]);
        }

        Assert.DoesNotContain(scroll.DescendantsAndSelf(), e =>
            e.Attribute("Width") is not null || e.Attribute("Height") is not null ||
            e.Attribute("TabIndex") is not null || e.Attribute("TextTrimming") is not null ||
            e.Name.LocalName is "KeyBinding" or "DockPanel");
    }

    [Fact]
    public void EachReadingWrapsAndHasAnIndependentExplanationBeforeTheOnlyAction()
    {
        var style = Assert.Single(Page.Descendants(), e => (string?)e.Attribute(X + "Key") == "ResourceReading");
        var setters = style.Elements().ToDictionary(e => Attr(e, "Property")!, e => Attr(e, "Value"));
        Assert.Equal("True", setters["Focusable"]);
        Assert.Equal("True", setters["KeyboardNavigation.IsTabStop"]);
        Assert.Equal("Wrap", setters["TextWrapping"]);
        Assert.Equal("{StaticResource FocusRing}", setters["FocusVisualStyle"]);

        var action = Match("AutomationProperties.AutomationId", "ResourcesOpenGame");
        foreach (var (id, summary, scope) in Sections)
        {
            var section = Match("AutomationProperties.AutomationId", id);
            var heading = Assert.Single(section.Descendants(), e => Attr(e, "AutomationProperties.HeadingLevel") == "Level2");
            var reading = Assert.Single(section.Descendants(), e => Attr(e, "Style") == "{StaticResource ResourceReading}" &&
                Attr(e, "Text")?.StartsWith("{Binding " + summary + ",", StringComparison.Ordinal) == true);
            var note = Assert.Single(section.Descendants(), e => (string?)e.Attribute(X + "Name") == scope);
            Assert.StartsWith("{Binding " + summary + ", Mode=OneWay", Attr(reading, "Text"));
            Assert.Contains("FallbackValue='Нет", Attr(reading, "Text"));
            Assert.Contains("TargetNullValue='Нет", Attr(reading, "Text"));
            Assert.Equal("{Binding ElementName=" + scope + ", Path=Text}", Attr(reading, "AutomationProperties.HelpText"));
            Assert.False(string.IsNullOrWhiteSpace(Attr(note, "Text")));
            Before(heading, reading);
            Before(reading, note);
            Before(note, action);
            Assert.All(reading.AncestorsAndSelf(), e =>
            {
                Assert.Null(e.Attribute("Visibility"));
                Assert.Null(e.Attribute("IsEnabled"));
            });
        }
    }

    [Fact]
    public void PageOffersGuardedNavigationReadsAndExplicitFocusActions()
    {
        var items = Page.Descendants().Where(e => e.Attribute("Command") is not null).ToArray();
        Assert.Equal(12, items.Length);
        Assert.Contains(items, e => Attr(e, "Command") == "{Binding TrimWorkingSetCommand}" &&
            Attr(e, "AutomationProperties.HelpText")!.Contains("подтверждение"));
        Assert.Contains(items, e => Attr(e, "Command") == "{Binding ApplyCpuPlacementCommand}" &&
            Attr(e, "AutomationProperties.HelpText")!.Contains("подтверждение"));
        Assert.Contains(items, e => Attr(e, "Command") == "{Binding RestoreCpuPlacementCommand}");
        Assert.Contains(items, e => Attr(e, "Command") == "{Binding ReviewFocusCommand}" &&
            Attr(e, "AutomationProperties.HelpText")!.Contains("Никаких изменений"));
        Assert.Contains(items, e => Attr(e, "Command") == "{Binding StartFocusCommand}" &&
            Attr(e, "AutomationProperties.HelpText")!.Contains("подтверждение"));
        Assert.Contains(items, e => Attr(e, "Command") == "{Binding StopFocusCommand}");
        var pickers = Page.Descendants().Where(e => e.Name.LocalName == "ComboBox").ToArray();
        Assert.Equal(4, pickers.Length);
        Assert.All(pickers, picker => Assert.Null(picker.Attribute("SelectedIndex")));
        var choices = Assert.Single(pickers, e => Attr(e, "ItemsSource") == "{Binding FocusChoices}");
        Assert.Equal("{Binding FocusChoices}", Attr(choices, "ItemsSource"));
        Assert.Equal("{Binding SelectedFocusChoice, Mode=TwoWay}", Attr(choices, "SelectedItem"));
        Assert.Null(choices.Attribute("SelectedIndex"));
        var item = Assert.Single(items, e => Attr(e, "Command") == "{Binding OpenGameSettingsCommand}");
        var refresh = Assert.Single(items, e => Attr(e, "Command") == "{Binding RefreshMemoryCommand}");
        var cpu = Assert.Single(items, e => Attr(e, "Command") == "{Binding RefreshCpuTopologyCommand}");
        Assert.Contains("Никаких изменений", Attr(cpu, "AutomationProperties.HelpText"));
        Assert.Equal("Проверить группы CPU", Attr(cpu, "AutomationProperties.Name"));
        Assert.Equal("Открыть раздел «Игра»", Attr(item, "AutomationProperties.Name"));
        Assert.Contains("не запрашивает закрытие", Attr(item, "AutomationProperties.HelpText"));
        Assert.Equal("Измерить ОЗУ сейчас", Attr(refresh, "AutomationProperties.Name"));
        Assert.Contains("Никаких изменений", Attr(refresh, "AutomationProperties.HelpText"));
        Assert.All(items, button =>
        {
            Assert.Equal("Button", button.Name.LocalName);
            Assert.Equal("{StaticResource FocusRing}", Attr(button, "FocusVisualStyle"));
            var unavailable = Assert.Single(button.Descendants(), e => Attr(e, "Property") == "Command");
            Assert.Equal("{x:Null}", Attr(unavailable, "Value"));
            Assert.Contains(unavailable.Elements(), e => Attr(e, "Property") == "IsEnabled" && Attr(e, "Value") == "False");
            Assert.Null(button.Attribute("IsDefault"));
        });
        Assert.DoesNotContain(Page.Descendants(), e =>
            e.Name.LocalName is "CheckBox" or "ToggleButton" or "Slider" or "Hyperlink" or "PasswordBox");
    }
}
