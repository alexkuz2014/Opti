using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Verify source order and bindings, not native focus traversal or a rendered Windows layout.</summary>
public sealed class HistorySessionLayoutTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Page = Load();
    private static readonly XElement Rows = Match(Page, "ItemsSource", "{Binding Sessions}");

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "HistoryView.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("HistoryView.xaml");
    }

    private static XElement Match(XElement scope, XName attribute, string value) =>
        Assert.Single(scope.Descendants(), e => (string?)e.Attribute(attribute) == value);
    private static XElement Text(string path) => Match(Page, "Text", "{Binding " + path + "}");
    private static void Before(XElement first, XElement second) =>
        Assert.True(XNode.DocumentOrderComparer.Compare(first, second) < 0);

    [Fact]
    public void RecoveryWarningAndFullJournalScopePrecedeTheGlobalAction_RegardlessOfFilters()
    {
        var notice = Text("RecoveryNotice");
        var all = Match(Page, "Command", "{Binding RollbackAllCommand}");
        var scope = Assert.Single(Page.Descendants(), e => ((string?)e.Attribute("Text"))?.Contains("скрытые фильтром") is true);
        Assert.Contains("отдельные твики", (string?)scope.Attribute("Text"));
        Before(Text("Summary"), all);
        Before(notice, Match(Page, "Command", "{Binding RefreshCommand}"));
        Before(notice, all);
        Before(scope, all);
        Assert.Equal("WrapPanel", all.Parent!.Name.LocalName);
        Assert.Equal("{Binding RecoveryNotice}", (string?)all.Attribute("ToolTip"));
        Assert.Equal("True", (string?)all.Attribute("ToolTipService.ShowOnDisabled"));
        Assert.Null(all.Attribute("IsEnabled"));
        Assert.Null(all.Attribute("CommandParameter"));
        Assert.DoesNotContain(notice.Ancestors(), e => e.Name.LocalName is "ItemsControl" or "Expander" || e.Attribute("IsEnabled") is not null);
    }

    [Fact]
    public void BlockedSessionsOfferKeyboardReadableWarningsEvenWhenBothActionsAreUnavailable()
    {
        var style = Match(Page, X + "Key", "HistoryWarningText");
        string Setter(string property) => (string)Match(style, "Property", property).Attribute("Value")!;
        Assert.Equal("True", Setter("Focusable"));
        Assert.Equal("True", Setter("KeyboardNavigation.IsTabStop"));
        Assert.Equal("{StaticResource FocusRing}", Setter("FocusVisualStyle"));
        Assert.Equal("Wrap", Setter("TextWrapping"));
        foreach (string path in new[] { "RecoveryNotice", "RecoveryHint" })
        {
            var warning = Text(path);
            Assert.Equal("{StaticResource HistoryWarningText}", (string?)warning.Attribute("Style"));
            var visible = Assert.Single(warning.AncestorsAndSelf().SelectMany(e => e.Attributes("Visibility")));
            Assert.Equal("{Binding " + path + ", Converter={StaticResource StrToVis}}", visible.Value);
        }
        var hint = Text("RecoveryHint");
        Assert.Equal("{Binding Details}", (string?)hint.Attribute("AutomationProperties.HelpText"));
        Assert.Equal(new[] { "Title", "RecoveryHint" }, hint.Descendants().Where(e => e.Name.LocalName == "Binding")
            .Select(e => (string?)e.Attribute("Path")));
    }

    [Fact]
    public void FullWidthSessionFactsAndNotesComeBeforeReportAndScopedRollback()
    {
        static XElement Action(string name) => Match(Rows, "Command",
            "{Binding DataContext." + name + "Command, RelativeSource={RelativeSource AncestorType=UserControl}}");
        var report = Action("OpenReport");
        var rollback = Action("RollbackSession");
        Assert.Same(report.Parent, rollback.Parent);
        Assert.Equal("WrapPanel", report.Parent!.Name.LocalName);
        Assert.Equal("Continue", (string?)report.Parent.Attribute("KeyboardNavigation.TabNavigation"));
        Before(report, rollback);
        foreach (var field in new[] { "Title", "PhaseText", "OutcomeText", "Details", "HistoricalActionsText", "HistoricalReadbackText", "RecoveryHint", "RollbackNote" })
            Before(Text(field), report);
        Before(Text("Details"), Text("HistoricalActionsText"));
        Before(Text("HistoricalActionsText"), Text("HistoricalReadbackText"));
        Before(Text("HistoricalReadbackText"), Text("RecoveryHint"));
        foreach (var field in new[] { "HistoricalActionsText", "HistoricalReadbackText" })
        {
            Assert.Equal("Wrap", (string?)Text(field).Attribute("TextWrapping"));
            Assert.Equal("{Binding " + field + ", Converter={StaticResource StrToVis}}", (string?)Text(field).Attribute("Visibility"));
        }
        Assert.DoesNotContain(Rows.Descendants(), e => e.Attribute("Width") is not null ||
            e.Attribute("TextTrimming") is not null || e.Attribute("DockPanel.Dock") is not null);
        Assert.Equal("Wrap", (string?)Text("OutcomeText").Attribute("TextWrapping"));
        Assert.Equal("{Binding ReportLabel}", (string?)report.Attribute("AutomationProperties.Name"));
        Assert.Equal("{Binding RollbackLabel}", (string?)rollback.Attribute("AutomationProperties.Name"));
        Assert.Equal("{Binding CanRollback, Converter={StaticResource BoolToVis}}", (string?)rollback.Attribute("Visibility"));
        foreach (var action in new[] { report, rollback })
        {
            Assert.Equal("{Binding}", (string?)action.Attribute("CommandParameter"));
            Assert.Equal("{Binding OutcomeText}", (string?)action.Attribute("AutomationProperties.ItemStatus"));
            Assert.Equal("{StaticResource FocusRing}", (string?)action.Attribute("FocusVisualStyle"));
            Assert.Null(action.Attribute("IsEnabled"));
        }
    }

    [Fact]
    public void SearchAccessKeyAndIdleOnlyFilterKeepTheirExistingTargets()
    {
        var search = Match(Page, X + "Name", "SearchBox");
        var label = Match(Page, "Target", "{Binding ElementName=SearchBox}");
        Assert.Equal("_Поиск", (string?)label.Attribute("Content"));
        Assert.Equal("{Binding Search, UpdateSourceTrigger=PropertyChanged}", (string?)search.Attribute("Text"));
        var filter = Match(Page, "IsChecked", "{Binding OnlyWithChanges}");
        Assert.Equal("{Binding IsIdle}", (string?)filter.Parent!.Attribute("IsEnabled"));
        Assert.Contains(filter.Parent, search.Ancestors());
    }
}
