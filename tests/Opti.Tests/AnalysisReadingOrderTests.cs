using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Static layout and binding contracts. Actual Windows text layout and keyboard input need native tests.</summary>
public sealed class AnalysisReadingOrderTests
{
    private static readonly XElement Page = Load();
    private static readonly XElement Report = Assert.Single(Page.Descendants(), e => e.Name.LocalName == "ScrollViewer");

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
        var summary = Bound(Report, "Text", "Summary");
        var errors = Bound(Report, "ItemsSource", "Errors");
        var caveat = Assert.Single(errors.Ancestors(), e => e.Name.LocalName == "Expander");
        Assert.StartsWith("{Binding Errors.Count,", (string?)caveat.Attribute("Visibility"));
        Assert.Contains(caveat.Descendants(), e => ((string?)e.Attribute("Text"))?.StartsWith("{Binding Errors.Count,") is true);
        Assert.Equal("Polite", (string?)summary.Attribute("AutomationProperties.LiveSetting"));
        Before(summary, caveat);
        Before(caveat, Bound(Report, "IsChecked", "FilterCritical"));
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
    public void PinnedManualChoicesDistinguishMeasurement_AndStillRespectSavedReportGuard()
    {
        var bar = Assert.Single(Page.Descendants(), e => (string?)e.Attribute("Style") == "{StaticResource ActionBar}"
            && (string?)e.Attribute("Grid.Row") == "1");
        Assert.DoesNotContain(Report, bar.Ancestors());
        foreach (var command in new[] { "AutoFixCommand", "MeasureBeforeCommand", "SkipToStrategyCommand" })
        {
            var button = Bound(bar, "Command", command);
            Assert.Contains(button.AncestorsAndSelf(), e => ((string?)e.Attribute("Visibility"))?.StartsWith("{Binding ShowPlanActions,") is true);
            if (command == "AutoFixCommand") continue;
            Assert.Contains(button.Ancestors(), e => e.Name.LocalName == "WrapPanel");
            var wording = command == "MeasureBeforeCommand" ? "с замером" : "без замера";
            Assert.Contains(wording, (string?)button.Attribute("AutomationProperties.Name"));
        }
        Bound(bar, "Text", "PlanNotice");
        Bound(bar, "Command", "CopyCardCommand");
        Bound(bar, "Command", "ExportReportCommand");
    }
}
