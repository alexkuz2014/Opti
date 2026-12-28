using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Только структура страницы: без сборщиков, записи ETW и запуска команд.</summary>
public sealed class StutterActionLayoutTests
{
    private static readonly XElement Page = Load();
    private static readonly XElement Report = Page.Descendants().Single(e => e.Name.LocalName == "ScrollViewer");
    private static readonly XElement Footer = Page.Descendants().Single(e => (string?)e.Attribute("Style") == "{StaticResource ActionBar}");

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "StutterView.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("StutterView.xaml");
    }

    private static XElement Bound(string attr, string name) =>
        Page.Descendants().Single(e => (string?)e.Attribute(attr) == "{Binding " + name + "}");

    private static XElement Button(string name) => Bound("Command", name + "Command");
    private static void Before(XNode a, XNode b) => Assert.True(XNode.DocumentOrderComparer.Compare(a, b) < 0);
    private static string? Visibility(XElement e) => (string?)e.Attribute("Visibility");

    [Fact]
    public void NoSamplesStillAllowsAStopOrFailureExplanationWithoutInventingAnInterval()
    {
        var headline = Bound("Text", "Headline");
        var time = Bound("Text", "CaptureText");
        var sources = Bound("ItemsSource", "Sources");
        var next = Bound("Text", "NextStep");
        Assert.Equal("{Binding Headline, Converter={StaticResource StrToVis}}", Visibility(headline.Parent!));
        Assert.Equal("{Binding CaptureText, Converter={StaticResource StrToVis}}", Visibility(time));
        Assert.Equal("{Binding NextStep, Converter={StaticResource StrToVis}}", Visibility(next.Parent!.Parent!));
        Assert.Same(headline.Parent, sources.Parent);
        Assert.Same(sources.Parent, next.Parent.Parent!.Parent);
        Before(headline, time);
        Before(time, sources);
        Before(sources, next);
        var empty = sources.Descendants().Single(e => (string?)e.Attribute("Property") == "HasItems");
        Assert.Equal("False", (string?)empty.Attribute("Value"));
        var setter = Assert.Single(empty.Elements());
        Assert.Equal("CoverageHint", (string?)setter.Attribute("TargetName"));
        Assert.Equal("Collapsed", (string?)setter.Attribute("Value"));
        Assert.Single(sources.Descendants(), e => e.Name.LocalName == "ItemsPresenter");
    }

    [Fact]
    public void PartialSourcesStayReadableWithoutConflatingMissingValuesWithZeroOrBlame()
    {
        var sources = Bound("ItemsSource", "Sources");
        var caveat = sources.Descendants().Single(e => e.Attribute("Text")?.Value.Contains("не равен нулю") == true);
        Assert.Contains("не доказывает", (string?)caveat.Attribute("Text"));
        var badge = sources.Descendants().Single(e => (string?)e.Attribute("Text") == "неполные данные").Parent!;
        Assert.Equal("{Binding Incomplete, Converter={StaticResource BoolToVis}}", Visibility(badge));
        Assert.Equal("WrapPanel", badge.Parent!.Name.LocalName);
        Assert.Contains(badge.ElementsBeforeSelf(), e => (string?)e.Attribute("Text") == "{Binding Title}");
        var reading = Bound("Text", "Reading");
        var detail = Bound("Text", "Detail");
        Before(badge, reading);
        Before(reading, detail);
        Assert.Same(badge.Parent.Parent, reading.Parent);
        Assert.Same(reading.Parent, detail.Parent);
        Assert.DoesNotContain(sources.Descendants(), e => e.Attribute("Height") != null || e.Attribute("TextTrimming") != null);
    }

    [Fact]
    public void ExpandedEvidenceAndManualChecksComeBeforeTheWarningAndRerun()
    {
        var findings = Bound("ItemsSource", "Findings");
        Assert.Equal("{Binding HasFindings, Converter={StaticResource BoolToVis}}", Visibility(findings.Parent!));
        var details = findings.Descendants().Single(e => e.Name.LocalName == "Expander");
        Assert.Equal("True", (string?)details.Attribute("IsExpanded"));
        Assert.Equal("WrapPanel", Bound("Text", "SeverityText").Parent!.Parent!.Name.LocalName);
        var evidence = Bound("ItemsSource", "Evidence");
        var steps = Bound("ItemsSource", "ManualSteps");
        Before(evidence, Bound("Text", "Explanation"));
        Before(Bound("Text", "Explanation"), steps);
        foreach (var list in new[] { evidence, steps })
        {
            Assert.Contains(details, list.Ancestors());
            Assert.Contains(list.Descendants(), e => (string?)e.Attribute("Text") == "{Binding}" && (string?)e.Attribute("TextWrapping") == "Wrap");
        }
        var warning = Report.Descendants().Single(e => e.Attribute("Text")?.Value.Contains("исчезнут с экрана") == true);
        Before(steps, warning);
        Before(warning, Button("Start"));
        Assert.Equal("{Binding StartText}", (string?)Button("Start").Attribute("Content"));
        Assert.Contains("до повтора", (string?)Button("Start").Attribute("AutomationProperties.HelpText"));
    }

    [Fact]
    public void PinnedLegacyCommandsDoNotPresentThemselvesAsTheNewTargetRecorder()
    {
        var nativeLab = Assert.Single(Report.Descendants(), e => e.Name.LocalName == "AntiStutterLabPanel");
        var intro = Report.Descendants().Single(e => e.Attribute("Text")?.Value.StartsWith("Системный опрос показывает") == true);
        Before(intro, nativeLab);
        Assert.Contains("паузы тестового потока", (string?)intro.Attribute("Text"));
        Assert.Contains("При доступности отдельно записывается DPC/ISR", (string?)intro.Attribute("Text"));
        Assert.Contains("не запись кадров выбранной цели", (string?)intro.Attribute("Text"));

        var start = Button("Start");
        Assert.Equal("{Binding StartText}", (string?)start.Attribute("Content"));
        Assert.Contains(Footer, start.Ancestors());
        var help = (string?)start.Attribute("AutomationProperties.HelpText");
        Assert.Contains("системные счётчики", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("при доступности — отдельная запись DPC/ISR", help);
        Assert.Contains("Кадры выбранной цели и FPS не измеряются", help);
        var tooltip = (string?)start.Attribute("ToolTip");
        Assert.Contains("Системный опрос без замера FPS", tooltip);
        Assert.Contains("DPC/ISR при доступности", tooltip);
        Assert.Equal("Остановить системный опрос", (string?)Button("Cancel").Attribute("Content"));
        Assert.Equal("Доступность опроса", (string?)Button("CheckAvailability").Attribute("Content"));
    }

    [Fact]
    public void StopAndAvailabilityRemainPinnedAfterTheReportAndKeepTheirGuards()
    {
        Assert.Same(Report.Parent, Footer.Parent);
        Assert.Equal("1", (string?)Footer.Attribute("Grid.Row"));
        Assert.Equal("Disabled", (string?)Report.Attribute("HorizontalScrollBarVisibility"));
        Assert.Equal("Continue", (string?)Report.Attribute("KeyboardNavigation.TabNavigation"));
        Before(Report, Footer);
        var stop = Button("Cancel");
        var check = Button("CheckAvailability");
        var start = Button("Start");
        var progress = Bound("IsIndeterminate", "IsStopping");
        Assert.Equal("{Binding Progress, Mode=OneWay}", (string?)progress.Attribute("Value"));
        Assert.Equal("{Binding IsRunning, Converter={StaticResource BoolToVis}}", Visibility(stop));
        Assert.Equal(Visibility(progress), Visibility(stop));
        Assert.Equal("{Binding IsRunning, Converter={StaticResource InvBoolToVis}}", Visibility(start));
        Assert.Equal("{Binding IsAvailable, Converter={StaticResource InvBoolToVis}}", Visibility(check));
        var unavailable = Footer.Descendants().Single(e => e.Name.LocalName == "TextBlock" && Visibility(e) == Visibility(check));
        Before(unavailable, check);
        Before(Bound("Text", "Status"), stop);
        Assert.Contains(Footer, stop.Ancestors());
        Assert.Equal("WrapPanel", stop.Parent!.Name.LocalName);
        Assert.Same(stop.Parent, check.Parent);
        Assert.Same(stop.Parent, start.Parent);
        Assert.NotNull(stop.Attribute("FocusVisualStyle"));
        Assert.NotNull(check.Attribute("FocusVisualStyle"));
        Assert.DoesNotContain(Page.Descendants(), e => e.Attribute("IsDefault") != null || e.Attribute("IsCancel") != null);
        Assert.Same(start, Page.Descendants().Last(e => e.Name.LocalName == "Button"));
    }
}
