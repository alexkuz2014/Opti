using Opti.Core.Profile;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

/// <summary>От команды на главной до повторной проверки. Без WMI, сети, установки или перезапуска.</summary>
public sealed class WindowsSetupJourneyTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-windows-setup-");
    public void Dispose() => _dir.Delete(recursive: true);

    private (MainViewModel Main, ViewModelTests.FakeServices Services) Create()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "fresh-install",
            _ => throw new InvalidOperationException("Не запрашивали замер"));
        return (new MainViewModel(svc), svc);
    }

    private static async Task<WindowsSetupViewModel> Open(MainViewModel main)
    {
        Assert.True(main.Home.WindowsSetupCommand.CanExecute(null));
        await main.Home.WindowsSetupCommand.ExecuteAsync(null);
        return Assert.IsType<WindowsSetupViewModel>(main.CurrentPage);
    }

    private static void NoActions(ViewModelTests.FakeServices svc, TuneSession session)
    {
        Assert.Empty(svc.Journal.GetAll());
        Assert.Empty(svc.Opened);
        Assert.False(svc.Restarted);
        Assert.False(svc.Awake);
        Assert.Empty(session.Before);
        Assert.Empty(session.After);
        Assert.Empty(session.AppliedFixIds);
        Assert.False(session.AutoMode);
        Assert.False(session.Maximum);
        Assert.Null(session.AutoFixIds);
    }

    [Fact]
    public async Task ReinstalledPcWithNoAutomaticPlan_ShowsNetworkAndUpdateEvidence_ThenOnlyNavigates()
    {
        var (main, svc) = Create();
        svc.Profile.Os.InstallDate = null; // Не полагаемся на возраст установки или срабатывание FRESH_WINDOWS.
        svc.Profile.ProblemDevices[0].Name = "private-device-name";
        svc.Profile.ProblemDevices[0].PnpDeviceId = "private-device-id";
        svc.Settings.ExcludedFixIds.AddRange(svc.Workflow.Catalog.Select(f => f.Id));
        var page = await Open(main);
        Assert.Empty(main.RecommendedFixes(main.Session!));
        Assert.True(page.Evidence.NetworkDriverMissing);
        Assert.Contains("сетевой адаптер", page.Evidence.Priority);
        Assert.True(page.Evidence.PendingRestart);
        Assert.Equal(2, page.Evidence.MissingDriverRows);
        Assert.Equal(0, page.Evidence.OtherDeviceRows);
        Assert.Contains("Код 28", page.Evidence.DeviceSummary);
        Assert.DoesNotContain("private-", page.Evidence.DeviceSummary);
        Assert.DoesNotContain("чипсет", page.Evidence.DeviceSummary);
        Assert.Contains("признак", page.Evidence.UpdateSummary);
        Assert.False(main.Home.WindowsSetupCommand.CanExecute(null));
        page.OpenDriversCommand.Execute(null);
        Assert.Same(main.Drivers, main.CurrentPage);
        Assert.Equal(2, main.Drivers.Groups.SelectMany(g => g.Rows).Count(r => r.Evidence == DriverEvidence.Missing));
        page.OpenProgramsCommand.Execute(null);
        Assert.Same(main.Drivers, main.CurrentPage); // устаревшая команда
        NoActions(svc, main.Session!);
    }

    [Fact]
    public async Task PartialInventoryAndUnknownUpdateState_AreNotCleanOrMissing()
    {
        var (main, svc) = Create();
        var p = svc.Profile;
        p.Os.PendingReboot = null;
        p.ProblemDevices = [new() { ErrorCode = 10, DeviceClass = "Net" }, new() { ErrorCode = 45 }, new() { ErrorCode = 22 }];
        p.CollectorErrors.Add("Устройства: private-error");
        p.Drivers.Add(new() { DeviceName = "Test display", Category = DriverCategory.Display });
        var page = await Open(main);
        Assert.True(page.Evidence.PartialInventory);
        Assert.Null(page.Evidence.PendingRestart);
        Assert.False(page.Evidence.NetworkDriverMissing);
        Assert.Equal(1, page.Evidence.OtherDeviceRows);
        Assert.Equal(0, page.Evidence.MissingDriverRows);
        Assert.Contains("неполные", page.Evidence.DeviceSummary);
        Assert.DoesNotContain("private-error", page.Evidence.DeviceSummary);
        Assert.DoesNotContain("драйвер не установлен", page.Evidence.DeviceSummary);
        Assert.Contains("Не удалось", page.Evidence.UpdateSummary);
        page.OpenProgramsCommand.Execute(null);
        Assert.Same(main.Software, main.CurrentPage);
        Assert.Empty(main.Software.RuntimeRows);
        Assert.False(main.Software.IsChecking);
        NoActions(svc, main.Session!);
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, false, true)]
    [InlineData(true, false, true, false)]
    [InlineData(false, false, false, false)]
    public async Task BasicDisplaySignal_IsNotCode28(bool gpuFlag, bool driverFlag, bool software, bool observed)
    {
        var (main, svc) = Create();
        var p = svc.Profile;
        p.ProblemDevices.Clear();
        p.Gpus[0].UsingBasicDriver = gpuFlag;
        p.Gpus[0].IsSoftware = software;
        p.Drivers.Add(new() { Category = DriverCategory.Display, DeviceName = driverFlag ? "Microsoft Basic Display Adapter" : "Test display" });
        var page = await Open(main);
        Assert.Equal(observed, page.Evidence.BasicDisplay);
        Assert.Equal(0, page.Evidence.MissingDriverRows);
        Assert.DoesNotContain("драйвер не установлен", page.Evidence.DeviceSummary);
        NoActions(svc, main.Session!);
    }

    [Fact]
    public async Task RecheckUsesNewAnalysis_DoesNotDeclareSuccessOrLaunchTests()
    {
        var (main, svc) = Create();
        var initial = await Open(main);
        var old = main.Session!;
        svc.Profile.ProblemDevices.Clear();
        svc.Profile.Drivers.Add(new() { DeviceName = "Test display", Category = DriverCategory.Display });
        svc.Profile.Os.PendingReboot = false;
        await initial.RecheckCommand.ExecuteAsync(null);
        var latest = Assert.IsType<WindowsSetupViewModel>(main.CurrentPage);
        Assert.NotSame(old, main.Session);
        Assert.NotSame(initial, latest);
        Assert.Equal(2, initial.Evidence.MissingDriverRows);
        Assert.Equal(0, latest.Evidence.MissingDriverRows);
        Assert.False(latest.Evidence.PartialInventory);
        Assert.False(latest.Evidence.PendingRestart);
        Assert.Contains("не означает", latest.Evidence.UpdateSummary);
        Assert.False(initial.OpenReportCommand.CanExecute(null));
        latest.OpenReportCommand.Execute(null);
        Assert.Same(main.Analysis, main.CurrentPage);
        NoActions(svc, old);
        NoActions(svc, main.Session!);
    }

    [Fact]
    public async Task CancellationDoesNotReopenAnEarlierReport()
    {
        var (main, svc) = Create();
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        var old = main.Session!;
        main.Navigate(main.Home);
        main.Home.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(HomeViewModel.IsAnalyzing) && main.Home.IsAnalyzing)
                main.Home.CancelAnalysisCommand.Execute(null);
        };
        await main.Home.WindowsSetupCommand.ExecuteAsync(null);
        Assert.Same(main.Home, main.CurrentPage);
        Assert.Same(old, main.Session);
        Assert.Contains("отменена", main.Toast);
        Assert.True(main.Home.WindowsSetupCommand.CanExecute(null));
        NoActions(svc, old);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(AbPhase.AwaitRebootB)]
    [InlineData(AbPhase.MeasureB)]
    public async Task PendingSessionCannotBeReplacedBySetup(AbPhase? ab)
    {
        var (main, svc) = Create();
        var old = new TuneSession { Profile = svc.Profile };
        if (ab is { } phase) old.AbTests.Add(new() { FixId = "old", Phase = phase });
        else old.Stage = SessionStage.AwaitingReboot;
        main.Session = old;
        Assert.False(main.Home.WindowsSetupCommand.CanExecute(null));
        await main.Home.WindowsSetupCommand.ExecuteAsync(null);
        Assert.Same(main.Home, main.CurrentPage);
        Assert.Same(old, main.Session);
        NoActions(svc, old);
    }

    [Fact]
    public async Task UnreadableHistoryOnlyAllowsAnUnsavedReport()
    {
        var (main, svc) = Create();
        main.Home.ReportHistoryIssue();
        var page = await Open(main);
        Assert.Contains("только просмотр", page.Snapshot);
        Assert.Equal(SessionStage.Closed, main.Session!.Stage);
        Assert.False(File.Exists(svc.Workflow.Store.PathOf(main.Session.Id)));
        page.OpenReportCommand.Execute(null);
        Assert.Same(main.Analysis, main.CurrentPage);
        Assert.False(main.Analysis.AutoFixCommand.CanExecute(null));
        NoActions(svc, main.Session);
    }
}
