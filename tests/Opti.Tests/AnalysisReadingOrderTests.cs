using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Static layout and binding contracts. Actual Windows text layout and keyboard input need native tests.</summary>
public sealed class AnalysisReadingOrderTests
{
    private static readonly XElement Page = Load();
    private static readonly XElement Report = Assert.Single(Page.Descendants(), e => e.Name.LocalName == "ScrollViewer");
    private static readonly XElement Details = Assert.Single(Report.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "AnalysisDetails");

    private static XElement Load()
    {
        for (var root = new DirectoryInfo(AppContext.BaseDirectory); root is not null; root = root.Parent)
        {
            var file = Path.Combine(root.FullName, "src", "Opti.App", "Views", "AnalysisView.xaml");
            if (File.Exists(file)) return XElement.Load(file);
        }
        throw new FileNotFoundException("AnalysisView.xaml");
    }

    private static XElement Bound(XElement scope, string attribute, string path) =>
        Assert.Single(scope.Descendants(), e => (string?)e.Attribute(attribute) == "{Binding " + path + "}");

    private static void Before(XElement first, XElement last) =>
        Assert.True(XNode.DocumentOrderComparer.Compare(first, last) < 0, $"Expected {first.Name.LocalName} before {last.Name.LocalName}");

    [Fact]
    public void PartialCoverageAndReasonsComeBeforeCounts_EmptyStateIsStillContextual()
    {
        Assert.Equal("Disabled", (string?)Report.Attribute("HorizontalScrollBarVisibility"));
        var summary = Assert.Single(Report.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "AnalysisCurrentSummary");
        var initial = Assert.Single(summary.Descendants(), e => (string?)e.Attribute("Property") == "Text" && (string?)e.Attribute("Value") == "{Binding SimpleAnalysisSummary}");
        var fallback = Assert.Single(summary.Descendants(), e => e.Name.LocalName == "DataTrigger" && (string?)e.Attribute("Binding") == "{Binding SimpleAnalysisSummary, FallbackValue={x:Null}}");
        Assert.Equal("{Binding SimpleAnalysisSummary, FallbackValue={x:Null}}", (string?)fallback.Attribute("Binding"));
        Assert.Equal("{x:Null}", (string?)fallback.Attribute("Value"));
        Assert.Contains(fallback.Elements(), e => (string?)e.Attribute("Property") == "Text" && (string?)e.Attribute("Value") == "{Binding Summary}");
        Assert.NotNull(initial);
        var detail = Assert.Single(Report.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "AnalysisFullSummary");
        Assert.Contains(Details, detail.Ancestors());
        Assert.Equal("{Binding SimpleAnalysisSummary, Converter={StaticResource StrToVis}, FallbackValue=Collapsed}", (string?)detail.Attribute("Visibility"));
        var full = Bound(detail, "Text", "Summary");
        Assert.Equal("True", (string?)full.Attribute("Focusable"));
        Assert.Equal("True", (string?)full.Attribute("KeyboardNavigation.IsTabStop"));
        Assert.Equal("{StaticResource FocusRing}", (string?)full.Attribute("FocusVisualStyle"));
        Assert.Equal("Wrap", (string?)full.Attribute("TextWrapping"));
        Assert.Null(full.Attribute("TextTrimming"));
        var errors = Bound(Report, "ItemsSource", "Errors");
        var caveat = errors.Parent!;
        Assert.Contains(Details, caveat.Ancestors());
        Assert.StartsWith("{Binding Errors.Count,", (string?)caveat.Attribute("Visibility"));
        Assert.Contains(caveat.Descendants(), e => ((string?)e.Attribute("Text"))?.StartsWith("{Binding Errors.Count,") is true);
        Assert.Equal("Polite", (string?)summary.Attribute("AutomationProperties.LiveSetting"));
        Before(summary, caveat);
        Before(detail, caveat);
        Before(detail, Bound(Report, "IsChecked", "FilterCritical"));
        var empty = Bound(Report, "Text", "EmptyText");
        Assert.Contains("ConverterParameter=invert", (string?)empty.Parent!.Attribute("Visibility"));
        Before(empty, Bound(Report, "ItemsSource", "Findings"));
    }

    [Fact]
    public void NarrowFiltersUseSeparateRowsForImportanceAndAction_AndDoNotSelectFixes()
    {
        var groups = Report.Descendants().Where(e => e.Name.LocalName == "UniformGrid").ToArray();
        Assert.Equal(new[] { "3", "2" }, groups.Select(g => (string?)g.Attribute("Columns")));
        Assert.Same(groups[0].Parent, groups[1].Parent);
        Assert.Equal("0", (string?)groups[0].Attribute("Grid.Row") ?? "0");
        Assert.Equal("1", (string?)groups[1].Attribute("Grid.Row"));
        Assert.All(groups[0].Parent!.Descendants().Where(e => e.Name.LocalName == "RowDefinition"),
            row => Assert.Equal("Auto", (string?)row.Attribute("Height")));
        foreach (var key in new[] { "Critical", "Important", "Advice", "Fixable", "Manual" })
        {
            var group = groups[key is "Fixable" or "Manual" ? 1 : 0];
            var button = Bound(group, "IsChecked", "Filter" + key);
            Assert.Equal("{Binding " + key + "Count}", (string?)button.Attribute("Tag"));
            Assert.StartsWith("{Binding " + key + "Count,", (string?)button.Attribute("AutomationProperties.Name"));
            Assert.Null(button.Attribute("Width"));
            Assert.Null(button.Attribute("Command"));
        }
        var selected = Assert.Single(Page.Descendants(), e => e.Name.LocalName == "DataTrigger" &&
            ((string?)e.Attribute("Binding"))?.StartsWith("{Binding IsChecked,") is true);
        Assert.Contains(selected.Elements(), setter => (string?)setter.Attribute("Property") == "Visibility" &&
            (string?)setter.Attribute("Value") == "Visible");
        Before(groups[1], Bound(Report, "Command", "ClearFilterCommand"));
        Assert.Contains(Report.Descendants(), e => ((string?)e.Attribute("Text"))?.StartsWith("{Binding Findings.Count,") is true &&
            (string?)e.Attribute("AutomationProperties.LiveSetting") == "Polite");
    }

    [Fact]
    public void FindingsExplainEvidenceBeforeFixes_WithoutTruncatingLongReasons()
    {
        var items = Bound(Report, "ItemsSource", "Findings");
        var row = Assert.Single(items.Descendants(), e => e.Name.LocalName == "Expander");
        Assert.Equal("{Binding Finding.Title}", (string?)row.Attribute("AutomationProperties.Name"));
        Assert.Equal("{Binding SeverityText}", (string?)row.Attribute("AutomationProperties.ItemStatus"));
        Assert.Equal("{Binding FixHint}", (string?)row.Attribute("AutomationProperties.HelpText"));
        var evidence = Bound(row, "ItemsSource", "Finding.Evidence");
        var options = Bound(row, "ItemsSource", "Fixes");
        Before(Bound(row, "Text", "Finding.Explanation"), evidence);
        Before(evidence, options);
        Assert.Contains(evidence.Descendants(), e => (string?)e.Attribute("Text") == "{Binding}" &&
            (string?)e.Attribute("TextWrapping") == "Wrap");
        Assert.Contains(row.Descendants(), e => e.Name.LocalName == "TextBlock" &&
            ((string?)e.Attribute("Visibility"))?.StartsWith("{Binding Finding.Evidence.Count,") is true &&
            ((string?)e.Attribute("Visibility"))?.Contains("ConverterParameter=invert") is true);
        foreach (var path in new[] { "Heading", "Info.What", "EvidenceHint", "Info.Risk", "Info.Reboot" })
            Bound(options, "Text", path);
        foreach (var path in new[] { "Excluded", "Finding.ManualSteps", "Detail.LinkItems" })
            Bound(row, "ItemsSource", path);
        Assert.DoesNotContain(row.DescendantsAndSelf(), e => e.Attribute("TextTrimming") is not null ||
            e.Attribute("MaxHeight") is not null || e.Attribute("Height") is not null);
    }

    [Fact]
    public void PrimaryIsInitialAndOptionalRoutesAreBehindOneDisclosure()
    {
        var primary = Bound(Report, "Command", "ExecuteAnalysisPrimaryCommand");
        Assert.Equal("{Binding AnalysisPrimaryAction.Title}", (string?)primary.Attribute("Content"));
        Assert.Equal("{Binding AnalysisPrimaryAction}", (string?)primary.Attribute("CommandParameter"));
        Assert.Equal("AnalysisPrimaryAction", (string?)primary.Attribute("AutomationProperties.AutomationId"));
        Assert.Equal("{StaticResource AccentButton}", (string?)primary.Attribute("Style"));
        Assert.Equal("{Binding AnalysisPrimaryAction.Title, Converter={StaticResource StrToVis}, FallbackValue=Collapsed}", (string?)primary.Attribute("Visibility"));
        Assert.Equal("{Binding AnalysisPrimaryAction.Title}", (string?)primary.Attribute("AutomationProperties.Name"));
        Assert.Equal("{Binding AnalysisPrimaryAction.Hint}", (string?)primary.Attribute("AutomationProperties.HelpText"));
        var hint = Bound(Report, "Text", "AnalysisPrimaryAction.Hint");
        Assert.Equal((string?)primary.Attribute("Visibility"), (string?)hint.Attribute("Visibility"));
        Assert.Same(primary.Parent, hint.Parent);
        Before(primary, hint);
        Before(hint, Details);
        var hero = Assert.Single(primary.Ancestors(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "AnalysisHero");
        Assert.Same(Details.Parent, hero.Parent);
        Assert.DoesNotContain(Details, primary.Ancestors());
        Before(primary, Details);
        Assert.Equal("{StaticResource FocusRing}", (string?)primary.Attribute("FocusVisualStyle"));
        Assert.Same(primary, Assert.Single(Page.Descendants(), e => (string?)e.Attribute("Style") == "{StaticResource AccentButton}"));
        var optional = Assert.Single(Details.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "AnalysisOptionalReviewRoutes");
        Assert.Equal("StackPanel", optional.Name.LocalName);
        Assert.Equal("Continue", (string?)optional.Attribute("KeyboardNavigation.TabNavigation"));
        Assert.Equal("{Binding ShowOptionalAnalysisRoutes, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}", (string?)optional.Attribute("Visibility"));
        Before(optional, Bound(Details, "ItemsSource", "Findings"));
        foreach (var command in new[] { "AutoFixCommand", "MeasureBeforeCommand" })
        {
            var button = Bound(optional, "Command", command);
            Assert.Contains(optional, button.Ancestors());
            Assert.Equal("{StaticResource LinkButton}", (string?)button.Attribute("Style"));
            Assert.Equal("{StaticResource FocusRing}", (string?)button.Attribute("FocusVisualStyle"));
            Assert.Null(button.Attribute("IsDefault"));
        }
        Assert.Contains("с замером", (string?)Bound(optional, "Command", "MeasureBeforeCommand").Attribute("AutomationProperties.Name"));
        Before(Bound(Report, "Text", "PlanNotice"), primary);
        Bound(Details, "Command", "CopyCardCommand");
        Bound(Details, "Command", "ExportReportCommand");
    }

}
