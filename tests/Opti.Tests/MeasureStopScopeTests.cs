using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Видимость и смысл команды по XAML, без запуска записи или WPF.</summary>
public sealed class MeasureStopScopeTests
{
    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "MeasureView.xaml");
            if (File.Exists(file)) return XElement.Load(file);
        }
        throw new FileNotFoundException("MeasureView.xaml");
    }

    [Fact]
    public void StopRequestsCompletionWithoutUndoInEitherMode_EscapeStaysSyntheticOnly()
    {
        const string running = "{Binding IsRunning, Converter={StaticResource BoolToVis}}";
        var page = Load();
        var cancel = Assert.Single(page.Descendants(), e => e.Attribute("Command")?.Value == "{Binding CancelCommand}");
        Assert.Equal("Остановить", cancel.Attribute("Content")?.Value);
        Assert.Equal(running, cancel.Attribute("Visibility")?.Value);
        Assert.Null(cancel.Attribute("IsEnabled"));
        var help = cancel.Attribute("AutomationProperties.HelpText")!.Value;
        Assert.Contains("Запросить остановку", help);
        Assert.Contains("без отката настроек", help);
        Assert.Contains("на этом экране", help);

        var scope = Assert.Single(page.Descendants(), e => e.Attribute("Text")?.Value.Contains("Остановка замера") == true);
        Assert.Equal(running, scope.Parent!.Attribute("Visibility")?.Value);
        Assert.Equal("Wrap", scope.Attribute("TextWrapping")?.Value);
        Assert.Contains("может занять время", scope.Attribute("Text")?.Value);
        Assert.Contains("не отменяет уже применённые настройки", scope.Attribute("Text")?.Value);
        Assert.DoesNotContain(scope.AncestorsAndSelf(), e => e.Attribute("Visibility")?.Value.Contains("IsGameMode") == true);
        var escape = Assert.Single(scope.ElementsAfterSelf(), e => e.Attribute("Text")?.Value.Contains("Esc") == true);
        Assert.Equal("{Binding IsGameMode, Converter={StaticResource InvBoolToVis}}", escape.Attribute("Visibility")?.Value);
    }
}
