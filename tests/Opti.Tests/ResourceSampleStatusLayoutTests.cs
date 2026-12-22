using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Portable disclosure contracts; does not run WPF, UI Automation, or any Windows resource operations.</summary>
public sealed class ResourceSampleStatusLayoutTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Status = Read("Views", "ResourceSampleStatus.xaml");

    private static XElement Read(params string[] parts)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine([dir.FullName, "src", "Opti.App", .. parts]);
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException(Path.Combine(parts));
    }

    private static XElement Node(XElement scope, XName attribute, string value) =>
        Assert.Single(scope.Descendants(), x => (string?)x.Attribute(attribute) == value);

    [Fact]
    public void TheSameSnapshotStatusIsReadableWithoutOpeningAnything()
    {
        var summary = Node(Status, "AutomationProperties.AutomationId", "ResourceSnapshotSummary");
        var heading = Node(Status, X + "Name", "SnapshotHeading");
        var text = (string)summary.Attribute("Text")!;
        Assert.StartsWith("{Binding SnapshotSummary, Mode=OneWay,", text);
        Assert.Contains("FallbackValue='Сведения о замере недоступны.'", text);
        Assert.Contains("TargetNullValue='Сведения о замере недоступны.'", text);
        Assert.Null(summary.Attribute("AutomationProperties.LabeledBy"));
        Assert.Equal("Polite", (string?)summary.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("Последний снимок", (string?)heading.Attribute("Text"));
        Assert.Single(Status.Descendants().Attributes("Text").Where(a => a.Value.Contains("Binding SnapshotSummary")));
        Assert.DoesNotContain(summary.AncestorsAndSelf(), e =>
            e.Attribute("IsEnabled") is not null || e.Attribute("Visibility") is not null || e.Name.LocalName == "Expander");
        Assert.True(XNode.DocumentOrderComparer.Compare(heading, summary) < 0);
    }

    [Fact]
    public void DisclosureDistinguishesGroupedCoresPhysicalAndCommittedMemoryAndEfficiency()
    {
        var explain = Assert.Single(Status.Descendants(), x => x.Name.LocalName == "Expander");
        Assert.Equal("False", (string?)explain.Attribute("IsExpanded"));
        Assert.Equal("Как читать показатели ресурсов", (string?)explain.Attribute("AutomationProperties.Name"));
        static string Detail(XElement e, string label) =>
            (string)Node(e, X + "Name", label).ElementsAfterSelf().First().Attribute("Text")!;
        Assert.Contains("номером группы Windows", Detail(explain, "GroupsHeading"));
        Assert.Contains("физическое ядро", Detail(explain, "GroupsHeading"));
        Assert.Contains("standby", Detail(explain, "MemoryHeading"));
        Assert.Contains("не равна занятой физической ОЗУ", Detail(explain, "MemoryHeading"));
        Assert.Contains("может включать общие страницы", Detail(explain, "MemoryHeading"));
        Assert.Contains("EcoQoS) не приостанавливает", Detail(explain, "BackgroundHeading"));
    }

    [Fact]
    public void KeyboardCanReadStatusAndExplanationsWithoutAnyResourceCommand()
    {
        var reading = Node(Status, X + "Key", "ResourceStatusReading");
        Assert.Equal("{StaticResource Body}", (string?)reading.Attribute("BasedOn"));
        foreach (var (property, value) in new[]
        {
            ("Focusable", "True"), ("KeyboardNavigation.IsTabStop", "True"),
            ("FocusVisualStyle", "{StaticResource FocusRing}"), ("TextWrapping", "Wrap"),
            ("AutomationProperties.Name", "{Binding Text, RelativeSource={RelativeSource Self}}")
        })
            Assert.Equal(value, (string?)Node(reading, "Property", property).Attribute("Value"));

        var readingStops = Status.Descendants().Where(e => (string?)e.Attribute("Style") == "{StaticResource ResourceStatusReading}").ToArray();
        Assert.Equal(4, readingStops.Length);
        Assert.DoesNotContain(readingStops, e => e.Attribute("IsEnabled") is not null || e.Attribute("IsTabStop") is not null);
        Assert.DoesNotContain(Status.DescendantsAndSelf(), e =>
            e.Name.LocalName is "Button" or "ToggleButton" or "CheckBox" or "Hyperlink" or "KeyBinding" or "MouseBinding" or "ProgressBar"
            || e.Attributes().Any(a => a.Name.LocalName is "Command" or "Click" or "IsDefault" or "Loaded" or "IsChecked"));
        foreach (var key in new[] { "Body", "Strong", "FocusRing", "Card" })
            Assert.Single(Read("App.xaml").Descendants(), e => (string?)e.Attribute(X + "Key") == key);
    }
}
