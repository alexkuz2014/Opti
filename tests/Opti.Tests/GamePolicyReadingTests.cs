using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Только разметка выбора фонового режима. Процессы и настройки не запрашиваются.</summary>
public sealed class GamePolicyReadingTests
{
    private static readonly XElement Page = Load();
    private static readonly XElement Switch = Find(Page, "IsChecked", "{Binding ThrottleBackground}");
    private static readonly XElement Card = Assert.Single(Switch.Ancestors(), e => (string?)e.Attribute("Style") == "{StaticResource Card}");

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "GameView.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("GameView.xaml");
    }

    private static XElement Find(XElement root, string key, string value) =>
        Assert.Single(root.Descendants(), e => (string?)e.Attribute(key) == value);

    [Fact]
    public void FullWidthScopeAndConsequencesPrecedeTheImmediateSwitch()
    {
        var title = Find(Card, "AutomationProperties.HeadingLevel", "Level3");
        var stack = title.Parent!;
        Assert.Equal("StackPanel", stack.Name.LocalName);
        Assert.Equal("Continue", (string?)stack.Attribute("KeyboardNavigation.TabNavigation"));
        Assert.DoesNotContain(Card.Descendants(), e => e.Attribute("Width") != null || e.Attribute("TextTrimming") != null);
        var notice = Find(Card, "KeyboardNavigation.IsTabStop", "True");
        Assert.Equal("True", (string?)notice.Attribute("Focusable"));
        Assert.Equal("{StaticResource FocusRing}", (string?)notice.Attribute("FocusVisualStyle"));
        Assert.Equal("Wrap", (string?)notice.Attribute("TextWrapping"));
        Assert.Contains("сразу, без подтверждения", (string?)notice.Attribute("Text"));
        Assert.Contains("ваш выбор, а не состояние программ", (string?)notice.Attribute("Text"));
        Assert.Same(stack, notice.Parent);
        Assert.Same(Switch.Parent, notice.ElementsAfterSelf().First());
        var earlier = notice.ElementsBeforeSelf().Select(e => (string?)e.Attribute("Text")).ToList();
        foreach (var scope in new[] { "не закрывает окна", "могут замедлиться", "Если выбор сохранён", "попытается вернуть" })
            Assert.Contains(earlier, text => text?.Contains(scope) == true);
    }

    [Theory]
    [InlineData("True", "Выбор: включено")]
    [InlineData("False", "Выбор: выключено")]
    public void VisibleChoiceFollowsPreferenceNotTheLastObservedProcessStatus(string value, string caption)
    {
        var label = Find(Card, "Value", caption);
        Assert.Equal("Text", (string?)label.Attribute("Property"));
        var trigger = label.Parent!;
        Assert.Equal("DataTrigger", trigger.Name.LocalName);
        Assert.Equal("{Binding ThrottleBackground}", (string?)trigger.Attribute("Binding"));
        Assert.Equal(value, (string?)trigger.Attribute("Value"));
        var text = Assert.Single(trigger.Ancestors(), e => e.Name.LocalName == "TextBlock");
        Assert.Equal("Wrap", (string?)text.Attribute("TextWrapping"));
        Assert.Contains(Switch.Parent!, text.Ancestors());
        Assert.DoesNotContain(text.AncestorsAndSelf(), e => e.Attribute("Visibility") != null);
        Assert.NotNull(Find(text, "Value", "Выбор неизвестен"));
        Assert.All(Card.Descendants().Where(e => e.Name.LocalName == "Setter"),
            e => Assert.Equal("Text", (string?)e.Attribute("Property")));
    }

    [Fact]
    public void DisabledCaptionReportsTheExistingSwitchNotANewPermissionOrAction()
    {
        Assert.Equal("{Binding IsIdle}", (string?)Card.Attribute("IsEnabled"));
        Assert.Equal("{Binding IsAvailable}", (string?)Switch.Attribute("IsEnabled"));
        Assert.Equal("{Binding ThrottleStatus}", (string?)Switch.Attribute("AutomationProperties.ItemStatus"));
        Assert.Equal("{StaticResource ToggleSwitch}", (string?)Switch.Attribute("Style"));
        var name = Switch.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Value;
        var disabled = Find(Card, "Text", "Сейчас изменить настройку нельзя.");
        Assert.Equal("{Binding IsEnabled, ElementName=" + name + ", Converter={StaticResource InvBoolToVis}}",
            (string?)disabled.Attribute("Visibility"));
        Assert.Same(Switch, Assert.Single(Card.Descendants(), e => e.Attribute("IsChecked") != null));
        Assert.DoesNotContain(Card.Descendants(), e => e.Attribute("Command") != null || e.Name.LocalName == "KeyBinding");
        foreach (var field in new[] { "ThrottleStatus", "SettingsNotice" })
            Assert.DoesNotContain(Card, Find(Page, "Text", "{Binding " + field + "}").Ancestors());
    }
}
