using System.Xml.Linq;
using Opti.Fixes.Services;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

/// <summary>Portable receipt contracts. No real measurements, Windows settings or native focus traversal.</summary>
public sealed class RepairReceiptLayoutTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Apply = Load("Apply");
    private static readonly XElement Compare = Load("Compare");

    private static XElement Load(string page)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.App", "Views", page + "View.xaml");
            if (File.Exists(file)) return XElement.Load(file);
        }
        throw new FileNotFoundException(page);
    }

    private static XElement Find(XElement scope, XName attribute, string value) =>
        Assert.Single(scope.Descendants(), e => (string?)e.Attribute(attribute) == value);
    private static XElement Bound(XElement scope, string property, string field) =>
        Find(scope, property, "{Binding " + field + "}");
    private static void Before(XElement a, XElement b) => Assert.True(XNode.DocumentOrderComparer.Compare(a, b) < 0);

    [Theory]
    [InlineData("Log", "ApplyReading")]
    [InlineData("MaxSteps", "ComparisonReading")]
    public void DetailsAreReadableAndRemainPrivateUntilOpened(string source, string readingKey)
    {
        var page = source == "Log" ? Apply : Compare;
        var steps = Bound(page, "ItemsSource", source);
        var step = Assert.Single(steps.Descendants(), e => e.Name.LocalName == "Expander");
        Assert.NotEqual("True", (string?)step.Attribute("IsExpanded"));
        Assert.Equal("{Binding Title}", (string?)step.Attribute("AutomationProperties.Name"));
        Assert.Equal("{Binding Status}", (string?)step.Attribute("AutomationProperties.ItemStatus"));
        var detailRows = Bound(step, "ItemsSource", "Details");
        var detail = Find(detailRows, "Text", "{Binding}");
        Assert.Equal("Continue", (string?)detailRows.Attribute("KeyboardNavigation.TabNavigation"));
        Assert.Equal("{Binding DataContext.Title, RelativeSource={RelativeSource AncestorType=ItemsControl}}",
            (string?)detail.Attribute("AutomationProperties.ItemStatus"));
        var empty = Find(step, "Text", "В отчёте нет подробностей об этом шаге.");
        var hide = Find(steps, "SourceName", (string)detailRows.Attribute(X + "Name")!);
        Assert.Equal("HasItems", (string?)hide.Attribute("Property"));
        Assert.Equal("True", (string?)hide.Attribute("Value"));
        var fallbackOnly = Assert.Single(hide.Elements());
        Assert.Equal((string?)empty.Attribute(X + "Name"), (string?)fallbackOnly.Attribute("TargetName"));
        Assert.Equal("Visibility", (string?)fallbackOnly.Attribute("Property"));
        Assert.Equal("Collapsed", (string?)fallbackOnly.Attribute("Value"));
        var style = Find(page, X + "Key", readingKey);
        string? Value(string property) => (string?)Find(style, "Property", property).Attribute("Value");
        Assert.Equal("True", Value("Focusable"));
        Assert.Equal("True", Value("KeyboardNavigation.IsTabStop"));
        Assert.Equal("Wrap", Value("TextWrapping"));
        Assert.Equal("{StaticResource FocusRing}", Value("FocusVisualStyle"));
        foreach (var text in new[] { detail, empty })
        {
            Assert.Equal("{StaticResource " + readingKey + "}", (string?)text.Attribute("Style"));
            Assert.DoesNotContain(text.AncestorsAndSelf(), e => e.Name.LocalName == "Expander.Header" ||
                e.Attribute("Command") != null || e.Attribute("TextTrimming") != null || e.Attribute("IsEnabled") != null);
        }
        Assert.DoesNotContain(steps.Descendants(), e => e.Attribute("Command") != null || e.Name.LocalName == "KeyBinding");
    }

    [Fact]
    public void PostRebootChecksAndTheNextStepAreReadingTargetsNotActions()
    {
        var check = Find(Bound(Apply, "ItemsSource", "PostRebootItems"), "ContentTemplate", "{StaticResource ApplyStatusRow}");
        Assert.Equal("True", (string?)check.Attribute("Focusable"));
        Assert.Equal("True", (string?)check.Attribute("IsTabStop"));
        Assert.Equal("{StaticResource FocusRing}", (string?)check.Attribute("FocusVisualStyle"));
        var next = Bound(Apply, "Text", "NextText");
        var key = Find(Apply, "Target", "{Binding ElementName=" + (string?)next.Attribute(X + "Name") + "}");
        Assert.Equal("_Дальше", (string?)key.Attribute("Content"));
        Assert.Equal("Alt+Д", (string?)next.Attribute("AutomationProperties.AccessKey"));
        Assert.Equal("{StaticResource ApplyReading}", (string?)next.Attribute("Style"));
        Assert.DoesNotContain(next.AncestorsAndSelf(), e => e.Attribute("Command") != null || e.Attribute("IsEnabled") != null);
        Before(check, next);
        Before(next, Bound(Apply, "IsEnabled", "IsIdle"));
    }

    [Fact]
    public void SessionStepsFollowLimitsBeforeMetricsAndTheirScopeIsNotAVerdict()
    {
        var steps = Bound(Compare, "ItemsSource", "MaxSteps");
        var limit = Find(steps.Parent!, "Text", "Это шаги всей сессии. По ним нельзя определить, какая настройка повлияла на результат.");
        Assert.Equal("{Binding MaxSteps.Count, Converter={StaticResource CountToVis}}", (string?)steps.Parent!.Attribute("Visibility"));
        Assert.Equal("{StaticResource ComparisonReading}", (string?)limit.Attribute("Style"));
        Before(Bound(Compare, "ItemsSource", "Warnings"), limit);
        Before(limit, steps);
        Before(steps, Bound(Compare, "ItemsSource", "Cards"));
        var saved = Bound(Compare, "ItemsSource", "AppliedFixes");
        var journalScope = Assert.Single(saved.ElementsBeforeSelf(), e => e.Attribute("Text")?.Value.Contains("не всегда означает возврат") == true);
        Assert.Equal("{StaticResource ComparisonReading}", (string?)journalScope.Attribute("Style"));
    }

    [Fact]
    public void UnrecordedReasonIsDistinctFromEvidenceOfFailureOrAConfirmedImprovement()
    {
        var svc = new ViewModelTests.FakeServices(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), "desktop-rtx", _ => throw new InvalidOperationException());
        var session = new TuneSession { MaxSteps = [new() { Title = "Игровой режим", Status = "не удалось подтвердить", Tone = Palette.Warn, Details = ["значение неизвестно"] }] };
        var main = new MainViewModel(svc) { Session = session };
        var report = new ApplyReport { SessionId = session.Id };
        report.Results.Add(new("optional", FixOutcome.Skipped, [], "параметр изменился"));
        report.Results.Add(new("empty", FixOutcome.NothingToChange, []));
        var receipt = new ApplyViewModel(main, report);
        Assert.Equal("пропущено", receipt.Log[0].Status);
        Assert.Equal("Причина: параметр изменился", Assert.Single(receipt.Log[0].Details));
        Assert.Empty(receipt.Log[1].Details);
        var compare = CompareViewModel.ForSession(main, session);
        Assert.False(compare.ShowVerdict);
        Assert.False(compare.ShowRollbackHint);
        Assert.NotNull(compare.NextStep);
        var row = Assert.Single(compare.MaxSteps);
        Assert.Equal(receipt.Log[2].Status, row.Status);
        Assert.Equal("значение неизвестно", Assert.Single(row.Details));
        Assert.Empty(svc.Journal.GetAll());
        Assert.Empty(svc.Opened);
        Assert.False(svc.Restarted);
    }
}
