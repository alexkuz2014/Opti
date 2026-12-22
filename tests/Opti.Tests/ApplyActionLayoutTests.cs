using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Контракт XAML для чтения статусов и порядка действий. Команды здесь не вызываются.</summary>
public sealed class ApplyActionLayoutTests
{
    private static readonly XDocument View = Load();

    private static XDocument Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "ApplyView.xaml");
            if (File.Exists(path)) return XDocument.Load(path);
        }
        throw new FileNotFoundException("ApplyView.xaml");
    }

    private static XElement Bound(string property, string name) =>
        View.Descendants().Single(e => e.Attribute(property)?.Value == "{Binding " + name + "}");

    private static XElement Action(string name) => Bound("Command", name + "Command");

    [Fact]
    public void ResultsAndWarningsPrecedePinnedNextStepWithoutHidingRestorePointOrManualAdvice()
    {
        var scroll = View.Descendants().Single(e => e.Name.LocalName == "ScrollViewer");
        Assert.Equal("Disabled", scroll.Attribute("HorizontalScrollBarVisibility")?.Value);
        Assert.Equal("Continue", scroll.Attribute("KeyboardNavigation.TabNavigation")?.Value);
        var overview = Bound("ItemsSource", "Overview");
        foreach (var field in new[] { "Label", "Summary" })
            Assert.Contains(overview.Descendants(), e => e.Attribute("Text")?.Value == "{Binding " + field + ", Mode=OneWay}");
        var next = Bound("Text", "NextText");
        var bar = next.Ancestors().Single(e => e.Attribute("Style")?.Value == "{StaticResource ActionBar}");
        Assert.DoesNotContain(scroll, bar.Ancestors());
        Assert.Equal("Polite", next.Attribute("AutomationProperties.LiveSetting")?.Value);
        var rows = new[] { Bound("Text", "Headline"), Bound("Text", "RestorePoint"),
                           Bound("Text", "ReadbackEvidenceNotice"), Bound("ItemsSource", "PostRebootItems"), overview, Bound("ItemsSource", "Log") };
        foreach (var row in rows)
        {
            Assert.Contains(scroll, row.Ancestors());
            Assert.True(XNode.DocumentOrderComparer.Compare(row, bar) < 0);
            Assert.DoesNotContain(row.Ancestors(), e => e.Name.LocalName == "Expander");
        }
        Assert.Equal("{Binding RestorePoint, Converter={StaticResource StrToVis}}", rows[1].Attribute("Visibility")?.Value);
        Assert.Equal("{Binding ReadbackEvidenceNotice, Converter={StaticResource StrToVis}}", rows[2].Attribute("Visibility")?.Value);
        Assert.Equal("Polite", rows[2].Attribute("AutomationProperties.LiveSetting")?.Value);
        Assert.Equal("{StaticResource ApplyReading}", rows[2].Attribute("Style")?.Value);
    }

    [Fact]
    public void BothResultListsWrapStatusBelowTitleOutsideTechnicalDetails()
    {
        var key = XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml");
        var template = View.Descendants().Single(e => e.Attribute(key)?.Value == "ApplyStatusRow");
        var title = template.Descendants().Single(e => e.Attribute("Text")?.Value == "{Binding Title}");
        var status = template.Descendants().Single(e => e.Attribute("Text")?.Value == "{Binding Status}");
        Assert.Same(title.Parent, status.Parent);
        Assert.True(XNode.DocumentOrderComparer.Compare(title, status) < 0);
        foreach (var field in new[] { title, status })
        {
            Assert.Equal("Wrap", field.Attribute("TextWrapping")?.Value);
            Assert.Null(field.Attribute("MaxWidth"));
            Assert.Null(field.Attribute("TextTrimming"));
        }
        foreach (var source in new[] { "Log", "PostRebootItems" })
        {
            var row = Bound("ItemsSource", source).Descendants().Single(e =>
                e.Attribute("ContentTemplate")?.Value == "{StaticResource ApplyStatusRow}");
            Assert.Equal("{Binding}", row.Attribute("Content")?.Value);
            if (source == "Log") Assert.Contains(row.Ancestors(), e => e.Name.LocalName == "Expander.Header");
        }
        var expander = Bound("ItemsSource", "Details").Ancestors().Single(e => e.Name.LocalName == "Expander");
        Assert.Equal("{Binding Title}", expander.Attribute("AutomationProperties.Name")?.Value);
        Assert.Equal("{Binding Status}", expander.Attribute("AutomationProperties.ItemStatus")?.Value);
    }

    [Fact]
    public void DeferPrecedesExplicitRestartAndUndoWithoutChangingTheirGates()
    {
        var buttons = View.Descendants().Where(e => e.Name.LocalName == "Button").ToArray();
        Assert.Equal(4, buttons.Length);
        var choices = Bound("IsEnabled", "IsIdle");
        Assert.Equal("WrapPanel", choices.Name.LocalName);
        Assert.All(buttons, button => Assert.Contains(choices, button.Ancestors()));
        var later = Action("RebootLater");
        var restart = Action("RebootNow");
        var next = Action("Continue");
        var undo = Action("Rollback");
        Assert.True(XNode.DocumentOrderComparer.Compare(later, restart) < 0);
        Assert.True(XNode.DocumentOrderComparer.Compare(next, undo) < 0);
        Assert.Equal("{Binding RebootRequired, Converter={StaticResource BoolToVis}}", later.Attribute("Visibility")?.Value);
        Assert.Equal(later.Attribute("Visibility")?.Value, restart.Attribute("Visibility")?.Value);
        Assert.Equal("{Binding RebootRequired, Converter={StaticResource InvBoolToVis}}", next.Attribute("Visibility")?.Value);
        Assert.Equal("{Binding ContinueText}", next.Attribute("Content")?.Value);
        Assert.Equal("{Binding PendingCount, Converter={StaticResource CountToVis}}", undo.Attribute("Visibility")?.Value);
        Assert.Contains("PendingCount", undo.Attribute("AutomationProperties.ItemStatus")!.Value);
        foreach (var button in new[] { restart, undo })
        {
            Assert.NotEqual("{StaticResource AccentButton}", button.Attribute("Style")?.Value);
            Assert.NotNull(button.Attribute("FocusVisualStyle"));
            Assert.Contains("подтвержден", button.Attribute("AutomationProperties.HelpText")!.Value);
        }
        Assert.DoesNotContain(View.Descendants(), e => e.Attribute("IsDefault")?.Value == "True" || e.Name.LocalName == "KeyBinding");
    }
}
