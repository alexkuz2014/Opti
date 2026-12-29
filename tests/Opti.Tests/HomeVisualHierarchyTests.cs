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
        var primary = By(launch, "AutomationProperties.AutomationId", "StartQuickMonitor");
        var next = By(Home, X + "Key", "HomeNextObservationButton");
        Assert.Equal("Ускорить", Setter(next, "Content"));
        Assert.Equal("Ускорить", Setter(next, "AutomationProperties.Name"));
        Assert.Equal("{Binding Main.QuickMonitor.StartBrainCommand}", (string?)primary.Attribute("Command"));
        Assert.Equal("{StaticResource HomeNextObservationButton}", (string?)primary.Attribute("Style"));
        Assert.Equal("{StaticResource HomePrimaryButton}", (string?)next.Attribute("BasedOn"));
        Assert.Equal("48", Setter(By(Home, X + "Key", "HomePrimaryButton"), "MinHeight"));
        Assert.DoesNotContain(launch.Descendants(), e => e.Name.LocalName is "Canvas" or "Viewbox" or "LinearGradientBrush");
        Assert.Contains("Ничего не меняем без подтверждения", (string?)By(launch, "AutomationProperties.AutomationId", "QuickMonitorScope").Attribute("Text"));
        var style = By(Home, X + "Key", "HomePrimaryButton");
        Assert.Equal("{DynamicResource AccentFillColorDefaultBrush}", Setter(style, "Background"));
        Assert.Equal("{DynamicResource TextOnAccentFillColorPrimaryBrush}", Setter(style, "Foreground"));
    }

    private static string? Setter(XElement scope, string property) =>
        (string?)Assert.Single(scope.Elements(), e => (string?)e.Attribute("Property") == property).Attribute("Value");

    [Fact]
    public void PreparedResultTakesPriorityAndRepeatCannotLookLikeAnotherPrimaryAction()
    {
        var result = By(Home, "AutomationProperties.AutomationId", "MonitorResult");
        var launch = By(Home, "AutomationProperties.AutomationId", "HomeLaunch");
        var review = By(result, "AutomationProperties.AutomationId", "ReviewMonitorPlan");
        Assert.True(XNode.DocumentOrderComparer.Compare(result, launch) < 0);
        Assert.Equal("{StaticResource HomeReviewPlanButton}", (string?)review.Attribute("Style"));
        var reviewStyle = By(Home, X + "Key", "HomeReviewPlanButton");
        Assert.Equal("{StaticResource HomePrimaryButton}", (string?)reviewStyle.Attribute("BasedOn"));
        var secondaryReview = Assert.Single(reviewStyle.Descendants(), e => e.Name.LocalName == "DataTrigger" &&
            (string?)e.Attribute("Binding") == "{Binding Main.QuickMonitor.HasTrialApproval}" && (string?)e.Attribute("Value") == "True");
        Assert.Equal("{DynamicResource CardBackgroundFillColorDefaultBrush}", Setter(secondaryReview, "Background"));
        Assert.Equal("{DynamicResource TextFillColorPrimaryBrush}", Setter(secondaryReview, "Foreground"));
        Assert.Equal("36", Setter(secondaryReview, "MinHeight"));
        Assert.Equal("{Binding Main.QuickMonitor.HasReviewPlan, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}", (string?)review.Attribute("Visibility"));
        Assert.Equal("{Binding Main.QuickMonitor.ReviewPlanCommand}", (string?)review.Attribute("Command"));
        var next = By(Home, X + "Key", "HomeNextObservationButton");
        var repeat = Assert.Single(next.Descendants(), e => e.Name.LocalName == "DataTrigger" &&
            (string?)e.Attribute("Binding") == "{Binding Main.QuickMonitor.HasResult}" && (string?)e.Attribute("Value") == "True");
        Assert.Equal("Повторить проверку", Setter(repeat, "Content"));
        Assert.Equal(Setter(repeat, "Content"), Setter(repeat, "AutomationProperties.Name"));
        Assert.DoesNotContain(repeat.Elements(), e => (string?)e.Attribute("Property") is "Background" or "Foreground" or "MinHeight");
        var secondary = next.Descendants().Where(e => e.Name.LocalName == "MultiDataTrigger").ToArray();
        Assert.Equal(2, secondary.Length);
        foreach (var (trigger, action) in secondary.Zip(new[] { "HasReviewPlan", "HasTrialApproval" }))
        {
            Assert.Contains(trigger.Descendants(), e => (string?)e.Attribute("Binding") == "{Binding Main.QuickMonitor.HasResult}" && (string?)e.Attribute("Value") == "True");
            Assert.Contains(trigger.Descendants(), e => (string?)e.Attribute("Binding") == "{Binding Main.QuickMonitor." + action + "}" && (string?)e.Attribute("Value") == "True");
            Assert.Equal("{DynamicResource CardBackgroundFillColorDefaultBrush}", Setter(trigger, "Background"));
            Assert.Equal("{DynamicResource TextFillColorPrimaryBrush}", Setter(trigger, "Foreground"));
            Assert.Equal("{DynamicResource CardStrokeColorDefaultBrush}", Setter(trigger, "BorderBrush"));
            Assert.Equal("36", Setter(trigger, "MinHeight"));
        }
        Assert.Contains("заменит текущий результат", Setter(repeat, "AutomationProperties.HelpText"));
        var notice = By(launch, "AutomationProperties.AutomationId", "MonitorRepeatNotice");
        Assert.Contains("HasResult", (string?)notice.Attribute("Visibility"));
        Assert.True(XNode.DocumentOrderComparer.Compare(notice, By(launch, "AutomationProperties.AutomationId", "StartQuickMonitor")) < 0);
        Assert.Single(Home.Descendants(), e => (string?)e.Attribute("Command") == "{Binding Main.QuickMonitor.StartBrainCommand}");
        Assert.Single(Home.Descendants(), e => (string?)e.Attribute("Command") == "{Binding Main.QuickMonitor.ReviewPlanCommand}");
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
}
