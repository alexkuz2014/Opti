using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Source-order, focus and binding contracts; not a native WPF render or UI automation test.</summary>
public sealed class SoftwareRuntimeLayoutTests
{
    private static readonly XElement Page = Load();
    private static readonly XElement Check = Find("Command", "{Binding CheckRuntimesCommand}");
    private static readonly XElement Executable = Find("Command", "{Binding CheckExecutableCommand}");
    private static readonly XElement Guide = Find("Command", "{Binding OpenCommand}");
    private static readonly XElement Rows = Find("ItemsSource", "{Binding RuntimeRows}");

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "SoftwareView.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("SoftwareView.xaml");
    }

    private static XElement Find(XName attribute, string value) =>
        Assert.Single(Page.Descendants(), e => (string?)e.Attribute(attribute) == value);
    private static XElement Text(string path) => Find("Text", "{Binding " + path + "}");
    private static void Before(XElement first, XElement second) =>
        Assert.True(XNode.DocumentOrderComparer.Compare(first, second) < 0);

    [Fact]
    public void KeyboardCanReachSummaryAndEachArchitectureBeforeExternalLinks()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var evidence = Find(x + "Key", "SoftwareEvidence");
        string Setter(string key) => (string)Assert.Single(evidence.Elements(),
            e => (string?)e.Attribute("Property") == key).Attribute("Value")!;
        Assert.Equal("True", Setter("Focusable"));
        Assert.Equal("True", Setter("KeyboardNavigation.IsTabStop"));
        Assert.Equal("{StaticResource FocusRing}", Setter("FocusVisualStyle"));
        Assert.Equal("Wrap", Setter("TextWrapping"));

        var summary = Text("RuntimeSummary");
        var row = Text("Text");
        Before(Check, summary);
        Before(summary, Rows);
        Before(Rows, Guide);
        Assert.Contains(Rows, row.Ancestors());
        Assert.Same(row.Parent, Text("AppliesTo").Parent);
        Assert.Equal("{Binding Text}", (string?)row.Attribute("AutomationProperties.Name"));
        Assert.Equal("{Binding AppliesTo}", (string?)row.Attribute("AutomationProperties.HelpText"));
        Assert.Contains(Rows.Descendants(), e => (string?)e.Attribute("Fill") == "{Binding Tone, Converter={StaticResource ToneToBrush}}");
        foreach (var result in new[] { summary, row, Text("RuntimeNote") })
            Assert.Equal("{StaticResource SoftwareEvidence}", (string?)result.Attribute("Style"));
        Assert.DoesNotContain(Rows.DescendantsAndSelf(), e => e.Attribute("Visibility") is not null || e.Attribute("Command") is not null);
    }

    [Fact]
    public void ErrorsAndOlderEntriesRemainReadableEvenWithoutRows()
    {
        var note = Text("RuntimeNote");
        Assert.Same(Rows.Parent, note.Parent);
        Before(Rows, note);
        Before(note, Guide);
        Assert.Equal("{Binding RuntimeNote, Converter={StaticResource StrToVis}}", (string?)note.Attribute("Visibility"));
        Assert.DoesNotContain(note.Ancestors(), e => e.Attribute("Visibility") is not null || e.Name.LocalName == "Expander");
        foreach (var text in new[] { note, Text("RuntimeSummary") })
            Assert.Equal("Polite", (string?)text.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("{Binding RuntimeButton}", (string?)Check.Attribute("Content"));
        Assert.Equal("{Binding RuntimeSummary}", (string?)Check.Attribute("AutomationProperties.ItemStatus"));
        var progress = Find("IsIndeterminate", "{Binding IsChecking}");
        Assert.Equal("{Binding IsChecking, Converter={StaticResource BoolToVis}}", (string?)progress.Attribute("Visibility"));
    }

    [Fact]
    public void LocalCheckIsSeparateFromOptionalGuideAndOriginalCatalogCommands()
    {
        var local = Assert.Single(Check.Ancestors(), e => e.Name.LocalName == "Border");
        var siteHeading = Assert.Single(Page.Descendants(), e => (string?)e.Attribute("AutomationProperties.HeadingLevel") == "Level2"
            && ((string?)e.Attribute("Text"))?.Contains("по желанию") == true);
        Assert.Same(local.Parent, siteHeading.Parent);
        Before(local, siteHeading);
        Before(siteHeading, Guide);
        Assert.Equal(new[] { Check, Executable }, local.Descendants().Where(e => e.Attribute("Command") is not null));
        Before(Text("RuntimeNote"), Executable);
        var fileSummary = Text("GameRuntimeSummary");
        Before(Executable, fileSummary);
        Before(fileSummary, Guide);
        Assert.Equal("{StaticResource SoftwareEvidence}", (string?)fileSummary.Attribute("Style"));
        Assert.Equal("Polite", (string?)fileSummary.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("{Binding GameRuntimeSummary, Converter={StaticResource StrToVis}}", (string?)fileSummary.Attribute("Visibility"));
        Assert.Equal("ReviewGameExecutable", (string?)Executable.Attribute("AutomationProperties.AutomationId"));
        Assert.Contains("Не запускает", (string?)Executable.Attribute("AutomationProperties.HelpText"));
        Assert.Equal("{Binding RuntimeGuide}", (string?)Guide.Attribute("CommandParameter"));
        Assert.Equal("{Binding GuideLabel}", (string?)Guide.Attribute("Content"));
        Assert.Equal("{Binding RuntimeGuide.Url}", (string?)Guide.Attribute("AutomationProperties.HelpText"));
        var catalog = Find("ItemsSource", "{Binding Categories}");
        Before(Guide, catalog);
        var site = Find("Command", "{Binding DataContext.OpenCommand, RelativeSource={RelativeSource AncestorType=UserControl}}");
        Assert.Contains(catalog, site.Ancestors());
        Assert.Equal("{Binding}", (string?)site.Attribute("CommandParameter"));
        Assert.Equal("{Binding Url}", (string?)site.Attribute("AutomationProperties.HelpText"));
        Assert.Equal("{StaticResource FocusRing}", (string?)site.Attribute("FocusVisualStyle"));
        Assert.Equal(new[] { Check, Executable, Guide, site }, Page.Descendants().Where(e => e.Attribute("Command") is not null));
        Assert.All(new[] { Check, Executable, Guide, site }, action => Assert.Null(action.Attribute("IsEnabled")));
    }

    [Fact]
    public void NarrowCardsWrapFullUrlAndReadDetailsBeforeOpeningTheBrowser()
    {
        var url = Text("Url");
        var site = Find("Content", "Открыть сайт");
        Assert.Equal("Wrap", (string?)url.Attribute("TextWrapping"));
        Assert.Equal("StackPanel", url.Parent!.Name.LocalName);
        Assert.Same(url.Parent, site.Parent);
        foreach (var field in new[] { "Name", "Description", "Note" })
            Before(Text(field), url);
        Before(url, site);
        Assert.Equal("{Binding Note, Converter={StaticResource StrToVis}}", (string?)Text("Note").Attribute("Visibility"));
        Assert.DoesNotContain(Page.Descendants(), e => e.Attribute("Width") is not null ||
            e.Attribute("TextTrimming") is not null || (string?)e.Attribute("TextWrapping") == "NoWrap" ||
            (string?)e.Attribute("Orientation") == "Horizontal");
    }
}
