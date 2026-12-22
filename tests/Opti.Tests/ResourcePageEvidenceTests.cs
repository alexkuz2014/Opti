using Opti.Core.Profile;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ResourcePageEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-resource-page-");
    public void Dispose() => _dir.Delete(recursive: true);

    [Fact]
    public void OpeningUsesExistingSnapshotWithoutActionsOrNewReads()
    {
        var services = new ViewModelTests.FakeServices(_dir.FullName, "fresh-install",
            _ => throw new InvalidOperationException("No automatic benchmark"));
        var main = new MainViewModel(services);
        main.Session = new TuneSession
        {
            Profile = new SystemProfile
            {
                Cpu = new() { Cores = 8, Threads = 16 },
                Memory = new() { TotalMb = 16000, AvailableMb = 4000 },
            },
        };
        var nav = Assert.Single(main.Nav, row => row.Title == "Ресурсы");
        main.NavigateToCommand.Execute(nav);
        var page = Assert.IsType<ResourcesViewModel>(main.CurrentPage);
        Assert.Contains("8 ядер", page.CpuSummary);
        Assert.Contains("16 потоков", page.CpuSummary);
        Assert.Contains("25 %", page.MemorySummary);
        Assert.Contains("не текущие показания", page.SnapshotSummary);
        Assert.Empty(services.Journal.GetAll());
        Assert.Empty(services.Opened);
        Assert.False(services.Restarted);
    }

    [Fact]
    public void MissingAndContradictoryEvidenceIsNotPresentedAsZeroOrAsKnown()
    {
        var main = new MainViewModel(new ViewModelTests.FakeServices(_dir.FullName, "fresh-install",
            _ => throw new InvalidOperationException()));
        main.Navigate(main.Resources);
        Assert.Contains("неизвестно", main.Resources.CpuSummary);
        Assert.Contains("нет данных", main.Resources.MemorySummary);
        main.Session = new TuneSession { Profile = new()
        {
            Cpu = new() { Cores = 8, Threads = 4 },
            Memory = new() { TotalMb = 100, AvailableMb = 110 },
        } };
        main.Resources.OnShown();
        Assert.Contains("противоречат", main.Resources.CpuSummary);
        Assert.Contains("нет данных", main.Resources.MemorySummary);
    }

    [Fact]
    public void ExplicitMemorySampleIsReadOnceAndNeverOverwritesSavedProfile()
    {
        const long mib = 1048576;
        int reads = 0;
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "fresh-install",
            _ => throw new InvalidOperationException())
        {
            ReadMemoryFixture = () => ++reads == 1
                ? new(DateTimeOffset.Now, 16000 * mib, 4000 * mib, 24000 * mib, 32000 * mib)
                : null,
        };
        var main = new MainViewModel(svc) { Session = new TuneSession
        {
            Profile = new() { Memory = new() { TotalMb = 16000, AvailableMb = 8000 } },
        } };
        main.Resources.RefreshMemoryCommand.Execute(null);
        Assert.Equal(0, reads);
        main.Navigate(main.Resources);
        Assert.Equal(0, reads);
        Assert.Contains("50 %", main.Resources.MemorySummary);
        main.Resources.RefreshMemoryCommand.Execute(null);
        Assert.Equal(1, reads);
        Assert.Contains("25 %", main.Resources.MemorySummary);
        Assert.Contains("75 %", main.Resources.MemorySummary);
        Assert.Contains("Память не очищалась", main.Resources.MemoryObservation);
        Assert.Equal(8000, main.Session!.Profile!.Memory.AvailableMb);
        Assert.Null(main.Session.Profile.Memory.Pressure);
        main.Resources.RefreshMemoryCommand.Execute(null);
        Assert.Equal(2, reads);
        Assert.Contains("50 %", main.Resources.MemorySummary);
        Assert.Contains("недоступен", main.Resources.MemoryObservation);
        Assert.Empty(svc.Journal.GetAll());
    }

    [Fact]
    public void ExplicitCpuReadShowsGroupsWithoutChangingTheProfileOrInventingCoreTypes()
    {
        var data = new byte[64];
        data[0] = 32;
        data[8] = 1;
        data[32] = 32;
        data[40] = 2;
        data[44] = 1;
        data[50] = 7;
        var topology = Opti.Native.CpuSetTopologyNative.Decode(data, [1u, 1u]);
        Assert.NotNull(topology);
        int reads = 0;
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "fresh-install",
            _ => throw new InvalidOperationException())
        {
            ReadCpuSetsFixture = () => ++reads == 1 ? topology : null,
        };
        var main = new MainViewModel(svc) { Session = new TuneSession
        {
            Profile = new() { Cpu = new() { Cores = 8, Threads = 16 } },
        } };
        main.Resources.RefreshCpuTopologyCommand.Execute(null);
        Assert.Equal(0, reads);
        main.Navigate(main.Resources);
        Assert.Equal(0, reads);
        Assert.Contains("8 ядер", main.Resources.CpuSummary);
        main.Resources.RefreshCpuTopologyCommand.Execute(null);
        Assert.Equal(1, reads);
        Assert.Contains("Групп: 2", main.Resources.CpuSummary);
        Assert.Contains("Группа 1: 1", main.Resources.CpuSummary);
        Assert.Contains("Классы Windows: 7:", main.Resources.CpuSummary);
        Assert.DoesNotContain("P-ядра", main.Resources.CpuSummary);
        Assert.Equal(8, main.Session!.Profile!.Cpu.Cores);
        main.Resources.RefreshCpuTopologyCommand.Execute(null);
        Assert.Equal(2, reads);
        Assert.Contains("недоступна", main.Resources.CpuObservation);
        Assert.Contains("8 ядер", main.Resources.CpuSummary);
        Assert.Empty(svc.Journal.GetAll());
    }

    [Fact]
    public void GameLinkUsesExistingSidebarGuardAndNeverNavigatesFromAStalePage()
    {
        var main = new MainViewModel(new ViewModelTests.FakeServices(_dir.FullName, "fresh-install",
            _ => throw new InvalidOperationException()));
        main.Resources.OpenGameSettingsCommand.Execute(null);
        Assert.Same(main.Home, main.CurrentPage);
        main.Navigate(main.Resources);
        var game = Assert.Single(main.Nav, row => ReferenceEquals(row.Page(), main.Game));
        game.IsEnabled = false;
        main.Resources.OpenGameSettingsCommand.Execute(null);
        Assert.Same(main.Resources, main.CurrentPage);
        game.IsEnabled = true;
        main.Resources.OpenGameSettingsCommand.Execute(null);
        Assert.Same(main.Game, main.CurrentPage);
    }
}
