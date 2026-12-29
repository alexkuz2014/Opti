using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Проверка разметки, без сохранения настроек и запуска оптимизации.</summary>
public sealed class SettingsExclusionScopeTests
{
    private static XElement Exclusions()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "SettingsView.xaml");
            if (File.Exists(file))
                return Assert.Single(XElement.Load(file).Descendants(), e => e.Attribute("ItemsSource")?.Value == "{Binding ExcludedFixes}");
        }
        throw new FileNotFoundException("SettingsView.xaml");
    }

    [Fact]
    public void SelectingEveryExclusionIsNotPresentedAsReadOnlyMode()
    {
        var list = Exclusions();
        var group = Assert.Single(list.Ancestors(), e => e.Name.LocalName == "Expander");
        Assert.Contains("Исключить", group.Attribute("Header")?.Value);
        var note = Assert.Single(list.ElementsBeforeSelf(), e => e.Name.LocalName == "TextBlock");
        var text = note.Attribute("Text")!.Value;
        Assert.Contains("После сохранения отмеченные исправления не попадут в новый план", text);
        Assert.Contains("«Оптимизировать ПК» может применить игровые твики без дополнительного подтверждения", text);
        Assert.Contains("Для отдельного отчёта без изменений выберите «Проверить настройки»", text);
        Assert.Equal("Wrap", note.Attribute("TextWrapping")?.Value);
        Assert.Equal("True", note.Attribute("Focusable")?.Value);
        Assert.Equal("True", note.Attribute("KeyboardNavigation.IsTabStop")?.Value);
        Assert.Equal("{StaticResource FocusRing}", note.Attribute("FocusVisualStyle")?.Value);
        Assert.DoesNotContain(group.DescendantsAndSelf(), e => e.Attribute("Command") is not null);
    }

    [Fact]
    public void CheckboxHelpClarifiesPolarityWithoutChangingSelectionOrIdentity()
    {
        var box = Assert.Single(Exclusions().Descendants(), e => e.Name.LocalName == "CheckBox");
        Assert.Equal("{Binding IsChecked}", box.Attribute("IsChecked")?.Value);
        Assert.Equal("{Binding Detail}", box.Attribute("AutomationProperties.Name")?.Value);
        var help = box.Attribute("AutomationProperties.HelpText")!.Value;
        Assert.Contains("исключить это исправление", help);
        Assert.Contains("после сохранения", help);
        Assert.Contains("не откат", help);
    }
}
