using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Проверка разметки строки. Команда отчёта не вызывается.</summary>
public sealed class HistoryHtmlScopeTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Rows = LoadRows();
    private static readonly XElement Scope = Assert.Single(Rows.Descendants(), e => e.Attribute(X + "Name")?.Value == "HistoryReportScope");
    private static readonly XElement Report = Assert.Single(Rows.Descendants(), e => e.Attribute("Command")?.Value ==
        "{Binding DataContext.OpenReportCommand, RelativeSource={RelativeSource AncestorType=UserControl}}");

    private static XElement LoadRows()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "HistoryView.xaml");
            if (File.Exists(file))
                return Assert.Single(XElement.Load(file).Descendants(), e => e.Attribute("ItemsSource")?.Value == "{Binding Sessions}");
        }
        throw new FileNotFoundException("HistoryView.xaml");
    }

    [Fact]
    public void ResolvedRowsDiscloseLocalReplacementAndSensitiveContentsBeforeAction()
    {
        Assert.Same(Report.Parent!.Parent, Scope.Parent);
        Assert.True(XNode.DocumentOrderComparer.Compare(Scope, Report) < 0);
        Assert.Equal("{Binding IsUnresolved, Converter={StaticResource InvBoolToVis}}", Scope.Attribute("Visibility")?.Value);
        Assert.Equal("Wrap", Scope.Attribute("TextWrapping")?.Value);
        var text = Scope.Attribute("Text")!.Value;
        Assert.Contains("создаёт или заменяет локальный HTML-отчёт этой сессии", text);
        Assert.Contains("Перед передачей", text);
        Assert.Contains("пути, заметки и записи журнала", text);
        Assert.Contains("Сессии Brain используют сокращённый HTML", text);
        Assert.Equal("Сохранить и открыть HTML", Report.Attribute("Content")?.Value);
    }

    [Fact]
    public void HistoryHeaderDistinguishesStoredChangesFromCurrentValueAndMeasuredBenefit()
    {
        var page = Rows.Ancestors().Last();
        var caption = Assert.Single(page.Descendants(), e =>
            ((string?)e.Attribute("Text"))?.StartsWith("Это сохранённые результаты.", StringComparison.Ordinal) == true);
        var text = caption.Attribute("Text")!.Value;
        Assert.Contains("Запись журнала не подтверждает текущее значение", text);
        Assert.Contains("«Без сравнения» — эффект не подтверждён замерами", text);
        Assert.Contains("При откате Opti пропускает настройки, которые позже изменили вы или Windows", text);
        Assert.True(XNode.DocumentOrderComparer.Compare(caption, Rows) < 0);
        Assert.DoesNotContain(caption.AncestorsAndSelf(), e => e.Attribute("Visibility") is not null ||
            e.Name.LocalName == "Expander");
    }

    [Fact]
    public void SessionActionRetainsRecoveryHintAndReadsVisibleScopeWithoutRawSessionFields()
    {
        Assert.Equal("{Binding}", Report.Attribute("CommandParameter")?.Value);
        Assert.Equal("{Binding RecoveryHint}", Report.Attribute("ToolTip")?.Value);
        Assert.Equal("True", Report.Attribute("ToolTipService.ShowOnDisabled")?.Value);
        Assert.Null(Report.Attribute("IsEnabled"));
        Assert.Null(Report.Attribute("Visibility"));
        var help = Assert.Single(Report.Elements(), e => e.Name.LocalName == "AutomationProperties.HelpText");
        var bindings = help.Descendants().Where(e => e.Name.LocalName == "Binding").ToArray();
        Assert.Equal(new[] { "Details", "RecoveryHint", "Text" }, bindings.Select(b => b.Attribute("Path")?.Value));
        Assert.Equal(Scope.Attribute(X + "Name")!.Value, bindings[^1].Attribute("ElementName")?.Value);
    }
}
