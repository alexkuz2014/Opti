using System.Xml.Linq;
using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

/// <summary>Проверяем разметку и открытие сохранённого отчёта, но не нативный фокус WPF.</summary>
public sealed class CleanupCompareDecisionLayoutTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Cleanup = Load("Cleanup");
    private static readonly XElement Compare = Load("Compare");

    private static XElement Load(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.App", "Views", name + "View.xaml");
            if (File.Exists(file)) return XElement.Load(file);
        }
        throw new FileNotFoundException(name);
    }

    private static XElement Find(XElement scope, XName key, string value) =>
        Assert.Single(scope.Descendants(), e => (string?)e.Attribute(key) == value);
    private static XElement Text(XElement scope, string path) => Find(scope, "Text", "{Binding " + path + "}");
    private static void Before(XElement a, XElement b) => Assert.True(XNode.DocumentOrderComparer.Compare(a, b) < 0);

    [Theory]
    [InlineData("CoverageText", "К", null)]
    [InlineData("ResultText", "И", "{Binding ResultText, Converter={StaticResource StrToVis}}")]
    [InlineData("MetricHeading", "П", "{Binding Cards.Count, Converter={StaticResource CountToVis}}")]
    public void ShortcutsMoveToVisibleEvidenceWithoutStartingAnyCommand(string path, string key, string? gate)
    {
        var page = path == "MetricHeading" ? Compare : Cleanup;
        var target = Text(page, path);
        var label = Find(page, "Target", "{Binding ElementName=" + (string?)target.Attribute(X + "Name") + "}");
        Assert.Equal("Label", label.Name.LocalName);
        Assert.StartsWith("_" + key, (string?)label.Attribute("Content"));
        Assert.Equal("Alt+" + key, (string?)target.Attribute("AutomationProperties.AccessKey"));
        Assert.Equal(gate, (string?)label.Attribute("Visibility"));
        if (gate != null) Assert.Contains(target.Ancestors(), a => (string?)a.Attribute("Visibility") == gate);
        Assert.Equal("TextBlock", target.Name.LocalName);
        Assert.DoesNotContain(target.AncestorsAndSelf().Concat(label.AncestorsAndSelf()),
            e => e.Attribute("Command") != null || e.Name.LocalName is "CheckBox" or "Button" or "Expander");
        if (page == Compare)
        {
            Assert.Equal("True", (string?)target.Attribute("Focusable"));
            Assert.Equal("{StaticResource FocusRing}", (string?)target.Attribute("FocusVisualStyle"));
        }
        else Assert.Equal("{StaticResource CleanupReading}", (string?)target.Attribute("Style"));
    }

    [Fact]
    public void CategoryReviewAndReceiptSeparateFileEstimatesFromTheWindowsVolume()
    {
        var review = Find(Cleanup, "Command", "{Binding CleanCommand}");
        Assert.Contains("каждой категории", (string?)review.Attribute("AutomationProperties.HelpText"));
        var scope = Assert.Single(Cleanup.Descendants(), e => ((string?)e.Attribute("Text"))?.Contains("включая кэш") == true);
        Before(scope, Find(Cleanup, "ItemsSource", "{Binding AutoItems}"));
        var result = Text(Cleanup, "ResultText");
        var observation = Text(Cleanup, nameof(CleanupViewModel.DiskSpaceObservation));
        var observed = Find(Cleanup, "Visibility", "{Binding DiskSpaceObservation, Converter={StaticResource StrToVis}}");
        Assert.Contains(observed, observation.Ancestors());
        Assert.Same(result.Parent, observed.Parent);
        Before(result, observed);
        Assert.DoesNotContain(observed.Descendants(), e => e.Attribute("Command") != null ||
            (string?)e.Attribute("Text") is "{Binding TotalText}" or "{Binding SizeText}");
        var style = Find(Cleanup, X + "Key", "CleanupReading");
        foreach (var item in new[] { result, observation })
        {
            Assert.Equal("{StaticResource CleanupReading}", (string?)item.Attribute("Style"));
            Assert.Equal("Polite", (string?)item.Attribute("AutomationProperties.LiveSetting"));
        }
        Assert.Equal("Wrap", (string?)Find(style, "Property", "TextWrapping").Attribute("Value"));
        Assert.Equal("True", (string?)Find(style, "Property", "KeyboardNavigation.IsTabStop").Attribute("Value"));
        Assert.Equal("{StaticResource FocusRing}", (string?)Find(style, "Property", "FocusVisualStyle").Attribute("Value"));
    }

    [Fact]
    public void SelectionHighlightIsNotAClaimThatFilesWereDeletedOrAreStillEligible()
    {
        var choices = Find(Cleanup, "ItemsSource", "{Binding AutoItems}");
        var status = Find(choices, X + "Name", "CategorySelection");
        Assert.Equal("CheckBox", status.Parent!.Name.LocalName);
        Assert.Equal("Недоступно", (string?)status.Attribute("Text"));
        var selected = Find(choices, "Value", "Выбрано").Parent!;
        Assert.Equal("MultiDataTrigger", selected.Name.LocalName);
        foreach (var member in new[] { "CanSelect", "IsChecked" })
            Assert.Equal("True", (string?)Find(selected, "Binding", "{Binding " + member + "}").Attribute("Value"));
        Assert.Equal("{Binding Measured, Converter={StaticResource BoolToVis}}",
            (string?)Find(choices, "Text", "Оценка:").Attribute("Visibility"));
    }

    [Fact]
    public void SessionSnapshotIsSeparateFromEvidenceAndFileDeletionIsOutsideRollback()
    {
        var summary = Text(Compare, nameof(CompareViewModel.UniversalSummary));
        var context = Find(Compare, "Visibility", "{Binding HasUniversalSummary, Converter={StaticResource BoolToVis}}");
        Assert.Contains(context, summary.Ancestors());
        Assert.DoesNotContain(context.Descendants(), e => e.Attribute("Command") != null);
        Before(Find(Compare, "ItemsSource", "{Binding Warnings}"), context);
        Before(context, Find(Compare, "ItemsSource", "{Binding MaxSteps}"));
        foreach (var item in new[] { summary, Text(Compare, "MeasuredSummary") })
            Assert.Equal("{StaticResource ComparisonReading}", (string?)item.Attribute("Style"));
        var bar = Find(Compare, "Style", "{StaticResource ActionBar}");
        var scope = Assert.Single(bar.Descendants(), e => ((string?)e.Attribute("Text"))?.Contains("не вернёт удалённые файлы") == true);
        var rollback = Find(bar, "Command", "{Binding RollbackSessionCommand}");
        Before(scope, rollback);
        Assert.Equal("{Binding AppliedFixes.Count, Converter={StaticResource CountToVis}}", (string?)scope.Attribute("Visibility"));
        Assert.Equal((string?)scope.Attribute("Visibility"), (string?)rollback.Parent!.Attribute("Visibility"));
    }

    [Fact]
    public async Task ReopenFromHome_DoesNotTreatTheInitialSnapshotAsAResultOrReuseItForAb()
    {
        var folder = Directory.CreateTempSubdirectory("opti-result-");
        try
        {
            var services = new ViewModelTests.FakeServices(folder.FullName, "desktop-rtx", _ => throw new InvalidOperationException());
            var session = new TuneSession { Stage = SessionStage.Compared, Maximum = true, Profile = TestProfiles.Load("desktop-rtx") };
            services.Workflow.Store.Save(session);
            var main = new MainViewModel(services);
            await main.InitializeAsync();
            main.Home.ContinueSessionCommand.Execute(null);
            var page = Assert.IsType<CompareViewModel>(main.CurrentPage);
            Assert.True(page.HasUniversalSummary);
            Assert.False(page.ShowVerdict);
            Assert.False(page.ShowRollbackHint);
            var ab = CompareViewModel.ForAb(main, session, new AbTestRecord { FixId = "test" }, new ComparisonResult());
            Assert.False(ab.HasUniversalSummary);
            Assert.Null(ab.UniversalSummary);
            Assert.False(CompareViewModel.ForSession(main, new TuneSession()).HasUniversalSummary);
            Assert.Empty(services.Journal.GetAll());
        }
        finally { folder.Delete(recursive: true); }
    }
}
