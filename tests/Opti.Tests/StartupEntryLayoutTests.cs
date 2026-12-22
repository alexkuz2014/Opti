using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Source contracts for the startup section within GameView. Does not touch the registry or clipboard.</summary>
public sealed class StartupEntryLayoutTests
{
    private static readonly XElement Page = Load();
    private static readonly XElement Rows = Bound(Page, "ItemsSource", "StartupItems");
    private static readonly XElement Toggle = Bound(Rows, "IsChecked", "IsOn");
    private static readonly XElement Info = Bound(Page, "Text", "StartupInfo");

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "GameView.xaml");
            if (File.Exists(file)) return XElement.Load(file);
        }
        throw new FileNotFoundException("GameView.xaml");
    }

    private static XElement Bound(XElement scope, string attribute, string path) =>
        Assert.Single(scope.Descendants(), e => (string?)e.Attribute(attribute) == "{Binding " + path + "}");
    private static void Before(XElement first, XElement second) =>
        Assert.True(XNode.DocumentOrderComparer.Compare(first, second) < 0);

    [Fact]
    public void SelectableCountDoesNotCollectAppNamesCommandsOrErrors()
    {
        var summary = Bound(Page, "Text", "StartupSummary, Mode=OneWay");
        Assert.Equal("TextBox", summary.Name.LocalName);
        Assert.Equal("True", (string?)summary.Attribute("IsReadOnly"));
        Assert.Equal("Wrap", (string?)summary.Attribute("TextWrapping"));
        Assert.Equal("{StaticResource FocusRing}", (string?)summary.Attribute("FocusVisualStyle"));
        Assert.Contains("Ctrl+C", (string?)summary.Attribute("AutomationProperties.HelpText"));
        Assert.Equal("{Binding StartupSummary, Converter={StaticResource StrToVis}}", (string?)summary.Parent!.Attribute("Visibility"));
        Assert.Single(summary.DescendantsAndSelf().Attributes(), a => a.Value.StartsWith("{Binding ", StringComparison.Ordinal));
        Assert.Contains(summary.Parent.Elements(), e => ((string?)e.Attribute("Text"))?.Contains("личные данные") == true);
        Before(Info, summary);
        Before(summary, Rows);
        Assert.DoesNotContain(Rows.Descendants(), e => e.Name.LocalName == "TextBox" ||
            e.Attributes().Any(a => a.Value.Contains("Item.Command") || a.Value.Contains("ApprovedKey")));
    }

    [Fact]
    public void UnavailableAndBusyNoticesStayOutsideDisabledRowsAndExplainTheImmediateSwitch()
    {
        Assert.DoesNotContain(Info.AncestorsAndSelf(), e => e.Attribute("Visibility") is not null || e.Attribute("IsEnabled") is not null);
        Assert.Equal("True", (string?)Info.Attribute("KeyboardNavigation.IsTabStop"));
        var busy = Assert.Single(Rows.ElementsBeforeSelf(),
            e => (string?)e.Attribute("Visibility") == "{Binding IsPreparing, Converter={StaticResource BoolToVis}}");
        Assert.Equal("Polite", (string?)busy.Attribute("AutomationProperties.LiveSetting"));
        Assert.DoesNotContain(busy.AncestorsAndSelf(), e => e.Attribute("IsEnabled") is not null);
        var undo = Assert.Single(Page.Descendants(), e => ((string?)e.Attribute("Text"))?.Contains("Отдельного подтверждения нет") == true);
        Assert.Contains("обратно", (string?)undo.Attribute("Text"));
        Before(undo, Rows);
        Assert.Equal("{Binding IsIdle}", (string?)Rows.Attribute("IsEnabled"));
        Assert.Equal("{Binding CanToggle}", (string?)Toggle.Attribute("IsEnabled"));
        Assert.Equal("{Binding Name}", (string?)Toggle.Attribute("AutomationProperties.Name"));
        Assert.Equal("{Binding StateText}", (string?)Toggle.Attribute("AutomationProperties.ItemStatus"));
        Assert.Contains("сразу", (string?)Toggle.Attribute("AutomationProperties.HelpText"));
        Assert.Same(Toggle, Assert.Single(Rows.Descendants(), e => e.Attribute("IsChecked") is not null || e.Attribute("Command") is not null));
    }

    [Fact]
    public void EachNameStateAndLocalPreviewUseTheFullWidthBeforeTheImmediateControl()
    {
        var name = Bound(Rows, "Text", "Name");
        Assert.Equal("Continue", (string?)Rows.Attribute("KeyboardNavigation.TabNavigation"));
        Assert.Equal("{Binding StateText}", (string?)name.Attribute("AutomationProperties.ItemStatus"));
        Assert.Equal("True", (string?)name.Attribute("Focusable"));
        Assert.Equal("True", (string?)name.Attribute("KeyboardNavigation.IsTabStop"));
        Assert.Equal("{StaticResource FocusRing}", (string?)name.Attribute("FocusVisualStyle"));
        var details = Bound(Rows, "Text", "Detail");
        Assert.Contains(details.Parent!.Elements(), e => ((string?)e.Attribute("Text"))?.Contains("на этом ПК") == true);
        foreach (var field in new[] { name, Bound(Rows, "Text", "StateText"), details, Bound(Rows, "Text", "Error") })
        {
            Before(field, Toggle);
            Assert.Equal("Wrap", (string?)field.Attribute("TextWrapping"));
            Assert.DoesNotContain(field.AncestorsAndSelf().TakeWhile(e => e != Rows), e => e.Name.LocalName == "DockPanel" ||
                e.Attribute("Width") is not null || e.Attribute("TextTrimming") is not null);
        }
    }

    [Fact]
    public void FailedWriteWarnsAboutTheDisplayedStatusAndOffersRecheckWithoutAnExtraCommand()
    {
        var error = Bound(Rows, "Text", "Error");
        Assert.Equal("Polite", (string?)error.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("True", (string?)error.Attribute("KeyboardNavigation.IsTabStop"));
        Assert.Equal("True", (string?)error.Attribute("Focusable"));
        Assert.Equal("{Binding Error, Converter={StaticResource StrToVis}}", (string?)error.Parent!.Attribute("Visibility"));
        var next = Assert.Single(error.ElementsAfterSelf());
        Assert.Contains("могут быть неточными", (string?)next.Attribute("Text"));
        Assert.Contains("Диспетчере задач", (string?)next.Attribute("Text"));
        Before(next, Toggle);
        Assert.DoesNotContain(Toggle.Ancestors(), e => e.Attribute("Visibility") is not null);
    }
}
