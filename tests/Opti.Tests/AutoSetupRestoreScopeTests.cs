using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Контракт разметки: точка восстановления не является условием применения.</summary>
public sealed class AutoSetupRestoreScopeTests
{
    private static XElement LoadView()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "AutoSetupView.xaml");
            if (File.Exists(file)) return XElement.Load(file);
        }
        throw new FileNotFoundException("AutoSetupView.xaml");
    }

    [Fact]
    public void RestoreCaveatIsKeyboardReadableBeforeTestChoiceEvenWithoutAdvancedSettings()
    {
        var view = LoadView();
        var note = Assert.Single(view.Descendants(), e => e.Attribute("Text")?.Value.Contains("точки восстановления") == true);
        var levels = Assert.Single(view.Descendants(), e => e.Attribute("ItemsSource")?.Value == "{Binding Levels}");
        var text = note.Attribute("Text")!.Value;
        Assert.Contains("только отмеченные исправления", text);
        Assert.Contains("не подтвердит создание точки восстановления, Opti может продолжить", text);
        Assert.Contains("не заменяет резервную копию", text);
        Assert.Contains("Перезагрузку запускаете вы", text);

        Assert.Same(levels.Parent, note.Parent);
        Assert.True(XNode.DocumentOrderComparer.Compare(note, levels) < 0);
        Assert.DoesNotContain(note.AncestorsAndSelf(), e => e.Attribute("Visibility") is not null);
        Assert.Equal("TextBlock", note.Name.LocalName);
        Assert.Equal("Wrap", note.Attribute("TextWrapping")?.Value);
        Assert.Equal("True", note.Attribute("Focusable")?.Value);
        Assert.Equal("True", note.Attribute("KeyboardNavigation.IsTabStop")?.Value);
        Assert.Equal("{StaticResource FocusRing}", note.Attribute("FocusVisualStyle")?.Value);
        Assert.Null(note.Attribute("Command"));
    }
}
