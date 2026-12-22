using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Условия запуска относятся к одному клику, не к ручному выбору «Без теста».</summary>
public sealed class HomeOneClickGateTests
{
    private static XElement LoadHome()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "HomeView.xaml");
            if (File.Exists(file)) return XElement.Load(file);
        }
        throw new FileNotFoundException("HomeView.xaml");
    }

    [Fact]
    public void HeroExplainsBothEarlyExitsWithoutChangingReadOnlyScope()
    {
        var page = LoadHome();
        var start = Assert.Single(page.Descendants(), e => e.Attribute("Command")?.Value == "{Binding MaximumCommand}");
        var card = Assert.Single(start.Ancestors(), e =>
            e.Attribute("Visibility")?.Value == "{Binding CanStartNewSession, Converter={StaticResource BoolToVis}}");
        var note = Assert.Single(card.Descendants(), e =>
            e.Attribute("Text")?.Value.StartsWith("3D-тест:", StringComparison.Ordinal) == true);
        Assert.Contains(note.AncestorsAndSelf(), e =>
            e.Attribute("Visibility")?.Value == "{Binding IsIdle, Converter={StaticResource BoolToVis}}");
        var text = note.Attribute("Text")!.Value;
        Assert.Contains("исходный замер недоступен или непригоден", text);
        Assert.Contains("в один клик не изменит настройки", text);
        Assert.Contains("не к FPS в игре", text);

        var help = start.Attribute("AutomationProperties.HelpText")!.Value;
        Assert.Contains("Только после успешного исходного 3D-замера", help);
        Assert.Contains("подходящие обратимые настройки без дополнительного подтверждения", help);
        Assert.Contains("Без удаления файлов, установки драйверов и автоматической перезагрузки", help);
        foreach (var copy in new[] { text, help })
            Assert.Contains("Если менять нечего, повторного замера не будет", copy);

        var check = Assert.Single(card.Descendants(), e => e.Attribute("Command")?.Value == "{Binding AnalyzeCommand}");
        Assert.Contains("без изменения настроек ПК и без 3D-теста", check.Attribute("AutomationProperties.HelpText")?.Value);
    }
}
