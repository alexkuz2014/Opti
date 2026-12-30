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

    private static string LoadPrimarySource(string leaf = "HomeViewModel.Primary.cs")
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.ViewModels", leaf);
            if (File.Exists(file)) return File.ReadAllText(file);
        }
        throw new FileNotFoundException(leaf);
    }

    private static XElement Id(XElement root, string id) =>
        Assert.Single(root.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == id);

    private static void Before(XElement first, XElement second) =>
        Assert.True(XNode.DocumentOrderComparer.Compare(first, second) < 0);

    [Fact]
    public void OptiBrainIsTheOnlyOrdinaryObservationEntryWithInitialExtensionConsent()
    {
        var home = Load("Views/HomeView.xaml");
        var primary = Id(home, "HomePrimaryAction");
        Assert.Equal("{Binding DataContext.ExecutePrimaryCommand, RelativeSource={RelativeSource AncestorType={x:Type UserControl}}}", (string?)primary.Attribute("Command"));
        Assert.Equal("{Binding}", (string?)primary.Attribute("CommandParameter"));
        var scopeLabel = Id(home, "HomePrimaryHint");
        Assert.Equal("Wrap", (string?)scopeLabel.Attribute("TextWrapping"));
        Assert.Equal("{Binding Hint}", (string?)scopeLabel.Attribute("Text"));
        Assert.Equal("{Binding Hint}", (string?)primary.Attribute("AutomationProperties.HelpText"));
        Assert.Equal("{Binding PrimaryAction.Title, Converter={StaticResource StrToVis}, FallbackValue=Collapsed}", (string?)Id(home, "HomeLaunch").Attribute("Visibility"));
        Assert.Contains(primary.Ancestors(), e => (string?)e.Attribute("Content") == "{Binding PrimaryAction}");
        Assert.Null(primary.Attribute("Click"));
        // A short immutable caption is not the consent. Verify the actual modal
        // keeps duration, extension permission and separate apply confirmation.
        var selector = LoadPrimarySource();
        Assert.Contains("Проверка от 5 минут. Без изменения настроек.", selector);
        Assert.Contains("Посмотрите исправления перед применением.", selector);
        var consent=LoadPrimarySource("QuickMonitorViewModel.Brain.cs");
        Assert.Contains("Начнём с пяти минут системного наблюдения.", consent);
        Assert.Contains("Разрешите продлить при необходимости, максимум до 60 минут всего.", consent);
        Assert.Contains("Без записи кадров игры и изменения процессов или настроек.", consent);
        Assert.Contains("Любое изменение настроек потребует отдельного подтверждения.", consent);
        Assert.Contains("ConfirmAsync(\"Начать умную проверку Opti?\"", consent);
        Assert.Contains("q.CanStart && q.StartBrainCommand.CanExecute(null)", selector);
        Assert.Contains("PrimaryKind.Brain", selector);
        Assert.Contains("PrimaryKind.Analyze", selector);
        Assert.Contains("ReferenceEquals(displayed,_primaryAction)", selector);
        Assert.Contains("displayed!.SameRoute(live)", selector);
        Assert.Contains("StartBrainCommand.ExecuteAsync(null)", selector);
        Assert.DoesNotContain("ApplyCommand.Execute", selector);
        Assert.DoesNotContain(home.Descendants(), e => (string?)e.Attribute("Command") is
            "{Binding Main.QuickMonitor.StartQuickCommand}" or "{Binding Main.QuickMonitor.StartBackgroundCommand}");
        Assert.DoesNotContain(home.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") is
            "BackgroundMonitorOptions" or "BackgroundDuration" or "StartBackgroundMonitor");
        Assert.DoesNotContain(home.Descendants().Attributes(), a => a.Value.Contains("BackgroundMinutes") || a.Value.Contains("SelectedBackgroundMinutes"));
        Assert.DoesNotContain(home.Descendants(), e => (string?)e.Attribute("Command")=="{Binding Main.QuickMonitor.StartBrainCommand}");
        Assert.Contains("!q.Available", selector);
        Assert.Contains("CanAnalyze()", selector);
        Before(Id(home, "ResumeSession"), primary);
        Before(primary, Id(home, "HomeResultLinks"));
        Assert.Null(primary.Attribute("IsDefault"));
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
        Assert.Equal("Ход текущего окна наблюдения", (string?)progress.Attribute("AutomationProperties.Name"));
        Assert.Contains("не всей умной проверки",(string?)progress.Attribute("AutomationProperties.HelpText"));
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
        Assert.Contains("IsAdaptiveRechecking",(string?)status.Attribute("Visibility"));
        Assert.Contains("InvBoolToVis",(string?)status.Attribute("Visibility"));
        var rechecking=Id(global,"GlobalAdaptiveRecheck");
        Assert.Equal("{Binding QuickMonitor.AdaptiveRecheckText, NotifyOnTargetUpdated=True}",(string?)rechecking.Attribute("Text"));
        Assert.Equal("Polite",(string?)rechecking.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("OnMonitorStatusUpdated",(string?)rechecking.Attribute("TargetUpdated"));
        Assert.Contains("IsAdaptiveRechecking",(string?)rechecking.Attribute("Visibility"));
        Assert.DoesNotContain(page,rechecking.Ancestors());
        Assert.Equal("{Binding QuickMonitor.OpenResultCommand}", (string?)result.Attribute("Command"));
        Assert.Contains("HasResult", (string?)result.Attribute("Visibility"));
    }

    [Fact]
    public void ActualMonitorResultAndOptionalDetailsUseTheDedicatedReadOnlyModel()
    {
        var result = Id(Load("Views/HomeView.xaml"), "MonitorResult");
        Assert.Contains("HasResult", (string?)result.Attribute("Visibility"));
        Assert.Contains(result.Descendants(), e => (string?)e.Attribute("Text") == "{Binding Main.QuickMonitor.ResultText}");
        var detail = Id(result,"MonitorDetails");
        Assert.Equal("False", (string?)detail.Attribute("IsExpanded"));
        var detailText = Assert.Single(detail.Descendants(), e => (string?)e.Attribute("Text") == "{Binding Main.QuickMonitor.DetailText}");
        Assert.Equal("True", (string?)detailText.Attribute("Focusable"));
        Assert.Equal("True", (string?)detailText.Attribute("KeyboardNavigation.IsTabStop"));
        Assert.Equal("{StaticResource FocusRing}", (string?)detailText.Attribute("FocusVisualStyle"));
        Assert.Null(detail.Attribute("Visibility")); // optional detail text; export is separately reachable.
        var plan = Id(result, "MonitorPlanStatus");
        Assert.Equal("{Binding Main.QuickMonitor.PlanText}", (string?)plan.Attribute("Text"));
        Assert.Equal("{Binding Main.QuickMonitor.PlanText, Converter={StaticResource StrToVis}, FallbackValue=Collapsed}", (string?)plan.Attribute("Visibility"));
        var html = Id(result, "OpenMonitorHtml");
        Assert.DoesNotContain(detail, html.Ancestors());
        Assert.Same(Id(result, "MonitorResultActions"), html.Parent);
        Before(plan, html);
        Assert.Equal("{StaticResource LinkButton}", (string?)html.Attribute("Style"));
        Assert.Equal("Открыть отчёт (HTML)", (string?)html.Attribute("Content"));
        Before(html,detail);
        Assert.Equal("{Binding Main.QuickMonitor.OpenHtmlCommand}", (string?)html.Attribute("Command"));
        Assert.Contains("HasResult", (string?)html.Attribute("Visibility"));
        Assert.Contains("локальный", (string?)html.Attribute("AutomationProperties.HelpText"));
        Assert.Contains("ничего не отправляется", (string?)html.Attribute("AutomationProperties.HelpText"));
        Assert.Contains("Без нового анализа", (string?)html.Attribute("AutomationProperties.HelpText"));
        var hardware=Id(result,"OpenBrainHardwareSettings");
        Assert.DoesNotContain(detail,hardware.Ancestors());
        Assert.Contains(Id(result,"BrainEvidenceLinks"),hardware.Ancestors());
        Before(hardware,detail);
        Assert.Equal("{StaticResource LinkButton}",(string?)hardware.Attribute("Style"));
        Assert.Equal("{Binding Main.QuickMonitor.OpenBrainHardwareSettingsCommand}",(string?)hardware.Attribute("Command"));
        Assert.Contains("HasBrainHardwareSettings",(string?)hardware.Attribute("Visibility"));
        Assert.Contains("Ничего не меняется автоматически",(string?)hardware.Attribute("AutomationProperties.HelpText"));
        Assert.Null(hardware.Attribute("CommandParameter"));
        Assert.Null(hardware.Attribute("IsDefault"));
        var driver = Id(result, "OpenBrainDriverSupport");
        Assert.DoesNotContain(detail, driver.Ancestors());
        Assert.Contains(Id(result,"BrainEvidenceLinks"),driver.Ancestors());
        Before(driver,detail);
        Assert.Equal("{StaticResource LinkButton}", (string?)driver.Attribute("Style"));
        Assert.Equal("{Binding Main.QuickMonitor.OpenBrainDriverSupportCommand}", (string?)driver.Attribute("Command"));
        Assert.Contains("HasBrainDriverSupport", (string?)driver.Attribute("Visibility"));
        Assert.Contains("не скачивает и не устанавливает", (string?)driver.Attribute("AutomationProperties.HelpText"));
        Assert.Null(driver.Attribute("CommandParameter"));
        Assert.Null(driver.Attribute("IsDefault"));
        var capture = Id(result, "OpenGameDvrSettings");
        Assert.Contains(detail, capture.Ancestors());
        Assert.Equal("{Binding Main.QuickMonitor.OpenGameDvrSettingsCommand}", (string?)capture.Attribute("Command"));
        Assert.Contains("HasGameDvrSettings", (string?)capture.Attribute("Visibility"));
        Assert.Contains("после вашего подтверждения", (string?)capture.Attribute("AutomationProperties.HelpText"));
        Assert.Null(capture.Attribute("IsDefault")); Assert.Null(capture.Attribute("CommandParameter"));
        Assert.Equal(new[]
        {
            "{Binding DataContext.Main.QuickMonitor.ApproveClosedLoopTrialCommand, RelativeSource={RelativeSource AncestorType={x:Type UserControl}}}",
            "{Binding Main.QuickMonitor.OpenHtmlCommand}",
            "{Binding Main.QuickMonitor.OpenBrainHardwareSettingsCommand}", "{Binding Main.QuickMonitor.OpenBrainDriverSupportCommand}",
            "{Binding Main.QuickMonitor.OpenGameDvrSettingsCommand}",
        }, result.Descendants().Where(e => e.Attribute("Command") is not null).Select(e => (string?)e.Attribute("Command")));
        Assert.DoesNotContain(result.Descendants(), e => e.Name.LocalName is "Canvas" or "Polyline" || e.Attribute("IsDefault") is not null);
    }

    [Fact]
    public void ScopedTrialCardBindsTheExactDisplayedOfferAndGlobalStopNotAnotherMode()
    {
        var home = Load("Views/HomeView.xaml");
        var result = Id(home, "MonitorResult");
        var card = Id(result, "ClosedLoopTrialApproval");
        Assert.Equal("{Binding Main.QuickMonitor.TrialApprovalCard}", (string?)card.Attribute("Content"));
        Assert.Equal("{Binding Main.QuickMonitor.HasTrialApproval, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}", (string?)card.Attribute("Visibility"));
        var approve = Id(card, "ApproveClosedLoopTrial");
        Assert.Equal("Разрешить пробу", (string?)approve.Attribute("Content"));
        Assert.Equal("{Binding Offer}", (string?)approve.Attribute("CommandParameter"));
        Assert.Equal("{Binding Description}", (string?)approve.Attribute("AutomationProperties.HelpText"));
        Assert.Equal("{StaticResource FocusRing}", (string?)approve.Attribute("FocusVisualStyle"));
        Assert.Null(approve.Attribute("IsDefault"));
        Assert.Null(approve.Attribute("Click"));
        Assert.Single(card.Descendants(), e => e.Attribute("Command") is not null);
        var description = Assert.Single(card.Descendants(), e => (string?)e.Attribute("Text") == "{Binding Description}");
        Before(description, approve);
        // The optional scoped trial is independent advice after the primary,
        // never a competing CTA. Its own description/offer order is unchanged.
        Before(Id(home, "HomePrimaryAction"), card);
        Assert.Equal("{StaticResource LinkButton}", (string?)approve.Attribute("Style"));
        var receipt = Id(result, "ClosedLoopTrialReceipt");
        Assert.Equal("{Binding Main.QuickMonitor.TrialReceiptText, NotifyOnTargetUpdated=True}", (string?)receipt.Attribute("Text"));
        Assert.Equal("Polite", (string?)receipt.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("OnTrialReceiptUpdated", (string?)receipt.Attribute("TargetUpdated"));
        Assert.Equal("True", (string?)receipt.Attribute("Focusable"));
        Assert.Contains("TrialReceiptText", (string?)receipt.Attribute("Visibility"));

        var shell = Load("MainWindow.xaml");
        var global = Id(shell, "GlobalClosedLoopTrial");
        Before(global, Id(shell, "CurrentPage"));
        Assert.Equal("{Binding QuickMonitor.ShowGlobalTrialStatus, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}", (string?)global.Attribute("Visibility"));
        var stop = Id(global, "StopClosedLoopTrial");
        Assert.Equal("{Binding QuickMonitor.StopClosedLoopTrialCommand}", (string?)stop.Attribute("Command"));
        Assert.Contains("IsTrialActive", (string?)stop.Attribute("Visibility"));
        Assert.Contains("только после проверки", (string?)stop.Attribute("AutomationProperties.HelpText"));
        Assert.Equal("{StaticResource FocusRing}", (string?)stop.Attribute("FocusVisualStyle"));
        var status = Id(global, "ClosedLoopTrialStatus");
        Assert.Equal("{Binding QuickMonitor.TrialStatusText, NotifyOnTargetUpdated=True}", (string?)status.Attribute("Text"));
        Assert.Equal("Polite", (string?)status.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("OnMonitorStatusUpdated", (string?)status.Attribute("TargetUpdated"));
        Assert.DoesNotContain(global.Descendants(), e => e.Name.LocalName == "ProgressBar");
        Assert.Contains(Id(shell, "GlobalMonitorStatus").Descendants(), e => e.Name.LocalName == "DataTrigger" &&
            (string?)e.Attribute("Binding") == "{Binding QuickMonitor.IsTrialActive}" && (string?)e.Attribute("Value") == "True" &&
            e.Elements().Any(v => (string?)v.Attribute("Value") == "Collapsed"));
        var vm = typeof(Opti.ViewModels.QuickMonitorViewModel);
        foreach (var name in new[] {"CurrentTrialOffer","TrialApprovalCard","HasTrialApproval","LastTrialReceipt","TrialReceiptText","TrialStatusText",
            "IsTrialActive","IsTrialStopping","ShowGlobalTrialStatus","HasTrialRecoveryAttention","ApproveClosedLoopTrialCommand","StopClosedLoopTrialCommand"})
            Assert.NotNull(vm.GetProperty(name));
        Assert.Empty(typeof(Opti.Workflow.Adaptive.ClosedLoopTrialUiSession).GetConstructors());
        Assert.DoesNotContain(typeof(Opti.Workflow.Adaptive.ClosedLoopTrialUiSession).GetMethods(), m => m.Name == "Prepare");
    }

    [Fact]
    public void ActualBrainOutcomeAndPracticalChoicesRemainCompactAndOwnerBound()
    {
        var result=Id(Load("Views/HomeView.xaml"),"MonitorResult");
        XNamespace x="http://schemas.microsoft.com/winfx/2006/xaml";
        var reading=Assert.Single(result.Descendants(),e=>(string?)e.Attribute(x+"Name")=="MonitorResultReading");
        var readingStyle=Assert.Single(reading.Descendants(),e=>e.Name.LocalName=="Style");
        Assert.Contains(readingStyle.Elements(),e=>(string?)e.Attribute("Property")=="Text"
            && (string?)e.Attribute("Value")=="{Binding Main.QuickMonitor.HomeObservationSummary}");
        var fallback=Assert.Single(readingStyle.Descendants(), e=>e.Name.LocalName=="DataTrigger" && (string?)e.Attribute("Binding")=="{Binding Main.QuickMonitor.HomeObservationSummary}");
        Assert.Equal("{x:Null}",(string?)fallback.Attribute("Value"));
        Assert.Contains(fallback.Elements(),e=>(string?)e.Attribute("Value")=="{Binding Main.QuickMonitor.ResultText}");
        var noCards=Assert.Single(readingStyle.Descendants(),e=>e.Name.LocalName=="DataTrigger" && (string?)e.Attribute("Binding")=="{Binding ElementName=BrainResolutionList, Path=HasItems}");
        Assert.Equal("False",(string?)noCards.Attribute("Value"));
        Assert.Contains(noCards.Elements(),e=>(string?)e.Attribute("Value")=="{Binding Main.QuickMonitor.ResultText}");
        var cards=Id(result,"BrainResolvedChoices");
        var list=Assert.Single(cards.Descendants(),e=>e.Name.LocalName=="ItemsControl");
        Assert.Equal("{Binding Main.QuickMonitor.BrainResolutionCards}",(string?)list.Attribute("ItemsSource"));
        Assert.Contains("HasItems",(string?)cards.Attribute("Visibility"));
        var evidence=Assert.Single(list.Descendants(),e=>e.Name.LocalName=="Expander");
        Assert.Equal("False",(string?)evidence.Attribute("IsExpanded"));
        Assert.Equal("{Binding}",(string?)evidence.Attribute("Header"));
        var header=Assert.Single(evidence.Elements(),e=>e.Name.LocalName=="Expander.HeaderTemplate");
        var title=Assert.Single(header.Descendants(),e=>(string?)e.Attribute("Text")=="{Binding Title}");
        var shortStep=Assert.Single(header.Descendants(),e=>(string?)e.Attribute("Text")=="{Binding CompactNextStep}");
        Before(title,shortStep);
        Assert.Equal("{Binding CompactNextStep, Converter={StaticResource StrToVis}, FallbackValue=Collapsed}",(string?)shortStep.Attribute("Visibility"));
        Assert.Contains(header.Descendants(),e=>(string?)e.Attribute("Text")=="Подробнее");
        foreach(var field in new[]{"Observed","NextTest","CheckResult","Tradeoff"})
        {
            var detail=Assert.Single(evidence.Descendants(),e=>(string?)e.Attribute("Text")=="{Binding "+field+"}");
            Assert.DoesNotContain(header,detail.Ancestors());
            Assert.Equal("True",(string?)detail.Attribute("Focusable"));
            Assert.Equal("True",(string?)detail.Attribute("KeyboardNavigation.IsTabStop"));
            Assert.Equal("{StaticResource FocusRing}",(string?)detail.Attribute("FocusVisualStyle"));
            Assert.Equal("Wrap",(string?)detail.Attribute("TextWrapping"));
        }
        Assert.Contains(Id(result,"MonitorDetails").Descendants(),e=>(string?)e.Attribute("Text")=="{Binding Main.QuickMonitor.ResultText}");
        Assert.DoesNotContain(cards.Descendants(),e=>e.Attribute("Command") is not null);
        var adaptive=Id(result,"BrainAdaptiveRecheck");
        var memory=Id(result,"BrainPersonalMemory");
        Assert.Equal("{Binding Main.QuickMonitor.AdaptiveRecheckText}",(string?)adaptive.Attribute("Text"));
        Assert.Equal("{Binding Main.QuickMonitor.PersonalMemoryText}",(string?)memory.Attribute("Text"));
        Assert.Contains("StrToVis",(string?)memory.Attribute("Visibility"));
        Assert.Contains(Id(result,"MonitorDetails"),memory.Ancestors());
        var historical=Id(result,"MonitorActionResult");
        Assert.Equal("{Binding Main.QuickMonitor.PostActionText}",(string?)historical.Attribute("Text"));
        Assert.Contains(historical.Descendants(),e=>e.Name.LocalName=="DataTrigger" && (string?)e.Attribute("Binding")=="{Binding Main.QuickMonitor.AdaptiveRecheckText}" && (string?)e.Attribute("Value")=="{x:Null}");
        Assert.Contains(Id(result,"MonitorDetails").Descendants(),e=>(string?)e.Attribute("Text")=="{Binding Main.QuickMonitor.PostActionText}");
        Before(Id(result,"MonitorResultActions"),cards);
        Before(cards,Id(result,"MonitorDetails"));
    }

    [Fact]
    public void OneCtaAndOutcomeBindingsMatchTheActualBrainViewModelContract()
    {
        var vm=typeof(Opti.ViewModels.QuickMonitorViewModel);
        foreach(var property in new[]{"StartBrainCommand","CanStart","IsRunning","IsStopping","StopCommand","StatusText","RemainingText",
            "ProgressPercent","BrainObservationText","HomeObservationSummary","ResultText","DetailText","PlanText","PostActionText","BrainResolutionCards",
            "AdaptiveRecheckText","IsAdaptiveRechecking","PersonalMemoryText","ReviewPlanCommand","HasReviewPlan","OpenHtmlCommand"})
            Assert.NotNull(vm.GetProperty(property));
        Assert.Equal(typeof(IReadOnlyList<Opti.Workflow.Reports.PracticalResolutionCard>),vm.GetProperty("BrainResolutionCards")!.PropertyType);
        foreach(var field in new[]{"Title","Observed","NextTest","CheckResult","Tradeoff","CompactNextStep"})
            Assert.Equal(typeof(string),typeof(Opti.Workflow.Reports.PracticalResolutionCard).GetProperty(field)!.PropertyType);
    }

    [Fact]
    public void SecondaryStaticCheckIsDisclosedByDefaultExceptWhenBrainIsUnavailable()
    {
        var home = Load("Views/HomeView.xaml");
        var staticCheck = Id(home, "AnalyzeOnly");
        var automatic = Id(home, "HomeLegacyChecks");
        var scope = Id(home, "HomeAutomaticScope");
        Before(Id(home, "MonitorResult"), staticCheck);
        Assert.Equal("Проверить настройки", (string?)staticCheck.Attribute("Content"));
        Assert.Equal("{Binding AnalyzeCommand}", (string?)staticCheck.Attribute("Command"));
        Assert.Equal("{StaticResource LinkButton}", (string?)staticCheck.Attribute("Style"));
        var optional = Id(home, "HomeOptionalParameters");
        Assert.Same(optional, Assert.Single(staticCheck.Ancestors(), e => e.Name.LocalName == "Expander"));
        var optionalStyle = Assert.Single(optional.Elements(), e => e.Name.LocalName == "Expander.Style").Elements().Single();
        Assert.Equal("{StaticResource {x:Type Expander}}", (string?)optionalStyle.Attribute("BasedOn"));
        var expanded = Assert.Single(optionalStyle.Elements(), e => (string?)e.Attribute("Property") == "IsExpanded");
        Assert.Equal("False", (string?)expanded.Attribute("Value"));
        var fallback = Assert.Single(optionalStyle.Descendants(), e => e.Name.LocalName == "DataTrigger");
        Assert.Equal("{Binding Main.QuickMonitor.Available}", (string?)fallback.Attribute("Binding"));
        Assert.Equal("False", (string?)fallback.Attribute("Value"));
        Assert.Equal("True", (string?)Assert.Single(fallback.Elements(), e => (string?)e.Attribute("Property") == "IsExpanded").Attribute("Value"));
        Assert.Contains("Проверка настроек", (string?)Assert.Single(fallback.Elements(), e => (string?)e.Attribute("Property") == "Header").Attribute("Value"));
        Assert.Single(home.Descendants(), e => (string?)e.Attribute("Command") == "{Binding AnalyzeCommand}");
        Assert.DoesNotContain(optional, Id(home, "HomePrimaryAction").Ancestors());
        Assert.Contains(optional, automatic.Ancestors());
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
        Assert.Same(optional, Assert.Single(settings.Ancestors(), e => e.Name.LocalName == "Expander"));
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
