using Opti.Core.Profile;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ResourcePageEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-resource-page-");
    public void Dispose() => _dir.Delete(recursive: true);

    private static void OpenAnalysis(MainViewModel main) =>
        main.NavigateToCommand.Execute(main.Nav.Single(n => ReferenceEquals(n.Page(), main.Analysis)));

    private static void OpenResourceControls(MainViewModel main)
    {
        main.NavigateToCommand.Execute(main.Nav.Single(n => ReferenceEquals(n.Page(), main.Tweaks)));
        main.Tweaks.OpenResourceControlsCommand.Execute(null);
        Assert.Same(main.Resources, main.CurrentPage);
    }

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
        Assert.DoesNotContain(main.Nav, row => ReferenceEquals(row.Page(), main.Resources));
        OpenAnalysis(main);
        Assert.Same(main.Analysis, main.CurrentPage);
        var page = main.Resources;
        Assert.False(page.ShowColdResourceFacts);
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
        OpenResourceControls(main);
        Assert.Contains("неизвестно", main.Resources.CpuSummary);
        Assert.Contains("нет данных", main.Resources.MemorySummary);
        main.Session = new TuneSession { Profile = new()
        {
            Cpu = new() { Cores = 8, Threads = 4 },
            Memory = new() { TotalMb = 100, AvailableMb = 110 },
        } };
        Assert.False(main.Resources.ShowColdResourceFacts);
        OpenAnalysis(main);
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
        OpenResourceControls(main);
        main.Resources.RefreshMemoryCommand.Execute(null);
        Assert.Equal(0, reads);
        OpenAnalysis(main);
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
        var data = new byte[96];
        data[0] = 32;
        data[8] = 1;
        data[32] = 32;
        data[40] = 2;
        data[44] = 1;
        data[50] = 7;
        data[64] = 32;
        data[72] = 3;
        data[78] = 1;
        data[79] = 1;
        data[80] = 3; // same group, different cache index
        var topology = Opti.Native.CpuSetTopologyNative.Decode(data, [2u, 1u]);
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
        OpenResourceControls(main);
        main.Resources.RefreshCpuTopologyCommand.Execute(null);
        Assert.Equal(0, reads);
        OpenAnalysis(main);
        Assert.Equal(0, reads);
        Assert.Contains("8 ядер", main.Resources.CpuSummary);
        main.Resources.RefreshCpuTopologyCommand.Execute(null);
        Assert.Equal(1, reads);
        Assert.Contains("Групп: 2", main.Resources.CpuSummary);
        Assert.Contains("Группа 1: 1", main.Resources.CpuSummary);
        Assert.Contains("Классы Windows: 7:", main.Resources.CpuSummary);
        Assert.Contains("Групп общего кэша: 1", main.Resources.CpuSummary);
        Assert.Contains("Групп общего кэша: 2 (лог. процессоров: 1/1)", main.Resources.CpuSummary);
        Assert.DoesNotContain("P-ядра", main.Resources.CpuSummary);
        Assert.DoesNotContain("CCD", main.Resources.CpuSummary);
        Assert.Equal(8, main.Session!.Profile!.Cpu.Cores);
        main.Resources.RefreshCpuTopologyCommand.Execute(null);
        Assert.Equal(2, reads);
        Assert.Contains("недоступна", main.Resources.CpuObservation);
        Assert.Contains("8 ядер", main.Resources.CpuSummary);
        Assert.Empty(svc.Journal.GetAll());
    }

    [Fact]
    public void ColdReadIsReachableAndOwnerReplacementInvalidatesWithoutNewReads()
    {
        const long mib = 1048576;
        int reads = 0;
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "fresh-install", _ => throw new InvalidOperationException())
        {
            ReadMemoryFixture = () => { ++reads; return new(DateTimeOffset.Now, 16000*mib, 4000*mib, 24000*mib, 32000*mib); },
        };
        var main = new MainViewModel(svc);
        Assert.True(main.Resources.ShowColdResourceFacts);
        Assert.False(main.Nav.Single(n => ReferenceEquals(n.Page(), main.Analysis)).IsEnabled);
        OpenResourceControls(main);
        Assert.Equal(0, reads);
        main.Resources.RefreshMemoryCommand.Execute(null);
        Assert.Equal(1, reads);
        Assert.Contains("25 %", main.Resources.MemorySummary);
        var replacement = new TuneSession { Profile = new() { Memory = new() { TotalMb = 16000, AvailableMb = 8000 } } };
        main.Session = replacement;
        Assert.False(main.Resources.ShowColdResourceFacts);
        Assert.Contains("50 %", main.Resources.MemorySummary);
        main.Resources.RefreshMemoryCommand.Execute(null);
        Assert.Equal(1, reads);
        OpenAnalysis(main);
        Assert.Same(main.Analysis, main.CurrentPage);
        Assert.Equal(1, reads);
        main.Session = null;
        Assert.True(main.Resources.ShowColdResourceFacts);
        Assert.Contains("нет данных", main.Resources.MemorySummary);
        main.Resources.RefreshMemoryCommand.Execute(null);
        Assert.Equal(1, reads);
        Assert.Empty(svc.Journal.GetAll());
    }

    [Theory]
    [InlineData(0)] // navigation away and back to the same VM/owner
    [InlineData(1)] // different owner
    [InlineData(2)] // different profile inside the same owner
    public void ContextChangedDuringReadCannotPublishIntoNewOwnerOrReopenedPage(int change)
    {
        const long mib = 1048576;
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "fresh-install", _ => throw new InvalidOperationException());
        var main = new MainViewModel(svc) { Session = new TuneSession
        {
            Profile = new() { Memory = new() { TotalMb = 16000, AvailableMb = 8000 } },
        } };
        OpenAnalysis(main);
        int reads = 0;
        svc.ReadMemoryFixture = () =>
        {
            ++reads;
            if (change == 1) main.Session = new TuneSession
            {
                Profile = new() { Memory = new() { TotalMb = 16000, AvailableMb = 12000 } },
            };
            else if (change == 2) main.Session!.Profile = new() { Memory = new() { TotalMb = 16000, AvailableMb = 12000 } };
            else
            {
                main.NavigateToCommand.Execute(main.Nav.Single(n => n.IsEnabled && ReferenceEquals(n.Page(), main.Home)));
                OpenAnalysis(main);
            }
            return new(DateTimeOffset.Now, 16000*mib, 4000*mib, 24000*mib, 32000*mib);
        };
        main.Resources.RefreshMemoryCommand.Execute(null);
        Assert.Equal(1, reads);
        Assert.Same(main.Analysis, main.CurrentPage);
        Assert.Contains(change == 0 ? "50 %" : "75 %", main.Resources.MemorySummary);
        Assert.DoesNotContain("25 %", main.Resources.MemorySummary);
        Assert.DoesNotContain("Память не очищалась", main.Resources.MemoryObservation);
        Assert.Empty(svc.Journal.GetAll());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void OwnerReplacementFromReadNotificationCannotLeaveMixedFacts(bool cpu, bool successfulRead)
    {
        const long mib = 1048576;
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "fresh-install", _ => throw new InvalidOperationException());
        var main = new MainViewModel(svc) { Session = new TuneSession
        {
            Profile = new() { Cpu = new() { Cores = 8, Threads = 16 }, Memory = new() { TotalMb = 16000, AvailableMb = 8000 } },
        } };
        var data = new byte[32]; data[0] = 32; data[8] = 1;
        var topology = Opti.Native.CpuSetTopologyNative.Decode(data, [1u]);
        Assert.NotNull(topology);
        int reads = 0;
        svc.ReadCpuSetsFixture = () => { ++reads; return successfulRead ? topology : null; };
        svc.ReadMemoryFixture = () => { ++reads; return successfulRead ? new(DateTimeOffset.Now, 16000*mib, 4000*mib, 24000*mib, 32000*mib) : null; };
        OpenAnalysis(main);
        bool swapped = false;
        int changing = 0;
        main.Resources.PropertyChanging += (_, e) =>
        {
            if (e.PropertyName is nameof(ResourcesViewModel.CpuObservation) or nameof(ResourcesViewModel.CpuSummary)
                or nameof(ResourcesViewModel.MemoryObservation) or nameof(ResourcesViewModel.MemorySummary))
                ++changing; // No generated pre-assignment callback for read-only projection fields.
        };
        main.Resources.PropertyChanged += (_, e) =>
        {
            if (swapped || e.PropertyName != (cpu ? nameof(ResourcesViewModel.CpuObservation) : nameof(ResourcesViewModel.MemorySummary))) return;
            swapped = true;
            main.Session = new TuneSession { Profile = new()
            {
                Cpu = new() { Cores = 12, Threads = 24 }, Memory = new() { TotalMb = 16000, AvailableMb = 12000 },
            } };
        };
        if (cpu) main.Resources.RefreshCpuTopologyCommand.Execute(null);
        else main.Resources.RefreshMemoryCommand.Execute(null);
        Assert.True(swapped);
        Assert.Equal(0, changing);
        Assert.Equal(1, reads);
        Assert.Contains("12 ядер", main.Resources.CpuSummary);
        Assert.Contains("75 %", main.Resources.MemorySummary);
        Assert.Equal("Топология CPU Sets не запрашивалась.", main.Resources.CpuObservation);
        Assert.Equal("Текущий замер ОЗУ не запрашивался.", main.Resources.MemoryObservation);
        Assert.Empty(svc.Journal.GetAll());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NestedResetCannotOverwriteNewOwnerOrProfile(bool sameOwner)
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "fresh-install", _ => throw new InvalidOperationException());
        var main = new MainViewModel(svc);
        var newer = new SystemProfile
        { CollectedAt = default, Cpu = new() { Cores = 12, Threads = 24 }, Memory = new() { TotalMb = 16000, AvailableMb = 12000 } };
        bool swapped = false;
        main.Resources.PropertyChanged += (_, e) =>
        {
            if (swapped || e.PropertyName != nameof(ResourcesViewModel.SnapshotSummary)) return;
            swapped = true;
            if (sameOwner) main.Session!.Profile = newer;
            else main.Session = new TuneSession { Profile = newer };
        };
        main.Session = new TuneSession { Profile = new()
        {
            CollectedAt = DateTimeOffset.UtcNow, Cpu = new() { Cores = 8, Threads = 16 }, Memory = new() { TotalMb = 16000, AvailableMb = 8000 },
        } };
        Assert.True(swapped);
        Assert.Same(newer, main.Session!.Profile);
        Assert.Contains("12 ядер", main.Resources.CpuSummary);
        Assert.Contains("75 %", main.Resources.MemorySummary);
        Assert.Equal("Нет снимка с датой. Запустите проверку на главной.", main.Resources.SnapshotSummary);
        Assert.Empty(svc.Journal.GetAll());
    }

    [Fact]
    public void GameLinkUsesExistingSidebarGuardAndNeverNavigatesFromAStalePage()
    {
        var main = new MainViewModel(new ViewModelTests.FakeServices(_dir.FullName, "fresh-install",
            _ => throw new InvalidOperationException()));
        main.Resources.OpenGameSettingsCommand.Execute(null);
        Assert.Same(main.Home, main.CurrentPage);
        OpenResourceControls(main);
        var game = Assert.Single(main.Nav, row => ReferenceEquals(row.Page(), main.Game));
        game.IsEnabled = false;
        main.Resources.OpenGameSettingsCommand.Execute(null);
        Assert.Same(main.Resources, main.CurrentPage);
        game.IsEnabled = true;
        main.Resources.OpenGameSettingsCommand.Execute(null);
        Assert.Same(main.Game, main.CurrentPage);
    }
}
