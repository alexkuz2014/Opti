using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Проверки структуры XAML. Не заменяют проверку переноса и фокуса в окне Windows.</summary>
public sealed class HomeActionLayoutTests
{
    private static readonly XDocument View = Load();

    private static XDocument Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "HomeView.xaml");
            if (File.Exists(path)) return XDocument.Load(path);
        }
        throw new FileNotFoundException("HomeView.xaml");
    }

    private static XElement Bound(string property, string name) =>
        View.Descendants().Single(e => e.Attribute(property)?.Value == "{Binding " + name + "}");

    private static bool VisibleFor(XElement e, string name, string converter = "BoolToVis") =>
        e.Attribute("Visibility")?.Value == "{Binding " + name + ", Converter={StaticResource " + converter + "}}";

    [Fact]
    public void CurrentGoalAndDiagnosticFirstLaunchOrderComeBeforeTheOptionalPresetList()
    {
        var goal = Bound("Text", "GoalText");
        var start = Bound("Command", "MaximumCommand");
        var check = Bound("Command", "AnalyzeCommand");
        var choices = Bound("ItemsSource", "Goals");
        Assert.True(XNode.DocumentOrderComparer.Compare(goal, check) < 0);
        Assert.True(XNode.DocumentOrderComparer.Compare(check, start) < 0);
        Assert.True(XNode.DocumentOrderComparer.Compare(check, choices) < 0);
        Assert.True(XNode.DocumentOrderComparer.Compare(choices, start) < 0);
        var optional = Assert.Single(View.Descendants(), e =>
            (string?)e.Attribute("AutomationProperties.AutomationId") == "HomeOptionalParameters");
        Assert.Same(optional, Assert.Single(check.Ancestors(), e => e.Name.LocalName == "Expander"));
        Assert.Contains(optional, goal.Ancestors());
        Assert.Contains(optional, choices.Ancestors());
        Assert.Contains(optional, start.Ancestors());
        var primary = Assert.Single(View.Descendants(), e =>
            (string?)e.Attribute("Style") == "{StaticResource HomePrimaryButton}");
        Assert.Equal("HomePrimaryAction", (string?)primary.Attribute("AutomationProperties.AutomationId"));
        Assert.Equal("{Binding Title}", (string?)primary.Attribute("Content"));
        Assert.Equal("{Binding DataContext.ExecutePrimaryCommand, RelativeSource={RelativeSource AncestorType={x:Type UserControl}}}",
            (string?)primary.Attribute("Command"));
        Assert.Equal("{Binding}", (string?)primary.Attribute("CommandParameter"));
        Assert.Equal("{Binding Title}", (string?)primary.Attribute("AutomationProperties.Name"));
        Assert.Equal("{Binding Hint}", (string?)primary.Attribute("AutomationProperties.HelpText"));
        Assert.NotNull(primary.Attribute("FocusVisualStyle"));
        Assert.Contains(primary.Ancestors(), e => (string?)e.Attribute("Content") == "{Binding PrimaryAction}");
        Assert.DoesNotContain(View.Descendants(), e =>
            (string?)e.Attribute("Command") == "{Binding Main.QuickMonitor.StartBrainCommand}");
        Assert.DoesNotContain(optional, primary.Ancestors());
        Assert.True(XNode.DocumentOrderComparer.Compare(primary, optional) < 0);
        Assert.DoesNotContain(new[] { check, start }.SelectMany(e => e.AncestorsAndSelf()),
            e => e.Attribute("TabIndex") is not null || e.Attribute("KeyboardNavigation.TabIndex") is not null);
        Assert.Equal("{Binding GoalText}", start.Attribute("AutomationProperties.ItemStatus")?.Value);
        Assert.Equal("{Binding SelectedGoal}", choices.Attribute("SelectedItem")?.Value);
        Assert.Equal("{Binding IsIdle}", choices.Attribute("IsEnabled")?.Value);
        Assert.Equal("Once", choices.Attribute("KeyboardNavigation.TabNavigation")?.Value);
        Assert.Equal("Title", choices.Attribute("TextSearch.TextPath")?.Value);
        Assert.Contains(choices.ElementsBeforeSelf(), e => e.Attribute("Text")?.Value.Contains("необязательно") == true);
        Assert.DoesNotContain(View.Descendants(), e => e.Attribute("IsDefault")?.Value == "True");
    }

    [Fact]
    public void EachActionWrapsWithItsOwnVisibleConsequence()
    {
        var start = Bound("Command", "MaximumCommand");
        var check = Bound("Command", "AnalyzeCommand");
        var disclosure = start.Ancestors().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "HomeLegacyChecks");
        Assert.Equal("False", (string?)disclosure.Attribute("IsExpanded"));
        Assert.Contains(disclosure.Ancestors(), e => VisibleFor(e, "IsIdle"));
        Assert.DoesNotContain(disclosure, check.Ancestors());
        foreach (var (button, text) in new[] { (start, "применение настроек"), (check, "без изменения настроек") })
        {
            var note = Assert.Single(button.ElementsBeforeSelf(), e => ((string?)e.Attribute("Text"))?.Contains(text) == true);
            Assert.Equal("Wrap", (string?)note.Attribute("TextWrapping"));
            Assert.Contains(button.Ancestors(), e => VisibleFor(e, "CanStartNewSession"));
            Assert.NotNull(button.Attribute("AutomationProperties.HelpText"));
        }
        Assert.NotNull(check.Attribute("FocusVisualStyle"));
    }

    [Fact]
    public void ReadOnlyWorkDoesNotShowOptimizationInstructionsAndCancelIsNotInsideTheIdleControls()
    {
        var notice = View.Descendants().Single(e => VisibleFor(e, "AnalyzeCommand.IsRunning"));
        Assert.Contains("без изменения настроек", notice.Attribute("Text")!.Value);
        Assert.Contains(View.Descendants(), e => VisibleFor(e, "MaximumCommand.IsRunning"));
        foreach (var phrase in new[] { "В один клик", "3D-тест:" })
        {
            var copy = View.Descendants().Single(e => e.Attribute("Text")?.Value.StartsWith(phrase) == true);
            Assert.Contains(copy.AncestorsAndSelf(), e => VisibleFor(e, "IsIdle"));
        }
        var cancel = Bound("Command", "CancelAnalysisCommand");
        Assert.Contains(cancel.Ancestors(), e => VisibleFor(e, "IsAnalyzing"));
        Assert.DoesNotContain(cancel.AncestorsAndSelf(), e => VisibleFor(e, "IsIdle")
            || e.Attribute("IsEnabled")?.Value == "{Binding IsIdle}");
        Assert.True(XNode.DocumentOrderComparer.Compare(cancel, Bound("ItemsSource", "Goals")) < 0);
        Assert.NotNull(cancel.Attribute("FocusVisualStyle"));
        Assert.Equal("Polite", Bound("Text", "ProgressText").Attribute("AutomationProperties.LiveSetting")?.Value);
    }

    [Fact]
    public void OptionalStartupUpdateDisclosureIsConditionalAndDoesNotPromiseInstallOrAllGameDetection()
    {
        var notice=Assert.Single(View.Descendants(), e=>e.Attribute("Text")?.Value.StartsWith("Если включён поиск обновлений",StringComparison.Ordinal)==true);
        var text=notice.Attribute("Text")!.Value;
        Assert.Contains("может отправить один запрос на GitHub",text);
        Assert.Contains("откладывается при неизвестном контексте окна или распознанной игре",text);
        Assert.Contains("Список распознаваемых игр ограничен",text);
        Assert.Contains("не скачивает и ничего не устанавливает",text);
        Assert.True(VisibleFor(notice,"Main.SettingsPage.HasUpdateChannel"));
    }

    [Fact]
    public void RecoveryStaysAheadOfNewWorkAndDriftRemainsIndependentlyVisible()
    {
        var start = Bound("Command", "MaximumCommand");
        var retry = Bound("Command", "RecheckHistoryCommand");
        var resume = Bound("Command", "ContinueSessionCommand");
        Assert.Contains(retry.Ancestors(), e => VisibleFor(e, "HistoryIssue", "StrToVis"));
        Assert.Contains(resume.Ancestors(), e => VisibleFor(e, "ShowSession"));
        foreach (var action in new[] { retry, resume })
        {
            Assert.True(XNode.DocumentOrderComparer.Compare(action, start) < 0);
            Assert.DoesNotContain(action.Ancestors(), e => VisibleFor(e, "CanStartNewSession"));
        }
        var restore = Bound("Command", "RestoreDriftCommand");
        Assert.True(VisibleFor(restore, "HasDriftChanges"));
        Assert.Contains(restore.Ancestors(), e => VisibleFor(e, "DriftText", "StrToVis"));
        Assert.DoesNotContain(Bound("Text", "DriftText").Ancestors(), e => VisibleFor(e, "HasDriftChanges"));
    }
}
