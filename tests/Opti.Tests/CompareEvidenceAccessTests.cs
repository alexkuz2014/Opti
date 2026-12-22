using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Checks markup order, accessible evidence and guard placement; not native focus traversal.</summary>
public sealed class CompareEvidenceAccessTests
{
    private const string Reading = "{StaticResource ComparisonReading}";
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Page = Load();
    private static readonly XElement Cards = Find(Page, "ItemsSource", "{Binding Cards}");

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "CompareView.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("CompareView.xaml");
    }

    private static XElement Find(XElement parent, XName attr, string value) =>
        Assert.Single(parent.Descendants(), e => (string?)e.Attribute(attr) == value);
    private static XElement Text(string path) => Find(Page, "Text", "{Binding " + path + "}");
    private static XElement Wording(string fragment) =>
        Assert.Single(Page.Descendants(), e => ((string?)e.Attribute("Text"))?.Contains(fragment) == true);
    private static void Before(XElement first, XElement second) =>
        Assert.True(XNode.DocumentOrderComparer.Compare(first, second) < 0);

    [Fact]
    public void KeyboardCanReviewUncertaintyAndSourceCoverageBeforeNumbersAndExports()
    {
        var reading = Find(Page, X + "Key", "ComparisonReading");
        string Setter(string property) => (string)Find(reading, "Property", property).Attribute("Value")!;
        Assert.Equal("True", Setter("Focusable"));
        Assert.Equal("True", Setter("KeyboardNavigation.IsTabStop"));
        Assert.Equal("{StaticResource FocusRing}", Setter("FocusVisualStyle"));
        Assert.Equal("Wrap", Setter("TextWrapping"));
        var warnings = Find(Page, "ItemsSource", "{Binding Warnings}");
        var evidence = new[] { Text("Message"), Text("NextStep"), Text("RollbackHint"), Text("BeforeDetails"),
            Text("AfterDetails"), Find(warnings, "Text", "{Binding}") };
        foreach (var point in evidence)
        {
            Assert.Equal(Reading, (string?)point.Attribute("Style"));
            Assert.DoesNotContain(point.Ancestors(), e => e.Name.LocalName == "Expander" ||
                (string?)e.Attribute("Style") == "{StaticResource ComparisonActions}");
            Before(point, Cards);
        }
        Assert.Equal("{Binding MeasuredSummary}", (string?)Text("Message").Attribute("AutomationProperties.HelpText"));
        var missing = Wording("Это не ноль");
        Assert.Equal("{Binding ShowVerdict, Converter={StaticResource InvBoolToVis}}", (string?)missing.Attribute("Visibility"));
        Before(missing, Cards);
        Before(Cards, Find(Page, "Command", "{Binding ExportRedactedHtmlCommand}"));
    }

    [Fact]
    public void MetricKeyboardSummaryOnlyReadsObservedValuesAndKeepsVerdictInsideItsGate()
    {
        var name = Find(Cards, "Text", "{Binding Name}");
        Assert.Equal(Reading, (string?)name.Attribute("Style"));
        Assert.Equal(new[] { "DataContext.BeforeCaption", "Before", "Unit", "DataContext.AfterCaption", "After" },
            name.Descendants().Where(e => e.Name.LocalName == "Binding").Select(e => (string?)e.Attribute("Path")));
        var first = Text("Before, Mode=OneWay").Parent!;
        var second = Text("After, Mode=OneWay").Parent!;
        Assert.Same(first.Parent, second.Parent);
        Assert.Equal("1", (string?)second.Attribute("Grid.Row"));
        foreach (var number in new[] { first, second })
            Assert.Equal("Wrap", (string?)number.Attribute("TextWrapping"));
        var verdict = Find(Cards, "AutomationProperties.HelpText", "{Binding Ci}");
        Assert.Equal(Reading, (string?)verdict.Attribute("Style"));
        var guard = Find(Cards, "Visibility", "{Binding DataContext.ShowVerdict, RelativeSource={RelativeSource AncestorType=UserControl}, Converter={StaticResource BoolToVis}}");
        foreach (var part in new[] { verdict, Text("Delta, Mode=OneWay"), Text("VerdictText, Mode=OneWay"), Text("Ci") })
            Assert.Contains(guard, part.Ancestors());
    }

    [Fact]
    public void PlotCaveatsAndIndividualRunDescriptionsPrecedeTheRelevantCharts()
    {
        var line = Assert.Single(Page.Descendants(), e => e.Name.LocalName == "FrameTimeChart");
        var bars = Assert.Single(Page.Descendants(), e => e.Name.LocalName == "HistogramChart");
        foreach (var side in new[] { "Before", "After" })
        {
            var details = Text(side + "PlotDetails");
            Assert.Equal(Reading, (string?)details.Attribute("Style"));
            Assert.Equal("{Binding " + side + "Label}", (string?)details.Attribute("AutomationProperties.ItemStatus"));
            Before(details, line);
        }
        Before(Wording("один прогон"), line);
        Before(Wording("часть пиков"), line);
        Before(Wording("меньше 100 %"), bars);
    }

    [Fact]
    public void ShortcutTargetsTheReadableJournalNotAButtonAndBothPendingStatesKeepItAvailable()
    {
        var journal = Text("FixedSummary");
        var label = Find(Page, "Target", "{Binding ElementName=" + (string?)journal.Attribute(X + "Name") + "}");
        Assert.Equal("_Действия", (string?)label.Attribute("Content"));
        Assert.Equal(Reading, (string?)journal.Attribute("Style"));
        var busy = Wording("Запрос на откат");
        foreach (var item in new[] { journal, busy })
            Assert.DoesNotContain(item.Ancestors(), e => e.Name.LocalName == "ScrollViewer" ||
                (string?)e.Attribute("Style") == "{StaticResource ComparisonActions}");
        foreach (var scope in new[] { "Fix", "Session" })
        {
            var trigger = Find(busy, "Binding", "{Binding Rollback" + scope + "Command.IsRunning}");
            Assert.Equal("True", (string?)trigger.Attribute("Value"));
            Assert.Equal("Visible", (string?)Find(trigger, "Property", "Visibility").Attribute("Value"));
        }
        var rows = Find(Page, "ItemsSource", "{Binding AppliedFixes}");
        Before(Wording("не только текущего теста A/B"), rows);
        var undo = Assert.Single(rows.Descendants(), e => e.Attribute("Command") is not null);
        Before(Text("Changes"), undo);
        Assert.Equal("StackPanel", (string?)undo.Parent?.Parent?.Name.LocalName);
        Assert.Equal("{Binding}", (string?)undo.Attribute("CommandParameter"));
    }
}
