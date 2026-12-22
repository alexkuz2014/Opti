using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Контракт разметки автоплана, без старта теста или применения настроек.</summary>
public sealed class AutoSetupActionLayoutTests
{
    private static readonly XDocument View = Load();

    private static XDocument Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "AutoSetupView.xaml");
            if (File.Exists(path)) return XDocument.Load(path);
        }
        throw new FileNotFoundException("AutoSetupView.xaml");
    }

    private static XElement Bound(string attribute, string name) =>
        View.Descendants().Single(e => e.Attribute(attribute)?.Value == "{Binding " + name + "}");

    [Fact]
    public void TwoOrThreeModesShareTheRowWithoutFixedWidthOrSeparateTabStops()
    {
        var modes = Bound("ItemsSource", "Levels");
        Assert.Equal("{Binding SelectedLevel}", modes.Attribute("SelectedItem")?.Value);
        Assert.Equal("Title", modes.Attribute("TextSearch.TextPath")?.Value);
        Assert.Equal("Once", modes.Attribute("KeyboardNavigation.TabNavigation")?.Value);
        var grid = modes.Descendants().Single(e => e.Name.LocalName == "UniformGrid");
        Assert.Equal("1", grid.Attribute("Rows")?.Value);
        Assert.Null(grid.Attribute("Columns"));
        Assert.DoesNotContain(modes.Descendants(), e => e.Attribute("Width") is not null || e.Attribute("TextTrimming") is not null);
        Assert.Contains(modes, Bound("Text", "Description").Ancestors());
    }

    [Theory]
    [InlineData("Runs", "1", "10")]
    [InlineData("Duration", "10", "300")]
    public void FullWidthSlidersKeepTheOriginalUnitsAndAvailability(string field, string min, string max)
    {
        var slider = Bound("Value", field);
        Assert.Equal("Slider", slider.Name.LocalName);
        Assert.Equal(min, slider.Attribute("Minimum")?.Value);
        Assert.Equal(max, slider.Attribute("Maximum")?.Value);
        Assert.Equal("1", slider.Attribute("TickFrequency")?.Value);
        Assert.Equal("True", slider.Attribute("IsSnapToTickEnabled")?.Value);
        Assert.NotNull(slider.Attribute("FocusVisualStyle"));
        Assert.Equal("StackPanel", slider.Parent!.Name.LocalName);
        Assert.Contains(slider.ElementsBeforeSelf().Descendants(), e => e.Attribute("Text")?.Value == "{Binding " + field + ", Mode=OneWay}");
        foreach (var gate in new[] { "ShowTestSettings", "ShowAdvanced" })
            Assert.Contains(slider.Ancestors(), e => e.Attribute("Visibility")?.Value == "{Binding " + gate + ", Converter={StaticResource BoolToVis}}");
    }

    [Fact]
    public void EveryGroupUsesTheCurrentCheckAndRetainsTheWarnings()
    {
        var edit = Bound("IsEnabled", "CanEdit");
        foreach (var name in new[] { "ImmediateFixes", "RestartFixes", "OptionalFixes" })
        {
            var group = Bound("ItemsSource", name);
            Assert.Contains(edit, group.Ancestors());
            Assert.Equal("{StaticResource SetupFixCard}", group.Attribute("ItemTemplate")?.Value);
            Assert.NotNull(group.Attribute("AutomationProperties.Name"));
        }
        var choice = Bound("IsChecked", "IsSelected");
        Assert.NotNull(choice.Attribute("FocusVisualStyle"));
        var template = choice.Ancestors().Single(e => e.Name.LocalName == "DataTemplate");
        var nameKey = XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml");
        var trigger = template.Descendants().Single(e => e.Attribute("SourceName")?.Value == choice.Attribute(nameKey)!.Value);
        Assert.Equal("IsChecked", trigger.Attribute("Property")?.Value);
        Assert.Contains(trigger.Elements(), e => e.Attribute("Property")?.Value == "Text" && e.Attribute("Value")?.Value == "Выбрано");
        Assert.Contains(template, Bound("ItemsSource", "Notes").Ancestors());
        Assert.Contains(template, Bound("Text", "RiskText").Ancestors());
        Assert.Equal("{Binding ShowEvidence, Converter={StaticResource BoolToVis}}", Bound("Text", "EvidenceText").Attribute("Visibility")?.Value);
        Assert.Contains(template.Descendants(), e => e.Attribute("Visibility")?.Value == "{Binding RequiresReboot, Converter={StaticResource BoolToVis}}");
    }

    [Fact]
    public void LiveTimingOrNoTestCaveatAndConsentHintStayAheadOfTheFinalCommand()
    {
        var start = Bound("Command", "StartCommand");
        var back = Bound("Command", "BackCommand");
        var bar = start.Ancestors().Single(e => e.Attribute("Style")?.Value == "{StaticResource ActionBar}");
        Assert.DoesNotContain(bar.Ancestors(), e => e.Name.LocalName == "ScrollViewer");
        Assert.True(XNode.DocumentOrderComparer.Compare(Bound("ItemsSource", "OptionalFixes"), bar) < 0);
        Assert.True(XNode.DocumentOrderComparer.Compare(back, start) < 0);
        Assert.Equal("{Binding StartText}", start.Attribute("Content")?.Value);
        Assert.Equal("{Binding StartHint}", start.Attribute("AutomationProperties.HelpText")?.Value);
        Assert.Contains(bar, Bound("Text", "Notice").Ancestors());
        foreach (var field in new[] { "PlanText", "TestText", "StartHint" })
        {
            var copy = Bound("Text", field);
            Assert.Contains(bar, copy.Ancestors());
            Assert.DoesNotContain(copy.AncestorsAndSelf(), e => e.Attribute("Visibility") is not null);
            Assert.True(XNode.DocumentOrderComparer.Compare(copy, back) < 0);
        }
        Assert.Equal("Polite", Bound("Text", "TestText").Attribute("AutomationProperties.LiveSetting")?.Value);
        Assert.DoesNotContain(View.Descendants(), e => e.Attribute("IsDefault")?.Value == "True" || e.Name.LocalName == "KeyBinding");
    }
}
