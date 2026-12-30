using System.Xml.Linq;
using Opti.Core.Strategy;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

/// <summary>Готовый тестовый снимок и разметка. Повторный анализ и применение не запускаются.</summary>
public sealed class AnalysisSnapshotProfileTests
{
    private static readonly XElement Page = Load();
    private static readonly XElement Lines = Find("ItemsSource", "{Binding ProfileLines}");
    private static readonly XElement Card = Assert.Single(Lines.Ancestors(), e => (string?)e.Attribute("AutomationProperties.Name") == "Снимок ПК и цель отчёта");
    private static readonly XElement Details = Assert.Single(Card.Ancestors(), e => e.Name.LocalName == "Expander");

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "AnalysisView.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("AnalysisView.xaml");
    }

    private static XElement Find(string key, string value) =>
        Assert.Single(Page.Descendants(), e => (string?)e.Attribute(key) == value);

    private static void Before(XElement first, XElement second) =>
        Assert.True(XNode.DocumentOrderComparer.Compare(first, second) < 0);

    [Fact]
    public void HeaderNamesTheSnapshotAndNextGoalWithoutHidingWarningsOrCommands()
    {
        var device = Find("Text", "{Binding DeviceText}");
        var rule = Find("Text", "«Повторить анализ» использует цель с главной.");
        Assert.Equal("False", (string?)Details.Attribute("IsExpanded"));
        Assert.Equal("AnalysisDetails", (string?)Details.Attribute("AutomationProperties.AutomationId"));
        Assert.Equal("Снимок ПК и цель отчёта", (string?)Card.Attribute("AutomationProperties.Name"));
        Assert.Equal("{Binding DeviceText}", (string?)Card.Attribute("AutomationProperties.ItemStatus"));
        Assert.Contains(Card, device.Ancestors());
        Assert.Contains(Card, rule.Ancestors());
        foreach (var text in new[] { device, rule })
        {
            Assert.Equal("Wrap", (string?)text.Attribute("TextWrapping"));
            Assert.DoesNotContain(text.AncestorsAndSelf(), e => e.Attribute("Visibility") != null || e.Attribute("IsEnabled") != null);
        }
        Before(device, rule);
        Before(rule, Lines);
        var summary = Find("Text", "{Binding Summary}");
        var full = Assert.Single(summary.Ancestors(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "AnalysisFullSummary");
        Assert.Same(Card.Parent, full.Parent);
        foreach (var node in new[] { summary, Find("ItemsSource", "{Binding Errors}"), Find("ItemsSource", "{Binding Findings}"),
                     Find("Command", "{Binding ReanalyzeCommand}") })
        {
            Assert.DoesNotContain(Card, node.Ancestors());
            Assert.Contains(Details, node.Ancestors());
            Before(node, Card);
        }
        var notice = Find("Text", "{Binding PlanNotice}");
        Assert.DoesNotContain(Details, notice.Ancestors());
        Before(notice, Details);
    }

    [Fact]
    public void ExistingProfileLinesWrapAndHaveReadOnlyKeyboardStopsInCaptureContext()
    {
        var context = Find("Text", "Здесь «сейчас» означает «на момент анализа».");
        Assert.Same(context.Parent, Lines.Parent);
        Before(context, Lines);
        var text = Assert.Single(Lines.Descendants(), e => e.Name.LocalName == "TextBlock");
        Assert.Equal("{Binding}", (string?)text.Attribute("Text"));
        Assert.Equal("{Binding Converter={StaticResource StrToVis}}", (string?)text.Attribute("Visibility"));
        Assert.Equal("На момент анализа", (string?)text.Attribute("AutomationProperties.ItemStatus"));
        Assert.Equal("Wrap", (string?)text.Attribute("TextWrapping"));
        Assert.Equal("True", (string?)text.Attribute("Focusable"));
        Assert.Equal("True", (string?)text.Attribute("KeyboardNavigation.IsTabStop"));
        Assert.Equal("{StaticResource FocusRing}", (string?)text.Attribute("FocusVisualStyle"));
        Assert.DoesNotContain(Card.DescendantsAndSelf(), e => e.Attribute("Width") != null || e.Attribute("TextTrimming") != null ||
            e.Attribute("Height") != null || e.Attribute("Command") != null || e.Attribute("IsChecked") != null ||
            e.Attributes().Any(a => a.Value.Contains("Main.Home") || a.Value.Contains("SelectedGoal")));
    }

    [Theory]
    [InlineData(SessionStage.Analyzed, true)]
    [InlineData(SessionStage.AwaitingReboot, false)]
    public async Task SidebarShowsTheRestoredGoalAndRetainsReanalysisAndPlanGuards(SessionStage stage, bool canRepeat)
    {
        var dir = Directory.CreateTempSubdirectory("opti-profile-snapshot-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "laptop-optimus", _ => 8);
            services.Settings.DefaultGoal = UserGoal.MaxFps;
            var p = services.Profile;
            p.CollectedAt = new DateTimeOffset(2025, 3, 8, 14, 12, 0, TimeSpan.Zero);
            p.CollectorErrors.Add("Нет показаний тестового датчика");
            // Нет AppliedAt: восстановление не требует ни проверки времени загрузки, ни повторного замера.
            var saved = new TuneSession { Goal = UserGoal.QuietCool, Profile = p, Stage = stage, RebootRequired = !canRepeat };
            services.Workflow.Store.Save(saved);
            var main = new MainViewModel(services);
            await main.InitializeAsync();
            main.NavigateToCommand.Execute(main.Nav[1]);

            var page = Assert.IsType<AnalysisViewModel>(main.CurrentPage);
            Assert.Equal(UserGoal.MaxFps, main.SelectedGoal);
            Assert.Equal(saved.Id, main.Session!.Id);
            Assert.Equal(stage, main.Session.Stage);
            Assert.StartsWith($"{p.CollectedAt.LocalDateTime:dd.MM.yyyy HH:mm} · {saved.Goal.Ru()} · ", page.DeviceText);
            Assert.DoesNotContain(main.SelectedGoal.Ru(), page.DeviceText);
            Assert.Contains("Нет показаний тестового датчика", page.Errors);
            Assert.NotEmpty(page.ProfileLines);
            Assert.Equal(canRepeat, page.ReanalyzeCommand.CanExecute(null));
            Assert.Equal(canRepeat, page.ShowPlanActions);
            Assert.Equal(canRepeat, page.MeasureBeforeCommand.CanExecute(null));
            // This restored snapshot has no findings/plan rows. A current report
            // remains usable, but the old empty Strategy navigation is not a primary.
            Assert.False(page.SkipToStrategyCommand.CanExecute(null));
            if (canRepeat)
            {
                var primary = Assert.IsType<AnalysisViewModel.AnalysisPrimaryActionCard>(page.AnalysisPrimaryAction);
                Assert.False(primary.IsReview);
                Assert.True(page.ExecuteAnalysisPrimaryCommand.CanExecute(primary));
            }
            else Assert.Null(page.AnalysisPrimaryAction);
            if (!canRepeat)
            {
                Assert.Contains("перезагрузка", page.PlanNotice);
                Assert.False(page.AutoFixCommand.CanExecute(null));
            }
            Assert.Single(services.Workflow.Store.All());
            Assert.Empty(services.Journal.GetAll());
            Assert.Empty(services.Opened);
            Assert.False(services.Restarted);
        }
        finally { dir.Delete(recursive: true); }
    }
}
