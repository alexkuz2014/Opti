using System.Xml.Linq;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;
using Opti.ViewModels;

namespace Opti.Tests;

/// <summary>Готовый снимок плана и разметка отчёта. Анализ, исправления и ссылки не запускаются.</summary>
public sealed class AnalysisExclusionReadingTests
{
    private static readonly XElement Row = LoadRow();

    private static XElement LoadRow()
    {
        for (var root = new DirectoryInfo(AppContext.BaseDirectory); root is not null; root = root.Parent)
        {
            var file = Path.Combine(root.FullName, "src", "Opti.App", "Views", "AnalysisView.xaml");
            if (!File.Exists(file)) continue;
            var items = XElement.Load(file).Descendants().Single(e => (string?)e.Attribute("ItemsSource") == "{Binding Findings}");
            return items.Descendants().Single(e => e.Name.LocalName == "Expander");
        }
        throw new FileNotFoundException("AnalysisView.xaml");
    }

    private static XElement Find(string key, string value) =>
        Assert.Single(Row.Descendants(), e => (string?)e.Attribute(key) == value);

    [Fact]
    public void CountBelongsToThisFindingNotTheWholePlanOrRemainingActions()
    {
        var finding = new Finding
        {
            Id = "power", Title = "Питание", Severity = Severity.Advice, Explanation = "Настройки от сети",
            FixIds = { FixIds.PowerAcTuning, FixIds.PowerSchemePerf, FixIds.PowerThrottlingOff }
        };
        var plan = new StrategyPlan
        {
            Goal = UserGoal.Smoothness, Device = new(DeviceClass.HybridLaptop, false, false, null),
            Fixes = { new PlannedFix { Fix = new PowerAcTuningFix(), Selected = true } },
            Excluded = { new ExcludedFix(FixIds.DisplayMaxHz, "исключено в настройках", ["display"]) }
        };
        AnalysisFinding Read() => new(finding, plan, new Dictionary<string, string>());
        var original = Read();
        Assert.Equal(0, original.ExcludedCount);
        plan.Excluded.Add(new ExcludedFix(FixIds.PowerSchemePerf, "не подходит для этого ПК", ["power"]));
        var mixed = Read();
        Assert.Equal(1, mixed.ExcludedCount);
        Assert.Contains("не подходит для этого ПК", Assert.Single(mixed.Excluded));
        plan.Excluded.Add(new ExcludedFix(FixIds.PowerThrottlingOff, "исключено в настройках", ["power"]));
        var updated = Read();
        Assert.Equal(2, updated.ExcludedCount);
        Assert.Equal(1, mixed.ExcludedCount);
        Assert.Equal(original.FixHint, updated.FixHint);
        Assert.Same(Assert.Single(plan.Fixes), Assert.Single(updated.Fixes).Plan);
        Assert.True(updated.Fixes[0].Plan.Selected);
    }

    [Fact]
    public void HeaderNamesOmittedSettingsWithoutReplacingSeverityOrTheIncludedAction()
    {
        var hint = Find("Text", "{Binding FixHint}");
        var tag = Find("Text", "{Binding ExcludedCount, StringFormat='Настроек вне плана: {0}'}");
        Assert.Equal("WrapPanel", hint.Parent!.Name.LocalName);
        Assert.Same(hint.Parent, tag.Parent!.Parent);
        Assert.Contains(hint.Parent, Find("Text", "{Binding SeverityText}").Ancestors());
        Assert.Equal("Wrap", (string?)tag.Attribute("TextWrapping"));
        Assert.Equal("{Binding ExcludedCount, Converter={StaticResource CountToVis}}", (string?)tag.Parent.Attribute("Visibility"));
        var header = Assert.Single(tag.Ancestors(), e => e.Name.LocalName == "Expander.Header");
        Assert.DoesNotContain(header.Descendants(), e => e.Attribute("Command") != null || e.Attribute("IsChecked") != null ||
            (string?)e.Attribute("Focusable") == "True" || (string?)e.Attribute("KeyboardNavigation.IsTabStop") == "True");
    }

    [Fact]
    public void ReasonsHaveTheirOwnHeadingAfterOptionsAndBeforeManualStepsOrLinks()
    {
        var heading = Find("Text", "Почему эти настройки не вошли в план");
        var reasons = Find("ItemsSource", "{Binding Excluded}");
        Assert.Equal("Level4", (string?)heading.Attribute("AutomationProperties.HeadingLevel"));
        Assert.Equal("{Binding ExcludedCount, Converter={StaticResource CountToVis}}", (string?)heading.Attribute("Visibility"));
        Assert.Same(reasons, heading.ElementsAfterSelf().First());
        Assert.Contains(heading.ElementsBeforeSelf(), e => (string?)e.Attribute("ItemsSource") == "{Binding Fixes}");
        foreach (var path in new[] { "Finding.ManualSteps", "Detail.LinkItems" })
            Assert.Contains(Find("ItemsSource", "{Binding " + path + "}"), reasons.ElementsAfterSelf());
    }

    [Fact]
    public void OnlyARealExpandedReasonAddsAReadOnlyKeyboardStop()
    {
        var reasons = Find("ItemsSource", "{Binding Excluded}");
        Assert.DoesNotContain(reasons.Ancestors(), e => e.Name.LocalName == "Expander.Header");
        Assert.Equal("Continue", (string?)reasons.Attribute("KeyboardNavigation.TabNavigation"));
        var text = Assert.Single(reasons.Descendants(), e => (string?)e.Attribute("Focusable") == "True");
        Assert.Equal("TextBlock", text.Name.LocalName);
        Assert.Equal("{Binding}", (string?)text.Attribute("Text"));
        Assert.Equal("{Binding Converter={StaticResource StrToVis}}", (string?)text.Attribute("Visibility"));
        Assert.Equal("Wrap", (string?)text.Attribute("TextWrapping"));
        Assert.Equal("True", (string?)text.Attribute("KeyboardNavigation.IsTabStop"));
        Assert.Equal("{StaticResource FocusRing}", (string?)text.Attribute("FocusVisualStyle"));
        Assert.DoesNotContain(reasons.DescendantsAndSelf(), e => e.Attribute("Command") != null || e.Attribute("IsChecked") != null ||
            e.Attribute("Width") != null || e.Attribute("TextTrimming") != null);
    }
}
