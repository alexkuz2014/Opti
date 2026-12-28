using System.Xml.Linq;
using Opti.ViewModels;
using Opti.Workflow.Stutter;

namespace Opti.Tests;

public sealed class AntiStutterLabViewModelTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("opti-lab-ui-");

    private static AntiStutterLabResult Example(AntiStutterLabMode mode) => new(
        mode, 20, mode == AntiStutterLabMode.MonitorAll ? null : 15, null, null,
        "Учебный пример", "Учебная сводка", "Учебный следующий шаг");

    private static AntiStutterLabViewModel ViewModel() => new(() => true, (mode, _, _) => Task.FromResult(Example(mode)));

    [Theory]
    [InlineData(AntiStutterLabMode.Game, "условная игра", true)]
    [InlineData(AntiStutterLabMode.Application, "условное приложение", true)]
    [InlineData(AntiStutterLabMode.MonitorAll, "без выбранной", false)]
    public async Task EachModeNamesItsSyntheticTargetAndRequiresAnExplicitStart(
        AntiStutterLabMode mode, string target, bool hasTrialExample)
    {
        int calls = 0;
        var vm = new AntiStutterLabViewModel(() => true, (chosen, _, _) =>
        {
            calls++;
            Assert.Equal(mode, chosen);
            return Task.FromResult(Example(chosen));
        });
        Assert.Equal(3, vm.ModeOptions.Count);
        vm.Mode = mode;
        Assert.Contains(target, vm.TargetText);
        Assert.Contains("пока недоступна", vm.NativeAvailabilityText);
        Assert.Null(vm.ResultTitle);
        Assert.Null(vm.TrialPreviewText);
        Assert.False(vm.ShowTrialDemoCommand.CanExecute(null));
        vm.ShowTrialDemoCommand.Execute(null);
        Assert.Null(vm.TrialPreviewText);
        Assert.Equal(0, calls);
        await vm.StartDemoCommand.ExecuteAsync(null).WaitAsync(Deadline);
        Assert.Equal(1, calls);
        Assert.Equal("Учебный пример", vm.ResultTitle);
        Assert.Contains("не измерение вашего ПК", vm.StatusText);
        Assert.Equal(4, vm.ProgressStep);
        Assert.False(vm.IsBusy);
        Assert.Equal(hasTrialExample, vm.HasTargetDemoResult);
        Assert.Equal(hasTrialExample, vm.ShowTrialDemoCommand.CanExecute(null));
        Assert.Null(vm.TrialPreviewText);
        if (!hasTrialExample)
        {
            Assert.Contains("не образуют пару A/B", vm.ComparisonPlan);
            vm.ShowTrialDemoCommand.Execute(null);
            Assert.Null(vm.TrialPreviewText);
        }
        else
        {
            Assert.Contains("три независимых записи", vm.ComparisonPlan);
            Assert.Contains("три новые записи", vm.ComparisonPlan);
            Assert.Contains("сопоставимости", vm.ComparisonPlan);
        }
    }

    [Fact]
    public async Task FixedTrialIsExplicitSyntheticReceiptAndModeChangeClearsIt()
    {
        var vm = ViewModel();
        await vm.StartDemoCommand.ExecuteAsync(null);
        Assert.Null(vm.TrialPreviewText);
        vm.ShowTrialDemoCommand.Execute(null);
        Assert.Contains("намерение", vm.TrialPreviewText);
        Assert.Contains("проверка временного значения", vm.TrialPreviewText);
        Assert.Contains("условное улучшение", vm.TrialPreviewText);
        Assert.Contains("Возвращение исходного значения — подтверждено", vm.TrialPreviewText);
        Assert.Contains("Настройки ПК и настоящий журнал Opti не изменялись", vm.TrialPreviewText);
        vm.Mode = AntiStutterLabMode.MonitorAll;
        Assert.Null(vm.ResultTitle);
        Assert.Null(vm.TrialPreviewText);
        Assert.False(vm.ShowTrialDemoCommand.CanExecute(null));
    }

    [Fact]
    public async Task OneOwnedDemoAllowsBoundedMarksAndCancellationWithoutPublishingALateResult()
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var vm = new AntiStutterLabViewModel(() => true, async (mode, progress, ct) =>
        {
            calls++;
            progress!.Report(AntiStutterLabStep.Prepare);
            progress.Report(AntiStutterLabStep.Capture);
            started.SetResult(ct);
            await release.Task.WaitAsync(Deadline);
            progress.Report(AntiStutterLabStep.Review);
            return Example(mode);
        });
        var pending = vm.StartDemoCommand.ExecuteAsync(null);
        try
        {
            var token = await started.Task.WaitAsync(Deadline);
            Assert.True(vm.IsBusy);
            Assert.False(vm.CanChooseMode);
            Assert.False(vm.StartDemoCommand.CanExecute(null));
            Assert.True(vm.CancelDemoCommand.CanExecute(null));
            Assert.True(vm.MarkDemoCommand.CanExecute(null));
            Assert.Null(vm.ResultTitle);
            await vm.StartDemoCommand.ExecuteAsync(null);
            vm.Mode = AntiStutterLabMode.MonitorAll;
            Assert.Equal(AntiStutterLabMode.Game, vm.Mode);
            Assert.Equal(1, calls);

            for (int i = 0; i < 80; i++) vm.MarkDemoCommand.Execute(null);
            Assert.Equal(64, vm.MarkerCount);
            Assert.False(vm.MarkDemoCommand.CanExecute(null));
            vm.CancelDemoCommand.Execute(null);
            Assert.True(token.IsCancellationRequested);
            Assert.True(vm.IsBusy);
            Assert.False(vm.CancelDemoCommand.CanExecute(null));
            Assert.False(vm.MarkDemoCommand.CanExecute(null));
            Assert.False(vm.StartDemoCommand.CanExecute(null));
            Assert.Contains("Останавливаем", vm.StatusText);
        }
        finally
        {
            release.TrySetResult();
            await pending.WaitAsync(Deadline);
        }
        Assert.False(vm.IsBusy);
        Assert.Null(vm.ResultTitle);
        Assert.Null(vm.TrialPreviewText);
        Assert.False(vm.HasTargetDemoResult);
        Assert.Contains("остановлена", vm.StatusText);
    }

    private MainViewModel Main()
    {
        var main = new MainViewModel(new ViewModelTests.FakeServices(_temp.FullName, "gta-majestic-pc", _ => 8.0));
        main.Navigate(main.Stutter);
        return main;
    }

    [Fact]
    public async Task ExistingSystemCheckAndImportCannotOverlapDemoAndLeavingCancelsIt()
    {
        var main = Main();
        var page = main.Stutter;
        var demo = page.OfflineLab;

        page.IsRunning = true;
        Assert.False(demo.StartDemoCommand.CanExecute(null));
        await demo.StartDemoCommand.ExecuteAsync(null);
        Assert.False(demo.IsBusy);
        page.IsRunning = false;

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var importing = page.ImportStuttometerReportAsync(() => "synthetic.json", async (_, _) =>
        {
            started.SetResult();
            await release.Task.WaitAsync(Deadline);
            return new(StuttometerImportStatus.InvalidJson);
        });
        try
        {
            await started.Task.WaitAsync(Deadline);
            Assert.False(demo.StartDemoCommand.CanExecute(null));
            await demo.StartDemoCommand.ExecuteAsync(null);
            Assert.False(demo.IsBusy);
        }
        finally
        {
            release.TrySetResult();
            await importing.WaitAsync(Deadline);
        }
        Assert.Null(demo.ResultTitle);
        Assert.False(demo.ShowTrialDemoCommand.CanExecute(null));
        Assert.True(demo.StartDemoCommand.CanExecute(null));

        var run = demo.StartDemoCommand.ExecuteAsync(null);
        try
        {
            Assert.True(demo.IsBusy);
            Assert.False(page.CanImportStuttometerReport);
            page.IsAvailable = true;
            Assert.False(page.StartCommand.CanExecute(null));
            await page.ImportStuttometerReportAsync(() => throw new Xunit.Sdk.XunitException("Picker opened during demo."));
            await page.StartCommand.ExecuteAsync(null);
            Assert.False(page.IsRunning);
            main.Navigate(main.Home);
            Assert.Same(main.Home, main.CurrentPage);
            main.Navigate(page);
        }
        finally
        {
            await run.WaitAsync(Deadline);
        }

        Assert.False(demo.IsBusy);
        Assert.Null(demo.ResultTitle);
        Assert.Null(demo.TrialPreviewText);
        Assert.True(page.CanImportStuttometerReport);
        Assert.Empty(page.Findings);
        Assert.Empty(page.Sources);
        Assert.Null(main.Session);
    }

    [Fact]
    public void DemoPanelIsWithinExistingScrollRouteWithNativeControlPermanentlyUnwired()
    {
        static XElement Load(string name)
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", name);
                if (File.Exists(path)) return XElement.Load(path);
            }
            throw new FileNotFoundException(name);
        }
        var host = Load("StutterView.xaml");
        var panelHost = Assert.Single(host.Descendants(), e => e.Name.LocalName == "AntiStutterLabPanel");
        Assert.Equal("{Binding OfflineLab}", (string?)panelHost.Attribute("DataContext"));
        Assert.Contains(panelHost.Ancestors(), e => e.Name.LocalName == "ScrollViewer");
        Assert.Contains(host.Descendants(), e => (string?)e.Attribute("Command") == "{Binding OpenStuttometerReportCommand}");
        Assert.Contains(host.Descendants(), e => (string?)e.Attribute("Command") == "{Binding StartCommand}");
        var panel = Load("AntiStutterLabPanel.xaml");
        var native = Assert.Single(panel.Descendants(), e => (string?)e.Attribute("Content") == "Начать реальную запись");
        Assert.Equal("False", (string?)native.Attribute("IsEnabled"));
        Assert.Null(native.Attribute("Command"));
        Assert.Null(native.Attribute("Click"));
        Assert.Contains(panel.Descendants(), e => (string?)e.Attribute("Text") == "{Binding NativeAvailabilityText}");
        foreach (var command in new[] { "StartDemoCommand", "CancelDemoCommand", "MarkDemoCommand", "ShowTrialDemoCommand" })
        {
            var button = Assert.Single(panel.Descendants(), e => (string?)e.Attribute("Command") == "{Binding " + command + "}");
            Assert.Equal("{StaticResource FocusRing}", (string?)button.Attribute("FocusVisualStyle"));
        }
        var trial = Assert.Single(panel.Descendants(), e => (string?)e.Attribute("Command") == "{Binding ShowTrialDemoCommand}");
        Assert.Contains(trial.Ancestors(), e => (string?)e.Attribute("Visibility") == "{Binding HasTargetDemoResult, Converter={StaticResource BoolToVis}}");
        Assert.Contains(panel.Descendants(), e => (string?)e.Attribute("Text") == "{Binding ComparisonPlan}");
        Assert.Contains(panel.Descendants(), e => (string?)e.Attribute("Text") == "FPS вашего ПК и причина фризов неизвестны.");
    }

    public void Dispose() => _temp.Delete(recursive: true);
}
