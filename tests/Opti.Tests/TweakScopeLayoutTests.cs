using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>XAML contracts only. TweaksReviewTests covers approval and ownership on fake services.</summary>
public sealed class TweakScopeLayoutTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Page = Load();
    private static readonly XElement Rows = Find(Page, "ItemsSource", "{Binding Items}");
    private static readonly XElement Toggle = Find(Rows, "IsChecked", "{Binding IsOn, Mode=TwoWay}");

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "TweaksView.xaml");
            if (File.Exists(file)) return XElement.Load(file);
        }
        throw new FileNotFoundException("TweaksView.xaml");
    }

    private static XElement Find(XElement scope, XName attr, string value) =>
        Assert.Single(scope.Descendants(), e => (string?)e.Attribute(attr) == value);
    private static XElement Named(string name) => Find(Page, X + "Name", name);
    private static XElement Action(string name) => Find(Page, "Command", "{Binding " + name + "Command}");
    private static XElement Field(string path) => Find(Rows, "Text", "{Binding " + path + "}");
    private static void Before(XElement first, XElement second) =>
        Assert.True(XNode.DocumentOrderComparer.Compare(first, second) < 0);

    [Fact]
    public void CardShowsScopeStateAndErrorsBeforeAnyActionWithoutSellingARecommendationAsSpeed()
    {
        var source = Find(Rows, "Command", "{Binding DataContext.OpenLinkCommand, RelativeSource={RelativeSource AncestorType=UserControl}}");
        foreach (var field in new[] { "Title", "Description", "ImpactText", "ApplyText", "EvidenceText", "Error" })
        {
            Before(Field(field), source);
            Before(Field(field), Toggle);
        }
        Assert.Equal("{Binding Link}", (string?)source.Attribute("CommandParameter"));
        Assert.Equal("{Binding Link, Converter={StaticResource StrToVis}}", (string?)source.Attribute("Visibility"));
        Assert.Equal("{Binding IsAvailable, Converter={StaticResource BoolToVis}}", (string?)Toggle.Attribute("Visibility"));
        Assert.Equal("{Binding CanToggle}", (string?)Toggle.Attribute("IsEnabled"));
        Assert.Equal("{Binding ImpactText}", (string?)Toggle.Attribute("AutomationProperties.ItemStatus"));
        Assert.Equal("{Binding ApplyText}", (string?)Toggle.Attribute("AutomationProperties.HelpText"));
        Assert.Contains(Page.Descendants(), e => ((string?)e.Attribute("Text"))?.Contains("не прироста FPS") == true);
        Assert.Contains(Rows.Descendants(), e => (string?)e.Attribute("Visibility") == "{Binding ShowRecommendation, Converter={StaticResource BoolToVis}}");
        Assert.Contains(Field("EvidenceText").Ancestors(), e => (string?)e.Attribute("Visibility") == "{Binding ShowEvidence, Converter={StaticResource BoolToVis}}");
        Assert.DoesNotContain(Rows.Descendants(), e => e.Attribute("Width") is not null || e.Attribute("TextTrimming") is not null);
    }

    [Fact]
    public void UnavailableAndReadOnlyCardsKeepKeyboardAccessToTheReason()
    {
        var state = Field("ApplyText");
        Assert.DoesNotContain(state.AncestorsAndSelf(), e => e.Attribute("Visibility") is not null);
        Assert.Equal("{StaticResource TweakReading}", (string?)state.Attribute("Style"));
        var style = Find(Page, X + "Key", "TweakReading");
        var blocked = Find(style, "Binding", "{Binding CanToggle}");
        Assert.Equal("False", (string?)blocked.Attribute("Value"));
        foreach (var key in new[] { "KeyboardNavigation.IsTabStop", "Focusable" })
            Assert.Equal("True", (string?)Find(blocked, "Property", key).Attribute("Value"));
        Assert.Equal("Wrap", (string?)Find(style, "Property", "TextWrapping").Attribute("Value"));
        Assert.Equal("{StaticResource FocusRing}", (string?)Find(style, "Property", "FocusVisualStyle").Attribute("Value"));
        Assert.Equal(new[] { "Title", "ApplyText" }, state.Descendants().Where(e => e.Name.LocalName == "Binding")
            .Select(e => (string?)e.Attribute("Path")));
        Assert.Equal("{Binding IsExternal, Converter={StaticResource BoolToVis}}", (string?)Find(Rows, "Text", "Только просмотр").Attribute("Visibility"));
        Assert.Equal("Polite", (string?)Field("Error").Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("{Binding Error, Converter={StaticResource StrToVis}}", (string?)Field("Error").Attribute("Visibility"));
    }

    [Fact]
    public void SearchAndJournalShortcutTargetNonMutatingControlsBeforeBulkActions()
    {
        var search = Named("TweakSearch");
        var summary = Named("TweakSummary");
        Assert.Equal("{Binding Search, UpdateSourceTrigger=PropertyChanged}", (string?)search.Attribute("Text"));
        Assert.Equal("{Binding Summary}", (string?)summary.Attribute("Text"));
        Assert.Equal("True", (string?)summary.Attribute("Focusable"));
        foreach (var target in new[] { "TweakSearch", "TweakSummary" })
            Assert.Equal("Label", Find(Page, "Target", "{Binding ElementName=" + target + "}").Name.LocalName);
        Before(search, Action("Refresh"));
        Before(Find(Page, "Text", "{Binding PendingText}"), Rows);
        Before(Rows, summary);
        foreach (var command in new[] { "EnableRecommended", "DisableAll", "ImportConfig", "ExportConfig" })
            Before(summary, Action(command));
        var busy = Find(Page, "Binding", "{Binding IsBusy}");
        Assert.Equal("True", (string?)busy.Attribute("Value"));
        Assert.Equal("False", (string?)Find(busy, "Property", "IsEnabled").Attribute("Value"));
        Assert.DoesNotContain(Page.Descendants(), e => e.Attribute("IsDefault")?.Value == "True" || e.Name.LocalName == "KeyBinding");
    }

    [Fact]
    public void FilteredReviewAndAllSessionUndoStayDistinctFromFilePreviewAndImmediateReplacement()
    {
        var review = Named("ReviewScope");
        var file = Named("FileScope");
        Assert.NotSame(review.Parent, file.Parent);
        Assert.Contains("рекомендации", (string?)review.Attribute("Text"));
        Assert.Contains("всех сеансах", (string?)review.Attribute("Text"));
        Assert.Contains("Поиск не учитывается", (string?)file.Attribute("Text"));
        Assert.Contains("сразу заменяет файл", (string?)file.Attribute("Text"));
        Assert.Contains("не резервная копия", (string?)file.Attribute("Text"));
        foreach (var (action, scope) in new[] { ("EnableRecommended", review), ("DisableAll", review), ("ImportConfig", file), ("ExportConfig", file) })
        {
            Before(scope, Action(action));
            Assert.Equal("{Binding ElementName=" + (string?)scope.Attribute(X + "Name") + ", Path=Text}",
                (string?)Action(action).Attribute("AutomationProperties.HelpText"));
            Assert.Equal("WrapPanel", Action(action).Parent!.Name.LocalName);
        }
        Before(Action("ImportConfig"), Action("ExportConfig"));
    }
}
