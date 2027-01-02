using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Source-level presentation guards, not rendered WPF, UIA or Windows theme tests.</summary>
public sealed class HomeVisualHierarchyTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Resources = Load("App.xaml");
    private static readonly XElement Home = Load("Views/HomeView.xaml");
    private static readonly XElement Analysis = Load("Views/AnalysisView.xaml");

    private static XElement Load(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", relative);
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException(relative);
    }

    private static XElement Style(string key) =>
        Assert.Single(Resources.Descendants(), e => (string?)e.Attribute(X + "Key") == key);

    private static XElement By(XElement view, XName property, string value) =>
        Assert.Single(view.Descendants(), e => (string?)e.Attribute(property) == value);

    [Fact]
    public void SharedHierarchyIsOptInAndInheritsThemeAndHeadingSemantics()
    {
        foreach (var (key, basis) in new[]
                 {
                     ("WorkspacePageTitle", "PageTitle"),
                     ("WorkspaceCardTitle", "SectionTitle"),
                     ("WorkspaceSurface", "Card"),
                 })
        {
            var style = Style(key);
            Assert.Equal($"{{StaticResource {basis}}}", (string?)style.Attribute("BasedOn"));
            Assert.DoesNotContain(style.Descendants(), e => (string?)e.Attribute("Property")
                is "Foreground" or "Background" or "FocusVisualStyle" or "Template"
                or "AutomationProperties.HeadingLevel" or "TextWrapping");
        }

        Assert.Equal("Главная", (string?)Home.Attribute("AutomationProperties.Name"));
        Assert.DoesNotContain(Home.Descendants(), e => (string?)e.Attribute("Text") == "Opti Brain");
        var heading=By(By(Home, "AutomationProperties.AutomationId", "HomeLaunch").Descendants().Single(e => (string?)e.Attribute("Content") == "{Binding PrimaryAction}"),"Text","{Binding Heading}");
        Assert.Equal("{StaticResource WorkspacePageTitle}", (string?)heading.Attribute("Style"));
        Assert.Equal("Level1", (string?)heading.Attribute("AutomationProperties.HeadingLevel"));
        var analysisHeading=By(Analysis,"AutomationProperties.AutomationId","AnalysisHeading");
        var analysisStyle=Assert.Single(analysisHeading.Descendants(), e=>e.Name.LocalName=="Style");
        Assert.Equal("{StaticResource WorkspacePageTitle}",(string?)analysisStyle.Attribute("BasedOn"));
        Assert.Equal("Результаты анализа",Setter(analysisStyle,"Text"));
        Assert.Equal("{StaticResource WorkspaceCardTitle}", (string?)By(Analysis, "Text", "Снимок ПК и цель отчёта").Attribute("Style"));
    }

    [Fact]
    public void ColdHomeHasOneSolidReadOnlyPrimaryAndNoDecorativeHero()
    {
        var launch = By(Home, "AutomationProperties.AutomationId", "HomeLaunch");
        var primary = By(launch, "AutomationProperties.AutomationId", "HomePrimaryAction");
        Assert.Equal("{Binding Title}", (string?)primary.Attribute("Content"));
        Assert.Equal("{Binding Title}", (string?)primary.Attribute("AutomationProperties.Name"));
        Assert.Equal("{Binding DataContext.ExecutePrimaryCommand, RelativeSource={RelativeSource AncestorType={x:Type UserControl}}}", (string?)primary.Attribute("Command"));
        Assert.Equal("{Binding}", (string?)primary.Attribute("CommandParameter"));
        Assert.Equal("{StaticResource HomePrimaryButton}", (string?)primary.Attribute("Style"));
        Assert.Equal("48", Setter(By(Home, X + "Key", "HomePrimaryButton"), "MinHeight"));
        Assert.Equal("680",(string?)launch.Attribute("MaxWidth"));
        Assert.Equal("{DynamicResource CardBackgroundFillColorDefaultBrush}",(string?)launch.Attribute("Background"));
        var glyph=By(launch,"Text","{Binding StateGlyph}");
        Assert.Contains("StrToVis",(string?)glyph.Attribute("Visibility"));
        Assert.DoesNotContain(launch.Descendants(), e => e.Name.LocalName is "Canvas" or "Viewbox" or "LinearGradientBrush");
        Assert.Equal("{Binding Hint}", (string?)By(launch, "AutomationProperties.AutomationId", "HomePrimaryHint").Attribute("Text"));
        Assert.Equal("{Binding Hint}", (string?)primary.Attribute("AutomationProperties.HelpText"));
        var style = By(Home, X + "Key", "HomePrimaryButton");
        Assert.Equal("{DynamicResource AccentFillColorDefaultBrush}", Setter(style, "Background"));
        Assert.Equal("{DynamicResource TextOnAccentFillColorPrimaryBrush}", Setter(style, "Foreground"));
    }

    private static string? Setter(XElement scope, string property) =>
        (string?)Assert.Single(scope.Elements(), e => (string?)e.Attribute("Property") == property).Attribute("Value");

    [Fact]
    public void CurrentSummaryAndPrimaryPrecedeVariableResultsWithoutNewActions()
    {
        var result = By(Home, "AutomationProperties.AutomationId", "MonitorResult");
        var launch = By(Home, "AutomationProperties.AutomationId", "HomeLaunch");
        var primary = By(launch, "AutomationProperties.AutomationId", "HomePrimaryAction");
        // The current immutable hint is kept in reading order before the CTA;
        // the complete optional result remains reachable, not above the fold.
        var hint = By(launch, "AutomationProperties.AutomationId", "HomePrimaryHint");
        Assert.Equal("{Binding Hint}", (string?)hint.Attribute("Text"));
        Assert.DoesNotContain(launch.Descendants(), e => (string?)e.Attribute("Text") == "Следующий шаг");
        Assert.True(XNode.DocumentOrderComparer.Compare(hint, primary) < 0);
        Assert.True(XNode.DocumentOrderComparer.Compare(launch, result) < 0);
        Assert.Same(launch.Parent, result.Parent);
        foreach (var id in new[]
        {
            "ClosedLoopTrialApproval", "ClosedLoopTrialReceipt", "MonitorPlanStatus",
            "MonitorActionResult", "BrainAdaptiveRecheck", "BrainResolvedChoices"
        })
            Assert.True(XNode.DocumentOrderComparer.Compare(primary, By(result, "AutomationProperties.AutomationId", id)) < 0);
        var disclosure = By(Home, "AutomationProperties.AutomationId", "MonitorDetails");
        Assert.True(XNode.DocumentOrderComparer.Compare(result, disclosure) < 0);
        Assert.Equal("Подробнее", (string?)disclosure.Attribute("Header"));
        Assert.Equal("False", (string?)disclosure.Attribute("IsExpanded"));
        foreach (var id in new[] { "MonitorResultActions", "BrainEvidenceLinks", "FullMonitorResult", "HomeStaticCheck", "HomeResultLinks", "HomeSecondaryRoutes" })
            Assert.Contains(disclosure, By(Home, "AutomationProperties.AutomationId", id).Ancestors());
        Assert.DoesNotContain(disclosure, primary.Ancestors());
        // Long, real recovery guidance and cancellation stay available first;
        // this visual reordering never bypasses recovery to offer new work.
        foreach (var id in new[] { "OpenHistoryRecovery", "ResumeSession", "CancelAnalysis" })
            Assert.True(XNode.DocumentOrderComparer.Compare(By(Home, "AutomationProperties.AutomationId", id), primary) < 0);
        Assert.Single(Home.Descendants(), e => (string?)e.Attribute("Style") == "{StaticResource HomePrimaryButton}");
        Assert.Equal("{Binding PrimaryAction}", (string?)Assert.Single(primary.Ancestors(), e => e.Name.LocalName == "ContentControl").Attribute("Content"));
        Assert.Equal("{Binding}", (string?)primary.Attribute("CommandParameter"));
        Assert.Equal("{Binding PrimaryAction.Title, Converter={StaticResource StrToVis}, FallbackValue=Collapsed}", (string?)launch.Attribute("Visibility"));
        var details = By(launch, "AutomationProperties.AutomationId", "HomeAppliedDetails");
        Assert.Equal("{StaticResource LinkButton}", (string?)details.Attribute("Style"));
        Assert.Equal("{Binding}", (string?)details.Attribute("CommandParameter"));
        Assert.Equal("{Binding HasDetails, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}", (string?)details.Attribute("Visibility"));
        Assert.Equal("{Binding DataContext.OpenNextDetailsCommand, RelativeSource={RelativeSource AncestorType={x:Type UserControl}}}", (string?)details.Attribute("Command"));
        Assert.Equal("{StaticResource LinkButton}", (string?)By(result, "AutomationProperties.AutomationId", "ApproveClosedLoopTrial").Attribute("Style"));
        Assert.DoesNotContain(Home.Descendants(), e => (string?)e.Attribute("Command") is "{Binding Main.QuickMonitor.StartBrainCommand}" or "{Binding Main.QuickMonitor.ReviewPlanCommand}");
        Assert.DoesNotContain(new[] { primary, details }, e => e.Attribute("Click") is not null);
        Assert.DoesNotContain(Home.Descendants(), e => (string?)e.Attribute("IsDefault") == "True");
    }

    [Fact]
    public void ContextualNextActionIsSeparateAndSecondaryWithoutLosingItsExactToken()
    {
        var launch = By(Home, "AutomationProperties.AutomationId", "HomeLaunch");
        var primary = By(launch, "AutomationProperties.AutomationId", "HomePrimaryAction");
        var primaryCard = Assert.Single(primary.Ancestors(), e=>e.Name.LocalName=="ContentControl");
        var next = By(launch, "AutomationProperties.AutomationId", "HomeNextActionCard");
        var action = By(next, "AutomationProperties.AutomationId", "HomeNextAction");
        var details = By(next, "AutomationProperties.AutomationId", "HomeAppliedDetails");
        var heading = By(next, "AutomationProperties.AutomationId", "HomeNextHeading");
        var hint = By(next, "AutomationProperties.AutomationId", "HomeNextHint");
        Assert.Same(primaryCard.Parent, next.Parent);
        Assert.Equal("{Binding PrimaryAction}", (string?)primaryCard.Attribute("Content"));
        Assert.Equal("{Binding NextAction}", (string?)next.Attribute("Content"));
        Assert.Equal("{Binding NextAction.Title, Converter={StaticResource StrToVis}, FallbackValue=Collapsed}", (string?)next.Attribute("Visibility"));
        Assert.True(XNode.DocumentOrderComparer.Compare(primary,next) < 0);
        Assert.True(XNode.DocumentOrderComparer.Compare(heading,hint) < 0);
        Assert.True(XNode.DocumentOrderComparer.Compare(hint,action) < 0);
        Assert.Equal("{Binding Heading}", (string?)heading.Attribute("Text"));
        Assert.Equal("Level2", (string?)heading.Attribute("AutomationProperties.HeadingLevel"));
        Assert.Equal("{Binding Hint}", (string?)hint.Attribute("Text"));
        Assert.Equal("Polite", (string?)hint.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("Wrap", (string?)hint.Attribute("TextWrapping"));
        Assert.Equal("{Binding Title}", (string?)action.Attribute("Content"));
        Assert.Equal("{Binding Title}", (string?)action.Attribute("AutomationProperties.Name"));
        Assert.Equal("{Binding Hint}", (string?)action.Attribute("AutomationProperties.HelpText"));
        Assert.Equal("{Binding DataContext.ExecuteNextCommand, RelativeSource={RelativeSource AncestorType={x:Type UserControl}}}", (string?)action.Attribute("Command"));
        Assert.Equal("{Binding DataContext.OpenNextDetailsCommand, RelativeSource={RelativeSource AncestorType={x:Type UserControl}}}", (string?)details.Attribute("Command"));
        Assert.Equal("{Binding HasDetails, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}", (string?)details.Attribute("Visibility"));
        foreach(var button in new[]{action,details})
        {
            Assert.Equal("{Binding}", (string?)button.Attribute("CommandParameter"));
            Assert.Equal("{StaticResource LinkButton}", (string?)button.Attribute("Style"));
            Assert.Equal("{StaticResource FocusRing}", (string?)button.Attribute("FocusVisualStyle"));
            Assert.Null(button.Attribute("Click"));
            Assert.Null(button.Attribute("IsDefault"));
            Assert.Same(next, Assert.Single(button.Ancestors(),e=>e.Name.LocalName=="ContentControl"));
        }
        Assert.DoesNotContain(primaryCard,next.Ancestors());
        Assert.DoesNotContain(next.Ancestors(),e=>e.Name.LocalName=="Expander");
        Assert.DoesNotContain(next.Descendants(),e=>e.Attribute("TextTrimming") is not null || e.Attribute("MaxHeight") is not null);
        Assert.Single(launch.Descendants(), e=>(string?)e.Attribute("Style")=="{StaticResource HomePrimaryButton}");
    }

    [Fact]
    public void IndependentDriftWarningFollowsMainActionWithoutHidingRecoveryOrReadout()
    {
        var launch = By(Home, "AutomationProperties.AutomationId", "HomeLaunch");
        var warning = By(Home, "AutomationProperties.AutomationId", "HomeDriftWarning");
        var readout = By(warning, "Text", "{Binding DriftText}");
        var history = By(warning, "AutomationProperties.AutomationId", "OpenDriftHistory");
        var restore = By(warning, "AutomationProperties.AutomationId", "RestoreDrift");
        Assert.True(XNode.DocumentOrderComparer.Compare(launch, warning) < 0);
        Assert.True(XNode.DocumentOrderComparer.Compare(warning, By(Home, "AutomationProperties.AutomationId", "MonitorResult")) < 0);
        Assert.Same(launch.Parent, warning.Parent);
        Assert.Equal("680", (string?)warning.Attribute("MaxWidth"));
        Assert.Equal("{Binding DriftText, Converter={StaticResource StrToVis}}", (string?)warning.Attribute("Visibility"));
        Assert.Equal("{Binding IsIdle}", (string?)warning.Attribute("IsEnabled"));
        Assert.Equal("Wrap", (string?)readout.Attribute("TextWrapping"));
        Assert.Equal("Polite", (string?)readout.Attribute("AutomationProperties.LiveSetting"));
        Assert.True(XNode.DocumentOrderComparer.Compare(readout, history) < 0);
        Assert.True(XNode.DocumentOrderComparer.Compare(readout, restore) < 0);
        Assert.Equal("{Binding OpenHistoryCommand}", (string?)history.Attribute("Command"));
        Assert.Equal("{Binding RestoreDriftCommand}", (string?)restore.Attribute("Command"));
        Assert.Equal("Повторно применить настройки Opti", (string?)restore.Attribute("Content"));
        Assert.Equal("{Binding HasDriftChanges, Converter={StaticResource BoolToVis}}", (string?)restore.Attribute("Visibility"));
        Assert.Contains("Это не откат", (string?)restore.Attribute("AutomationProperties.HelpText"));
        foreach (var button in new[]{history,restore})
        {
            Assert.Equal("{StaticResource LinkButton}", (string?)button.Attribute("Style"));
            Assert.Equal("{StaticResource FocusRing}", (string?)button.Attribute("FocusVisualStyle"));
            Assert.Null(button.Attribute("Click"));
            Assert.Null(button.Attribute("IsDefault"));
        }
        Assert.DoesNotContain(warning.Descendants(), e => e.Attribute("TextTrimming") is not null || e.Attribute("MaxHeight") is not null);
    }

    [Fact]
    public void StaticInspectionAndAutomaticActionAreSeparateFromThePrimaryAndKeepConsent()
    {
        var disclosure = By(Home, "AutomationProperties.AutomationId", "HomeLegacyChecks");
        var apply = By(disclosure, "AutomationProperties.AutomationId", "OptimizePc");
        var inspect = By(Home, "AutomationProperties.AutomationId", "AnalyzeOnly");
        Assert.Equal("False", (string?)disclosure.Attribute("IsExpanded"));
        Assert.Equal("{Binding AnalyzeCommand}", (string?)inspect.Attribute("Command"));
        Assert.Equal("{Binding MaximumCommand}", (string?)apply.Attribute("Command"));
        Assert.Same(By(Home, "AutomationProperties.AutomationId", "HomeOptionalParameters"),
            inspect.Ancestors().First(e => e.Name.LocalName == "Expander"));
        Assert.Null(apply.Attribute("Style"));
        Assert.Equal("{StaticResource LinkButton}", (string?)inspect.Attribute("Style"));
        foreach (var button in new[] { apply, inspect })
        {
            Assert.Equal("{StaticResource FocusRing}", (string?)button.Attribute("FocusVisualStyle"));
            Assert.Null(button.Attribute("IsDefault"));
        }
        var consent = By(disclosure, "AutomationProperties.AutomationId", "HomeDeletionConsent");
        Assert.True(XNode.DocumentOrderComparer.Compare(consent, apply) < 0);
        Assert.True(XNode.DocumentOrderComparer.Compare(inspect, consent) < 0);
    }

    [Fact]
    public void LastObservationUsesFlatBoundedRowsAndOneDisclosureKeepsEveryExactField()
    {
        var result = By(Home, "AutomationProperties.AutomationId", "MonitorResult");
        var status=By(result,X+"Name","MonitorResultReading");
        Assert.Null(status.Attribute("AutomationProperties.HeadingLevel"));
        Assert.Equal("{StaticResource Secondary}",(string?)Assert.Single(status.Descendants(),e=>e.Name.LocalName=="Style").Attribute("BasedOn"));
        var brief = By(result, X + "Name", "BrainResolutionList");
        Assert.Equal("{Binding Main.QuickMonitor.HomeBriefCards}", (string?)brief.Attribute("ItemsSource"));
        Assert.Equal("{Binding RelativeSource={RelativeSource Self}, Path=HasItems, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}", (string?)brief.Attribute("Visibility"));
        Assert.DoesNotContain(brief.Descendants(), e => e.Name.LocalName is "Expander" or "Button");
        var separator=Assert.Single(brief.Descendants(),e=>e.Name.LocalName=="Border");
        Assert.Equal("0,0,0,1",(string?)separator.Attribute("BorderThickness"));
        Assert.Null(separator.Attribute("Background"));
        var row = By(brief, "AutomationProperties.AutomationId", "BrainBriefTitle");
        Assert.Equal("{Binding CompactNextStep}", (string?)row.Attribute("AutomationProperties.HelpText"));
        Assert.Equal("Wrap", (string?)row.Attribute("TextWrapping"));
        Assert.Equal("True", (string?)row.Attribute("Focusable"));
        Assert.Equal("True", (string?)row.Attribute("KeyboardNavigation.IsTabStop"));
        Assert.Equal("{StaticResource FocusRing}", (string?)row.Attribute("FocusVisualStyle"));
        var titleStyle = Assert.Single(row.Descendants(), e => e.Name.LocalName == "Style");
        Assert.Equal("{StaticResource Body}", (string?)titleStyle.Attribute("BasedOn"));
        string? Setter(XElement scope, string property) => (string?)Assert.Single(scope.Elements(),
            e => e.Name.LocalName == "Setter" && (string?)e.Attribute("Property") == property).Attribute("Value");
        Assert.Equal("{Binding Title}", Setter(titleStyle, "Text"));
        Assert.Equal("{Binding Title}", Setter(titleStyle, "AutomationProperties.Name"));
        Assert.Null(row.Attribute("Foreground"));
        Assert.DoesNotContain(titleStyle.Elements(), e => (string?)e.Attribute("Property") == "Foreground");
        var severityTriggers = titleStyle.Descendants().Where(e => e.Name.LocalName == "DataTrigger").ToArray();
        Assert.Equal(2, severityTriggers.Length);
        Assert.All(severityTriggers, e => Assert.Equal("{Binding DisplaySeverity}", (string?)e.Attribute("Binding")));
        var critical = Assert.Single(severityTriggers, e => (string?)e.Attribute("Value") == "{x:Static findings:Severity.Critical}");
        Assert.Equal("{Binding Title, StringFormat='! Критично: {0}'}", Setter(critical, "Text"));
        Assert.Equal("{Binding Title, StringFormat='Критично: {0}'}", Setter(critical, "AutomationProperties.Name"));
        Assert.Equal("{DynamicResource OptiToneBadBrush}", Setter(critical, "Foreground"));
        var important = Assert.Single(severityTriggers, e => (string?)e.Attribute("Value") == "{x:Static findings:Severity.Important}");
        Assert.Equal("{Binding Title, StringFormat='Важно: {0}'}", Setter(important, "Text"));
        Assert.Equal("{Binding Title, StringFormat='Важно: {0}'}", Setter(important, "AutomationProperties.Name"));
        Assert.Equal("{DynamicResource OptiToneWarnBrush}", Setter(important, "Foreground"));
        var metric = By(brief, "Text", "{Binding BriefObserved}");
        Assert.Equal("{Binding BriefObserved, Converter={StaticResource StrToVis}, FallbackValue=Collapsed}", (string?)metric.Attribute("Visibility"));
        Assert.Equal("{StaticResource Secondary}", (string?)metric.Attribute("Style"));
        Assert.Equal("Wrap", (string?)metric.Attribute("TextWrapping"));
        Assert.Equal("Right", (string?)metric.Attribute("TextAlignment"));
        Assert.Equal("0", (string?)row.Attribute("Grid.Column"));
        Assert.Equal("1", (string?)metric.Attribute("Grid.Column"));
        Assert.Same(row.Parent, metric.Parent);
        Assert.Equal(new[]{"2*","*"}, row.Parent!.Descendants().Where(e => e.Name.LocalName == "ColumnDefinition").Select(e => (string?)e.Attribute("Width")).ToArray());
        Assert.Null(metric.Attribute("TextTrimming"));
        var full = By(Home, "AutomationProperties.AutomationId", "MonitorDetails");
        Assert.Equal("False", (string?)full.Attribute("IsExpanded"));
        Assert.DoesNotContain(full, brief.Ancestors());
        var all = By(full, "AutomationProperties.AutomationId", "BrainFullResolutionList");
        Assert.Equal("{Binding Main.QuickMonitor.BrainResolutionCards}", (string?)all.Attribute("ItemsSource"));
        foreach (var field in new[] {"Observed", "NextTest", "CheckResult", "Tradeoff"})
        {
            var detail = By(all, "Text", "{Binding " + field + "}");
            Assert.Equal("True", (string?)detail.Attribute("Focusable"));
            Assert.Equal("True", (string?)detail.Attribute("KeyboardNavigation.IsTabStop"));
            Assert.Equal("{StaticResource FocusRing}", (string?)detail.Attribute("FocusVisualStyle"));
            Assert.Equal("Wrap", (string?)detail.Attribute("TextWrapping"));
        }
        Assert.DoesNotContain(all.Descendants(), e => e.Name.LocalName == "Expander" || e.Attribute("MaxHeight") is not null || e.Attribute("TextTrimming") is not null || e.Attribute("Command") is not null);
        Assert.Contains(full.Descendants(), e => (string?)e.Attribute("Text") == "{Binding Main.QuickMonitor.ResultText}");
        Assert.Contains(full.Descendants(), e => (string?)e.Attribute("Command") == "{Binding Main.QuickMonitor.OpenHtmlCommand}");
        // No other disclosure on the initial surface. All nested option controls remain reachable inside this one expander.
        Assert.All(Home.Descendants().Where(e => e.Name.LocalName == "Expander" && e != full), e => Assert.Contains(full, e.Ancestors()));
        foreach (var id in new[] { "ClosedLoopTrialApproval", "ClosedLoopTrialReceipt", "MonitorPlanStatus", "MonitorActionResult", "BrainAdaptiveRecheck" })
            Assert.DoesNotContain(full, By(result, "AutomationProperties.AutomationId", id).Ancestors());
    }

}
