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
        var actionGrid = Assert.Single(tools.Ancestors(), e => e.Name.LocalName == "Grid" && e.Parent == notice.Parent);
        Assert.Same(notice.Parent, actionGrid.Parent);
        Assert.Equal(new[] { "2*", "*" }, actionGrid.Elements().Single(e => e.Name.LocalName == "Grid.ColumnDefinitions").Elements().Select(c => (string?)c.Attribute("Width")));
        Assert.Equal("Wrap", (string?)notice.Attribute("TextWrapping"));
        Assert.Equal("Polite", (string?)notice.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("{Binding PlanNotice, Converter={StaticResource StrToVis}}", (string?)notice.Attribute("Visibility"));
        Before(notice, tools);
        Assert.DoesNotContain(Action("Reanalyze").AncestorsAndSelf(), e => e.Attribute("Visibility") != null || e.Attribute("IsEnabled") != null);
        var exports = Assert.Single(Footer.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "AnalysisReportTools");
        Assert.Equal("False", (string?)exports.Attribute("IsExpanded"));
        Assert.Equal("Continue", (string?)exports.Attribute("KeyboardNavigation.TabNavigation"));
        Before(notice, exports);
        Assert.Same(actionGrid, exports.Parent);
        Assert.Equal("1", (string?)exports.Attribute("Grid.Column"));
        Assert.Equal("Top", (string?)exports.Attribute("VerticalAlignment"));
        foreach (var command in new[] { "CopyCard", "ExportReport", "ExportShareHtml" })
        {
            var button = Action(command);
            Assert.Contains(exports, button.Ancestors());
            Assert.DoesNotContain(button.AncestorsAndSelf(), e => e.Attribute("Visibility") != null || e.Attribute("IsEnabled") != null);
        }
        var reveal = Action("RevealShareCopy");
        Assert.DoesNotContain(exports, reveal.Ancestors());
        Assert.Contains(Footer, reveal.Ancestors());
        Before(reveal, exports);
        Assert.Equal("{StaticResource FocusRing}", (string?)reveal.Attribute("FocusVisualStyle"));
        Assert.Equal("{Binding RevealShareCopyText, Converter={StaticResource StrToVis}}", (string?)reveal.Attribute("Visibility"));
        Assert.NotNull(Action("Reanalyze").Attribute("FocusVisualStyle"));
        Assert.Contains("буфер", (string?)Action("CopyCard").Attribute("AutomationProperties.HelpText"));
        Assert.Contains("HTML", (string?)Action("ExportReport").Attribute("AutomationProperties.Name"));
        var privacy = Assert.Single(exports.Descendants(), e => e.Attribute("Text")?.Value.Contains("перед отправкой") == true);
        Before(privacy, Action("ExportShareHtml"));
        Assert.Contains("Ничего не отправляет", (string?)Action("ExportShareHtml").Attribute("ToolTip"));
    }

    [Fact]
    public void MainReviewIsPinnedAndOptionalRoutesKeepMeasurementAndSeparateStartConsequences()
    {
        var manual = Action("MeasureBefore");
        var skip = Action("ExecuteAnalysisPrimary");
        var review = Action("AutoFix");
        var summary = Bound("Text", "AutoFixText");
        var optional = Assert.Single(Report.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "AnalysisOptionalReviewRoutes");
        Assert.Equal("False", (string?)optional.Attribute("IsExpanded"));
        Assert.Equal("Continue", (string?)optional.Attribute("KeyboardNavigation.TabNavigation"));
        Assert.Contains(Footer, skip.Ancestors());
        Assert.DoesNotContain(optional, skip.Ancestors());
        Assert.Equal("{Binding AnalysisPrimaryAction.Title}", (string?)skip.Attribute("Content"));
        Assert.Equal("{Binding AnalysisPrimaryAction}", (string?)skip.Attribute("CommandParameter"));
        Assert.Equal("{Binding AnalysisPrimaryAction.Hint}", (string?)skip.Attribute("ToolTip"));
        Assert.Equal("{Binding AnalysisPrimaryAction.Hint}", (string?)skip.Attribute("AutomationProperties.HelpText"));
        Assert.DoesNotContain(Footer.Descendants(), e => (string?)e.Attribute("Command") == "{Binding SkipToStrategyCommand}");
        Before(skip, Action("Reanalyze"));
        foreach (var action in new[] { manual, review })
        {
            Assert.Contains(optional, action.Ancestors());
            Assert.DoesNotContain(Footer, action.Ancestors());
            Assert.Equal("{StaticResource LinkButton}", (string?)action.Attribute("Style"));
            Assert.Equal("{StaticResource FocusRing}", (string?)action.Attribute("FocusVisualStyle"));
        }
        Assert.Contains("необязательно", (string?)manual.Attribute("Content"));
        Assert.Contains("Дополнительный", (string?)review.Attribute("Content"));
        Assert.Contains(optional.Descendants(), e => e.Attribute("Text")?.Value.Contains("не будет сравнения") == true);
        Assert.Contains(optional, summary.Ancestors());
        Before(summary, review);
        Assert.Equal("ReviewAutoPlan", (string?)review.Attribute("AutomationProperties.AutomationId"));
        Assert.Contains(review.ElementsAfterSelf(), e => e.Attribute("Text")?.Value.Contains("Запуск отдельно") == true);
        Assert.Contains("Изменения начнутся только после отдельного запуска", (string?)review.Attribute("AutomationProperties.HelpText"));
        Assert.Contains(Footer, Action("ExportShareHtml").Ancestors());
        Assert.Contains(Footer, Action("RevealShareCopy").Ancestors());
    }

}
