using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Статический контракт отчёта: без сетевых запросов, запуска команд или записи HTML.</summary>
public sealed class AnalysisActionLayoutTests
{
    private static readonly XElement Page = Load();
    private static readonly XElement Report = Page.Descendants().Single(e => e.Name.LocalName == "ScrollViewer");
    private static readonly XElement Hero = Page.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "AnalysisHero");
    private static readonly XElement Details = Page.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "AnalysisDetails");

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
    public void OneScrollRootKeepsStatusThenPrimaryThenOneInitialDisclosure()
    {
        Assert.Same(Page, Report.Parent);
        Assert.Equal("Continue", (string?)Report.Attribute("KeyboardNavigation.TabNavigation"));
        Assert.Equal("Auto", (string?)Report.Attribute("VerticalScrollBarVisibility"));
        Assert.DoesNotContain(Page.Descendants(), e => (string?)e.Attribute("Style") == "{StaticResource ActionBar}");
        Assert.DoesNotContain(Report.Descendants(), e => e.Attribute("TabIndex") != null ||
            e.Attribute("KeyboardNavigation.TabIndex") != null || (string?)e.Attribute("IsDefault") == "True");
        var primary = Action("ExecuteAnalysisPrimary");
        var summary = Report.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "AnalysisCurrentSummary");
        Assert.Contains(Hero, primary.Ancestors());
        Assert.Same(Details.Parent, Hero.Parent);
        Assert.Same(primary.Parent, summary.Parent);
        var heading = Report.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "AnalysisHeading");
        Assert.Same(primary.Parent, heading.Parent);
        Assert.Contains(heading.Descendants(), e => (string?)e.Attribute("Property") == "Text" &&
            (string?)e.Attribute("Value") == "Результаты анализа" && e.Parent?.Name.LocalName == "Style");
        foreach (var (value, title) in new[] { ("True", "Анализ завершён"), ("False", "Нет доступных исправлений") })
        {
            var trigger = Assert.Single(heading.Descendants(), e => (string?)e.Attribute("Binding") == "{Binding AnalysisPrimaryAction.IsReview, FallbackValue={x:Null}}" && (string?)e.Attribute("Value") == value);
            Assert.Contains(trigger.Elements(), e => (string?)e.Attribute("Property") == "Text" && (string?)e.Attribute("Value") == title);
        }
        Before(heading, summary);
        Assert.Equal("{DynamicResource CardBackgroundFillColorDefaultBrush}", (string?)Hero.Attribute("Background"));
        Assert.Equal("{DynamicResource CardStrokeColorDefaultBrush}", (string?)Hero.Attribute("BorderBrush"));
        Assert.Equal("{StaticResource RadiusCard}", (string?)Hero.Attribute("CornerRadius"));
        Assert.Equal("Center", (string?)primary.Attribute("HorizontalAlignment"));
        Assert.Contains(summary.Descendants(), e => (string?)e.Attribute("Binding") == "{Binding Errors.Count, Converter={StaticResource CountToVis}}" && (string?)e.Attribute("Value") == "Visible");
        Assert.Equal("False", (string?)Details.Attribute("IsExpanded"));
        Assert.Equal("Подробнее", (string?)Details.Attribute("Header"));
        Assert.Same(Details, Assert.Single(Report.Descendants(), e => e.Name.LocalName == "Expander" && !e.Ancestors().Contains(Details)));
        Before(summary, primary);
        Before(primary, Details);
        Assert.Contains(Details, Bound("ItemsSource", "ProfileLines").Ancestors());
        Assert.Contains(Details, Action("Reanalyze").Ancestors());
    }

    [Fact]
    public void QualifiedFactIsOneFlatRowAndNeutralGlyphRequiresAnExactCurrentAction()
    {
        var glyph = Assert.Single(Hero.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "AnalysisStateGlyph");
        Assert.Equal("False", (string?)glyph.Attribute("Focusable"));
        Assert.Contains(glyph.Descendants(), e => (string?)e.Attribute("Property") == "Visibility" &&
            (string?)e.Attribute("Value") == "Collapsed" && e.Parent?.Name.LocalName == "Style");
        foreach (var (value, mark) in new[] { ("True", "\uE721"), ("False", "\uE8A5") })
        {
            var trigger = Assert.Single(glyph.Descendants(), e => (string?)e.Attribute("Binding") == "{Binding AnalysisPrimaryAction.IsReview, FallbackValue={x:Null}}" && (string?)e.Attribute("Value") == value);
            Assert.Contains(trigger.Elements(), e => (string?)e.Attribute("Property") == "Text" && (string?)e.Attribute("Value") == mark);
            Assert.Contains(trigger.Elements(), e => (string?)e.Attribute("Property") == "Visibility" && (string?)e.Attribute("Value") == "Visible");
        }
        var fact = Assert.Single(Report.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "AnalysisFactRow");
        Assert.Same(Hero.Parent, fact.Parent);
        Assert.Same(Details.Parent, fact.Parent);
        Assert.Equal("{Binding SimpleAnalysisFact, Converter={StaticResource StrToVis}, FallbackValue=Collapsed}", (string?)fact.Attribute("Visibility"));
        Assert.Equal("0,0,0,1", (string?)fact.Attribute("BorderThickness"));
        Assert.Equal("{DynamicResource DividerStrokeColorDefaultBrush}", (string?)fact.Attribute("BorderBrush"));
        Assert.Null(fact.Attribute("Background"));
        var text = Assert.Single(fact.Elements());
        Assert.Equal("{Binding SimpleAnalysisFact}", (string?)text.Attribute("Text"));
        Assert.Equal("True", (string?)text.Attribute("Focusable"));
        Assert.Equal("True", (string?)text.Attribute("KeyboardNavigation.IsTabStop"));
        Assert.Equal("{StaticResource FocusRing}", (string?)text.Attribute("FocusVisualStyle"));
        Assert.DoesNotContain(fact.DescendantsAndSelf(), e => e.Attribute("Command") != null || e.Attribute("CommandParameter") != null);
        Before(Hero, fact);
        Before(fact, Details);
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
    public void PendingNoticePrecedesPrimaryAndReportToolsDoNotRequireAnOpenPlan()
    {
        var notice = Bound("Text", "PlanNotice");
        var primary = Action("ExecuteAnalysisPrimary");
        Assert.Contains(Hero, notice.Ancestors());
        Assert.Equal("Wrap", (string?)notice.Attribute("TextWrapping"));
        Assert.Equal("Polite", (string?)notice.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("{Binding PlanNotice, Converter={StaticResource StrToVis}}", (string?)notice.Attribute("Visibility"));
        Before(notice, primary);
        Before(notice, Details);
        var exports = Assert.Single(Details.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "AnalysisReportTools");
        Assert.Equal("StackPanel", exports.Name.LocalName);
        Assert.Equal("Continue", (string?)exports.Attribute("KeyboardNavigation.TabNavigation"));
        foreach (var command in new[] { "Reanalyze", "CopyCard", "ExportReport", "ExportShareHtml" })
        {
            var button = Action(command);
            Assert.Contains(exports, button.Ancestors());
            Assert.DoesNotContain(button.AncestorsAndSelf(), e => e.Attribute("Visibility") != null || e.Attribute("IsEnabled") != null);
        }
        var reveal = Action("RevealShareCopy");
        Assert.DoesNotContain(Details, reveal.Ancestors());
        Assert.Contains(Hero, reveal.Ancestors());
        Before(primary, reveal);
        Before(reveal, Details);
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
    public void InitialReviewAndOptionalRoutesKeepMeasurementAndSeparateStartConsequences()
    {
        var manual = Action("MeasureBefore");
        var skip = Action("ExecuteAnalysisPrimary");
        var review = Action("AutoFix");
        var summary = Bound("Text", "AutoFixText");
        var optional = Assert.Single(Report.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "AnalysisOptionalReviewRoutes");
        Assert.Equal("StackPanel", optional.Name.LocalName);
        Assert.Equal("{Binding ShowOptionalAnalysisRoutes, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}", (string?)optional.Attribute("Visibility"));
        Assert.Equal("Continue", (string?)optional.Attribute("KeyboardNavigation.TabNavigation"));
        Assert.Contains(Hero, skip.Ancestors());
        Assert.DoesNotContain(optional, skip.Ancestors());
        Assert.Equal("{Binding AnalysisPrimaryAction.Title}", (string?)skip.Attribute("Content"));
        Assert.Equal("{Binding AnalysisPrimaryAction}", (string?)skip.Attribute("CommandParameter"));
        Assert.Equal("{Binding AnalysisPrimaryAction.Hint}", (string?)skip.Attribute("ToolTip"));
        Assert.Equal("{Binding AnalysisPrimaryAction.Hint}", (string?)skip.Attribute("AutomationProperties.HelpText"));
        Assert.DoesNotContain(Page.Descendants(), e => (string?)e.Attribute("Command") == "{Binding SkipToStrategyCommand}");
        Before(skip, Action("Reanalyze"));
        foreach (var action in new[] { manual, review })
        {
            Assert.Contains(optional, action.Ancestors());
            Assert.Contains(Details, action.Ancestors());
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
        Assert.Contains(Details, Action("ExportShareHtml").Ancestors());
        Assert.DoesNotContain(Details, Action("RevealShareCopy").Ancestors());
    }

}
