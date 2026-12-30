using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Статическая проверка формы, без записи настроек или запроса обновлений.</summary>
public sealed class SettingsActionLayoutTests
{
    private static readonly XDocument View = Load();

    private static XDocument Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "SettingsView.xaml");
            if (File.Exists(path)) return XDocument.Load(path);
        }
        throw new FileNotFoundException("SettingsView.xaml");
    }

    private static XElement Bound(string attribute, string name) =>
        View.Descendants().Single(e => e.Attribute(attribute)?.Value == "{Binding " + name + "}");

    private static XElement Action(string name) => View.Descendants().Single(e =>
        e.Name.LocalName == "Button" && e.Attribute("Command")?.Value == "{Binding " + name + "Command}");

    [Fact]
    public void ActiveChecksAndDraftErrorsHaveTheirOwnSpaceBeforeSaveAndDiscard()
    {
        var save = Action("Save");
        var bar = save.Ancestors().Single(e => e.Attribute("Style")?.Value == "{StaticResource ActionBar}");
        var actions = save.Parent!;
        Assert.Equal("WrapPanel", actions.Name.LocalName);
        Assert.Same(actions, Action("Discard").Parent);
        Assert.DoesNotContain(bar.Ancestors(), e => e.Name.LocalName == "ScrollViewer");
        foreach (var field in new[] { "ActiveChecks", "DraftStatus" })
        {
            var status = Bound("Text", field);
            Assert.Contains(bar, status.Ancestors());
            Assert.DoesNotContain(actions, status.Ancestors());
            Assert.DoesNotContain(status.AncestorsAndSelf(), e => e.Attribute("Visibility") is not null || e.Attribute("Width") is not null);
            Assert.True(XNode.DocumentOrderComparer.Compare(status, actions) < 0);
            Assert.Equal("Polite", status.Attribute("AutomationProperties.LiveSetting")?.Value);
        }
        var draft = Bound("Text", "DraftStatus");
        Assert.Equal("Wrap", draft.Attribute("TextWrapping")?.Value);
        Assert.Contains(draft.ElementsBeforeSelf(), e => e.Attribute("Foreground")?.Value.Contains("DraftTone") == true);
    }

    [Fact]
    public void SaveAndRetryShareTheOriginalShortcutAndDiscardRemainsExplicit()
    {
        var key = View.Descendants().Single(e => e.Name.LocalName == "KeyBinding");
        var save = Action("Save");
        var discard = Action("Discard");
        Assert.Equal("Ctrl+S", key.Attribute("Gesture")?.Value);
        Assert.Equal("{Binding SaveCommand}", key.Attribute("Command")?.Value);
        Assert.Equal("Ctrl+S", save.Attribute("AutomationProperties.AcceleratorKey")?.Value);
        Assert.Contains("повторите", save.Attribute("AutomationProperties.HelpText")!.Value);
        Assert.True(XNode.DocumentOrderComparer.Compare(save, discard) < 0);
        Assert.Contains("Файл не изменится", discard.Attribute("AutomationProperties.HelpText")!.Value);
        Assert.NotNull(discard.Attribute("FocusVisualStyle"));
        Assert.DoesNotContain(View.Descendants(), e => e.Attribute("IsDefault")?.Value == "True" || e.Attribute("IsCancel")?.Value == "True");
        foreach (var field in new[] { "SyntheticDurationText", "MeasureDurationText", "MeasureWarmupText" })
            Assert.Contains(View.Descendants(), e => e.Attribute("Text")?.Value == "{Binding " + field + ", UpdateSourceTrigger=PropertyChanged}");
    }

    [Fact]
    public void DraftNetworkAndUpdateChoicesHaveSeparateLabelsAndNoCommands()
    {
        var network = Bound("IsChecked", "NetworkCheckInAnalysis");
        var updates = Bound("IsChecked", "CheckForUpdates");
        foreach (var box in new[] { network, updates })
        {
            Assert.Null(box.Attribute("Command"));
            Assert.NotNull(box.Attribute("FocusVisualStyle"));
            Assert.NotNull(box.Attribute("AutomationProperties.Name"));
            Assert.Contains(box.Elements(), e => e.Name.LocalName == "TextBlock" && e.Attribute("TextWrapping")?.Value == "Wrap");
        }
        Assert.Contains("Не влияет на поиск обновлений", network.Attribute("AutomationProperties.HelpText")!.Value);
        var target = Bound("IsEnabled", "NetworkCheckInAnalysis");
        Assert.Equal("{Binding NetworkTarget, UpdateSourceTrigger=PropertyChanged}", target.Attribute("Text")?.Value);
        Assert.Null(target.Attribute("Width"));
        Assert.Equal("StackPanel", target.Parent?.Name.LocalName);
        Assert.True(XNode.DocumentOrderComparer.Compare(Bound("Text", "ServiceChecks"), target) < 0);
        Assert.True(XNode.DocumentOrderComparer.Compare(target, updates) < 0);
    }

    [Fact]
    public void MonitoringOnboardingUsesCurrentActionsAndKeepsNetworkPolicyExplicit()
    {
        var intro = Assert.Single(View.Descendants(), e => e.Attribute("Text")?.Value.StartsWith("«Ускорить» запускает Opti Brain", StringComparison.Ordinal) == true);
        var introduction = intro.Attribute("Text")!.Value;
        Assert.Contains("5 минут", introduction);
        Assert.Contains("с разрешения в начале", introduction);
        Assert.Contains("до 60 минут, если источник поддерживает",introduction);
        Assert.DoesNotContain("Наблюдать дольше",introduction);
        Assert.Contains("Наблюдение и проверка после него не меняют настройки ПК", introduction);
        Assert.Contains("«Проверить настройки» — отдельный отчёт без изменений", introduction);
        Assert.Contains("Сохранение параметров здесь не запускает проверку", introduction);
        var measurement = Assert.Single(View.Descendants(), e => e.Attribute("Text")?.Value.StartsWith("Отдельная команда «Оптимизировать ПК»", StringComparison.Ordinal) == true);
        Assert.Contains("без дополнительного подтверждения после успешного исходного 3D-замера", measurement.Attribute("Text")!.Value);
        var heading = Assert.Single(View.Descendants(), e => e.Attribute("Text")?.Value == "Сетевые тесты при отдельной проверке");
        var scope = heading.ElementsAfterSelf().First().Attribute("Text")!.Value;
        Assert.Contains("После сохранения", scope);
        Assert.Contains("«Проверить настройки», повторного анализа и «Оптимизировать ПК»", scope);
        Assert.Contains("Opti Brain («Ускорить»), дополнительные опросы и проверка после них не запускают активные сетевые тесты", scope);
        var network = Bound("IsChecked", "NetworkCheckInAnalysis");
        Assert.Equal("Проверять сеть при отдельной проверке настроек", network.Attribute("AutomationProperties.Name")?.Value);
        Assert.Equal("Проверять сеть при отдельной проверке настроек", network.Element(network.Name.Namespace + "TextBlock")!.Attribute("Text")?.Value);
        var help = network.Attribute("AutomationProperties.HelpText")!.Value;
        Assert.Contains("«Проверить настройки», повторном анализе и «Оптимизировать ПК»", help);
        Assert.Contains("Наблюдение и проверка после него не используют эти тесты", help);
        Assert.Contains("Не влияет на поиск обновлений", help);
        var allLabels = string.Join(" ", View.Descendants().Attributes().Select(a => a.Value));
        Assert.DoesNotContain("«Только проверить»", allLabels);
        Assert.DoesNotContain("обоих режимах на главной", allLabels);
        Assert.DoesNotContain("обеих кнопок на главной", allLabels);
    }

    [Fact]
    public void OptionalManualMeasurementsCollapseWithoutHidingScopeOrDraftWarnings()
    {
        var group = Assert.Single(View.Descendants(), e =>
            e.Attribute("AutomationProperties.AutomationId")?.Value == "SettingsManualMeasurements");
        Assert.Equal("Expander", group.Name.LocalName);
        Assert.Equal("False", group.Attribute("IsExpanded")?.Value);
        Assert.Equal("Ручные замеры (необязательно)", group.Attribute("Header")?.Value);
        Assert.Equal("Ручные замеры, необязательно", group.Attribute("AutomationProperties.Name")?.Value);
        Assert.Equal("Continue", group.Attribute("KeyboardNavigation.TabNavigation")?.Value);
        Assert.Contains("не обязательны для запуска Opti Brain", group.Attribute("AutomationProperties.HelpText")!.Value);
        Assert.DoesNotContain(group.DescendantsAndSelf(), e => e.Attribute("Command") is not null
            || e.Attribute("IsEnabled") is not null || e.Attribute("Visibility") is not null
            || e.Attribute("Focusable")?.Value == "False" || e.Attribute("KeyboardNavigation.IsTabStop")?.Value == "False");
        var runs = Bound("SelectedItem", "MeasureRuns");
        Assert.Contains(group, runs.Ancestors());
        Assert.Equal("{Binding RunCounts}", runs.Attribute("ItemsSource")?.Value);
        foreach (var field in new[] { "SyntheticDurationText", "MeasureDurationText", "MeasureWarmupText" })
        {
            var editor = Assert.Single(View.Descendants(), e => e.Attribute("Text")?.Value ==
                "{Binding " + field + ", UpdateSourceTrigger=PropertyChanged}");
            Assert.Contains(group, editor.Ancestors());
            Assert.NotNull(editor.Attribute("AutomationProperties.Name"));
            Assert.NotNull(editor.Attribute("AutomationProperties.HelpText"));
        }
        var automaticScope = Assert.Single(View.Descendants(), e => e.Attribute("Text")?.Value.StartsWith(
            "Отдельная команда «Оптимизировать ПК»", StringComparison.Ordinal) == true);
        var singleRun = Assert.Single(View.Descendants(), e => e.Attribute("Visibility")?.Value ==
            "{Binding SingleRun, Converter={StaticResource BoolToVis}}");
        var time = Bound("Text", "MeasurementTime");
        foreach (var notice in new[] { automaticScope, singleRun, time })
            Assert.DoesNotContain(notice.Ancestors(), e => e.Name.LocalName == "Expander" ||
                e.Attribute("Visibility") is not null || e.Attribute("IsEnabled") is not null);
        Assert.Contains("без дополнительного подтверждения после успешного исходного 3D-замера", automaticScope.Attribute("Text")!.Value);
        Assert.Equal("Один прогон даст цифры, но не подтвердит эффект.", singleRun.Attribute("Text")?.Value);
        Assert.Equal("Wrap", singleRun.Attribute("TextWrapping")?.Value);
        Assert.Equal("Polite", singleRun.Attribute("AutomationProperties.LiveSetting")?.Value);
        Assert.Equal("Polite", time.Attribute("AutomationProperties.LiveSetting")?.Value);
        Assert.True(XNode.DocumentOrderComparer.Compare(automaticScope, group) < 0);
        Assert.True(XNode.DocumentOrderComparer.Compare(group, singleRun) < 0);
        Assert.True(XNode.DocumentOrderComparer.Compare(singleRun, time) < 0);
        Assert.DoesNotContain(group, Action("Save").Ancestors());
        Assert.DoesNotContain(group, Action("Discard").Ancestors());
    }

    [Fact]
    public void FirstRunHelpIsReadOnlyAndAvailableWithoutTheUpdateChannel()
    {
        var heading = View.Descendants().Single(e => e.Attribute("Text")?.Value == "Справка: первый запуск");
        Assert.Equal("Level2", heading.Attribute("AutomationProperties.HeadingLevel")?.Value);
        Assert.Contains(heading.Ancestors(), e => e.Name.LocalName == "ScrollViewer");
        var panel = heading.ElementsAfterSelf().First();
        Assert.Equal("Border", panel.Name.LocalName);
        Assert.DoesNotContain(heading.AncestorsAndSelf().Concat(panel.DescendantsAndSelf()),
            e => e.Attribute("Visibility") is not null || e.Attribute("IsEnabled") is not null);
        Assert.DoesNotContain(panel.DescendantsAndSelf(), e => e.Attribute("Command") is not null
            || e.Attribute("NavigateUri") is not null || e.Attribute("Focusable")?.Value == "True"
            || e.Name.LocalName is "Button" or "Hyperlink");
        var paragraphs = panel.Descendants().Where(e => e.Name.LocalName == "TextBlock").ToArray();
        Assert.Equal(2, paragraphs.Length);
        Assert.All(paragraphs, e => Assert.Equal("Wrap", e.Attribute("TextWrapping")?.Value));
        var verify = paragraphs[0].Attribute("Text")!.Value;
        Assert.Contains("Opti.exe и SHA256SUMS.txt из одного релиза", verify);
        Assert.Contains("строкой именно для Opti.exe", verify);
        Assert.Contains("она повторяется или сумма не совпадает, не запускайте файл", verify);
        var limits = paragraphs[1].Attribute("Text")!.Value;
        Assert.Contains("не подтверждает издателя", limits);
        Assert.Contains("в тестовой Windows", limits);
        Assert.Contains("FIRST-RUN.txt, если он есть в архиве", limits);
        Assert.Contains("docs/windows-first-run.txt", limits);
    }

    [Fact]
    public void OneTimeRequestsRemainOutsideTheDraftToggleAndRespectTheUpdateChannel()
    {
        var check = Action("CheckUpdates");
        var releases = Action("OpenReleases");
        var startup = Bound("IsChecked", "CheckForUpdates");
        Assert.Same(check.Parent, releases.Parent);
        Assert.Contains(check.ElementsBeforeSelf(), e => e.Attribute("Text")?.Value.Contains("Разовые действия") == true);
        Assert.Contains("Однократный запрос", check.Attribute("AutomationProperties.HelpText")!.Value);
        foreach (var element in new[] { startup, check, releases })
        {
            Assert.Contains(element.Ancestors(), e => e.Attribute("Visibility")?.Value == "{Binding HasUpdateChannel, Converter={StaticResource BoolToVis}}");
            Assert.DoesNotContain(element.Ancestors(), e => e.Name.LocalName == "CheckBox" || e.Attribute("IsEnabled") is not null);
        }
        Assert.Contains(View.Descendants(), e => e.Attribute("Visibility")?.Value == "{Binding HasUpdateChannel, Converter={StaticResource InvBoolToVis}}");
        Assert.Equal("Polite", Bound("Text", "UpdateStatus").Attribute("AutomationProperties.LiveSetting")?.Value);
    }
}
