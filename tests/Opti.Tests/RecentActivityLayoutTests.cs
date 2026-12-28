using System.Xml.Linq;

namespace Opti.Tests;

public sealed class RecentActivityLayoutTests
{
    private static XElement Page(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", name + ".xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException(name);
    }

    [Fact]
    public void FirstPanelHasDateAndSeparateLocalCheckBeforeRuntimeOrWebActions()
    {
        var outer = Page("SoftwareView");
        var panel = Assert.Single(outer.Descendants(), x => x.Name.LocalName == "RecentActivityPanel");
        Assert.Equal("{Binding Recent}", (string?)panel.Attribute("DataContext"));
        Assert.True(XNode.DocumentOrderComparer.Compare(panel, outer.Descendants().First(e => e.Attribute("Command") != null)) < 0);

        var activity = Page("RecentActivityPanel");
        var days = activity.Descendants().Single(e => (string?)e.Attribute("ItemsSource") == "{Binding Days}");
        Assert.Equal("{Binding SelectedDay, Mode=TwoWay}", (string?)days.Attribute("SelectedItem"));
        Assert.Equal("{Binding IsIdle}", (string?)days.Attribute("IsEnabled"));
        var actions = activity.Descendants().Where(e => e.Attribute("Command") != null).ToList();
        Assert.Equal(["{Binding CheckCommand}", "{Binding OpenSecurityCommand}", "{Binding ReviewPlanCommand}", "{Binding OpenHistoryCommand}", "{Binding HideCommand}"],
            actions.Select(a => a.Attribute("Command")!.Value));
        Assert.True(XNode.DocumentOrderComparer.Compare(days, actions[0]) < 0);
        Assert.All(actions, a => Assert.Equal("{StaticResource FocusRing}", (string?)a.Attribute("FocusVisualStyle")));
        Assert.Contains("Сканирование не запускается", actions[1].Attribute("AutomationProperties.HelpText")!.Value);
        Assert.Contains(actions[1].Ancestors(), e => (string?)e.Attribute("Visibility") ==
            "{Binding HasResult, Converter={StaticResource BoolToVis}}");
        Assert.Null(actions[1].Attribute("CommandParameter"));
        Assert.Equal("{Binding PlanSummary}", (string?)actions[2].Attribute("AutomationProperties.HelpText"));
        Assert.Contains(actions[2].Ancestors(), e => (string?)e.Attribute("Visibility") ==
            "{Binding PlanSummary, Converter={StaticResource StrToVis}}");
        Assert.Equal("{Binding HasHistory, Converter={StaticResource BoolToVis}}", (string?)actions[3].Attribute("Visibility"));
        Assert.Contains("Откат не запускается", actions[3].Attribute("AutomationProperties.HelpText")!.Value);
    }

    [Fact]
    public void SuggestedNextStepIsOneReadableResultBeforeDetailedSectionsAndCannotRunAnAction()
    {
        var activity = Page("RecentActivityPanel");
        var steps = activity.Descendants().Where(e => (string?)e.Attribute("Text") == "{Binding NextStep}").ToList();
        var next = Assert.Single(steps);
        Assert.Equal("Polite", (string?)next.Attribute("AutomationProperties.LiveSetting"));
        var result = next.Ancestors().First(e => (string?)e.Attribute("Visibility") ==
            "{Binding HasResult, Converter={StaticResource BoolToVis}}");
        Assert.Contains(result.Descendants(), e => (string?)e.Attribute("Text") == "Следующий шаг");
        Assert.True(XNode.DocumentOrderComparer.Compare(next,
            activity.Descendants().Single(e => (string?)e.Attribute("ItemsSource") == "{Binding Events}")) < 0);
        Assert.DoesNotContain(next.Parent!.Descendants(), e => e.Attribute("Command") != null || e.Name.LocalName == "Hyperlink");
    }

    [Fact]
    public void EventsAreTextOnlyAndSourceLimitsAreVisibleWithoutExpandingAnything()
    {
        var panel = Page("RecentActivityPanel");
        var events = panel.Descendants().Single(e => (string?)e.Attribute("ItemsSource") == "{Binding Events}");
        Assert.DoesNotContain(events.Descendants(), e => e.Attribute("Command") != null || e.Name.LocalName == "Hyperlink");
        Assert.Equal(["{Binding Source}", "{Binding Title}", "{Binding Detail}"],
            events.Descendants().Attributes("Text").Select(a => a.Value));
        foreach (var binding in new[] { "{Binding SoftwareSummary}", "{Binding JournalSummary}",
            "{Binding DefenderStatus}", "{Binding DefenderSummary}" })
        {
            var result = panel.Descendants().Single(e => (string?)e.Attribute("Text") == binding);
            Assert.Equal("Polite", result.Attribute("AutomationProperties.LiveSetting")!.Value);
            Assert.True(XNode.DocumentOrderComparer.Compare(result, events) < 0);
        }
        var copy = string.Join(" ", panel.Descendants().Attributes("Text").Select(a => a.Value));
        Assert.Contains("не открывает скачанные файлы", copy);
        Assert.Contains("не запускает сканирование", copy);
        Assert.Contains("карантин или удалить", copy);
        Assert.Contains("не доказывает причину или заражение", copy);
        Assert.Contains("обновление", copy);
        Assert.Contains("вне Opti", copy);
        Assert.DoesNotContain(panel.Descendants(), e => e.Attribute("TextTrimming") != null || e.Attribute("Width") != null);
    }
}
