using System.Globalization;
using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Читаем только XAML. Прогоны, отрисовка, сохранение и открытие отчётов не запускаются.</summary>
public sealed class CompareChartBracketTests
{
    private const string Reading = "{StaticResource ComparisonReading}";
    private static readonly XElement Page = Load();
    private static readonly XElement Plots = Assert.Single(Page.Descendants(), e =>
        (string?)e.Attribute("Visibility") == "{Binding HasCharts, Converter={StaticResource BoolToVis}}");

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "CompareView.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("CompareView.xaml");
    }

    private static XElement Chart(string type) => Assert.Single(Plots.Descendants(), e => e.Name.LocalName == type);

    [Theory]
    [InlineData("FrameTimeChart", "часть пиков", "время с начала прогона (с)", "интервал между кадрами (мс)")]
    [InlineData("HistogramChart", "меньше 100 %", "длительность интервала (мс)", "среди всех интервалов прогона (%)")]
    public void AFocusableCaveatAndAxisKeyBracketEachPlotBeforeAnyExport(
        string type, string caveat, string horizontal, string vertical)
    {
        var plot = Chart(type);
        var warning = plot.ElementsBeforeSelf().Last();
        var key = plot.ElementsAfterSelf().First();
        Assert.Contains(caveat, (string?)warning.Attribute("Text"));
        foreach (var point in new[] { warning, key })
        {
            Assert.Equal("TextBlock", point.Name.LocalName);
            Assert.Equal(Reading, (string?)point.Attribute("Style"));
            Assert.DoesNotContain(point.AncestorsAndSelf().TakeWhile(e => e != Plots), e =>
                e.Attribute("Visibility") != null || e.Attribute("Command") != null || e.Attribute("IsEnabled") != null ||
                e.Attribute("Height") != null || e.Attribute("Width") != null || e.Attribute("TextTrimming") != null);
        }
        var scroll = Assert.Single(plot.Ancestors(), e => e.Name.LocalName == "ScrollViewer");
        Assert.Equal("Continue", (string?)scroll.Attribute("KeyboardNavigation.TabNavigation"));
        Assert.Equal("Wrap", (string?)key.Attribute("TextWrapping"));
        string[] axes = key.Attribute("Text")!.Value.Split('\n');
        Assert.Equal(2, axes.Length);
        Assert.Contains(horizontal, axes[0]);
        Assert.Contains(vertical, axes[1]);
        if (type == "HistogramChart")
            Assert.Contains("Если в группе два столбца, они идут слева направо в порядке подписей", axes[1]);
        var export = Assert.Single(Page.Descendants(), e => (string?)e.Attribute("Command") == "{Binding ExportRedactedHtmlCommand}");
        Assert.True(XNode.DocumentOrderComparer.Compare(key, export) < 0);
    }

    [Theory]
    [InlineData("FrameTimeChart")]
    [InlineData("HistogramChart")]
    public void AxisStatusUsesExactlyTheVisibleRunLabelsWithoutInventingAMissingSeries(string type)
    {
        var plot = Chart(type);
        var key = plot.ElementsAfterSelf().First();
        var status = Assert.Single(key.Elements(), e => e.Name.LocalName == "AutomationProperties.ItemStatus");
        var labels = Assert.Single(status.Elements(), e => e.Name.LocalName == "MultiBinding");
        Assert.Equal(new[] { "BeforeLabel", "AfterLabel" }, labels.Elements().Select(e => (string?)e.Attribute("Path")));
        foreach (var binding in labels.Elements())
        {
            Assert.Equal("OneWay", (string?)binding.Attribute("Mode"));
            Assert.Equal("", (string?)binding.Attribute("TargetNullValue"));
            Assert.Equal("", (string?)binding.Attribute("FallbackValue"));
            string field = binding.Attribute("Path")!.Value;
            var legend = Assert.Single(plot.Parent!.Descendants(), e =>
                (string?)e.Attribute("Visibility") == "{Binding " + field + ", Converter={StaticResource StrToVis}}");
            Assert.Contains(legend.Descendants(), e => (string?)e.Attribute("Text") == "{Binding " + field + "}");
            Assert.True(XNode.DocumentOrderComparer.Compare(legend, plot) < 0);
        }
        var title = Assert.Single(plot.Parent!.Elements(), e => (string?)e.Attribute("AutomationProperties.HeadingLevel") == "Level3");
        string format = labels.Attribute("StringFormat")!.Value;
        string Result(string a, string b) => string.Format(CultureInfo.InvariantCulture, format, a, b)
            .Replace('\n', ' ').Replace("  ", " ").Trim();
        string heading = title.Attribute("Text")!.Value + ".";
        Assert.Equal(heading, Result("", ""));
        Assert.Equal(heading + " B · прогон №2", Result("", "B · прогон №2"));
        Assert.Equal(heading + " A · прогон №1", Result("A · прогон №1", ""));
        Assert.Equal(heading + " До После", Result("До", "После"));
    }
}
