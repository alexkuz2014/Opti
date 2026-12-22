using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Доступность пояснений по разметке, без создания и открытия отчёта.</summary>
public sealed class CompareDisclosureFocusTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Page = Load();

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "CompareView.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("CompareView.xaml");
    }

    private static XElement Action(string command) =>
        Assert.Single(Page.Descendants(), e => (string?)e.Attribute("Command") == "{Binding " + command + "}");

    private static void BeforeGuardedAction(XElement note, XElement button)
    {
        Assert.Equal("TextBlock", note.Name.LocalName);
        Assert.Equal("{StaticResource ComparisonReading}", (string?)note.Attribute("Style"));
        Assert.True(XNode.DocumentOrderComparer.Compare(note, button) < 0);
        const string guarded = "{StaticResource ComparisonActions}";
        Assert.Contains(button.Ancestors(), e => (string?)e.Attribute("Style") == guarded);
        Assert.DoesNotContain(note.AncestorsAndSelf(), e => (string?)e.Attribute("Style") == guarded ||
            e.Attribute("IsEnabled") != null || e.Attribute("Command") != null || e.Attribute("KeyboardNavigation.IsTabStop") != null);
    }

    [Theory]
    [InlineData("CopyScope", "ExportRedactedHtmlCommand", "не анонимна")]
    [InlineData("FullScope", "ExportHtmlCommand", "имена, пути")]
    public void EachHtmlPrivacyNoticeIsReadableWithoutInvokingItsExport(string name, string command, string warning)
    {
        var note = Assert.Single(Page.Descendants(), e => (string?)e.Attribute(X + "Name") == name);
        var button = Action(command);
        BeforeGuardedAction(note, button);
        Assert.Contains(warning, (string?)note.Attribute("Text"));
        Assert.DoesNotContain(note.AncestorsAndSelf(), e => e.Attribute("Visibility") != null);
        Assert.Equal("{Binding ElementName=" + name + ", Path=Text}", (string?)button.Attribute("AutomationProperties.HelpText"));
    }

    [Fact]
    public void RawFrameNoticeUsesTheSameAvailabilityAsCsv()
    {
        var note = Assert.Single(Page.Descendants(), e => e.Attribute("Text")?.Value.StartsWith("CSV содержит") == true);
        var button = Action("ExportCsvCommand");
        BeforeGuardedAction(note, button);
        Assert.Contains("исключённые", (string?)note.Attribute("Text"));
        Assert.Equal("{Binding HasCsvFrames, Converter={StaticResource BoolToVis}}", (string?)note.Attribute("Visibility"));
        Assert.Equal(note.Attribute("Visibility")!.Value, (string?)button.Attribute("Visibility"));
    }
}
