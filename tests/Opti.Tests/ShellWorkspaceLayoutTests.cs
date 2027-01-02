using System.Xml.Linq;

namespace Opti.Tests;

public sealed class ShellWorkspaceLayoutTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Window = Load("MainWindow.xaml");
    private static readonly XElement App = Load("App.xaml");

    [Fact]
    public void HeaderOnlyReportsActualOperationsAndKeepsNavigationKeyboardGroupsIntact()
    {
        var header = Assert.Single(Window.Descendants(), e =>
            (string?)e.Attribute("AutomationProperties.AutomationId") == "WorkspaceHeader");
        Assert.DoesNotContain(header.Descendants(), e => (string?)e.Attribute("Text") is "{Binding CurrentPage.Title}" or "РАЗДЕЛ" or "Проверка и оптимизация");
        Assert.Contains(header.Descendants(), e => (string?)e.Attribute("Property") == "AutomationProperties.LiveSetting" ||
            (string?)e.Attribute("Style") == "{StaticResource StepCaption}");
        Assert.Equal(new[]
        {
            // Exactly one retained read-only summary link and three mutually exclusive
            // sets of conditional cooperative links in the bounded details area;
            // never another operation/start button.
            "{Binding QuickMonitor.OpenFlightRecorderSummaryCommand}",
            "{Binding QuickMonitor.ConfirmSteamDownloadingCommand}",
            "{Binding QuickMonitor.ConfirmSteamNetworkDownloadingCommand}",
            "{Binding QuickMonitor.ConfirmSteamPausedCommand}",
            "{Binding QuickMonitor.ConfirmSteamLimitedCommand}",
            "{Binding QuickMonitor.ConfirmSteamPersistenceCommand}",
            "{Binding QuickMonitor.DeclineSteamPersistenceCommand}",
            "{Binding QuickMonitor.DismissSteamCooperativeCommand}",
            "{Binding QuickMonitor.ConfirmChromeRunningCommand}",
            "{Binding QuickMonitor.ConfirmChromeChoiceCommand}",
            "{Binding QuickMonitor.DismissChromeCooperativeCommand}",
            "{Binding QuickMonitor.ConfirmRustDeskRunningCommand}",
            "{Binding QuickMonitor.ConfirmRustDeskChoiceCommand}",
            "{Binding QuickMonitor.DismissRustDeskCooperativeCommand}",
            "{Binding QuickMonitor.PauseStartupObservationCommand}", "{Binding QuickMonitor.ResumeStartupObservationCommand}",
            "{Binding QuickMonitor.StopCommand}", "{Binding QuickMonitor.OpenResultCommand}", "{Binding QuickMonitor.StopClosedLoopTrialCommand}",
        }, header.Descendants().Where(e => e.Attribute("Command") is not null).Select(e => (string?)e.Attribute("Command")));

        // One distinct global trial stop slot, not a new navigation/action group.
        // Terminal recovery attention can stay visible, but Stop exists only while
        // the actual actor is active. The old passive monitor header does not compete.
        var trial = Assert.Single(header.Descendants(), e =>
            (string?)e.Attribute("AutomationProperties.AutomationId") == "GlobalClosedLoopTrial");
        Assert.Equal("{Binding QuickMonitor.ShowGlobalTrialStatus, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}",
            (string?)trial.Attribute("Visibility"));
        var stop = Assert.Single(trial.Descendants(), e => e.Attribute("Command") is not null);
        Assert.Equal("StopClosedLoopTrial", (string?)stop.Attribute("AutomationProperties.AutomationId"));
        Assert.Equal("{Binding QuickMonitor.StopClosedLoopTrialCommand}", (string?)stop.Attribute("Command"));
        Assert.Equal("{Binding QuickMonitor.IsTrialActive, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}",
            (string?)stop.Attribute("Visibility"));
        Assert.Equal("{StaticResource FocusRing}", (string?)stop.Attribute("FocusVisualStyle"));
        Assert.Null(stop.Attribute("CommandParameter"));
        Assert.Null(stop.Attribute("Click"));
        Assert.Null(stop.Attribute("IsDefault"));
        var status = Assert.Single(trial.Descendants(), e =>
            (string?)e.Attribute("AutomationProperties.AutomationId") == "ClosedLoopTrialStatus");
        Assert.Equal("{Binding QuickMonitor.TrialStatusText, NotifyOnTargetUpdated=True}", (string?)status.Attribute("Text"));
        Assert.Equal("Polite", (string?)status.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("OnMonitorStatusUpdated", (string?)status.Attribute("TargetUpdated"));
        Assert.DoesNotContain(trial.Descendants(), e => e.Name.LocalName == "ProgressBar");
        var monitor = Assert.Single(header.Descendants(), e =>
            (string?)e.Attribute("AutomationProperties.AutomationId") == "GlobalMonitorStatus");
        Assert.Contains(monitor.Descendants(), e => e.Name.LocalName == "DataTrigger" &&
            (string?)e.Attribute("Binding") == "{Binding QuickMonitor.IsTrialActive}" && (string?)e.Attribute("Value") == "True" &&
            e.Elements().Any(v => (string?)v.Attribute("Property") == "Visibility" && (string?)v.Attribute("Value") == "Collapsed"));
        Assert.Equal(typeof(bool), typeof(Opti.ViewModels.QuickMonitorViewModel).GetProperty("ShowGlobalTrialStatus")?.PropertyType);
        Assert.Equal(typeof(bool), typeof(Opti.ViewModels.QuickMonitorViewModel).GetProperty("IsTrialActive")?.PropertyType);
        Assert.DoesNotContain(header.DescendantsAndSelf(), e => (string?)e.Attribute("Focusable") == "True");
        var page = Assert.Single(Window.Descendants(), e =>
            (string?)e.Attribute("AutomationProperties.AutomationId") == "CurrentPage");
        Assert.Equal("Once", (string?)page.Attribute("KeyboardNavigation.ControlTabNavigation"));
        Assert.Equal("{Binding CurrentPage.Title}", (string?)page.Attribute("AutomationProperties.Name"));
        Assert.True(XNode.DocumentOrderComparer.Compare(header, page) < 0);
    }

    [Fact]
    public void ContinuousObservationHasOneReadOnlyStatusAndExplicitPauseOrResumeWithoutFakeProgress()
    {
        XElement ById(string id) => Assert.Single(Window.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == id);
        var card = ById("StartupObservationStatusCard");
        var status = ById("StartupObservationStatus");
        var pause = ById("PauseStartupObservation");
        var resume = ById("ResumeStartupObservation");
        Assert.Equal("{Binding QuickMonitor.StartupObservationStatus, Converter={StaticResource StrToVis}, FallbackValue=Collapsed}", (string?)card.Attribute("Visibility"));
        Assert.Contains(ById("WorkspaceHeader"), card.Ancestors());
        Assert.DoesNotContain(ById("CurrentPage"), card.Ancestors());
        Assert.Equal("{Binding QuickMonitor.StartupObservationStatus}", (string?)status.Attribute("Text"));
        Assert.Equal("Polite", (string?)status.Attribute("AutomationProperties.LiveSetting"));
        Assert.Null(status.Attribute("TargetUpdated")); // passive status must not take keyboard focus
        var latest = Assert.Single(card.Descendants(), e => (string?)e.Attribute("Text") == "{Binding QuickMonitor.StartupObservationSummary}");
        Assert.Equal("{Binding QuickMonitor.StartupObservationEnabled, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}", (string?)pause.Attribute("Visibility"));
        Assert.Equal("{Binding QuickMonitor.StartupObservationEnabled, Converter={StaticResource InvBoolToVis}, FallbackValue=Collapsed}", (string?)resume.Attribute("Visibility"));
        var history = ById("OpenFlightRecorderSummary");
        var summary = ById("FlightRecorderSummary");
        var steam = ById("SteamCooperativeCard");
        var downloading = ById("ConfirmSteamDownloading");
        var paused = ById("ConfirmSteamPaused");
        var networkDownloading = ById("ConfirmSteamNetworkDownloading");
        var limited = ById("ConfirmSteamLimited");
        var persistence = ById("ConfirmSteamPersistence");
        var decline = ById("DeclineSteamPersistence");
        var dismiss = ById("DismissSteamCooperative");
        var chrome = ById("ChromeCooperativeCard");
        var chromeRunning = ById("ConfirmChromeRunning");
        var chromeChoice = ById("ConfirmChromeChoice");
        var chromeDismiss = ById("DismissChromeCooperative");
        var chromeText = ById("ChromeCooperativeText");
        var rustDesk = ById("RustDeskCooperativeCard");
        var rustDeskRunning = ById("ConfirmRustDeskRunning");
        var rustDeskChoice = ById("ConfirmRustDeskChoice");
        var rustDeskDismiss = ById("DismissRustDeskCooperative");
        Assert.Equal(new[]{rustDeskRunning,rustDeskChoice,rustDeskDismiss},rustDesk.Descendants().Where(e=>e.Attribute("Command") is not null));
        Assert.Equal(new[] { history, downloading, networkDownloading, paused, limited, persistence, decline, dismiss, chromeRunning, chromeChoice, chromeDismiss, rustDeskRunning, rustDeskChoice, rustDeskDismiss, pause, resume },
            card.Descendants().Where(e => e.Attribute("Command") is not null));
        Assert.Equal(new[] { downloading, networkDownloading, paused, limited, persistence, decline, dismiss }, steam.Descendants().Where(e => e.Attribute("Command") is not null));
        Assert.Equal("{Binding QuickMonitor.HasSteamCooperativeCard, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}",
            (string?)steam.Attribute("Visibility"));
        Assert.Equal("{Binding QuickMonitor.ConfirmSteamDownloadingCommand}", (string?)downloading.Attribute("Command"));
        Assert.Equal("{Binding QuickMonitor.ConfirmSteamPausedCommand}", (string?)paused.Attribute("Command"));
        Assert.Equal("{Binding QuickMonitor.DismissSteamCooperativeCommand}", (string?)dismiss.Attribute("Command"));
        Assert.Equal("{Binding QuickMonitor.ConfirmSteamPersistenceCommand}", (string?)persistence.Attribute("Command"));
        Assert.Equal("{Binding QuickMonitor.DeclineSteamPersistenceCommand}", (string?)decline.Attribute("Command"));
        Assert.Equal("{Binding QuickMonitor.SteamPersistenceButtonText}", (string?)persistence.Attribute("Content"));
        Assert.Equal("{Binding QuickMonitor.SteamPersistenceHelpText}", (string?)persistence.Attribute("AutomationProperties.HelpText"));
        foreach(var choice in new[]{persistence,decline})
            Assert.Equal("{Binding QuickMonitor.CanConfirmSteamPersistence, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}", (string?)choice.Attribute("Visibility"));
        Assert.Equal("{Binding QuickMonitor.CanConfirmSteamDownloading, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}",
            (string?)downloading.Attribute("Visibility"));
        Assert.Equal("{Binding QuickMonitor.CanConfirmSteamPaused, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}",
            (string?)paused.Attribute("Visibility"));
        Assert.Contains("Steam скачивал", (string?)downloading.Attribute("AutomationProperties.HelpText"));
        const string manualPauseLabel = "Вручную приостановил ту же незавершённую загрузку; игра и программы работают";
        Assert.Equal(manualPauseLabel, (string?)paused.Attribute("AutomationProperties.Name"));
        Assert.Equal(manualPauseLabel, (string?)Assert.Single(paused.Descendants(), e => e.Name.LocalName == "TextBlock").Attribute("Text"));
        Assert.Contains("RustDesk, Spotify и OBS", (string?)paused.Attribute("AutomationProperties.HelpText"));
        Assert.Contains("вручную нажал «Пауза»", (string?)paused.Attribute("AutomationProperties.HelpText"));
        Assert.Contains("для той же незавершённой загрузки", (string?)paused.Attribute("AutomationProperties.HelpText"));
        Assert.Contains("Не подтверждаю автоматическую паузу, запуск игры, завершение загрузки, установку или копирование",
            (string?)paused.Attribute("AutomationProperties.HelpText"));
        var steamText = ById("SteamCooperativeText");
        Assert.Contains(steam, steamText.Ancestors());
        Assert.Equal("{Binding QuickMonitor.SteamCooperativeText, NotifyOnTargetUpdated=True}", (string?)steamText.Attribute("Text"));
        Assert.Equal("OnMonitorStatusUpdated", (string?)steamText.Attribute("TargetUpdated"));
        Assert.Equal("Polite", (string?)steamText.Attribute("AutomationProperties.LiveSetting"));
        Assert.Same(status.Parent, history.Parent); // compact link alongside real status
        Assert.Equal("{Binding QuickMonitor.OpenFlightRecorderSummaryCommand}", (string?)history.Attribute("Command"));
        Assert.Equal("{Binding QuickMonitor.FlightRecorderSummaryButtonText}", (string?)history.Attribute("Content"));
        Assert.Contains("HasFlightRecorderHistory", (string?)history.Attribute("Visibility"));
        Assert.Contains("без нового сканирования", (string?)history.Attribute("AutomationProperties.HelpText"));
        Assert.Contains("FlightRecorderSummaryText", (string?)summary.Attribute("Visibility"));
        Assert.Equal("{Binding QuickMonitor.FlightRecorderSummaryText, NotifyOnTargetUpdated=True}", (string?)summary.Attribute("Text"));
        Assert.Equal("OnMonitorStatusUpdated", (string?)summary.Attribute("TargetUpdated"));
        Assert.Equal("Polite", (string?)summary.Attribute("AutomationProperties.LiveSetting"));
        var viewport = ById("BackgroundDetailsViewport");
        Assert.Equal("ScrollViewer", viewport.Name.LocalName);
        Assert.Contains(viewport, latest.Ancestors());
        Assert.Contains(viewport, summary.Ancestors());
        Assert.Contains(viewport, steam.Ancestors());
        Assert.Contains(viewport, chrome.Ancestors());
        Assert.Contains(chrome, chromeText.Ancestors());
        Assert.Equal("{Binding QuickMonitor.HasChromeCooperativeCard, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}",
            (string?)chrome.Attribute("Visibility"));
        Assert.Equal(new[] { chromeRunning, chromeChoice, chromeDismiss }, chrome.Descendants().Where(e => e.Attribute("Command") is not null));
        foreach (var link in new[] { chromeRunning, chromeChoice, chromeDismiss })
        {
            Assert.Contains(chrome, link.Ancestors());
            Assert.Contains(viewport, link.Ancestors());
            Assert.Equal("Button", link.Name.LocalName);
            Assert.Null(link.Attribute("CommandParameter"));
        }
        foreach (var link in new[] { downloading, paused, persistence, decline, dismiss })
        {
            Assert.Contains(steam, link.Ancestors());
            Assert.Contains(viewport, link.Ancestors());
            Assert.Equal("Button", link.Name.LocalName);
            Assert.Null(link.Attribute("CommandParameter"));
        }
        Assert.Equal("120", (string?)viewport.Attribute("MaxHeight"));
        Assert.Equal("Auto", (string?)viewport.Attribute("VerticalScrollBarVisibility"));
        Assert.Equal("Disabled", (string?)viewport.Attribute("HorizontalScrollBarVisibility"));
        Assert.Equal("{StaticResource MessageScroll}", (string?)viewport.Attribute("Style"));
        Assert.Equal("Последние данные и история фона", (string?)viewport.Attribute("AutomationProperties.Name"));
        Assert.All(new[] { latest, summary, steamText, chromeText }, text => Assert.Equal("Wrap", (string?)text.Attribute("TextWrapping")));
        Assert.DoesNotContain(viewport.Descendants(), e => e.Attribute("TextTrimming") is not null ||
            e.Attribute("MaxHeight") is not null);
        foreach (var control in new[] { status, history, pause, resume })
            Assert.DoesNotContain(viewport, control.Ancestors()); // original always-reachable controls remain outside scrolling
        Assert.Same(pause.Parent, resume.Parent);
        Assert.Equal("{Binding QuickMonitor.StartupObservationControlsAvailable, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}", (string?)pause.Parent?.Attribute("Visibility"));
        foreach (var button in new[] { history, pause, resume, downloading, paused, persistence, decline, dismiss, chromeRunning, chromeChoice, chromeDismiss })
        {
            Assert.Equal("{StaticResource LinkButton}", (string?)button.Attribute("Style"));
            Assert.Equal("{StaticResource FocusRing}", (string?)button.Attribute("FocusVisualStyle"));
            Assert.Null(button.Attribute("IsDefault"));
            Assert.Null(button.Attribute("Click"));
        }
        Assert.Contains("Закрытие Opti завершает наблюдение", (string?)pause.Attribute("AutomationProperties.HelpText"));
        Assert.DoesNotContain(card.Descendants(), e => e.Name.LocalName == "ProgressBar");
    }

    [Theory]
    [InlineData("OptiRailBrush")]
    [InlineData("OptiWorkspaceBrush")]
    [InlineData("OptiShellHeaderBrush")]
    [InlineData("OptiRailSelectionBrush")]
    [InlineData("OptiRailSelectionStrokeBrush")]
    public void ShellSurfaceHasAnEarlyFallbackAndUsesLiveThemeResources(string key)
    {
        var resource = Assert.Single(App.Descendants(), e => (string?)e.Attribute(X + "Key") == key);
        Assert.Equal("SolidColorBrush", resource.Name.LocalName);
        Assert.Matches("^#[0-9A-F]{6}$", (string)resource.Attribute("Color")!);
        Assert.Contains(Window.DescendantsAndSelf(), e => e.Attributes().Any(a =>
            a.Value == "{DynamicResource " + key + "}"));
    }

    private static XElement Load(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", name);
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException(name);
    }
}
