using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Source contracts only. Actual Windows size, focus, Narrator and theme behavior require native acceptance.</summary>
public sealed class QuietMonitorLayoutTests
{
    private static XElement Load(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.App", relative);
            if (File.Exists(file)) return XElement.Load(file);
        }
        throw new FileNotFoundException(relative);
    }

    private static XElement Id(XElement root, string id) =>
        Assert.Single(root.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == id);

    private static void Before(XElement first, XElement second) =>
        Assert.True(XNode.DocumentOrderComparer.Compare(first, second) < 0);

    [Fact]
    public void TheQuickMonitorIsFirstAndTheLongMonitorRequiresAnExplicitDuration()
    {
        var home = Load("Views/HomeView.xaml");
        var primary = Id(home, "StartQuickMonitor");
        var background = Id(home, "BackgroundMonitorOptions");
        var duration = Id(home, "BackgroundDuration");
        var startLong = Id(home, "StartBackgroundMonitor");
        Assert.Equal("{Binding Main.QuickMonitor.StartQuickCommand}", (string?)primary.Attribute("Command"));
        Assert.Equal("{Binding Main.QuickMonitor.CanStart}", (string?)primary.Attribute("IsEnabled"));
        Assert.Contains("5 минут", (string?)Id(home, "QuickMonitorScope").Attribute("Text"));
        Assert.Contains("проверка настроек, если доступна", (string?)Id(home, "QuickMonitorScope").Attribute("Text"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var next = Assert.Single(home.Descendants(), e => (string?)e.Attribute(x + "Key") == "HomeNextObservationButton");
        Assert.Contains("без сетевых тестов", (string?)Assert.Single(next.Elements(), e => (string?)e.Attribute("Property") == "AutomationProperties.HelpText").Attribute("Value"));
        Assert.Contains("Available", (string?)primary.Attribute("Visibility"));
        Assert.Contains(primary.Ancestors(), e => (string?)e.Attribute("Visibility") == "{Binding IsIdle, Converter={StaticResource BoolToVis}}");
        Assert.Equal("False", (string?)background.Attribute("IsExpanded"));
        Assert.Contains("Available", (string?)background.Attribute("Visibility"));
        var unavailable = Id(home, "QuickMonitorUnavailable");
        Assert.Contains("InvBoolToVis", (string?)unavailable.Attribute("Visibility"));
        Assert.Contains("Available", (string?)unavailable.Attribute("Visibility"));
        Assert.Contains("Наблюдение недоступно", (string?)unavailable.Attribute("Text"));
        Before(unavailable, primary);
        Assert.Contains(background, duration.Ancestors());
        Assert.Contains(background, startLong.Ancestors());
        Assert.Equal("{Binding Main.QuickMonitor.BackgroundMinutes}", (string?)duration.Attribute("ItemsSource"));
        Assert.Equal("{Binding Main.QuickMonitor.SelectedBackgroundMinutes, Mode=TwoWay}", (string?)duration.Attribute("SelectedItem"));
        Assert.Null(duration.Attribute("SelectedIndex"));
        Assert.Null(duration.Attribute("SelectionChanged"));
        Assert.Equal("{Binding Main.QuickMonitor.StartBackgroundCommand}", (string?)startLong.Attribute("Command"));
        Before(primary, duration);
        Before(duration, startLong);
        Before(Id(home, "ResumeSession"), primary);
        Before(primary, Id(home, "HomeResultLinks"));
        Assert.DoesNotContain(new[] { primary, startLong }, button => button.Attribute("IsDefault") is not null);
    }

    [Fact]
    public void GlobalProgressAndStopAreNotInsideAnyPageAndOnlyMeaningfulStatusIsAnnounced()
    {
        var shell = Load("MainWindow.xaml");
        var global = Id(shell, "GlobalMonitorStatus");
        var page = Id(shell, "CurrentPage");
        var stop = Id(shell, "StopMonitor");
        var result = Id(shell, "OpenMonitorResult");
        Before(global, page);
        Assert.DoesNotContain(page, stop.Ancestors());
        Assert.Equal("{Binding QuickMonitor.StopCommand}", (string?)stop.Attribute("Command"));
        Assert.Equal("{StaticResource FocusRing}", (string?)stop.Attribute("FocusVisualStyle"));
        var progress = Assert.Single(global.Descendants(), e => e.Name.LocalName == "ProgressBar");
        Assert.Equal("{Binding QuickMonitor.ProgressPercent, Mode=OneWay}", (string?)progress.Attribute("Value"));
        var remaining = Assert.Single(global.Descendants(), e => (string?)e.Attribute("Text") == "{Binding QuickMonitor.RemainingText}");
        Assert.Null(remaining.Attribute("AutomationProperties.LiveSetting"));
        var timeGate = Assert.Single(progress.Ancestors(), e => ((string?)e.Attribute("Visibility"))?.StartsWith("{Binding QuickMonitor.RemainingText,") == true);
        Assert.Contains(timeGate.Ancestors(), e => ((string?)e.Attribute("Visibility"))?.StartsWith("{Binding QuickMonitor.IsStopping,") == true &&
            ((string?)e.Attribute("Visibility"))?.Contains("InvBoolToVis") == true);
        Assert.DoesNotContain(timeGate, stop.Ancestors()); // Stop stays reachable during follow-up and cancellation.
        Assert.DoesNotContain(stop.Ancestors(), e => ((string?)e.Attribute("Visibility"))?.Contains("QuickMonitor.IsStopping") == true);
        var status = Assert.Single(global.Descendants(), e => ((string?)e.Attribute("Text"))?.StartsWith("{Binding QuickMonitor.StatusText,") == true);
        Assert.Equal("Polite", (string?)status.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("OnMonitorStatusUpdated", (string?)status.Attribute("TargetUpdated"));
        Assert.Equal("{Binding QuickMonitor.OpenResultCommand}", (string?)result.Attribute("Command"));
        Assert.Contains("HasResult", (string?)result.Attribute("Visibility"));
    }

    [Fact]
    public void ActualMonitorResultAndOptionalDetailsUseTheDedicatedReadOnlyModel()
    {
        var result = Id(Load("Views/HomeView.xaml"), "MonitorResult");
        Assert.Contains("HasResult", (string?)result.Attribute("Visibility"));
        Assert.Contains(result.Descendants(), e => (string?)e.Attribute("Text") == "{Binding Main.QuickMonitor.ResultText}");
        var detail = Assert.Single(result.Descendants(), e => e.Name.LocalName == "Expander");
        Assert.Equal("False", (string?)detail.Attribute("IsExpanded"));
        var detailText = Assert.Single(detail.Descendants(), e => (string?)e.Attribute("Text") == "{Binding Main.QuickMonitor.DetailText}");
        Assert.Equal("True", (string?)detailText.Attribute("Focusable"));
        Assert.Equal("True", (string?)detailText.Attribute("KeyboardNavigation.IsTabStop"));
        Assert.Equal("{StaticResource FocusRing}", (string?)detailText.Attribute("FocusVisualStyle"));
        Assert.Null(detail.Attribute("Visibility")); // HTML is still reachable if textual details are unavailable.
        var plan = Id(result, "MonitorPlanStatus");
        Assert.Equal("{Binding Main.QuickMonitor.PlanText}", (string?)plan.Attribute("Text"));
        Assert.Equal("{Binding Main.QuickMonitor.PlanText, Converter={StaticResource StrToVis}, FallbackValue=Collapsed}", (string?)plan.Attribute("Visibility"));
        var review = Id(result, "ReviewMonitorPlan");
        Assert.Equal("Посмотреть исправления", (string?)review.Attribute("Content"));
        Assert.Equal("{Binding Main.QuickMonitor.ReviewPlanCommand}", (string?)review.Attribute("Command"));
        Assert.Contains("HasReviewPlan", (string?)review.Attribute("Visibility"));
        Assert.Contains("не меняются", (string?)review.Attribute("AutomationProperties.HelpText"));
        Before(plan, review);
        var html = Id(result, "OpenMonitorHtml");
        Assert.Contains(detail, html.Ancestors());
        Assert.DoesNotContain(detail, review.Ancestors());
        Assert.Equal("{Binding Main.QuickMonitor.OpenHtmlCommand}", (string?)html.Attribute("Command"));
        Assert.Contains("HasResult", (string?)html.Attribute("Visibility"));
        Assert.Contains("локальный", (string?)html.Attribute("AutomationProperties.HelpText"));
        Assert.Contains("Ничего не отправляется", (string?)html.Attribute("AutomationProperties.HelpText"));
        Assert.Equal(new[] { "{Binding Main.QuickMonitor.ReviewPlanCommand}", "{Binding Main.QuickMonitor.OpenHtmlCommand}" },
            result.Descendants().Where(e => e.Attribute("Command") is not null).Select(e => (string?)e.Attribute("Command")));
        Assert.DoesNotContain(result.Descendants(), e => e.Name.LocalName is "Canvas" or "Polyline" || e.Attribute("IsDefault") is not null);
    }

    [Fact]
    public void DirectSecondaryStaticCheckFollowsTheMonitorResultOutsideAnyAutomaticDisclosure()
    {
        var home = Load("Views/HomeView.xaml");
        var staticCheck = Id(home, "AnalyzeOnly");
        var automatic = Id(home, "HomeLegacyChecks");
        var scope = Id(home, "HomeAutomaticScope");
        Before(Id(home, "MonitorResult"), staticCheck);
        Assert.Equal("Проверить настройки", (string?)staticCheck.Attribute("Content"));
        Assert.Equal("{Binding AnalyzeCommand}", (string?)staticCheck.Attribute("Command"));
        Assert.Equal("{StaticResource LinkButton}", (string?)staticCheck.Attribute("Style"));
        Assert.DoesNotContain(staticCheck.Ancestors(), e => e.Name.LocalName == "Expander");
        Assert.Contains(staticCheck.Ancestors(), e => ((string?)e.Attribute("Visibility"))?.Contains("Main.QuickMonitor.IsRunning") == true &&
            ((string?)e.Attribute("Visibility"))?.Contains("InvBoolToVis") == true);
        var secondary = Id(home, "HomeSecondaryRoutes");
        Assert.Contains("Main.QuickMonitor.IsRunning", (string?)secondary.Attribute("Visibility"));
        Assert.Contains("InvBoolToVis", (string?)secondary.Attribute("Visibility"));
        Assert.Contains(secondary, Id(home, "RepairRoutes").Ancestors());
        Assert.Contains(secondary, Id(home, "HomeToolsDisclosure").Ancestors());
        Assert.DoesNotContain(secondary, Id(home, "OpenHistoryRecovery").Ancestors());
        Assert.DoesNotContain(secondary, Id(home, "ResumeSession").Ancestors());
        Assert.Equal("False", (string?)automatic.Attribute("IsExpanded"));
        Assert.Contains(automatic, scope.Ancestors());
        Assert.Contains(automatic, Id(home, "OptimizePc").Ancestors());
        var settings = Assert.Single(home.Descendants(), e => (string?)e.Attribute("Text") == "{Binding Main.SettingsPage.ActiveChecks, Mode=OneWay}");
        Assert.DoesNotContain(settings.Ancestors(), e => e.Name.LocalName == "Expander");
        Before(settings, staticCheck);
        Before(settings, Id(home, "OptimizePc"));
    }

    [Fact]
    public void ExplicitResultRequestTargetsOnlyTheLoadedActiveHomeTemplate()
    {
        var home = Load("Views/HomeView.xaml");
        var shell = Load("MainWindow.xaml");
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        Assert.Equal("PageHost", (string?)Id(shell, "CurrentPage").Attribute(x + "Name"));
        var result = Id(home, "MonitorResult");
        Assert.Equal("MonitorResultPanel", (string?)result.Attribute(x + "Name"));
        var reading = Assert.Single(result.Descendants(), e => (string?)e.Attribute(x + "Name") == "MonitorResultReading");
        Assert.Equal("True", (string?)reading.Attribute("Focusable"));
        Assert.Equal("{StaticResource FocusRing}", (string?)reading.Attribute("FocusVisualStyle"));
    }

    [Fact]
    public void SyntheticStutterDemoIsDevOnlyWhileSystemObservationAndImportRemainAccessible()
    {
        var view = Load("Views/StutterView.xaml");
        var demo = Id(view, "DevStutterDemo");
        Assert.Equal("False", (string?)demo.Attribute("IsExpanded"));
        Assert.Equal("{Binding Main.ShowDeveloperTools, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}", (string?)demo.Attribute("Visibility"));
        Assert.Contains(demo.Descendants(), e => e.Name.LocalName == "AntiStutterLabPanel" && (string?)e.Attribute("DataContext") == "{Binding OfflineLab}");
        foreach (var command in new[] { "StartCommand", "CancelCommand", "OpenStuttometerReportCommand", "CancelStuttometerImportCommand" })
        {
            var button = Assert.Single(view.Descendants(), e => (string?)e.Attribute("Command") == "{Binding " + command + "}");
            Assert.DoesNotContain(demo, button.Ancestors());
        }
    }
}
