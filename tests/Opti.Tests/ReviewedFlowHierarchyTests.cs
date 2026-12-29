using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Source-only UI contracts. Native visual/keyboard/HC acceptance is a separate gate.</summary>
public sealed class ReviewedFlowHierarchyTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static XElement Page(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = name == "App"
                ? Path.Combine(dir.FullName, "src", "Opti.App", "App.xaml")
                : Path.Combine(dir.FullName, "src", "Opti.App", "Views", name + ".xaml");
            if (File.Exists(file)) return XElement.Load(file);
        }
        throw new FileNotFoundException(name);
    }

    private static XElement By(XElement page, XName key, string value) =>
        Assert.Single(page.Descendants(), e => (string?)e.Attribute(key) == value);
    private static XElement Id(XElement page, string id) => By(page, "AutomationProperties.AutomationId", id);
    private static void Before(XElement first, XElement second) =>
        Assert.True(XNode.DocumentOrderComparer.Compare(first, second) < 0);

    [Fact]
    public void TheDefaultPlanIsVisibleAndAnyPriorOptionalSelectionsRemainExplicitBeforeConfirmation()
    {
        var page = Page("StrategyView");
        var recommended = Id(page, "RecommendedPlan");
        var optional = Id(page, "OptionalPlan");
        var optionalList = By(optional, "ItemsSource", "{Binding OptionalFixes}");
        Assert.DoesNotContain(recommended.Ancestors(), e => e.Name.LocalName == "Expander");
        Assert.Contains(recommended.Descendants(), e => (string?)e.Attribute("ItemsSource") == "{Binding AutomaticFixes}");
        Assert.Contains(optional.Descendants(), e => ((string?)e.Attribute("Text"))?.Contains("SelectedOptionalCount") == true);
        var expand = By(optional, "Binding", "{Binding SelectedOptionalCount, Converter={StaticResource CountToVis}}");
        Assert.Equal("Visible", (string?)expand.Attribute("Value"));
        Assert.Contains(expand.Elements(), e => (string?)e.Attribute("Property") == "IsExpanded" && (string?)e.Attribute("Value") == "True");
        var apply = By(page, "Command", "{Binding ApplyCommand}");
        Assert.Equal("Подтвердить план", (string?)apply.Attribute("Content"));
        Assert.Same(apply, By(page, "Style", "{StaticResource FlowPrimaryButton}"));
        Assert.Contains(optional, optionalList.Ancestors());
        var count = Id(page, "OptionalSelectionSummary");
        Assert.Contains("SelectedOptionalCount", (string?)count.Attribute("Visibility"));
        Before(count, apply);
        var bar = Assert.Single(apply.Ancestors(), e => (string?)e.Attribute("Style") == "{StaticResource ActionBar}");
        Assert.Contains(bar, count.Ancestors());
        foreach (var binding in new[] { "{Binding IsChecked}", "{Binding BitLockerAcknowledged}" })
        {
            var check = By(page, "IsChecked", binding);
            Assert.DoesNotContain(check.Ancestors(), e => e.Name.LocalName == "Expander");
            Before(check, apply);
        }
        Assert.Equal("False", (string?)Id(page, "AbPlan").Attribute("IsExpanded"));
        Assert.Equal("False", (string?)Id(page, "PlanAdvice").Attribute("IsExpanded"));
    }

    [Fact]
    public void ActualApplyAndComparisonStatesPrecedeTechnicalDetailsAndNeverInventAcceleration()
    {
        var apply = Page("ApplyView");
        var headline = By(apply, "Text", "{Binding Headline}");
        var log = By(apply, "ItemsSource", "{Binding Log}");
        var readback = By(apply, "Text", "{Binding ReadbackEvidenceNotice}");
        var next = By(apply, "Command", "{Binding ContinueCommand}");
        Assert.Contains(apply.Descendants(), e => ((string?)e.Attribute("Text"))?.Contains("Эффект скорости не определяется по записи настроек") == true);
        Before(headline, log);
        Before(readback, log);
        Before(log, next);
        Assert.DoesNotContain(log.Ancestors(), e => e.Name.LocalName == "Expander");
        var compare = Page("CompareView");
        var verdict = Id(compare, "ComparisonVerdictSurface");
        var records = By(compare, "ItemsSource", "{Binding AppliedFixes}");
        var cards = By(compare, "ItemsSource", "{Binding Cards}");
        Assert.Contains(verdict.Descendants(), e => (string?)e.Attribute("Text") == "Эффект не подтверждён"
            && (string?)e.Attribute("Visibility") == "{Binding ShowVerdict, Converter={StaticResource InvBoolToVis}}");
        Assert.DoesNotContain(By(compare, "Text", "{Binding NextStep}").Ancestors(), e => e.Name.LocalName == "Expander");
        Before(verdict, records);
        Before(records, cards);
        Before(cards, Id(compare, "ComparisonCharts"));
        Assert.Equal("False", (string?)Id(compare, "ComparisonCharts").Attribute("IsExpanded"));
        Assert.Equal("False", (string?)Id(compare, "ComparisonExports").Attribute("IsExpanded"));
        Assert.Contains(records.Descendants(), e => ((string?)e.Attribute("Command"))?.Contains("RollbackFixCommand") == true);
    }

    [Fact]
    public void SharedPrimaryStyleIsSolidNativeAndDisclosureRetainsKeyboardSemantics()
    {
        var resources = Page("FlowActionStyles");
        var shared = Page("App");
        var primary = By(shared, X + "Key", "FlowPrimaryButton");
        Assert.Equal("{StaticResource AccentButton}", (string?)primary.Attribute("BasedOn"));
        Assert.DoesNotContain(primary.Descendants(), e => (string?)e.Attribute("Property") is "Template" or "Background" or "Foreground");
        var common = By(shared, X + "Key", "AccentButton");
        Assert.DoesNotContain(common.Descendants(), e => e.Name.LocalName == "LinearGradientBrush"
            || ((string?)e.Attribute("Value"))?.Contains("Gradient") == true);
        Assert.Contains(common.Elements(), e => (string?)e.Attribute("Property") == "Background" && (string?)e.Attribute("Value") == "{DynamicResource AccentFillColorDefaultBrush}");
        Assert.Contains(common.Elements(), e => (string?)e.Attribute("Property") == "Foreground" && (string?)e.Attribute("Value") == "{DynamicResource TextOnAccentFillColorPrimaryBrush}");
        var disclosure = By(resources, X + "Key", "FlowRowDisclosure");
        var toggle = Assert.Single(disclosure.Descendants(), e => e.Name.LocalName == "ToggleButton");
        Assert.Equal("{Binding IsExpanded, RelativeSource={RelativeSource TemplatedParent}, Mode=TwoWay}", (string?)toggle.Attribute("IsChecked"));
        Assert.Equal("{DynamicResource FocusRing}", (string?)toggle.Attribute("FocusVisualStyle"));
        Assert.Null(toggle.Attribute("Command"));
        foreach (var view in new[] { "StrategyView", "ApplyView", "CompareView" })
            Assert.Contains(Page(view).Descendants(), e => (string?)e.Attribute("Source") == "FlowActionStyles.xaml");
    }
}
