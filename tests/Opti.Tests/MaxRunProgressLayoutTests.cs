using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>XAML only. MaximumTests exercises the actual cancellation and late-result guards on fakes.</summary>
public sealed class MaxRunProgressLayoutTests
{
    private const string Busy = "{Binding IsBusy, Converter={StaticResource BoolToVis}}";
    private static readonly XElement Page = Load();
    private static readonly XElement Details = Assert.Single(Page.Descendants(), e => e.Name.LocalName == "ScrollViewer");

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "MaxRunView.xaml");
            if (File.Exists(file)) return XElement.Load(file);
        }
        throw new FileNotFoundException("MaxRunView.xaml");
    }

    private static XElement Find(XElement scope, string attr, string value) =>
        Assert.Single(scope.Descendants(), e => (string?)e.Attribute(attr) == value);
    private static void Before(XElement first, XElement second) =>
        Assert.True(XNode.DocumentOrderComparer.Compare(first, second) < 0);

    [Fact]
    public void LiveStatusRemainsVisibleAfterFinishAndDoesNotInventNumericProgress()
    {
        var status = Find(Page, "AutomationProperties.AutomationId", "MaxRunStatus");
        Assert.Equal("{Binding Status}", (string?)status.Attribute("Text"));
        Assert.Equal("Polite", (string?)status.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("Wrap", (string?)status.Attribute("TextWrapping"));
        Assert.DoesNotContain(status.AncestorsAndSelf(), e => e.Attribute("Visibility") is not null || e.Name.LocalName == "ScrollViewer");
        Assert.Equal(Busy, (string?)Find(Page, "Text", "Текущий шаг").Attribute("Visibility"));
        Assert.Equal("{Binding IsBusy, Converter={StaticResource InvBoolToVis}}", (string?)Find(Page, "Text", "Итог этапа").Attribute("Visibility"));
        var progress = Assert.Single(Page.Descendants(), e => e.Name.LocalName == "ProgressBar");
        Assert.Equal("{Binding IsBusy, Mode=OneWay}", (string?)progress.Attribute("IsIndeterminate"));
        Assert.Equal(Busy, (string?)progress.Attribute("Visibility"));
        Assert.Null(progress.Attribute("Value"));
    }

    [Fact]
    public void StopIsTheOnlyActionAndDoesNotClaimAnImmediateRollback()
    {
        var stop = Assert.Single(Page.Descendants(), e => e.Attribute("Command") is not null);
        Assert.Equal("{Binding CancelCommand}", (string?)stop.Attribute("Command"));
        Assert.Equal(Busy, (string?)stop.Attribute("Visibility"));
        Assert.Equal("{StaticResource FocusRing}", (string?)stop.Attribute("FocusVisualStyle"));
        Assert.Equal("{Binding ElementName=StopScope, Path=Text}", (string?)stop.Attribute("AutomationProperties.HelpText"));
        Assert.Null(stop.Attribute("IsEnabled"));
        Assert.Null(stop.Attribute("IsDefault"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var scope = Assert.Single(Page.Descendants(), e => (string?)e.Attribute(x + "Name") == "StopScope");
        Assert.Equal(Busy, (string?)scope.Attribute("Visibility"));
        Assert.Contains("текущего шага", (string?)scope.Attribute("Text"));
        Assert.Contains("не отменятся", (string?)scope.Attribute("Text"));
        Before(scope, stop);
        Before(stop, Details);
        Assert.DoesNotContain(Details, stop.Ancestors());
    }

    [Fact]
    public void ConditionalStepResultsAreReadableWithoutExpandingOrRelyingOnColor()
    {
        Assert.Equal("Disabled", (string?)Details.Attribute("HorizontalScrollBarVisibility"));
        Assert.Equal("Continue", (string?)Details.Attribute("KeyboardNavigation.TabNavigation"));
        var heading = Find(Details, "Text", "Результаты по шагам");
        Assert.Equal("{Binding Steps.Count, Converter={StaticResource CountToVis}}", (string?)heading.Attribute("Visibility"));
        var rows = Find(Details, "ItemsSource", "{Binding Steps}");
        var expander = Assert.Single(rows.Descendants(), e => e.Name.LocalName == "Expander");
        Assert.Equal("{Binding Status}", (string?)expander.Attribute("AutomationProperties.ItemStatus"));
        var title = Find(rows, "Text", "{Binding Title}");
        var status = Find(rows, "Text", "{Binding Status}");
        Assert.Same(title.Parent, status.Parent);
        Assert.Contains(status.Ancestors(), e => e.Name.LocalName == "Expander.Header");
        Before(title, status);
        Before(status, Find(rows, "ItemsSource", "{Binding Details}"));
        foreach (var field in new[] { title, status, Find(rows, "Text", "{Binding}") })
            Assert.Equal("Wrap", (string?)field.Attribute("TextWrapping"));
        Assert.DoesNotContain(rows.Descendants(), e => e.Attribute("Width") is not null || e.Attribute("TextTrimming") is not null);
        foreach (string phrase in new[] { "не подтверждает изменение", "сверил его в Windows", "Без сопоставимых замеров", "в «Истории»", "сами выберете время" })
            Assert.Contains(Details.Descendants(), e => ((string?)e.Attribute("Text"))?.Contains(phrase) == true);
    }
}
