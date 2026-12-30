using System.Xml.Linq;
using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class GuidedOptimizeTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-guided-");
    public void Dispose() => _dir.Delete(recursive: true);

    [Fact]
    public void HomeHasOnePrimaryReadOnlyMonitorAndSeparateStaticAnalysisAndOptimization()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "Opti.App"))) root = root.Parent;
        Assert.NotNull(root);
        var view = XDocument.Load(Path.Combine(root.FullName, "src", "Opti.App", "Views", "HomeView.xaml"));
        var buttons = view.Descendants().Where(e => e.Name.LocalName == "Button").ToArray();
        var primary = Assert.Single(buttons, b => (string?)b.Attribute("Style") == "{StaticResource HomePrimaryButton}");
        Assert.Equal("HomePrimaryAction", (string?)primary.Attribute("AutomationProperties.AutomationId"));
        Assert.Equal("{Binding Title}", (string?)primary.Attribute("Content"));
        Assert.Equal("{Binding}", (string?)primary.Attribute("CommandParameter"));
        Assert.Equal("{Binding DataContext.ExecutePrimaryCommand, RelativeSource={RelativeSource AncestorType={x:Type UserControl}}}", (string?)primary.Attribute("Command"));
        Assert.Contains(primary.Ancestors(), e => (string?)e.Attribute("Content") == "{Binding PrimaryAction}");
        Assert.Null(primary.Attribute("Click"));
        Assert.DoesNotContain(buttons,b=>(string?)b.Attribute("Command") is "{Binding Main.QuickMonitor.StartQuickCommand}" or "{Binding Main.QuickMonitor.StartBackgroundCommand}" or "{Binding Main.QuickMonitor.StartBrainCommand}" or "{Binding Main.QuickMonitor.ReviewPlanCommand}");
        var approval = Assert.Single(buttons, b => (string?)b.Attribute("AutomationProperties.AutomationId") == "ApproveClosedLoopTrial");
        Assert.Equal("{StaticResource LinkButton}", (string?)approval.Attribute("Style"));
        Assert.Equal("{Binding Offer}", (string?)approval.Attribute("CommandParameter"));
        Assert.Contains(approval.Ancestors(), e => ((string?)e.Attribute("Visibility"))?.Contains("HasTrialApproval") == true);
        Assert.Null(approval.Attribute("IsDefault"));
        // Variable trial evidence follows the single current-state CTA.
        Assert.True(XNode.DocumentOrderComparer.Compare(primary, approval) < 0);
        var trialDescription = Assert.Single(approval.Ancestors().First(e =>
            (string?)e.Attribute("AutomationProperties.AutomationId") == "ClosedLoopTrialApproval")
            .Descendants(), e => (string?)e.Attribute("Text") == "{Binding Description}");
        Assert.True(XNode.DocumentOrderComparer.Compare(trialDescription, approval) < 0);
        var staticCheck = Assert.Single(buttons, b => (string?)b.Attribute("Command") == "{Binding AnalyzeCommand}");
        Assert.Equal("Проверить настройки", (string?)staticCheck.Attribute("Content"));
        var optional = Assert.Single(view.Descendants(), e =>
            (string?)e.Attribute("AutomationProperties.AutomationId") == "HomeOptionalParameters");
        Assert.Same(optional, Assert.Single(staticCheck.Ancestors(), e => e.Name.LocalName == "Expander"));
        var optionalStyle = Assert.Single(optional.Elements(), e => e.Name.LocalName == "Expander.Style").Elements().Single();
        var defaultExpansion = Assert.Single(optionalStyle.Elements(), e => (string?)e.Attribute("Property") == "IsExpanded");
        Assert.Equal("False", (string?)defaultExpansion.Attribute("Value"));
        var fallback = Assert.Single(optionalStyle.Descendants(), e => e.Name.LocalName == "DataTrigger");
        Assert.Equal("{Binding Main.QuickMonitor.Available}", (string?)fallback.Attribute("Binding"));
        Assert.Equal("False", (string?)fallback.Attribute("Value"));
        Assert.Equal("True", (string?)Assert.Single(fallback.Elements(), e => (string?)e.Attribute("Property") == "IsExpanded").Attribute("Value"));
        Assert.DoesNotContain(optional, primary.Ancestors());
        Assert.Contains(primary.Ancestors(), e => ((string?)e.Attribute("Visibility"))?.Contains("PrimaryAction.Title") == true);
        var scope = Assert.Single(view.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "HomePrimaryHint");
        Assert.DoesNotContain(optional, scope.Ancestors());
        Assert.Equal("{Binding Hint}", (string?)scope.Attribute("Text"));
        Assert.Equal("{Binding Hint}", (string?)primary.Attribute("AutomationProperties.HelpText"));
        Assert.Equal("{Binding ShowSecondaryAnalyze, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}", (string?)staticCheck.Attribute("Visibility"));
        Assert.DoesNotContain(buttons, b => (string?)b.Attribute("Command") == "{Binding OptimizeCommand}");
        var optimization = Assert.Single(buttons, b => (string?)b.Attribute("Command") == "{Binding MaximumCommand}");
        Assert.Equal("Оптимизировать ПК", (string?)optimization.Attribute("Content"));
        Assert.Null(optimization.Attribute("Visibility"));
        Assert.All(new[] { primary, optimization }, button =>
        {
            Assert.Null(button.Attribute("IsDefault"));
            Assert.Equal("{StaticResource FocusRing}", (string?)button.Attribute("FocusVisualStyle"));
        });
        Assert.Contains(view.Descendants(), e => ((string?)e.Attribute("Text"))?.Contains(
            "Без удаления файлов, установки драйверов и автоматической перезагрузки") == true);
    }

    [Theory]
    [InlineData(UserGoal.MaxFps)]
    [InlineData(UserGoal.QuietCool)]
    public async Task PrimaryActionUsesDisplayedGoalAndGoesStraightToTheBenchmark(UserGoal goal)
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", n => n < 2 ? 8.5 : 7.0);
        var main = new MainViewModel(svc);
        if (goal == UserGoal.QuietCool)
        {
            main.SettingsPage.DefaultGoal = GoalOption.All.Single(g => g.Goal == goal);
            main.SettingsPage.SaveCommand.Execute(null);
            main.Navigate(main.Home);
            Assert.Null(main.Home.SelectedGoal);
            Assert.Contains(goal.Ru(), main.Home.GoalText);
        }
        else
        {
            var preset = main.Home.Goals.Single(g => g.Goal == goal);
            main.Home.SelectedGoal = preset;
            Assert.Contains(preset.Title, main.Home.GoalText);
        }
        PageViewModel? firstPage = null;
        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(main.CurrentPage)) firstPage ??= main.CurrentPage;
        };

        await main.Home.MaximumCommand.ExecuteAsync(null);
        var before = Assert.IsType<MeasureViewModel>(firstPage);
        Assert.True(before.AutoRun);
        Assert.Equal(MeasurePhase.Before, before.Phase);
        await ViewModelTests.WaitForPage<CompareViewModel>(main, 30000);
        var session = Assert.IsType<TuneSession>(main.Session);
        Assert.Equal(goal, session.Goal);
        Assert.True(session.Maximum && session.AutoMode);
        Assert.NotEmpty(session.Before);
        Assert.Equal(session.Before.Count, session.After.Count);
        Assert.Contains(FixIds.DisplayMaxHz, session.AppliedFixIds);
        if (goal == UserGoal.QuietCool) Assert.DoesNotContain(FixIds.PowerAcTuning, session.AppliedFixIds);
        Assert.False(svc.Restarted);
        Assert.False(svc.Awake);

        main.Navigate(main.Home);
        Assert.Equal("Результат последнего теста", main.Home.OpenSessionTitle);
        Assert.Equal("Открыть сравнение", main.Home.ContinueText);
        Assert.NotNull(main.Home.ActiveChangesText);
    }

    [Fact]
    public async Task DiagnosisMakesNoChangesAndCanceledOptimizationKeepsPreviousReport()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8);
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        Assert.Same(main.Analysis, main.CurrentPage);
        var previous = Assert.IsType<TuneSession>(main.Session);
        Assert.False(previous.AutoMode || previous.Maximum);
        Assert.Empty(previous.Before);
        Assert.Empty(svc.Journal.GetAll());

        main.Navigate(main.Home);
        // Как и уже запущенные сборщики Windows, FakeServices вернёт профиль, несмотря на отмену.
        main.Home.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(main.Home.IsAnalyzing) && main.Home.IsAnalyzing)
                main.Home.CancelAnalysisCommand.Execute(null);
        };
        await main.Home.MaximumCommand.ExecuteAsync(null);
        Assert.Same(main.Home, main.CurrentPage);
        Assert.Same(previous, main.Session);
        Assert.Single(svc.Workflow.Store.All());
        Assert.Empty(svc.Journal.GetAll());
        Assert.True(main.Home.IsIdle);
        Assert.False(svc.Awake);
    }

    [Fact]
    public async Task PendingRebootCannotBeReplacedAndContinueDoesNotRestart()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(svc);
        var pending = new TuneSession { Profile = svc.Profile, Stage = SessionStage.AwaitingReboot, RebootRequired = true };
        main.Session = pending;
        Assert.True(main.Home.WaitingForReboot);
        Assert.False(main.Home.MaximumCommand.CanExecute(null));
        Assert.False(main.Home.AnalyzeCommand.CanExecute(null));
        await main.Home.MaximumCommand.ExecuteAsync(null);
        Assert.Same(pending, main.Session);
        main.Home.ContinueSessionCommand.Execute(null);
        Assert.True(Assert.IsType<ApplyViewModel>(main.CurrentPage).RebootRequired);
        Assert.False(svc.Restarted);
        Assert.Empty(svc.Journal.GetAll());
    }

    [Theory]
    [InlineData(SessionStage.Applied)]
    [InlineData(SessionStage.VerifiedAfterReboot)]
    public void ContinueRespectsSkippedTestEvenWithAnOlderBaseline(SessionStage stage)
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8);
        var session = new TuneSession
        {
            Profile = svc.Profile, Stage = stage, SkipMeasure = true,
            Before = { new() { Label = "до" } },
        };
        svc.Workflow.Store.Save(session);
        var main = new MainViewModel(svc) { Session = session };
        Assert.Contains("не проверен", main.Home.OpenSessionText);
        Assert.Equal("Открыть историю", main.Home.ContinueText);
        main.Home.ContinueSessionCommand.Execute(null);
        Assert.Same(main.History, main.CurrentPage);
        Assert.Empty(session.After);
        Assert.Empty(svc.Journal.GetAll());
    }

    [Fact]
    public void ContinueDoesNotReplaceMissingBaselineModeWithGameCapture()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8)
        {
            ModeAvailable = mode => mode == MeasureMode.Game,
        };
        var session = new TuneSession
        {
            Profile = svc.Profile, Stage = SessionStage.Applied, MeasureMode = MeasureMode.Synthetic,
            Before = { new() { Label = "до" } },
        };
        var main = new MainViewModel(svc) { Session = session };
        main.Home.ContinueSessionCommand.Execute(null);
        Assert.Same(main.Home, main.CurrentPage);
        Assert.Contains("недоступен", main.Toast);
        Assert.Equal(Palette.Bad, main.ToastColor);
        Assert.Empty(session.After);
    }
}
