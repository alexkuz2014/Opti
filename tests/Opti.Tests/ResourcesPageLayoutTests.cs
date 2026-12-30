using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Source layout contracts of internal resource actions. No WPF or Windows operations.</summary>
public sealed class ResourcesPageLayoutTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Page = Load("ResourcesView.xaml");
    private static readonly XElement Tweaks = Load("TweaksView.xaml");
    private static readonly string[] Sections = ["ResourceCpuActions", "ResourceMemoryActions", "ResourceBackground"];

    private static XElement Load(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", name);
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException(name);
    }

    private static string? Attr(XElement e, string key) => (string?)e.Attribute(key);
    private static XElement Match(string key, string value) => Assert.Single(Page.Descendants(), e => Attr(e, key) == value);
    private static XElement Command(string name) => Match("Command", "{Binding " + name + "Command}");
    private static void Before(XElement a, XElement b) => Assert.True(XNode.DocumentOrderComparer.Compare(a, b) < 0);

    [Fact]
    public void SharedFactsAppearOnlyAsColdFallbackAndNeverHideResourceActions()
    {
        var scroll = Assert.Single(Page.Elements(), e => e.Name.LocalName == "ScrollViewer");
        Assert.Equal("Auto", Attr(scroll, "VerticalScrollBarVisibility"));
        Assert.Equal("Disabled", Attr(scroll, "HorizontalScrollBarVisibility"));
        Assert.Equal("Continue", Attr(scroll, "KeyboardNavigation.TabNavigation"));
        var title = Match("Style", "{StaticResource PageTitle}");
        Assert.Equal("Временные настройки приложений", Attr(title, "Text"));
        var disclosure = Assert.Single(scroll.Descendants(), e => Attr(e, "Text")?.Contains("не меняет настройки") == true);
        var facts = Assert.Single(scroll.Descendants(), e => e.Name.LocalName == "ResourceFactsView");
        Assert.Equal("{Binding ShowColdResourceFacts, Converter={StaticResource BoolToVis}}", Attr(facts, "Visibility"));
        Assert.Null(facts.Attribute("DataContext"));
        Assert.DoesNotContain(scroll.Descendants(), e => e.Name.LocalName == "ResourceSampleStatus");
        Assert.DoesNotContain(scroll.Descendants().Attributes(), a => a.Value.Contains("{Binding CpuSummary") || a.Value.Contains("{Binding MemorySummary"));
        var analyzedHint = Match("Visibility", "{Binding ShowColdResourceFacts, Converter={StaticResource InvBoolToVis}}");
        Assert.Contains("«Анализ»", Attr(analyzedHint, "Text"));
        Before(title, Command("BackToTweaks")); Before(Command("BackToTweaks"), disclosure); Before(disclosure, facts);
        var sectionCards = Sections.Select(s => Match("AutomationProperties.AutomationId", s)).ToList();
        Before(facts, sectionCards[0]); Before(analyzedHint, sectionCards[0]);
        Assert.Same(facts.Parent, sectionCards[0].Parent);
        for (int i = 0; i < sectionCards.Count; i++)
        {
            Assert.All(sectionCards[i].AncestorsAndSelf(), e => { Assert.Null(e.Attribute("Visibility")); Assert.Null(e.Attribute("IsEnabled")); });
            Assert.Same(sectionCards[0].Parent, sectionCards[i].Parent);
            if (i > 0) Before(sectionCards[i - 1], sectionCards[i]);
        }
        Assert.DoesNotContain(scroll.DescendantsAndSelf(), e => e.Attribute("Width") is not null || e.Attribute("Height") is not null ||
            e.Attribute("TabIndex") is not null || e.Attribute("TextTrimming") is not null || e.Name.LocalName is "KeyBinding" or "DockPanel");
    }

    [Fact]
    public void EachActionSectionKeepsItsOwnScopeAndReadableStateBeforeActions()
    {
        var style = Assert.Single(Page.Descendants(), e => (string?)e.Attribute(X + "Key") == "ResourceReading");
        var setters = style.Elements().ToDictionary(e => Attr(e, "Property")!, e => Attr(e, "Value"));
        Assert.Equal("True", setters["Focusable"]);
        Assert.Equal("True", setters["KeyboardNavigation.IsTabStop"]);
        Assert.Equal("Wrap", setters["TextWrapping"]);
        Assert.Equal("{StaticResource FocusRing}", setters["FocusVisualStyle"]);
        foreach (var (id, reading, command, caveat) in new[]
        {
            ("ResourceCpuActions", "PlacementObservation", "ListPlacementTargets", "не меняя жёсткую привязку"),
            ("ResourceMemoryActions", "TrimObservation", "ReviewTrim", "Не очищает всю ОЗУ"),
            ("ResourceBackground", "FocusObservation", "ReviewFocus", "При аварийном завершении Opti возврат не гарантирован")
        })
        {
            var section = Match("AutomationProperties.AutomationId", id);
            var heading = Assert.Single(section.Descendants(), e => Attr(e, "AutomationProperties.HeadingLevel") == "Level2");
            var state = Assert.Single(section.Descendants(), e => Attr(e, "Text")?.StartsWith("{Binding " + reading, StringComparison.Ordinal) == true);
            var note = Assert.Single(section.Descendants(), e => Attr(e, "Text")?.Contains(caveat) == true);
            Before(heading, note); Before(note, state); Before(state, Command(command));
            Assert.All(state.AncestorsAndSelf(), e => { Assert.Null(e.Attribute("Visibility")); Assert.Null(e.Attribute("IsEnabled")); });
        }
        var background = Match("AutomationProperties.AutomationId", "ResourceBackground");
        var summary = Assert.Single(background.Descendants(), e => Attr(e, "Text")?.StartsWith("{Binding BackgroundSummary,", StringComparison.Ordinal) == true);
        Assert.StartsWith("{Binding BackgroundSummary, Mode=OneWay", Attr(summary, "Text"));
        Assert.Contains("FallbackValue='Нет", Attr(summary, "Text"));
        Assert.Contains("TargetNullValue='Нет", Attr(summary, "Text"));
        Assert.Equal("{Binding ElementName=BackgroundScope, Path=Text}", Attr(summary, "AutomationProperties.HelpText"));
        Before(summary, Match("AutomationProperties.AutomationId", "ResourcesOpenGame"));
    }

    [Fact]
    public void ExistingActionAndRecoveryControlsRemainExplicitWithoutFactsDuplication()
    {
        var items = Page.Descendants().Where(e => e.Attribute("Command") is not null).ToArray();
        Assert.Equal(new[] { "BackToTweaks", "ListPlacementTargets", "ReviewCpuPlacement", "ApplyCpuPlacement", "RestoreCpuPlacement",
            "ReviewTrim", "TrimWorkingSet", "ReviewFocus", "StartFocus", "StopFocus", "OpenGameSettings" }
            .Select(name => "{Binding " + name + "Command}"), items.Select(e => Attr(e, "Command")));
        foreach (var name in new[] { "TrimWorkingSet", "ApplyCpuPlacement", "StartFocus" })
            Assert.Contains("подтверждение", Attr(Command(name), "AutomationProperties.HelpText"));
        Assert.Contains("Никаких изменений", Attr(Command("ReviewFocus"), "AutomationProperties.HelpText"));
        Assert.Contains("Возврат только для точно того же экземпляра", Attr(Command("RestoreCpuPlacement"), "AutomationProperties.HelpText"));
        Assert.Contains("подтвердить возврат", Attr(Command("StopFocus"), "AutomationProperties.HelpText"));
        Assert.Contains("не запрашивает закрытие", Attr(Command("OpenGameSettings"), "AutomationProperties.HelpText"));
        var pickers = Page.Descendants().Where(e => e.Name.LocalName == "ComboBox").ToArray();
        Assert.Equal(4, pickers.Length);
        Assert.All(pickers, picker => Assert.Null(picker.Attribute("SelectedIndex")));
        var choices = Assert.Single(pickers, e => Attr(e, "ItemsSource") == "{Binding FocusChoices}");
        Assert.Equal("{Binding SelectedFocusChoice, Mode=TwoWay}", Attr(choices, "SelectedItem"));
        Assert.All(items, button =>
        {
            Assert.Equal("Button", button.Name.LocalName);
            Assert.Equal("{StaticResource FocusRing}", Attr(button, "FocusVisualStyle"));
            var unavailable = Assert.Single(button.Descendants(), e => Attr(e, "Property") == "Command");
            Assert.Equal("{x:Null}", Attr(unavailable, "Value"));
            Assert.Contains(unavailable.Elements(), e => Attr(e, "Property") == "IsEnabled" && Attr(e, "Value") == "False");
            Assert.Null(button.Attribute("IsDefault"));
            Assert.DoesNotContain(button.AncestorsAndSelf(), e => e.Attribute("Visibility") is not null);
        });
        Assert.DoesNotContain(Page.Descendants(), e => e.Name.LocalName is "CheckBox" or "ToggleButton" or "Slider" or "Hyperlink" or "PasswordBox");
    }

    [Fact]
    public void RecoveryHintOnlyAppearsForExistingLeaseStateAndUsesTheSameExplicitEntry()
    {
        var entry = Assert.Single(Tweaks.Descendants(), e => Attr(e, "Command") == "{Binding OpenResourceControlsCommand}");
        var hint = Assert.Single(Tweaks.Descendants(), e => (string?)e.Attribute(X + "Name") == "ResourceRecoveryHint");
        Assert.Equal("{Binding ElementName=ResourceRecoveryHint, Path=Text}", Attr(entry, "AutomationProperties.ItemStatus"));
        Assert.Equal("ResourceRecoveryHint", Attr(hint, "AutomationProperties.AutomationId"));
        Assert.Equal("Polite", Attr(hint, "AutomationProperties.LiveSetting"));
        Assert.Equal("Wrap", Attr(hint, "TextWrapping"));
        Assert.Same(entry.Parent, hint.Parent);
        Before(entry, hint);
        Before(hint, Assert.Single(Tweaks.Descendants(), e => (string?)e.Attribute(X + "Name") == "TweakSearch"));
        var style = Assert.Single(hint.Descendants(), e => e.Name.LocalName == "Style");
        string? Value(XElement scope, string property) => Attr(Assert.Single(scope.Elements(), e => Attr(e, "Property") == property), "Value");
        Assert.Equal("Collapsed", Value(style, "Visibility"));
        Assert.Equal("", Value(style, "Text"));
        var triggers = style.Descendants().Where(e => e.Name.LocalName == "DataTrigger").ToArray();
        Assert.Equal(new[] { "{Binding Main.Resources.CanStopFocus}", "{Binding Main.Resources.CanRestorePlacement}" },
            triggers.Select(e => Attr(e, "Binding")));
        Assert.All(triggers, trigger =>
        {
            Assert.Equal("True", Attr(trigger, "Value"));
            Assert.Equal("Visible", Value(trigger, "Visibility"));
            Assert.Equal("Доступна проверка или возврат временной настройки.", Value(trigger, "Text"));
        });
        Assert.DoesNotContain(hint.DescendantsAndSelf(), e => e.Attribute("Command") is not null ||
            e.Attribute("Click") is not null || e.Attribute("Loaded") is not null || e.Attribute("TargetUpdated") is not null ||
            e.Name.LocalName is "Button" or "Hyperlink" or "EventTrigger");
        Assert.DoesNotContain(hint.Ancestors(), e => e.Attribute("Visibility") is not null || e.Name.LocalName is "ItemsControl" or "Expander");
    }

    [Fact]
    public void TweaksEntryAndBackAreExplicitReadOnlyNavigationOutsideSearchResults()
    {
        var entry = Assert.Single(Tweaks.Descendants(), e => Attr(e, "Command") == "{Binding OpenResourceControlsCommand}");
        Assert.Equal("OpenResourceControls", Attr(entry, "AutomationProperties.AutomationId"));
        Assert.Equal("{StaticResource LinkButton}", Attr(entry, "Style"));
        Assert.Equal("Временные настройки приложений", Attr(entry, "Content"));
        Assert.Empty(entry.Elements());
        Assert.Equal("{StaticResource FocusRing}", Attr(entry, "FocusVisualStyle"));
        Assert.Contains("Сам переход ничего не меняет", Attr(entry, "AutomationProperties.HelpText"));
        var search = Assert.Single(Tweaks.Descendants(), e => (string?)e.Attribute(X + "Name") == "TweakSearch");
        Before(entry, search);
        Assert.DoesNotContain(entry.AncestorsAndSelf(), e => e.Attribute("Visibility") is not null || e.Name.LocalName is "ItemsControl" or "Expander");
        var back = Command("BackToTweaks");
        Assert.Equal("BackToTweaks", Attr(back, "AutomationProperties.AutomationId"));
        Assert.Equal("Вернуться к твикам", Attr(back, "Content"));
        Assert.DoesNotContain(back.Elements(), e => e.Name.LocalName == "TextBlock");
        Assert.Equal("{StaticResource FocusRing}", Attr(back, "FocusVisualStyle"));
        Assert.Contains("Настройки не меняются", Attr(back, "AutomationProperties.HelpText"));
        Before(back, Command("ListPlacementTargets"));
    }
}
