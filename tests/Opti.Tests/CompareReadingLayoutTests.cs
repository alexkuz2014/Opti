using System.Xml.Linq;
using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class CompareReadingLayoutTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-compare-layout-");
    private readonly MainViewModel _main;
    public CompareReadingLayoutTests() =>
        _main = new MainViewModel(new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8));
    public void Dispose() => _dir.Delete(true);

    private static MeasurementRun Run(double value, int count, string? source = "ETW", double? requested = null, double? warmup = null) => new()
    {
        Label = "run", Source = source,
        Conditions = new RunConditions { ProcessName = "game", OnAcPower = true, RequestedDurationSec = requested, WarmupSec = warmup },
        FrameTimesMs = Enumerable.Repeat(value, count).ToList(),
    };

    [Fact]
    public void PlotCaption_DescribesJustTheSelectedRunAndItsUnclippedPeak()
    {
        var excluded = Run(20, 400, "PresentMon");
        excluded.Warnings.Add("прерывание");
        var plotted = Run(10, 2000);
        plotted.FrameTimesMs[9] = 910;
        var original = plotted.FrameTimesMs.ToArray();
        var session = new TuneSession
        {
            Before = [excluded, plotted], After = [Run(10, 2000)], MeasureDurationSec = 60,
        };
        var page = CompareViewModel.ForSession(_main, session);
        Assert.False(page.ShowVerdict);
        Assert.True(page.HasCharts);
        Assert.True(page.HasCsvFrames);
        Assert.Equal("До", page.BeforeCaption);
        Assert.Equal("После", page.AfterCaption);
        Assert.Contains("PresentMon", page.BeforeDetails);
        Assert.Contains("2400", page.BeforeDetails);
        Assert.Contains("прогон №2", page.BeforeLabel);
        Assert.Contains("ETW (game)", page.BeforePlotDetails);
        Assert.DoesNotContain("PresentMon", page.BeforePlotDetails);
        Assert.Contains("2000", page.BeforePlotDetails);
        Assert.Contains($"{plotted.DurationSec:0.###} с", page.BeforePlotDetails);
        Assert.DoesNotContain("60 с", page.BeforePlotDetails);
        Assert.True(FrameChartData.Refresh(null, page.BeforeFrames, page.AfterFrames)!.ClipsPeaks);
        Assert.Contains("910 мс", page.BeforePlotDetails);
        Assert.Same(plotted.FrameTimesMs, page.BeforeFrames);
        Assert.Equal(original, page.BeforeFrames);
    }

    [Fact]
    public void AbCaption_OnlyTheAvailableVariantIsNamed_NotTheMainSession()
    {
        var session = new TuneSession { Before = [Run(20, 500)], After = [Run(10, 1000)] };
        var ab = new AbTestRecord { FixId = "choice", VariantB = "тест", RunsB = [Run(15, 3, " PresentMon ")] };
        var comparison = new Comparer { BootstrapIterations = 10 }.Compare(ab.RunsA, ab.RunsB);
        var page = CompareViewModel.ForAb(_main, session, ab, comparison);
        Assert.True(page.IsAb);
        Assert.Equal("A", page.BeforeCaption);
        Assert.Equal("B", page.AfterCaption);
        Assert.Empty(page.BeforeLabel);
        Assert.Empty(page.BeforePlotDetails);
        Assert.Empty(page.BeforeFrames);
        Assert.Contains("B: тест", page.AfterLabel);
        Assert.Contains("PresentMon (game)", page.AfterPlotDetails);
        Assert.Contains("прогон с ограничениями", page.AfterPlotDetails);
        Assert.Contains("15 мс", page.AfterPlotDetails);
        Assert.True(page.HasCsvFrames);
        Assert.True(page.HasCharts);
        Assert.False(page.ShowVerdict);
        Assert.Empty(_main.Services.Journal.GetAll());

        var empty = CompareViewModel.ForAb(_main, session, new AbTestRecord { FixId = "empty" }, new ComparisonResult());
        Assert.False(empty.HasCsvFrames);
        Assert.False(empty.HasCharts);
    }

    [Theory]
    [InlineData(0, 10, false)]
    [InlineData(1, 10, true)]
    [InlineData(3, double.PositiveInfinity, true)]
    [InlineData(4, double.NaN, true)]
    [InlineData(5, -1, true)]
    public void NoDrawableRun_LeavesNoCaption_CsvDependsOnRawIntervals(int count, double value, bool csv)
    {
        var page = CompareViewModel.ForSession(_main, new TuneSession { Before = [Run(value, count)] });
        Assert.False(page.HasCharts);
        Assert.Equal(csv, page.HasCsvFrames);
        Assert.Empty(page.BeforeLabel);
        Assert.Empty(page.BeforePlotDetails);
        Assert.Empty(page.AfterPlotDetails);
        Assert.False(page.ShowVerdict);
        Assert.NotNull(page.NextStep);
    }

    [Fact]
    public void ComparableSeries_ShowTheExistingVerdictButDoNotCombineRunsForTheLegend()
    {
        var page = CompareViewModel.ForSession(_main, new TuneSession
        {
            Before = [Run(20, 500), Run(20, 500)], After = [Run(10, 1000), Run(10, 1000)],
        });
        Assert.True(page.ShowVerdict);
        Assert.Equal(Verdict.Better, page.Result.Overall);
        Assert.Null(page.NextStep);
        Assert.Contains("20 с без прогрева", page.BeforeDetails);
        Assert.Contains("10 с", page.BeforePlotDetails);
        Assert.Contains("10 с", page.AfterPlotDetails);
        Assert.DoesNotContain("с ограничениями", page.AfterPlotDetails);
    }

    [Fact]
    public void DifferentTimingPlans_KeepActualPlotDurationsAndReferenceOnlyWarnings()
    {
        var page = CompareViewModel.ForSession(_main, new TuneSession
        {
            Before = [Run(20, 500, requested: 10, warmup: 5), Run(20, 500, requested: 10, warmup: 5)],
            After = [Run(10, 1000, requested: 11, warmup: 0), Run(10, 1000, requested: 11, warmup: 0)],
        });
        Assert.False(page.ShowVerdict);
        Assert.NotNull(page.NextStep);
        Assert.Contains(page.Warnings, w => w.Contains("прогрев"));
        Assert.Contains(page.Warnings, w => w.Contains("длительность"));
        Assert.Contains("10 с", page.BeforePlotDetails);
        Assert.Contains("10 с", page.AfterPlotDetails);
        Assert.DoesNotContain("11 с", page.AfterPlotDetails);
        Assert.DoesNotContain("5 с", page.BeforePlotDetails);
    }

    private static XDocument Layout()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "CompareView.xaml");
            if (File.Exists(path)) return XDocument.Load(path);
            dir = dir.Parent;
        }
        throw new FileNotFoundException("CompareView.xaml");
    }

    private static bool Bound(XElement element, string attribute, string name) =>
        element.Attribute(attribute)?.Value.Contains("{Binding " + name, StringComparison.Ordinal) == true;

    [Fact]
    public void MetricLayout_UsesAvailableWidthAndNeverRevealsDeltaOrVerdictOnReferenceOnlySeries()
    {
        var xml = Layout();
        var cards = xml.Descendants().Single(e => Bound(e, "ItemsSource", "Cards"));
        Assert.Contains(cards.Descendants(), e => e.Name.LocalName == "UniformGrid");
        Assert.DoesNotContain(cards.Descendants(), e => e.Name.LocalName == "Border" && e.Attribute("Width") is not null);
        foreach (string caption in new[] { "BeforeCaption", "AfterCaption" })
            Assert.Contains(cards.Descendants(), e => Bound(e, "Text", "DataContext." + caption));
        foreach (string name in new[] { "Delta", "VerdictText", "Ci" })
        {
            var value = cards.Descendants().Single(e => Bound(e, "Text", name));
            Assert.Contains(value.Ancestors(), e => Bound(e, "Visibility", "DataContext.ShowVerdict")
                                                    && e.Attribute("Visibility")!.Value.Contains("Resource BoolToVis"));
        }
        Assert.Contains(xml.Descendants(), e => Bound(e, "Text", "NextStep") && !e.Ancestors().Any(a => a.Name.LocalName == "Expander"));
        Assert.Contains(xml.Descendants(), e => Bound(e, "Text", "FixedSummary") && !e.Ancestors().Any(a => a.Name.LocalName == "ScrollViewer"));
    }

    [Fact]
    public void BothCharts_HaveMatchedTextLegendsAndUnits_WhenEitherSeriesIsMissing()
    {
        var xml = Layout();
        foreach (string type in new[] { "FrameTimeChart", "HistogramChart" })
        {
            var chart = xml.Descendants().Single(e => e.Name.LocalName == type);
            var card = chart.Ancestors().First(e => e.Name.LocalName == "Border");
            Assert.Contains("миллисекунд", chart.Attribute("AutomationProperties.Name")!.Value);
            foreach (var (label, series) in new[] { ("BeforeLabel", "PrimaryBrush"), ("AfterLabel", "SecondaryBrush") })
            {
                var legend = card.Descendants().Single(e => Bound(e, "Visibility", label));
                Assert.Contains(legend.Descendants(), e => Bound(e, "Text", label));
                Assert.Contains(legend.Descendants(), e => e.Attribute("Fill")?.Value == chart.Attribute(series)?.Value);
            }
        }
        Assert.Contains(xml.Descendants(), e => Bound(e, "Text", "BeforePlotDetails"));
        Assert.Contains(xml.Descendants(), e => Bound(e, "Text", "AfterPlotDetails"));
        Assert.Contains(xml.Descendants(), e => e.Attribute("Text")?.Value.Contains("меньше 100 %") == true);
    }

    [Fact]
    public void ActionGroups_PreserveRedactionAndRollbackScope_WithoutNestedRollbackButton()
    {
        var xml = Layout();
        var buttons = xml.Descendants().Where(e => e.Name.LocalName == "Button").ToList();
        XElement Action(string name) => buttons.Single(b => b.Attribute("Command")?.Value.Contains(name) == true);
        var undo = Action("RollbackFixCommand");
        Assert.DoesNotContain(undo.Ancestors(), a => a.Name.LocalName == "Expander.Header");
        Assert.NotNull(undo.Attribute("AutomationProperties.Name"));
        Assert.NotNull(undo.Attribute("FocusVisualStyle"));
        Assert.Contains(undo.Ancestors(), a => Bound(a, "Visibility", "RolledBack"));
        Assert.True(Bound(Action("RollbackSessionCommand"), "Visibility", "IsAb"));
        Assert.True(Bound(Action("ExportCsvCommand"), "Visibility", "HasCsvFrames"));
        Assert.True(Bound(Action("RevealRedactedCopyCommand"), "Visibility", "RevealCopyText"));
        Assert.Contains("CopyScope", Action("ExportRedactedHtmlCommand").Attribute("AutomationProperties.HelpText")!.Value);
        Assert.Contains("FullScope", Action("ExportHtmlCommand").Attribute("AutomationProperties.HelpText")!.Value);
        foreach (var button in buttons)
            Assert.Contains(button.Ancestors(), a => a.Attribute("Style")?.Value == "{StaticResource ComparisonActions}");
        foreach (var name in new[] { "RollbackFixCommand", "RollbackSessionCommand" })
            Assert.Contains(xml.Descendants(), e => Bound(e, "Binding", $"DataContext.{name}.IsRunning")
                && e.Descendants().Any(d => d.Attribute("Property")?.Value == "IsEnabled" && d.Attribute("Value")?.Value == "False"));
    }
}
