using System.Xml.Linq;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Services;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

/// <summary>Возврат после «Позже» на вымышленном журнале, без применения или перезапуска.</summary>
public sealed class ApplyOverviewDisclosureTests
{
    private const string PrivateText = @"C:\private\example.txt";

    private sealed class Fixture
    {
        public ViewModelTests.FakeServices Services { get; } = new(
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), "desktop-rtx", _ => 8);
        public TuneSession Session { get; } = new() { Stage = SessionStage.AwaitingReboot, RebootRequired = true };
        public MainViewModel Main { get; }

        public Fixture() => Main = new MainViewModel(Services) { Session = Session };

        public void Add(string id, bool applied = true)
        {
            if (applied) Session.AppliedFixIds.Add(id);
            Services.Journal.Append(new ChangeRecord
            {
                SessionId = Session.Id, FixId = id, Type = ChangeType.Registry,
                Target = PrivateText + id, Before = StateValue.Str(PrivateText), After = StateValue.Str(PrivateText)
            });
        }

        public ApplyViewModel Resume()
        {
            Main.Home.ContinueSessionCommand.Execute(null);
            var page = Assert.IsType<ApplyViewModel>(Main.CurrentPage);
            Assert.True(page.RebootRequired);
            Assert.Empty(page.Log);
            Assert.False(Services.Restarted);
            Assert.Empty(Services.Opened);
            return page;
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public void DeferredImmediateGroupKeepsTheTwoNameSummaryAndOnlyRevealsTheRemainder(int count)
    {
        var f = new Fixture();
        var selected = f.Services.Workflow.Catalog.Where(x => !x.RequiresReboot).Take(count).ToArray();
        Assert.Equal(count, selected.Length);
        foreach (var fix in selected.Reverse()) f.Add(fix.Id);
        if (count > 0) f.Add(selected[0].Id);
        var resumed = f.Resume();
        if (count == 0) { Assert.Empty(resumed.Overview); return; }
        var row = Assert.Single(resumed.Overview);
        Assert.Equal("Без перезагрузки", row.Label);
        var summary = string.Join("; ", selected.Take(2).Select(x => x.Title));
        Assert.Equal(summary + (count > 2 ? "; ещё " + (count - 2) : "") + ".", row.Summary);
        Assert.Equal(count <= 2 ? null : string.Join(Environment.NewLine, selected.Skip(2).Select(x => "• " + x.Title)), row.MoreNames);
    }

    [Fact]
    public void DeferralWithoutReportPreservesSeparateGroupsAndDoesNotAddJournalOrManualFreeText()
    {
        var f = new Fixture();
        var catalog = f.Services.Workflow.Catalog;
        var now = catalog.Where(x => !x.RequiresReboot).Take(3).ToList();
        var later = catalog.Where(x => x.RequiresReboot).Take(3).ToList();
        foreach (var fix in now) f.Add(fix.Id);
        foreach (var fix in later) f.Add(fix.Id, applied: false);
        f.Add(PrivateText);
        f.Add(catalog.Where(x => !x.RequiresReboot).Skip(3).First().Id, applied: false);
        foreach (var title in new[] { "Совет 1", "Совет 2", PrivateText })
            f.Session.Findings.Add(new Finding
            {
                Id = title, Severity = Severity.Advice, Title = title, Explanation = PrivateText, ManualSteps = { PrivateText }
            });
        var ids = f.Services.Journal.GetAll().Select(r => r.Id).ToArray();
        var original = new ApplyViewModel(f.Main, new ApplyReport { SessionId = f.Session.Id, RebootRequired = true });
        f.Main.Navigate(original);
        original.RebootLaterCommand.Execute(null);
        Assert.Same(f.Main.Home, f.Main.CurrentPage);
        var resumed = f.Resume();

        Assert.Equal(original.Overview.ToArray(), resumed.Overview.ToArray());
        Assert.Equal(new[] { "Без перезагрузки", "Проверим после перезагрузки", "Только вручную" },
            resumed.Overview.Select(x => x.Label));
        Assert.Equal("• " + now[2].Title, resumed.Overview[0].MoreNames);
        Assert.Equal("• " + later[2].Title, resumed.Overview[1].MoreNames);
        Assert.Null(resumed.Overview[2].MoreNames);
        Assert.Equal("Совет 1; Совет 2; ещё 1. Шаги — в отчёте.", resumed.Overview[2].Summary);
        Assert.All(resumed.Overview, x => Assert.DoesNotContain(PrivateText, x.Summary + x.MoreNames));
        Assert.Equal(ids, f.Services.Journal.GetAll().Select(r => r.Id));
        Assert.Equal(ids.Length, resumed.PendingCount);
    }

    [Fact]
    public void MaximumUsesTheGamingCatalogTitleNotTheSavedStepDescription()
    {
        var f = new Fixture();
        foreach (var fix in f.Services.Workflow.Catalog.Where(x => !x.RequiresReboot).Take(2)) f.Add(fix.Id);
        f.Session.Maximum = true;
        f.Session.MaxSteps = [new() { Title = PrivateText, Tone = Palette.Good, Details = [PrivateText] }];
        var tweak = TweakCatalog.Find("NO_GAMEBAR_BUTTON")!;
        f.Add(tweak.FixId, applied: false);
        Assert.Equal("• " + tweak.Title, Assert.Single(f.Resume().Overview).MoreNames);
    }

    [Fact]
    public void OnlyNonemptyRemaindersHaveADisclosureAndItsContentsCannotInvokeActions()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "src", "Opti.App")))
            directory = directory.Parent;
        var page = XElement.Load(Path.Combine(directory!.FullName, "src", "Opti.App", "Views", "ApplyView.xaml"));
        var rows = Assert.Single(page.Descendants(), e => (string?)e.Attribute("ItemsSource") == "{Binding Overview}");
        Assert.Equal("{Binding Overview.Count, Converter={StaticResource CountToVis}}", (string?)rows.Parent!.Attribute("Visibility"));
        var disclosure = Assert.Single(rows.Descendants(), e => e.Name.LocalName == "Expander");
        Assert.Equal("{Binding MoreNames, Converter={StaticResource StrToVis}}", (string?)disclosure.Attribute("Visibility"));
        Assert.Equal("False", (string?)disclosure.Attribute("IsExpanded"));
        Assert.Contains("Label", (string?)disclosure.Attribute("AutomationProperties.Name"));
        var summary = Assert.Single(disclosure.ElementsBeforeSelf(), e => (string?)e.Attribute("Text") == "{Binding Summary, Mode=OneWay}");
        var rest = Assert.Single(disclosure.Elements());
        Assert.Equal("{Binding MoreNames, Mode=OneWay}", (string?)rest.Attribute("Text"));
        foreach (var text in new[] { summary, rest })
        {
            Assert.Equal("Wrap", (string?)text.Attribute("TextWrapping"));
            Assert.Equal("True", (string?)text.Attribute("Focusable"));
            Assert.Equal("True", (string?)text.Attribute("KeyboardNavigation.IsTabStop"));
            Assert.Equal("{StaticResource FocusRing}", (string?)text.Attribute("FocusVisualStyle"));
            Assert.Equal("{Binding Label}", (string?)text.Attribute("AutomationProperties.ItemStatus"));
        }
        Assert.DoesNotContain(rows.Descendants(), e => e.Attribute("Command") != null || e.Attribute("IsChecked") != null ||
            e.Attribute("TextTrimming") != null || e.Attribute("Width") != null || e.Attribute("Height") != null);
    }
}
