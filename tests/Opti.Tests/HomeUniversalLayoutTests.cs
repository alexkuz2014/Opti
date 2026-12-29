using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Проверки структуры главной, не заменяющие показ окна и проверку Narrator на Windows.</summary>
public sealed class HomeUniversalLayoutTests
{
    private static readonly XElement Page = Load();
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "HomeView.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("HomeView.xaml");
    }

    private static XElement ById(string id) =>
        Assert.Single(Page.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == id);

    private static void Before(XNode first, XNode second) => Assert.True(XNode.DocumentOrderComparer.Compare(first, second) < 0);

    [Fact]
    public void AutomaticAndDeleteScopesAreVisibleInsideTheExplicitAutomaticDisclosure()
    {
        var optimize = ById("OptimizePc");
        var hero = ById("HomeLegacyChecks");
        Assert.Equal("False", (string?)hero.Attribute("IsExpanded"));
        var scope = ById("HomeAutomaticScope");
        var deletion = ById("HomeDeletionConsent");
        Assert.Contains("обратимые настройки", (string?)scope.Attribute("Text"));
        Assert.Contains("без дополнительного подтверждения", (string?)scope.Attribute("Text"));
        foreach (var phrase in new[] { "кэш", "отдельного подтверждения" })
        {
            Assert.Contains(phrase, (string?)deletion.Attribute("Text"));
            Assert.Contains(phrase, (string?)optimize.Attribute("AutomationProperties.HelpText"));
        }
        foreach (var note in new[] { scope, deletion })
        {
            Assert.Contains(hero, note.Ancestors());
            Assert.Contains(note.AncestorsAndSelf(), e => (string?)e.Attribute("Visibility") == "{Binding IsIdle, Converter={StaticResource BoolToVis}}");
            Assert.DoesNotContain(note.AncestorsAndSelf().TakeWhile(e => e != hero), e => e.Name.LocalName == "Expander" || e.Attribute("Height") != null || e.Attribute("TextTrimming") != null);
            Assert.Equal("Wrap", (string?)note.Attribute("TextWrapping"));
            Before(note, optimize);
            Before(ById("AnalyzeOnly"), note);
        }
    }

    [Fact]
    public void SummaryIsAReadingStopOutsideTheLaunchGateAndNeverOverridesRecovery()
    {
        var summary = ById("HomeUniversalSummary");
        Before(ById("RecheckHistory"), summary);
        Before(ById("ResumeSession"), summary);
        Before(ById("HomeLaunch"), summary);
        Assert.DoesNotContain(summary.AncestorsAndSelf(), e => ((string?)e.Attribute("Visibility"))?.Contains("CanStartNewSession") == true);
        Assert.Contains(summary.Ancestors(), e => ((string?)e.Attribute("Visibility"))?.Contains("IsIdle") == true);
        Assert.Contains("HasUniversalSummary", (string?)summary.Attribute("Visibility"));
        Assert.Contains("FallbackValue=Collapsed", (string?)summary.Attribute("Visibility"));
        Assert.DoesNotContain(summary.DescendantsAndSelf(), e => e.Attribute("Command") != null);
        var text = Assert.Single(summary.Descendants(), e => (string?)e.Attribute("Text") == "{Binding UniversalSummary, Mode=OneWay}");
        Assert.Equal("True", (string?)text.Attribute("Focusable"));
        Assert.Equal("True", (string?)text.Attribute("KeyboardNavigation.IsTabStop"));
        Assert.Equal("{StaticResource FocusRing}", (string?)text.Attribute("FocusVisualStyle"));
        Assert.Equal("Polite", (string?)text.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("Wrap", (string?)text.Attribute("TextWrapping"));
    }

    [Fact]
    public void PriorWorkUsesHonestEmptyRowsAndNeverHidesRecovery()
    {
        var links = ById("HomeResultLinks");
        Before(ById("HomeLaunch"), links);
        Before(links, ById("HomeUniversalSummary"));
        Assert.DoesNotContain(links.AncestorsAndSelf(), e => ((string?)e.Attribute("Visibility"))?.Contains("CanStartNewSession") == true);
        Assert.Equal(2, links.Descendants().Count(e => e.Attribute("Command") != null));
        var cards = links.Elements().ToArray();
        Assert.Equal(2, cards.Length);
        foreach (var (card, command, label, title) in new[]
        {
            (cards[0], "OpenLastReportCommand", "LastAnalysisText", "Последняя проверка"),
            (cards[1], "OpenHistoryCommand", "ActiveChangesText", "История изменений")
        })
        {
            Assert.Contains(card.Descendants(), e => (string?)e.Attribute("Text") == title);
            var button = Assert.Single(card.Descendants(), e => (string?)e.Attribute("Command") == "{Binding " + command + "}");
            Assert.Equal("{Binding IsIdle}", (string?)button.Attribute("IsEnabled"));
            var text = Assert.Single(card.Descendants(), e => ((string?)e.Attribute("Text"))?.StartsWith("{Binding " + label + ", TargetNullValue=") == true);
            Assert.Equal("Wrap", (string?)text.Attribute("TextWrapping"));
            Before(text, button);
            var grid = Assert.Single(card.Elements(), e => e.Name.LocalName == "Grid");
            Assert.Equal(new[] { "Auto", "*", "Auto" }, grid.Descendants().Where(e => e.Name.LocalName == "RowDefinition").Select(e => (string?)e.Attribute("Height")));
            Assert.Equal("2", (string?)button.Attribute("Grid.Row"));
            Assert.Same(grid, button.Parent);
            Assert.Null(card.Attribute("Height"));
            Assert.Null(card.Attribute("MaxHeight"));
        }
        Assert.Equal("{Binding LastAnalysisText, Converter={StaticResource StrToVis}, FallbackValue=Collapsed}",
            (string?)cards[0].Descendants().Single(e => (string?)e.Attribute("Command") == "{Binding OpenLastReportCommand}").Attribute("Visibility"));
    }

    [Fact]
    public void DiskReadoutHasNoPlaceholderAndThereIsNoDecorativeBoard()
    {
        var disk = Assert.Single(Page.Descendants(), e => (string?)e.Attribute("Text") == "{Binding DiskText}");
        Before(ById("HomeLaunch"), disk);
        Assert.Equal("Wrap", (string?)disk.Attribute("TextWrapping"));
        var gate = disk.Ancestors().First(e => e.Name.LocalName == "Border");
        Assert.Equal("{Binding Text, ElementName=" + disk.Attribute(X + "Name")!.Value + ", Converter={StaticResource StrToVis}, FallbackValue=Collapsed}",
            (string?)gate.Attribute("Visibility"));
        var warning = Assert.Single(gate.Descendants(), e => (string?)e.Attribute("Visibility") ==
            "{Binding DiskLow, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}");
        Assert.Contains("Очистку", (string?)warning.Attribute("Text"));
        Assert.Equal("Wrap", (string?)warning.Attribute("TextWrapping"));
        Assert.DoesNotContain(ById("HomeLaunch").Descendants(), e => e.Name.LocalName is "Viewbox" or "Canvas" or "LinearGradientBrush");
    }

    [Fact]
    public void CompactLayoutsKeepOneCopyOfEachActionAndUseTheSameKeyboardControls()
    {
        foreach (string id in new[] { "HomeResultLinks", "RepairRoutes", "HomeTools" })
        {
            var grid = Assert.Single(ById(id).DescendantsAndSelf(), e => e.Name.LocalName == "UniformGrid");
            Assert.Equal("1", (string?)grid.Attribute("Columns"));
            Assert.Equal("OnCardAreaSizeChanged", (string?)grid.Attribute("SizeChanged"));
            Assert.Null(grid.Attribute("Width"));
            Assert.Null(grid.Attribute("Height"));
        }
        foreach (string id in new[] { "StartQuickMonitor", "OptimizePc", "AnalyzeOnly" })
        {
            var button = ById(id);
            if (id == "StartQuickMonitor")
            {
                var style = Assert.Single(Page.Descendants(), e => (string?)e.Attribute(X + "Key") == "HomeNextObservationButton");
                var repeat = Assert.Single(style.Descendants(), e => e.Name.LocalName == "DataTrigger");
                foreach (var state in new[] { style, repeat })
                    Assert.Equal((string?)Assert.Single(state.Elements(), e => (string?)e.Attribute("Property") == "Content").Attribute("Value"),
                        (string?)Assert.Single(state.Elements(), e => (string?)e.Attribute("Property") == "AutomationProperties.Name").Attribute("Value"));
            }
            else Assert.Equal((string?)button.Attribute("Content"), (string?)button.Attribute("AutomationProperties.Name"));
            Assert.Equal("{StaticResource FocusRing}", (string?)button.Attribute("FocusVisualStyle"));
            Assert.DoesNotContain(button.Descendants(), e => e.Attribute("Command") != null || e.Attribute("TextTrimming") != null);
        }
    }

    [Fact]
    public void OptionalRoutesUseANonColorSelectionMarkWithoutMovingTheText()
    {
        var routes = ById("RepairRoutes");
        var hint = ById("HomeRouteHint");
        var disclosure = ById("HomeRepairDisclosure");
        Assert.Equal("False", (string?)disclosure.Attribute("IsExpanded"));
        Assert.Contains(disclosure,routes.Ancestors());
        Assert.Contains("CanStartNewSession",(string?)disclosure.Attribute("Visibility"));
        Assert.Contains("необязательно", (string?)hint.Attribute("Text"));
        Assert.Contains("не запускает", (string?)hint.Attribute("Text"));
        var style = Assert.Single(routes.Descendants(), e => (string?)e.Attribute(X + "Key") == "RouteCheck");
        var hidden = Assert.Single(style.Elements(), e => (string?)e.Attribute("Property") == "Visibility");
        Assert.Equal("Hidden", (string?)hidden.Attribute("Value"));
        var trigger = Assert.Single(style.Descendants(), e => e.Name.LocalName == "DataTrigger");
        Assert.Equal("{Binding IsSelected, RelativeSource={RelativeSource AncestorType=ListBoxItem}}", (string?)trigger.Attribute("Binding"));
        Assert.Equal("True", (string?)trigger.Attribute("Value"));
        Assert.Contains(trigger.Elements(), e => (string?)e.Attribute("Property") == "Visibility" && (string?)e.Attribute("Value") == "Visible");
        var cards = routes.Descendants().Where(e => e.Name.LocalName == "ListBoxItem").ToArray();
        Assert.Equal(4, cards.Length);
        foreach (var card in cards)
        {
            Before(hint, card);
            Assert.Single(card.Descendants(), e => (string?)e.Attribute("Style") == "{StaticResource RouteCheck}");
            Assert.All(card.Descendants().Where(e => e.Name.LocalName == "TextBlock"),
                e => Assert.Equal("Wrap", (string?)e.Attribute("TextWrapping")));
        }
    }
}
