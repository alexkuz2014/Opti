using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Static WPF checks only. The process/consent paths are exercised separately with fakes.</summary>
public sealed class GamePaneLayoutTests
{
    private static readonly XElement Page = Load();

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "GameView.xaml");
            if (File.Exists(file)) return XElement.Load(file);
        }
        throw new FileNotFoundException("GameView.xaml");
    }

    private static XElement Bound(XElement scope, string attribute, string path) =>
        Assert.Single(scope.Descendants(), e => (string?)e.Attribute(attribute) == "{Binding " + path + "}");

    private static void Before(XElement first, XElement second) =>
        Assert.True(XNode.DocumentOrderComparer.Compare(first, second) < 0);

    [Theory]
    [InlineData("ThrottleStatus")]
    [InlineData("SettingsNotice")]
    public void PendingRestoreAndSaveWarningsAreIndependentOfToggleBusyStateAndScrollPosition(string path)
    {
        var notice = Bound(Page, "Text", path);
        Assert.Equal("Polite", (string?)notice.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("{StaticResource Body}", (string?)notice.Attribute("Style"));
        Assert.Null(notice.Attribute("Foreground"));
        var gates = notice.AncestorsAndSelf().ToArray();
        Assert.DoesNotContain(gates, e => e.Name.LocalName is "ScrollViewer" or "Expander" ||
            e.Attribute("IsEnabled") is not null || e.Attribute("TextTrimming") is not null);
        var visibility = Assert.Single(gates.SelectMany(e => e.Attributes("Visibility")));
        Assert.Equal("{Binding " + path + ", Converter={StaticResource StrToVis}}", visibility.Value);
        var footer = Assert.Single(gates, e => (string?)e.Attribute("DockPanel.Dock") == "Bottom");
        Assert.Contains(footer.ElementsAfterSelf(), e => e.Name.LocalName == "ScrollViewer" &&
            (string?)e.Attribute("HorizontalScrollBarVisibility") == "Disabled");
    }

    [Fact]
    public void ResponsiveAppChoicesSeparateMemoryAndProcessCountWithoutChangingSelection()
    {
        var apps = Bound(Page, "ItemsSource", "Apps");
        Assert.Equal("{Binding IsIdle}", (string?)apps.Attribute("IsEnabled"));
        var choice = Bound(apps, "IsChecked", "IsChecked");
        Assert.Equal("{Binding Name}", (string?)choice.Attribute("AutomationProperties.Name"));
        Assert.Equal("{Binding HelpText}", (string?)choice.Attribute("AutomationProperties.HelpText"));
        Assert.DoesNotContain(apps.Descendants(), e => e.Attribute("Width") is not null || e.Attribute("ItemWidth") is not null ||
            e.Attribute("MaxWidth") is not null || e.Attribute("Command") is not null);
        var facts = Assert.Single(choice.Descendants(), e => e.Name.LocalName == "WrapPanel");
        foreach (var field in new[] { "MemoryText", "Group.Count" })
            Assert.Contains(facts.Elements(), e => ((string?)e.Attribute("Text"))?.StartsWith("{Binding " + field + ", StringFormat=") is true);
        Before(Bound(Page, "Text", "AppsSummary"), apps);
        Before(apps, Bound(Page, "Text", "SelectionSummary"));
    }

    [Fact]
    public void OneOffCloseAndOptionalBackgroundPolicyHaveDistinctControlsAndGuards()
    {
        var prepare = Bound(Page, "Command", "PrepareCommand");
        var refresh = Bound(Page, "Command", "RefreshCommand");
        Assert.Same(prepare.Parent, refresh.Parent);
        Assert.Equal(3, Page.Descendants().Count(e => e.Attribute("Command") is not null));
        var verify = Bound(Page, "Command", "VerifyReturnCommand");
        Assert.Equal("{Binding VerifyReturnText, Converter={StaticResource StrToVis}}", (string?)verify.Attribute("Visibility"));
        Assert.DoesNotContain(verify.Ancestors(), e => e.Name.LocalName == "ScrollViewer");
        Assert.Equal("{Binding SelectionSummary}", (string?)prepare.Attribute("AutomationProperties.HelpText"));
        Assert.Contains(prepare.Ancestors(), section => section.Elements().Any(e =>
            ((string?)e.Attribute("Visibility"))?.StartsWith("{Binding IsPreparing,") is true));
        Assert.Contains(Page.Descendants(), e => ((string?)e.Attribute("Text"))?.Contains("обычный запрос") is true);
        var result = Bound(Page, "Text", "PrepResult");
        Assert.DoesNotContain(result.Ancestors(), e => ((string?)e.Attribute("Visibility"))?.Contains("SelectionSummary") is true);
        var policy = Bound(Page, "IsChecked", "ThrottleBackground");
        Before(result, policy);
        Assert.Equal("{Binding IsAvailable}", (string?)policy.Attribute("IsEnabled"));
        Assert.Equal("{Binding ThrottleStatus}", (string?)policy.Attribute("AutomationProperties.ItemStatus"));
        Assert.Contains(policy.Ancestors(), e => (string?)e.Attribute("IsEnabled") == "{Binding IsIdle}");
        Assert.Contains("Не зависит от отметок", (string?)policy.Attribute("AutomationProperties.HelpText"));
    }

    [Fact]
    public void StorageAdviceAndStartupStateStayVisibleEvenIfProcessAccessIsUnavailable()
    {
        foreach (var field in new[] { "DriveSummary", "StartupInfo" })
            Assert.DoesNotContain(Bound(Page, "Text", field).AncestorsAndSelf(), e => e.Attribute("Visibility") is not null);
        var disks = Bound(Page, "ItemsSource", "Drives");
        var divider = Assert.Single(disks.Descendants(), e => (string?)e.Attribute("Style") == "{StaticResource Divider}");
        Before(Bound(disks, "Text", "Detail"), divider);
        Before(divider, Bound(disks, "Text", "Verdict"));
        Assert.DoesNotContain(disks.Descendants(), e => e.Attribute("Command") is not null || e.Attribute("IsChecked") is not null);
        var startup = Bound(Page, "ItemsSource", "StartupItems");
        Assert.Equal("{Binding IsIdle}", (string?)startup.Attribute("IsEnabled"));
        var toggle = Bound(startup, "IsChecked", "IsOn");
        Assert.Equal("{Binding CanToggle}", (string?)toggle.Attribute("IsEnabled"));
        Assert.Equal("{Binding StateText}", (string?)toggle.Attribute("AutomationProperties.ItemStatus"));
        Assert.Equal("Wrap", (string?)Bound(startup, "Text", "Detail").Attribute("TextWrapping"));
        Assert.Equal("Polite", (string?)Bound(startup, "Text", "Error").Attribute("AutomationProperties.LiveSetting"));
    }
}
