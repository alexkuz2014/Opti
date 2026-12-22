using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Проверяется только разметка. Набор настроек не открываем и не записываем.</summary>
public sealed class TweakFileDisclosureTests
{
    private static readonly XElement Page = Load();
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private const string Location = "opti-tweaks.json рядом с программой";

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "TweaksView.xaml");
            if (File.Exists(file)) return XElement.Load(file);
        }
        throw new FileNotFoundException("TweaksView.xaml");
    }

    [Fact]
    public void SharedHelpDisclosesOverwriteAndPrivacyWithoutRevealingAnAbsolutePath()
    {
        var scope = Assert.Single(Page.Descendants(), e => e.Attribute(X + "Name")?.Value == "FileScope");
        var text = scope.Attribute("Text")!.Value;
        Assert.Contains(Location, text);
        Assert.Contains("просмотром и подтверждением", text);
        Assert.Contains("сразу заменяет файл", text);
        Assert.Contains("ID доступных включённых твиков", text);
        Assert.Contains("вне Opti", text);
        Assert.Contains("при передаче файла", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("настройки приватности", text);
        Assert.DoesNotContain(scope.AncestorsAndSelf(), e => e.Attribute("Visibility") is not null);
        Assert.DoesNotContain(Page.Descendants().Attributes(), a => a.Value.Contains("ConfigPath"));
    }

    [Theory]
    [InlineData("ImportConfigCommand", "Показать изменения", "подтверждение")]
    [InlineData("ExportConfigCommand", "Сразу заменить", "ID доступных включённых твиков")]
    public void TooltipsDistinguishPreviewFromImmediateReplacement(string command, string verb, string boundary)
    {
        var action = Assert.Single(Page.Descendants(), e => e.Attribute("Command")?.Value == "{Binding " + command + "}");
        Assert.Equal("{Binding ElementName=FileScope, Path=Text}", action.Attribute("AutomationProperties.HelpText")?.Value);
        var tooltip = action.Attribute("ToolTip")!.Value;
        Assert.StartsWith(verb, tooltip);
        Assert.Contains(Location, tooltip);
        Assert.Contains(boundary, tooltip);
        Assert.DoesNotContain("всех включённых", tooltip);
    }
}
