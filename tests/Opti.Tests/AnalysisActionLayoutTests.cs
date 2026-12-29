using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Статический контракт отчёта: без сетевых запросов, запуска команд или записи HTML.</summary>
public sealed class AnalysisActionLayoutTests
{
    private static readonly XElement Page = Load();
    private static readonly XElement Report = Page.Descendants().Single(e => e.Name.LocalName == "ScrollViewer");
    private static readonly XElement Footer = Page.Descendants().Single(e => (string?)e.Attribute("Style") == "{StaticResource ActionBar}");

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "AnalysisView.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("AnalysisView.xaml");
    }

    private static XElement Bound(string attribute, string name) =>
        Page.Descendants().Single(e => (string?)e.Attribute(attribute) == "{Binding " + name + "}");

    private static XElement Action(string name) => Bound("Command", name + "Command");

    private static void Before(XNode first, XNode second) => Assert.True(XNode.DocumentOrderComparer.Compare(first, second) < 0);

    [Fact]
    public void ReportScrollsBeforePinnedActionsWithoutOverlappingTheirRow()
    {
        var grid = Report.Parent!;
        Assert.Same(grid, Footer.Parent);
        Assert.Equal("Grid", grid.Name.LocalName);
        var rows = grid.Elements().Single(e => e.Name.LocalName == "Grid.RowDefinitions");
        Assert.Equal(new[] { "*", "Auto" }, rows.Elements().Select(r => (string?)r.Attribute("Height")));
        Assert.Equal("0", (string?)Report.Attribute("Grid.Row") ?? "0");
        Assert.Equal("1", (string?)Footer.Attribute("Grid.Row"));
        Assert.Null(Report.Attribute("Grid.RowSpan"));
        Assert.Equal("Continue", (string?)Report.Attribute("KeyboardNavigation.TabNavigation"));
        Assert.Equal("Auto", (string?)Report.Attribute("VerticalScrollBarVisibility"));
        Assert.DoesNotContain(grid.Descendants(), e => e.Attribute("TabIndex") != null ||
            e.Attribute("KeyboardNavigation.TabIndex") != null || (string?)e.Attribute("IsDefault") == "True");
        Before(Report, Footer);
        Before(Bound("ItemsSource", "ProfileLines"), Action("Reanalyze"));
    }

    [Fact]
    public void SnapshotAndFindingTitlesStaySeparateFromSelectionAndSeverity()
    {
        var snapshot = Report.Descendants().Single(e => e.Attribute("Text")?.Value.Contains("«применено»") == true);
        Before(snapshot, Bound("IsChecked", "FilterFixable"));
        var count = Page.Descendants().Single(e => e.Attribute("Text")?.Value.StartsWith("{Binding Tag,") == true);
        Assert.Equal("WrapPanel", count.Parent?.Parent?.Name.LocalName);
        Assert.Contains(count.Parent!.Elements(), e => (string?)e.Attribute("Visibility") == "Hidden");
        var title = Bound("Text", "Finding.Title");
        var hint = Bound("Text", "FixHint");
        var severity = Bound("Text", "SeverityText");
        Assert.Equal("WrapPanel", hint.Parent?.Name.LocalName);
        Assert.Same(title.Parent, hint.Parent?.Parent);
        Assert.Contains(hint.Parent!, severity.Ancestors());
        Before(title, severity);
        var links = Bound("ItemsSource", "Detail.LinkItems");
        var open = links.Descendants().Single(e => e.Name.LocalName == "Button");
        Assert.Equal("Left", (string?)open.Attribute("HorizontalAlignment"));
        Assert.Equal("{Binding Url}", (string?)open.Attribute("CommandParameter"));
        Assert.StartsWith("{Binding DataContext.OpenLinkCommand,", (string?)open.Attribute("Command"));
    }

    [Fact]
    public void PendingNoticePrecedesReportToolsWhichDoNotRequireAnOpenPlan()
    {
        var notice = Bound("Text", "PlanNotice");
        var tools = Action("Reanalyze").Parent!;
        Assert.Equal("WrapPanel", tools.Name.LocalName);
        Assert.Same(notice.Parent, tools.Parent);
        Assert.Equal("Wrap", (string?)notice.Attribute("TextWrapping"));
        Assert.Equal("Polite", (string?)notice.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("{Binding PlanNotice, Converter={StaticResource StrToVis}}", (string?)notice.Attribute("Visibility"));
        Before(notice, tools);
        foreach (var command in new[] { "Reanalyze", "CopyCard", "ExportReport" })
        {
            var button = Action(command);
            Assert.Same(tools, button.Parent);
            Assert.DoesNotContain(button.AncestorsAndSelf(), e => e.Attribute("Visibility") != null || e.Attribute("IsEnabled") != null);
        }
        Assert.NotNull(Action("Reanalyze").Attribute("FocusVisualStyle"));
        Assert.Contains("буфер", (string?)Action("CopyCard").Attribute("AutomationProperties.HelpText"));
        Assert.Contains("HTML", (string?)Action("ExportReport").Attribute("AutomationProperties.Name"));
        Assert.Contains(tools.Elements(), e => e.Attribute("Text")?.Value.Contains("перед отправкой") == true);
    }

    [Fact]
    public void ManualAndAutomaticReviewHaveIndependentRowsAndVisibleConsequences()
    {
        var manual = Action("MeasureBefore");
        var skip = Action("SkipToStrategy");
        var review = Action("AutoFix");
        var summary = Bound("Text", "AutoFixText");
        Before(Action("ExportReport"), manual);
        Before(manual, skip);
        Before(skip, summary);
        Before(summary, review);
        Assert.Same(manual.Parent, skip.Parent);
        Assert.Contains("необязательно", (string?)manual.Attribute("Content"));
        Assert.Contains("Дополнительный", (string?)review.Attribute("Content"));
        Assert.NotSame(manual.Parent, review.Parent);
        Assert.Contains(skip.ElementsAfterSelf(), e => e.Attribute("Text")?.Value.Contains("не будет сравнения") == true);
        Assert.Equal("Top", (string?)summary.Attribute("DockPanel.Dock"));
        Assert.Same(summary.Parent, review.Parent?.Parent);
        Assert.Equal("ReviewAutoPlan", (string?)review.Attribute("AutomationProperties.AutomationId"));
        Assert.Contains(review.ElementsAfterSelf(), e => e.Attribute("Text")?.Value.Contains("Запуск отдельно") == true);
        Assert.Same(review, Footer.Descendants().Last(e => e.Name.LocalName == "Button"));
    }
}
