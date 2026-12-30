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

        Assert.Equal("{StaticResource WorkspacePageTitle}", (string?)By(Home, "Text", "Opti Brain").Attribute("Style"));
        Assert.Equal("{StaticResource WorkspacePageTitle}", (string?)By(Analysis, "Text", "Результаты анализа").Attribute("Style"));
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
        var summary = By(launch, "AutomationProperties.AutomationId", "HomeResultSummary");
        var hint = By(launch, "AutomationProperties.AutomationId", "HomePrimaryHint");
        Assert.Equal("Следующий шаг", (string?)summary.Attribute("Text"));
        Assert.Equal("Level2", (string?)summary.Attribute("AutomationProperties.HeadingLevel"));
        Assert.Equal("{Binding DataContext.Main.QuickMonitor.HasResult, RelativeSource={RelativeSource AncestorType={x:Type UserControl}}, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}", (string?)summary.Attribute("Visibility"));
        Assert.Equal("{Binding Hint}", (string?)hint.Attribute("Text"));
        Assert.True(XNode.DocumentOrderComparer.Compare(summary, hint) < 0);
        Assert.True(XNode.DocumentOrderComparer.Compare(hint, primary) < 0);
        Assert.True(XNode.DocumentOrderComparer.Compare(launch, result) < 0);
        Assert.Same(launch.Parent, result.Parent);
        foreach (var id in new[]
        {
            "ClosedLoopTrialApproval", "ClosedLoopTrialReceipt", "MonitorPlanStatus",
            "MonitorActionResult", "BrainAdaptiveRecheck", "MonitorResultActions",
            "BrainResolvedChoices", "BrainEvidenceLinks", "MonitorDetails"
        })
            Assert.True(XNode.DocumentOrderComparer.Compare(primary, By(result, "AutomationProperties.AutomationId", id)) < 0);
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
        Assert.Equal("{Binding DataContext.OpenPrimaryDetailsCommand, RelativeSource={RelativeSource AncestorType={x:Type UserControl}}}", (string?)details.Attribute("Command"));
        Assert.Equal("{StaticResource LinkButton}", (string?)By(result, "AutomationProperties.AutomationId", "ApproveClosedLoopTrial").Attribute("Style"));
        Assert.DoesNotContain(Home.Descendants(), e => (string?)e.Attribute("Command") is "{Binding Main.QuickMonitor.StartBrainCommand}" or "{Binding Main.QuickMonitor.ReviewPlanCommand}");
        Assert.DoesNotContain(new[] { primary, details }, e => e.Attribute("Click") is not null);
        Assert.DoesNotContain(Home.Descendants(), e => (string?)e.Attribute("IsDefault") == "True");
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
            Assert.Single(inspect.Ancestors(), e => e.Name.LocalName == "Expander"));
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
    public void LastObservationLabelAndOneCompactDisclosurePerCardRetainEveryExactField()
    {
        var result = By(Home, "AutomationProperties.AutomationId", "MonitorResult");
        var heading = result.Elements().First();
        Assert.Equal("Последняя проверка", (string?)heading.Attribute("Text"));
        var list = By(result, X + "Name", "BrainResolutionList");
        var card = Assert.Single(list.Descendants(), e => e.Name.LocalName == "Expander");
        Assert.Equal("False", (string?)card.Attribute("IsExpanded"));
        Assert.Equal("{Binding}", (string?)card.Attribute("Header"));
        var header = Assert.Single(card.Elements(), e => e.Name.LocalName == "Expander.HeaderTemplate");
        Assert.Contains(header.Descendants(), e => (string?)e.Attribute("Text") == "Подробнее");
        var title = By(header, "Text", "{Binding Title}");
        var shortStep = By(header, "Text", "{Binding CompactNextStep}");
        Assert.Equal("{Binding CompactNextStep, Converter={StaticResource StrToVis}, FallbackValue=Collapsed}", (string?)shortStep.Attribute("Visibility"));
        Assert.True(XNode.DocumentOrderComparer.Compare(title, shortStep) < 0);
        foreach (var field in new[] {"Observed", "NextTest", "CheckResult", "Tradeoff"})
        {
            var detail = By(card, "Text", "{Binding " + field + "}");
            Assert.DoesNotContain(header, detail.Ancestors());
            Assert.Equal("True", (string?)detail.Attribute("Focusable"));
            Assert.Equal("True", (string?)detail.Attribute("KeyboardNavigation.IsTabStop"));
            Assert.Equal("{StaticResource FocusRing}", (string?)detail.Attribute("FocusVisualStyle"));
            Assert.Equal("Wrap", (string?)detail.Attribute("TextWrapping"));
        }
        Assert.DoesNotContain(list.Descendants(), e => e.Attribute("MaxHeight") is not null || e.Attribute("TextTrimming") is not null || e.Attribute("Command") is not null);
        var full = By(result, "AutomationProperties.AutomationId", "MonitorDetails");
        Assert.Contains(full.Descendants(), e => (string?)e.Attribute("Text") == "{Binding Main.QuickMonitor.ResultText}");
        Assert.Contains(result.Descendants(), e => (string?)e.Attribute("Command") == "{Binding Main.QuickMonitor.OpenHtmlCommand}");
    }

}
