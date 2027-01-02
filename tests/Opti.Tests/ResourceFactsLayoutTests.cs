using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Portable markup contracts for the shared read-only resource facts; not native WPF proof.</summary>
public sealed class ResourceFactsLayoutTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace V = "clr-namespace:Opti.App.Views";
    private static XElement Load(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", name + ".xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException(name);
    }
    private static string? Attr(XElement node, string key) => (string?)node.Attribute(key);
    private static void Before(XElement a, XElement b) => Assert.True(XNode.DocumentOrderComparer.Compare(a, b) < 0);

    [Fact]
    public void SharedFactsContainOnlyExplicitReadCommandsAndKeepOriginalScopeAndKeyboardAccess()
    {
        var page = Load("ResourceFactsView");
        Assert.Null(page.Attribute("DataContext"));
        Assert.DoesNotContain(page.DescendantsAndSelf(), node => node.Name.LocalName is "ScrollViewer" or "ComboBox" or "KeyBinding" or "DockPanel"
            || node.Attribute("Width") is not null || node.Attribute("Height") is not null || node.Attribute("TabIndex") is not null
            || node.Attribute("TextTrimming") is not null);
        var sample = Assert.Single(page.Descendants(V + "ResourceSampleStatus"));
        Assert.Null(sample.Attribute("DataContext"));
        var style = Assert.Single(page.Descendants(), e => (string?)e.Attribute(X + "Key") == "ResourceReading");
        var setters = style.Elements().ToDictionary(e => Attr(e,"Property")!, e=>Attr(e,"Value"));
        Assert.Equal("True", setters["Focusable"]);
        Assert.Equal("True", setters["KeyboardNavigation.IsTabStop"]);
        Assert.Equal("Wrap", setters["TextWrapping"]);
        Assert.Equal("{StaticResource FocusRing}", setters["FocusVisualStyle"]);
        Assert.Equal("Polite", setters["AutomationProperties.LiveSetting"]);
        foreach (var (id, summary, scope, command, actionId) in new[]
        {
            ("ResourceCpu", "CpuSummary", "CpuScope", "RefreshCpuTopologyCommand", "ResourcesRefreshCpuTopology"),
            ("ResourceMemory", "MemorySummary", "MemoryScope", "RefreshMemoryCommand", "ResourcesRefreshMemory"),
        })
        {
            var section = Assert.Single(page.Descendants(), e => Attr(e,"AutomationProperties.AutomationId") == id);
            var heading = Assert.Single(section.Descendants(), e => Attr(e,"AutomationProperties.HeadingLevel") == "Level2");
            var reading = Assert.Single(section.Descendants(), e => Attr(e,"Style") == "{StaticResource ResourceReading}" &&
                Attr(e,"Text")?.StartsWith("{Binding " + summary + ", Mode=OneWay", StringComparison.Ordinal) == true);
            var note = Assert.Single(section.Descendants(), e => (string?)e.Attribute(X+"Name") == scope);
            var action = Assert.Single(section.Descendants(), e=>Attr(e,"Command") == "{Binding " + command + "}");
            Assert.Contains("FallbackValue='Нет", Attr(reading,"Text"));
            Assert.Contains("TargetNullValue='Нет", Attr(reading,"Text"));
            Assert.Equal("{Binding ElementName=" + scope + ", Path=Text}", Attr(reading,"AutomationProperties.HelpText"));
            Assert.False(string.IsNullOrWhiteSpace(Attr(note,"Text")));
            Assert.Equal(actionId, Attr(action,"AutomationProperties.AutomationId"));
            Assert.Contains("Никаких изменений", Attr(action,"AutomationProperties.HelpText"));
            Assert.Equal("40", Attr(action,"MinHeight"));
            Assert.Equal("{StaticResource FocusRing}", Attr(action,"FocusVisualStyle"));
            Assert.Contains(action.Descendants(), e => Attr(e,"TextWrapping") == "Wrap");
            Assert.Contains(action.Descendants(), e => Attr(e,"Property") == "Command" && Attr(e,"Value") == "{x:Null}"
                && e.Descendants().Any(v=>Attr(v,"Property") == "IsEnabled" && Attr(v,"Value") == "False"));
            Before(sample, section); Before(heading, reading); Before(reading,note); Before(note,action);
            Assert.All(reading.AncestorsAndSelf(), e=>{ Assert.Null(e.Attribute("Visibility")); Assert.Null(e.Attribute("IsEnabled")); });
        }
        Assert.Equal(2, page.Descendants().Count(e=>e.Attribute("Command") is not null));
    }

    [Fact]
    public void AnalysisBindsTheSameResourceModelInOneCollapsedFactsSection()
    {
        var page = Load("AnalysisView");
        var facts = Assert.Single(page.Descendants(V + "ResourceFactsView"));
        Assert.Equal("{Binding Main.Resources}", Attr(facts,"DataContext"));
        var disclosure = Assert.Single(facts.Ancestors(), e=>Attr(e,"AutomationProperties.AutomationId") == "AnalysisResourceFacts");
        Assert.Equal("StackPanel", disclosure.Name.LocalName);
        var details = Assert.Single(disclosure.Ancestors(), e => Attr(e,"AutomationProperties.AutomationId") == "AnalysisDetails");
        Assert.Equal("Expander", details.Name.LocalName);
        Assert.Equal("False", Attr(details,"IsExpanded"));
        Assert.Equal("{Binding Main.Resources.ShowColdResourceFacts, Converter={StaticResource InvBoolToVis}, FallbackValue=Collapsed}", Attr(disclosure,"Visibility"));
        Assert.Single(facts.Ancestors(), e=>e.Name.LocalName == "ScrollViewer");
        Assert.DoesNotContain(disclosure.Descendants(), e=>e.Attribute("Command") is not null);
    }
}
