using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Проверяем доступность причины блокировки по разметке, не запуская WPF.</summary>
public sealed class AutoSetupNoticeAccessTests
{
    private static readonly XElement View = Load();

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "AutoSetupView.xaml");
            if (File.Exists(file)) return XElement.Load(file);
        }
        throw new FileNotFoundException("AutoSetupView.xaml");
    }

    private static XElement Bound(string attribute, string field) =>
        Assert.Single(View.Descendants(), e => e.Attribute(attribute)?.Value == "{Binding " + field + "}");

    [Fact]
    public void BlockReasonIsATabStopOnlyWhenPresentOutsideDisabledEditors()
    {
        var reason = Bound("Text", "Notice");
        var banner = Assert.Single(reason.Ancestors(), e => e.Attribute("Style")?.Value == "{StaticResource Callout}");
        Assert.Equal("{Binding Notice, Converter={StaticResource StrToVis}}", banner.Attribute("Visibility")?.Value);
        Assert.Contains(banner.Descendants(), e => e.Attribute("AutomationProperties.HeadingLevel") is not null);
        Assert.DoesNotContain(reason.AncestorsAndSelf(), e => e.Attribute("IsEnabled") is not null);
        Assert.Equal("True", reason.Attribute("Focusable")?.Value);
        Assert.Equal("True", reason.Attribute("KeyboardNavigation.IsTabStop")?.Value);
        Assert.Equal("{StaticResource FocusRing}", reason.Attribute("FocusVisualStyle")?.Value);
        Assert.Equal("Wrap", reason.Attribute("TextWrapping")?.Value);
        Assert.Equal("Polite", reason.Attribute("AutomationProperties.LiveSetting")?.Value);
        Assert.True(XNode.DocumentOrderComparer.Compare(banner, Bound("Text", "PlanText")) < 0);
        Assert.DoesNotContain(banner.DescendantsAndSelf(), e => e.Attribute("Command") is not null);
    }

    [Fact]
    public void ModeSelectionAndStartExposeTheSameReasonWithoutReplacingConsent()
    {
        var modes = Bound("ItemsSource", "Levels");
        var start = Bound("Command", "StartCommand");
        Assert.Equal("{Binding Notice}", modes.Attribute("AutomationProperties.ItemStatus")?.Value);
        Assert.Equal("{Binding Notice}", start.Attribute("AutomationProperties.ItemStatus")?.Value);
        Assert.Equal("{Binding SelectedLevel}", modes.Attribute("SelectedItem")?.Value);
        Assert.Equal("{Binding StartHint}", start.Attribute("AutomationProperties.HelpText")?.Value);
        Assert.Null(start.Attribute("IsEnabled")); // CanExecute remains the gate.
    }
}
