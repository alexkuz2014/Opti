using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Порядок чтения статусов на главной без запуска проверки, теста и настройки ПК.</summary>
public sealed class HomeHeroReadingTests
{
    private static readonly XElement Page = Load();

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "HomeView.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("HomeView.xaml");
    }

    private static XElement Bound(string attr, string name) =>
        Page.Descendants().Single(e => (string?)e.Attribute(attr) == "{Binding " + name + "}");

    private static XElement Action(string name) => Bound("Command", name + "Command");
    private static XElement Caption(string prefix) =>
        Page.Descendants().Single(e => e.Attribute("Text")?.Value.StartsWith(prefix, StringComparison.Ordinal) == true);

    private static void Before(XNode a, XNode b) => Assert.True(XNode.DocumentOrderComparer.Compare(a, b) < 0);

    [Fact]
    public void RecoveryAndLocalResultReadBeforeTheirOwnActionsAndAnyNewLaunch()
    {
        var issue = Bound("Text", "HistoryIssue");
        var open = Page.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "OpenHistoryRecovery");
        var retry = Action("RecheckHistory");
        var resume = Action("ContinueSession");
        var status = Bound("Text", "OpenSessionText");
        var heading = Bound("Text", "OpenSessionTitle");
        Assert.Equal("Level2", (string?)heading.Attribute("AutomationProperties.HeadingLevel"));
        Before(issue, open);
        Before(issue, retry);
        Before(heading, status);
        Before(status, resume);
        Assert.Equal("Polite", (string?)status.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("Wrap", (string?)status.Attribute("TextWrapping"));
        Assert.Equal("StackPanel", status.Parent!.Name.LocalName);
        Assert.Equal("WrapPanel", resume.Parent!.Name.LocalName);
        Assert.Same(status.Parent, resume.Parent.Parent);
        Assert.Equal("{Binding OpenSessionText}", (string?)resume.Attribute("AutomationProperties.HelpText"));
        Assert.Contains(resume.ElementsAfterSelf(), e => (string?)e.Attribute("Visibility") == "{Binding OfferHistory, Converter={StaticResource BoolToVis}}");
        foreach (var action in new[] { open, retry, resume })
        {
            Assert.NotNull(action.Attribute("FocusVisualStyle"));
            Before(action, Caption("В один клик"));
        }
    }

    [Fact]
    public void OneClickAndReadOnlyConsequencesPrecedeTheirButtonsWithoutTimingPromises()
    {
        var launch = Action("Maximum");
        var check = Action("Analyze");
        var intro = Caption("В один клик");
        var test = Caption("3D-тест:");
        var hero = launch.Ancestors().Single(e => (string?)e.Attribute("Visibility") == "{Binding CanStartNewSession, Converter={StaticResource BoolToVis}}");
        Assert.Contains(hero, intro.Ancestors());
        Assert.Contains(hero, test.Ancestors());
        Assert.Contains("без дополнительного подтверждения", (string?)intro.Attribute("Text"));
        Assert.Contains("не к FPS в игре", (string?)test.Attribute("Text"));
        Assert.DoesNotMatch(@"\d+\s*(с\b|сек|мин)", test.Attribute("Text")!.Value);
        Assert.Contains("без 3D-теста", (string?)check.Attribute("AutomationProperties.HelpText"));
        Before(intro, launch);
        foreach (var (button, caption) in new[] { (launch, Caption("Проверка и применение")), (check, Caption("Отчёт без изменения")) })
        {
            Assert.Same(button.Parent, caption.Parent);
            Assert.Equal("Wrap", (string?)caption.Attribute("TextWrapping"));
            Before(caption, button);
        }
    }

    [Fact]
    public void ProgressAndItsUnknownStateHaveTheirOwnRowBeforeCancel()
    {
        var step = Bound("Text", "ProgressText");
        var bar = Bound("IsIndeterminate", "ProgressUnknown, Mode=OneWay");
        var cancel = Action("CancelAnalysis");
        Assert.Equal("{Binding ProgressValue, Mode=OneWay}", (string?)bar.Attribute("Value"));
        Assert.Equal("{Binding ProgressMax, Mode=OneWay}", (string?)bar.Attribute("Maximum"));
        Assert.Equal("Wrap", (string?)step.Attribute("TextWrapping"));
        Assert.Equal("Top", (string?)step.Parent!.Attribute("DockPanel.Dock"));
        Assert.Same(step.Parent, bar.Parent);
        Assert.Same(bar.Parent!.Parent, cancel.Parent);
        Before(step, bar);
        Before(bar, cancel);
        Assert.Equal("{Binding ProgressText}", (string?)cancel.Attribute("AutomationProperties.HelpText"));
    }

    [Fact]
    public void DiagnosticHintAndDriftWarningRemainWholeAndDistinctFromTheTest()
    {
        var hint = Bound("Text", "LastAnalysisHint");
        var drift = Bound("Text", "DriftText");
        var restore = Action("RestoreDrift");
        var report = Action("OpenLastReport");
        var card = hint.Ancestors().First(e => e.Name.LocalName == "Border");
        Assert.Contains(card, report.Ancestors());
        Assert.Equal("1", (string?)hint.Parent!.Attribute("Grid.Row"));
        Assert.Equal("2", (string?)report.Attribute("Grid.Row"));
        Assert.Equal("{Binding LastAnalysisHint}", (string?)report.Attribute("AutomationProperties.HelpText"));
        Before(hint, report);
        Assert.DoesNotContain(Action("ContinueSession"), hint.Ancestors());
        Assert.Contains("не откат", (string?)restore.Attribute("AutomationProperties.HelpText"));
        Assert.Equal("Polite", (string?)drift.Attribute("AutomationProperties.LiveSetting"));
        Before(drift, restore);
        foreach (var text in new[] { hint, drift, Bound("Text", "OpenSessionText") })
        {
            Assert.Equal("Wrap", (string?)text.Attribute("TextWrapping"));
            Assert.DoesNotContain(text.AncestorsAndSelf(), e => e.Attribute("TextTrimming") != null ||
                e.Attribute("MaxHeight") != null || e.Attribute("Height") != null);
        }
    }
}
