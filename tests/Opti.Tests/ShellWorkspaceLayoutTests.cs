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
            "{Binding QuickMonitor.AcknowledgeCooperativeRestoreCommand}",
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
            "{Binding QuickMonitor.ConfirmRustDeskPersistenceCommand}",
            "{Binding QuickMonitor.DeclineRustDeskPersistenceCommand}",
            "{Binding QuickMonitor.DismissRustDeskCooperativeCommand}",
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
        var toggle = Assert.Single(card.Descendants(), e => (string?)e.Attribute(X + "Name") == "BackgroundObservationControl");
        Assert.Equal("Button", toggle.Name.LocalName);
        Assert.Equal("{StaticResource BackgroundObservationButton}", (string?)toggle.Attribute("Style"));
        Assert.Null(toggle.Attribute("Command"));
        Assert.Null(toggle.Attribute("Visibility"));
        Assert.Null(toggle.Attribute("Click"));
        Assert.Null(toggle.Attribute("IsDefault"));
        Assert.Equal("{StaticResource FocusRing}", (string?)toggle.Attribute("FocusVisualStyle"));
        var style = Assert.Single(Window.Descendants(), e => (string?)e.Attribute(X+"Key") == "BackgroundObservationButton");
        string? Value(XElement scope, string property) => (string?)Assert.Single(scope.Elements(),
            e => (string?)e.Attribute("Property") == property).Attribute("Value");
        var state = Assert.Single(style.Elements().Single(e=>e.Name.LocalName=="Style.Triggers").Elements());
        Assert.Equal("{Binding QuickMonitor.StartupObservationEnabled}", (string?)state.Attribute("Binding"));
        Assert.Equal("True", (string?)state.Attribute("Value"));
        Assert.Equal("{Binding QuickMonitor.ResumeStartupObservationCommand}", Value(style,"Command"));
        Assert.Equal("{Binding QuickMonitor.PauseStartupObservationCommand}", Value(state,"Command"));
        Assert.Equal("ResumeStartupObservation", Value(style,"AutomationProperties.AutomationId"));
        Assert.Equal("PauseStartupObservation", Value(state,"AutomationProperties.AutomationId"));
        Assert.Equal("Возобновить фон", Value(style,"Content"));
        Assert.Equal("Пауза фона", Value(state,"Content"));
        Assert.Equal(Value(style,"Content"), Value(style,"AutomationProperties.Name"));
        Assert.Equal(Value(state,"Content"), Value(state,"AutomationProperties.Name"));
        Assert.Contains("Закрытие Opti завершает наблюдение", Value(state,"AutomationProperties.HelpText"));
        Assert.Contains("без изменения настроек", Value(style,"AutomationProperties.HelpText"));
        Assert.Equal("{DynamicResource CardBackgroundFillColorDefaultBrush}", Value(style,"Background"));
        Assert.Equal("{DynamicResource TextFillColorPrimaryBrush}", Value(style,"Foreground"));
        Assert.Contains(style.Descendants(), e=>(string?)e.Attribute(X+"Name")=="StateIcon" &&
            (string?)e.Attribute("Text")=="\uE768");
        Assert.Contains(style.Descendants(), e=>(string?)e.Attribute("TargetName")=="StateIcon" &&
            (string?)e.Attribute("Value")=="\uE769");
        Assert.Contains(style.Descendants(), e=>(string?)e.Attribute("Property")=="IsMouseOver" &&
            e.Elements().Any(v=>(string?)v.Attribute("TargetName")=="Surface"));
        Assert.Equal(2, style.Descendants().Count(e=>(string?)e.Attribute("Property")=="Command"));
        Assert.DoesNotContain(style.Descendants(), e=>(string?)e.Attribute("Property") is "Visibility" or "IsDefault");
        Assert.Equal("{Binding QuickMonitor.StartupObservationStatus, Converter={StaticResource StrToVis}, FallbackValue=Collapsed}", (string?)card.Attribute("Visibility"));
        Assert.Contains(ById("WorkspaceHeader"), card.Ancestors());
        Assert.DoesNotContain(ById("CurrentPage"), card.Ancestors());
        Assert.Equal("{Binding QuickMonitor.StartupObservationStatus}", (string?)status.Attribute("Text"));
        Assert.Equal("Polite", (string?)status.Attribute("AutomationProperties.LiveSetting"));
        Assert.Null(status.Attribute("TargetUpdated")); // passive status must not take keyboard focus
        var latest = Assert.Single(card.Descendants(), e => (string?)e.Attribute("Text") == "{Binding QuickMonitor.StartupObservationSummary}");
        var history = ById("OpenFlightRecorderSummary");
        var summary = ById("FlightRecorderSummary");
        var reminder = ById("CooperativeRestoreReminder");
        var acknowledge = ById("AcknowledgeCooperativeRestore");
        Assert.Equal("{Binding QuickMonitor.CooperativeRestoreReminder.Text, Converter={StaticResource StrToVis}, FallbackValue=Collapsed}", (string?)reminder.Attribute("Visibility"));
        Assert.Same(acknowledge, Assert.Single(reminder.Descendants().Where(e => e.Attribute("Command") is not null)));
        Assert.Equal("{Binding QuickMonitor.AcknowledgeCooperativeRestoreCommand}", (string?)acknowledge.Attribute("Command"));
        Assert.Equal("{Binding QuickMonitor.CooperativeRestoreReminder}", (string?)acknowledge.Attribute("CommandParameter"));
        Assert.Equal("{StaticResource LinkButton}", (string?)acknowledge.Attribute("Style"));
        Assert.Contains("не меняет настройки", (string?)acknowledge.Attribute("AutomationProperties.HelpText"));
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
        var rustDeskPersistence = ById("ConfirmRustDeskPersistence");
        var rustDeskDecline = ById("DeclineRustDeskPersistence");
        var rustDeskDismiss = ById("DismissRustDeskCooperative");
        Assert.Equal(new[]{rustDeskRunning,rustDeskChoice,rustDeskPersistence,rustDeskDecline,rustDeskDismiss},rustDesk.Descendants().Where(e=>e.Attribute("Command") is not null));
        Assert.Equal(new[] { history, acknowledge, downloading, networkDownloading, paused, limited, persistence, decline, dismiss, chromeRunning, chromeChoice, chromeDismiss, rustDeskRunning, rustDeskChoice, rustDeskPersistence, rustDeskDecline, rustDeskDismiss },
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
        Assert.Contains(viewport, reminder.Ancestors());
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
        foreach (var control in new[] { status, history, toggle })
            Assert.DoesNotContain(viewport, control.Ancestors()); // original always-reachable controls remain outside scrolling
        Assert.Equal("{Binding QuickMonitor.StartupObservationControlsAvailable, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}", (string?)toggle.Parent?.Attribute("Visibility"));
        foreach (var button in new[] { history, downloading, paused, persistence, decline, dismiss, chromeRunning, chromeChoice, chromeDismiss })
        {
            Assert.Equal("{StaticResource LinkButton}", (string?)button.Attribute("Style"));
            Assert.Equal("{StaticResource FocusRing}", (string?)button.Attribute("FocusVisualStyle"));
            Assert.Null(button.Attribute("IsDefault"));
            Assert.Null(button.Attribute("Click"));
        }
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
