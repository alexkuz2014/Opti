using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Структура формы замера. Тесты не создают драйверы захвата и не запускают игру.</summary>
public sealed class MeasureActionLayoutTests
{
    private static readonly XElement Page = Load();
    private static readonly XElement Report = Page.Descendants().Single(e => e.Name.LocalName == "ScrollViewer");
    private static readonly XElement Footer = Page.Descendants().Single(e => (string?)e.Attribute("Style") == "{StaticResource ActionBar}");

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "MeasureView.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("MeasureView.xaml");
    }

    private static XElement Bound(string attr, string name) =>
        Page.Descendants().Single(e => (string?)e.Attribute(attr) == "{Binding " + name + "}");

    private static XElement Action(string name) => Bound("Command", name + "Command");
    private static string? Visibility(XElement e) => (string?)e.Attribute("Visibility");
    private static void Before(XNode a, XNode b) => Assert.True(XNode.DocumentOrderComparer.Compare(a, b) < 0);

    [Fact]
    public void BaselineAndTimingWarningAreNotEditableOrAnAlternativeToTheNewRecording()
    {
        var baseline = Bound("Text", "BaselineText");
        var warning = Bound("Text", "BaselineTimingText");
        var section = baseline.Parent!.Parent!;
        Assert.Equal("{Binding BaselineText, Converter={StaticResource StrToVis}}", Visibility(section));
        Assert.Contains(section, warning.Ancestors());
        Assert.Contains(warning.ElementsBeforeSelf(), e => Visibility(e) == "{Binding HasTimingWarning, Converter={StaticResource BoolToVis}}");
        Assert.DoesNotContain(section.Descendants(), e => e.Attribute("Command") != null || e.Name.LocalName == "TextBox");
        var modes = Bound("ItemsSource", "Modes");
        var note = modes.ElementsBeforeSelf().Single(e => e.Attribute("Text")?.Value.Contains("CSV") == true);
        Assert.Contains("не начнётся", (string?)note.Attribute("Text"));
        Before(section, note);
        Before(modes, Action("Start"));
    }

    [Fact]
    public void NarrowKeyboardChoicesRetainSourceAvailabilityAndSeparateTimingGuards()
    {
        var modes = Bound("SelectedItem", "SelectedMode");
        Assert.Equal("{Binding ModeEditable}", (string?)modes.Attribute("IsEnabled"));
        Assert.Equal("Once", (string?)modes.Attribute("KeyboardNavigation.TabNavigation"));
        Assert.Contains(modes.Descendants(), e => e.Name.LocalName == "UniformGrid" && (string?)e.Attribute("Rows") == "1");
        Assert.DoesNotContain(modes.Descendants(), e => e.Attribute("Width") != null);
        Assert.Contains(modes, Bound("IsEnabled", "Available").Ancestors());
        Assert.Contains(modes.Descendants(), e => Visibility(e) == "{Binding Available, Converter={StaticResource InvBoolToVis}}");
        foreach (var field in new[] { "ProcessName", "RunsText", "DurationText", "WarmupText" })
        {
            var input = Bound("Text", field + ", UpdateSourceTrigger=PropertyChanged");
            var editable = field is "ProcessName" or "RunsText" ? "ModeEditable" : "TimingEditable";
            Assert.Equal("{Binding " + editable + "}", (string?)input.Attribute("IsEnabled"));
            var shown = field == "ProcessName" ? "IsGameMode" : "ShowAdvanced";
            Assert.Contains(input.Ancestors(), e => Visibility(e) == "{Binding " + shown + ", Converter={StaticResource BoolToVis}}");
            Assert.NotNull(input.Attribute("FocusVisualStyle"));
        }
    }

    [Fact]
    public void LatestFramesHaveTheirOwnSourceUnitsAndAreNotSeriesAverages()
    {
        var status = Bound("Text", "Status").Parent!.Parent!;
        Assert.Equal("{Binding Status, Converter={StaticResource StrToVis}}", Visibility(status));
        Assert.Contains(status, Bound("Value", "Progress").Ancestors());
        Assert.Contains(status, Bound("Text", "LiveFps").Ancestors());
        var chart = Bound("Primary", "LiveFrameTimes");
        Assert.Equal("{Binding IsGameMode, Converter={StaticResource BoolToVis}}", Visibility(chart.Parent!));
        Assert.Contains(status.Descendants(), e => e.Attribute("Text")?.Value.Contains("не среднее по серии") == true);
        Assert.Contains(chart.ElementsAfterSelf(), e => e.Attribute("Text")?.Value.Contains("в мс") == true);
        var escape = status.Descendants().Single(e => e.Attribute("Text")?.Value.Contains("Esc") == true);
        Assert.Equal("{Binding IsRunning, Converter={StaticResource BoolToVis}}", Visibility(escape.Parent!));
        Assert.Equal("{Binding IsGameMode, Converter={StaticResource InvBoolToVis}}", Visibility(escape));
        Before(status, Bound("ItemsSource", "Completed"));
    }

    [Fact]
    public void CompletedRunWarningsPrecedeRemovalOfOnlyThatRun()
    {
        var runs = Bound("ItemsSource", "Completed");
        var warning = Bound("Text", "Warning");
        var remove = runs.Descendants().Single(e => e.Name.LocalName == "Button");
        Assert.Contains(runs.Descendants(), e => e.Attribute("Text")?.Value.Contains("два надёжных прогона") == true);
        Assert.Contains(runs.Descendants(), e => e.Name.LocalName == "ItemsPresenter");
        Before(Bound("Text", "Text"), warning);
        Before(warning, remove);
        Assert.Equal("Wrap", (string?)warning.Attribute("TextWrapping"));
        Assert.Equal("{Binding Warning, Converter={StaticResource StrToVis}}", Visibility(warning));
        Assert.StartsWith("{Binding DataContext.RemoveRunCommand,", (string?)remove.Attribute("Command"));
        Assert.Equal("{Binding}", (string?)remove.Attribute("CommandParameter"));
        Assert.StartsWith("{Binding Label,", (string?)remove.Attribute("AutomationProperties.Name"));
        Assert.NotNull(remove.Attribute("FocusVisualStyle"));
    }

    [Fact]
    public void PinnedEstimateBeforeControlsKeepsStopSkipAndFinishDistinct()
    {
        Assert.Same(Report.Parent, Footer.Parent);
        Assert.Equal("Disabled", (string?)Report.Attribute("HorizontalScrollBarVisibility"));
        Assert.Equal("Continue", (string?)Report.Attribute("KeyboardNavigation.TabNavigation"));
        Assert.Equal("1", (string?)Footer.Attribute("Grid.Row"));
        Before(Report, Footer);
        var estimate = Bound("Text", "EstimateText");
        Assert.Contains(Footer, estimate.Ancestors());
        Assert.Equal("Polite", (string?)estimate.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("Wrap", (string?)estimate.Attribute("TextWrapping"));
        var controls = Action("Cancel").Parent!;
        Before(estimate, controls);
        Assert.Equal("WrapPanel", controls.Name.LocalName);
        Assert.Equal("{Binding IsRunning, Converter={StaticResource BoolToVis}}", Visibility(Action("Cancel")));
        Assert.Equal("{Binding SeriesReady, Converter={StaticResource InvBoolToVis}}", Visibility(Action("Start")));
        Assert.Equal("{Binding SeriesReady, Converter={StaticResource BoolToVis}}", Visibility(Action("Finish")));
        Assert.Equal("{Binding CanSkip, Converter={StaticResource BoolToVis}}", Visibility(Action("Skip")));
        foreach (var name in new[] { "Start", "Finish", "Skip" })
        {
            Assert.Same(controls, Action(name).Parent);
            Assert.Same(Action(name), Bound("Content", name + "Text"));
        }
        Assert.Contains("Без исходной серии", (string?)Action("Skip").Attribute("AutomationProperties.HelpText"));
        Assert.DoesNotContain(Page.Descendants(), e => e.Attribute("IsDefault") != null || e.Attribute("IsCancel") != null);
    }
}
