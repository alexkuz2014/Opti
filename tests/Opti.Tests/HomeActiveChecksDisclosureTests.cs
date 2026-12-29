using System.Xml.Linq;
using Opti.ViewModels;

namespace Opti.Tests;

/// <summary>Только разметка и параметры тестовой копии. Без сетевых запросов и запуска анализа.</summary>
public sealed class HomeActiveChecksDisclosureTests
{
    private const string Checks = "{Binding Main.SettingsPage.ActiveChecks, Mode=OneWay}";
    private static readonly XElement Page = Load();
    private static readonly XElement Status = Find("Text", Checks);
    private static readonly XElement Card = Find("AutomationProperties.Name", "Данные и сеть");

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "HomeView.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("HomeView.xaml");
    }

    private static XElement Find(string key, string value) =>
        Assert.Single(Page.Descendants(), e => (string?)e.Attribute(key) == value);

    private static void Before(XElement first, XElement second) =>
        Assert.True(XNode.DocumentOrderComparer.Compare(first, second) < 0);

    [Fact]
    public void SavedStateIsReadableBeforeEitherLaunchAndDoesNotHideExistingWarnings()
    {
        var hero = Find("Visibility", "{Binding CanStartNewSession, Converter={StaticResource BoolToVis}}");
        Assert.Contains(hero, Card.Ancestors());
        Assert.Equal("{Binding IsIdle, Converter={StaticResource BoolToVis}}", (string?)Card.Attribute("Visibility"));
        Assert.Equal("False", (string?)Card.Attribute("IsExpanded"));
        Assert.Equal(Checks, (string?)Card.Attribute("AutomationProperties.ItemStatus"));
        Assert.Equal("Данные и сеть", (string?)Card.Attribute("AutomationProperties.Name"));
        Assert.Equal("Wrap", (string?)Status.Attribute("TextWrapping"));
        Assert.Equal("Polite", (string?)Status.Attribute("AutomationProperties.LiveSetting"));
        var optional = Find("AutomationProperties.AutomationId", "HomeOptionalParameters");
        Assert.Same(optional, Assert.Single(Status.Ancestors(), e => e.Name.LocalName == "Expander"));
        Assert.Contains(hero, Status.Ancestors());
        Before(Find("Text", "{Binding GoalText}"), Card);
        var warning = Assert.Single(hero.Descendants(), e => ((string?)e.Attribute("Text"))?.StartsWith("В один клик") == true);
        Assert.Contains(warning.Ancestors(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "HomeLegacyChecks" && (string?)e.Attribute("IsExpanded") == "False");
        Before(Card, warning);
        foreach (var command in new[] { "MaximumCommand", "AnalyzeCommand" })
        {
            var launch = Find("Command", "{Binding " + command + "}");
            Before(Status, launch);
            if (command == "MaximumCommand")
            {
                Before(Card, launch);
                Before(warning, launch);
            }
            Assert.DoesNotContain(Card, launch.Ancestors());
        }
    }

    [Fact]
    public void LocalHistoryProbesAndSeparateUpdateCheckHaveNoEditableOrActionableControls()
    {
        Assert.Equal("Continue", (string?)Card.Attribute("KeyboardNavigation.TabNavigation"));
        var details = Assert.Single(Card.Elements(), e => e.Name.LocalName == "StackPanel");
        XElement Line(string phrase) => Assert.Single(details.Elements(), e => ((string?)e.Attribute("Text"))?.Contains(phrase) == true);
        Assert.Contains("«Проверить настройки»", (string?)Line("локальной истории").Attribute("Text"));
        var probes = (string?)Line("Если сетевые тесты включены").Attribute("Text");
        foreach (string phrase in new[] { "проверка настроек и оптимизация", "пинг", "DNS", "TCP", "локальные параметры сети" })
            Assert.Contains(phrase, probes);
        Assert.Contains("Наблюдение и проверка после него не запускают эти тесты", probes);
        var updates = Line("GitHub");
        Assert.Contains("отдельно", (string?)updates.Attribute("Text"));
        Assert.Equal("{Binding Main.SettingsPage.HasUpdateChannel, Converter={StaticResource BoolToVis}}",
            (string?)updates.Attribute("Visibility"));
        Assert.Contains("«Сохранить»", (string?)Line("«Настройки»").Attribute("Text"));
        string? Style(string property) => (string?)Assert.Single(details.Descendants(),
            e => (string?)e.Attribute("Property") == property).Attribute("Value");
        Assert.Equal("True", Style("Focusable"));
        Assert.Equal("True", Style("KeyboardNavigation.IsTabStop"));
        Assert.Equal("{StaticResource FocusRing}", Style("FocusVisualStyle"));
        Assert.DoesNotContain(Card.DescendantsAndSelf(), e => e.Name.LocalName is "Button" or "Hyperlink" or "CheckBox" or "TextBox"
            || e.Attribute("Command") != null || e.Attribute("TextTrimming") != null || e.Attribute("Width") != null);
    }

    [Theory]
    [InlineData("1.2.3", true, false, true)]
    [InlineData("1.2.3", false, true, true)]
    [InlineData("1.2.3-dev.4", true, true, false)]
    public void HomeReadsCommittedChecksAcrossNavigationNotUnsavedInputs(string version, bool network, bool updates, bool hasChannel)
    {
        var dir = Directory.CreateTempSubdirectory("opti-home-checks-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8) { AppVersion = version };
            services.Settings.NetworkCheckInAnalysis = network;
            services.Settings.CheckForUpdates = updates;
            var main = new MainViewModel(services);
            var form = main.SettingsPage;
            Assert.Equal(hasChannel, form.HasUpdateChannel);
            string Read() => main.Home.Main.SettingsPage.ActiveChecks;
            void AssertLive(bool enabled, bool check)
            {
                Assert.Contains(enabled ? "сетевые тесты включены" : "сетевые тесты выключены", Read());
                if (hasChannel) Assert.Contains(check ? "при запуске включён" : "при запуске выключен", Read());
                else Assert.DoesNotContain("обновлений", Read());
                Assert.DoesNotContain("private-target", Read());
            }

            AssertLive(network, updates);
            main.Navigate(form);
            form.NetworkCheckInAnalysis = !network;
            form.CheckForUpdates = !updates;
            form.NetworkTarget = "private-target.test";
            main.Navigate(main.Home);
            Assert.True(form.HasChanges);
            AssertLive(network, updates);

            main.Navigate(form);
            form.SaveCommand.Execute(null);
            main.Navigate(main.Home);
            Assert.False(form.HasChanges);
            AssertLive(!network, !updates);
            Assert.Null(main.Session);
            Assert.Empty(services.Journal.GetAll());
            Assert.Empty(services.Opened);
        }
        finally { dir.Delete(recursive: true); }
    }
}
