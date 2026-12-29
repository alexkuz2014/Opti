using Opti.Core.Findings;
using Opti.Core.Profile;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class DriversPaneEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-driver-view-");
    private readonly ViewModelTests.FakeServices _svc;
    private readonly MainViewModel _main;

    public DriversPaneEvidenceTests()
    {
        _svc = new(_dir.FullName, "laptop-optimus", _ => 8);
        _main = new(_svc);
    }

    private DriversViewModel Show(SystemProfile profile)
    {
        _main.Session = new TuneSession { Profile = profile };
        _main.Navigate(_main.Drivers);
        _main.Drivers.Load(profile, TestProfiles.Now);
        return _main.Drivers;
    }

    private static IEnumerable<DriverRow> Rows(DriversViewModel page) => page.Groups.SelectMany(g => g.Rows);
    public void Dispose() => _dir.Delete(recursive: true);

    [Fact]
    public void SelectedAudioPackageHasReadOnlyOfficialSupportAndNoEndpointClaim()
    {
        var p=new SystemProfile {Device=new(){IsLaptop=true,Manufacturer="LENOVO"},Drivers={
            new(){DeviceName="Realtek Audio",Category=DriverCategory.Audio,Provider="Realtek",Version="6.0.1.1234",
                HardwareId=@"HDAUDIO\FUNC_01&VEN_10EC&DEV_0256&SUBSYS_123410EC&REV_1001"}}};
        var page=Show(p);var row=Assert.Single(Rows(page));
        Assert.Contains("6.0.1.1234",row.Details);Assert.Contains("активный выход",row.Details);
        Assert.Contains("неизвестны",row.Details);Assert.DoesNotContain("VEN_",row.Details);
        Assert.Equal("https://pcsupport.lenovo.com/",row.Url);Assert.Empty(_svc.Opened);
        page.OpenLinkCommand.Execute(row.Url);
        Assert.Equal(row.Url,Assert.Single(_svc.Opened));Assert.Empty(_svc.Journal.GetAll());
        p.CollectorErrors.Add("Драйверы: private");
        page.Load(p,TestProfiles.Now);
        Assert.Equal(Opti.Core.Drivers.AudioDriverSupport.MicrosoftSupport,Assert.Single(Rows(page)).Url);
        Assert.False(page.OpenLinkCommand.CanExecute(row.Url));
    }

    [Fact]
    public void BasicDisplayAndWindowsErrorsAreNotAllMissingDriverReports()
    {
        var p = new SystemProfile
        {
            Drivers = { new() { Category = DriverCategory.Display, DeviceName = "Microsoft Basic Display Adapter", Provider = "Microsoft" } },
            Gpus = { new() { UsingBasicDriver = true, Name = "Microsoft Basic Display Adapter" } },
            ProblemDevices =
            {
                new() { Name = "USB", ErrorCode = 28 }, new() { Name = "Audio", ErrorCode = 43 },
                new() { Name = "OK", ErrorCode = 0 }, new() { Name = "Disabled", ErrorCode = 22 },
                new() { Name = "Unplugged", ErrorCode = 45 },
            },
        };
        var page = Show(p);
        var all = Rows(page).ToList();
        Assert.Equal(3, all.Count);
        var basic = Assert.Single(all, r => r.Evidence == DriverEvidence.BasicDisplay);
        Assert.Contains("Базовый", basic.StatusText);
        Assert.DoesNotContain("не установлен", basic.StatusText);
        Assert.Contains("Код 28", Assert.Single(all, r => r.Evidence == DriverEvidence.Missing).Details);
        Assert.Contains("Код 43", Assert.Single(all, r => r.Evidence == DriverEvidence.DeviceError).Details);
        Assert.All(all, row => Assert.True(row.NeedsAttention));
        Assert.Empty(_svc.Opened);
        Assert.Empty(_svc.Journal.GetAll());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1968)]
    [InlineData(2006)]
    [InlineData(2030)]
    public void UnknownOrImpossibleDatesCannotProveFreshnessOrAnUpdate(int? year)
    {
        var p = new SystemProfile
        {
            Drivers = { new() { DeviceName = "NVIDIA GeForce RTX 4060", Category = DriverCategory.Display,
                Provider = "NVIDIA", Date = year is int y ? new DateTime(y, 1, 1) : null } },
        };
        var page = Show(p);
        var row = Assert.Single(Rows(page));
        Assert.Equal(DriverEvidence.Unknown, row.Evidence);
        Assert.False(row.NeedsAttention);
        Assert.Contains("версия неизвестна", row.Details);
        Assert.Contains("без оценки: 1", page.Summary);
        Assert.DoesNotContain("всё в порядке", page.Summary);
        page.OnlyAttention = true;
        Assert.Empty(page.Groups);
        Assert.Contains("Снимите фильтр", page.EmptyText);
    }

    [Fact]
    public void GenericAndOldAreDistinct_AndMicrosoftInBoxDateIsNeverAnAgeWarning()
    {
        var p = TestProfiles.Load("laptop-optimus");
        p.Drivers.Add(new()
        {
            DeviceName = "Microsoft Remote Display Adapter", Category = DriverCategory.Display,
            Provider = "Microsoft", Manufacturer = "Microsoft", Date = new DateTime(2017, 1, 1),
        });
        var page = Show(p);
        Assert.Contains(Rows(page), r => r.Evidence == DriverEvidence.Microsoft && !r.NeedsAttention);
        page.OnlyAttention = true;
        var rows = Rows(page).ToList();
        Assert.Equal(2, rows.Count);
        Assert.Single(rows, r => r.Evidence == DriverEvidence.Generic);
        Assert.Single(rows, r => r.Evidence == DriverEvidence.OldDate);
        Assert.All(rows, r => Assert.DoesNotContain("обновите", r.StatusText));
        Assert.True(page.HasOem);
        page.OpenOemCommand.Execute(null);
        page.OpenOptionalUpdatesCommand.Execute(null);
        Assert.Equal(new[] { page.OemUrl, Sources.WindowsOptionalUpdates }, _svc.Opened);
        Assert.Empty(_svc.Journal.GetAll());
    }

    [Fact]
    public void EarlierSnapshotIsNotReinterpretedAsAFreshInventory()
    {
        var p = new SystemProfile
        {
            CollectedAt = TestProfiles.Now.AddYears(-4),
            Drivers = { new() { DeviceName = "Realtek Ethernet", Category = DriverCategory.Network,
                Provider = "Realtek", Date = TestProfiles.Now.AddYears(-4).AddMonths(-2).Date } },
        };
        var page = Show(p);
        Assert.Equal(DriverEvidence.Dated, Assert.Single(Rows(page)).Evidence);
        Assert.Contains("2022", page.SnapshotText);
        Assert.Empty(_svc.Opened);
    }

    [Fact]
    public void PartialInventoryCanReportABasicGpuButNotInventOrHideOtherResults()
    {
        var p = new SystemProfile
        {
            Gpus = { new() { Name = "Display adapter", UsingBasicDriver = true } },
            CollectorErrors = { "Драйверы: путь к локальному журналу", "Устройства: private", "Обновления Windows: ignored" },
        };
        var page = Show(p);
        var row = Assert.Single(Rows(page));
        Assert.Equal(DriverEvidence.BasicDisplay, row.Evidence);
        Assert.Equal(Sources.WindowsOptionalUpdates, row.Url);
        Assert.Contains("список драйверов", page.CoverageText);
        Assert.Contains("ошибки устройств", page.CoverageText);
        Assert.DoesNotContain("private", page.CoverageText);
        Assert.DoesNotContain("администратора", page.CoverageText);
        p.Gpus.Clear();
        page.OnShown();
        Assert.Empty(page.Groups);
        Assert.Contains("Нет записей", page.Summary);
        Assert.Empty(_svc.Opened);
    }

    [Theory]
    [InlineData("Qualcomm Atheros", @"PCI\VEN_168C&DEV_0001")]
    [InlineData("NVIDIA adapter", @"PCI\VEN_8086&DEV_0001")]
    [InlineData("Intel adapter", @"PCI\VEN_8086F&DEV_0001")]
    public void AmbiguousOrContradictoryVendorDoesNotGuessAChipSupportPage(string name, string id)
    {
        var page = Show(new SystemProfile
        {
            Drivers = { new() { DeviceName = name, HardwareId = id, Category = DriverCategory.Network } },
        });
        var row = Assert.Single(Rows(page));
        Assert.Equal(Sources.WindowsOptionalUpdates, row.Url);
        Assert.False(page.OpenLinkCommand.CanExecute(Sources.IntelDsa));
        Assert.Empty(_svc.Opened);
    }

    [Fact]
    public void OnlyCurrentVisibleDestinationsCanOpen_AndProfileReplacementClearsPreviousLinks()
    {
        var page = Show(TestProfiles.Load("laptop-optimus"));
        var nvidia = Assert.Single(Rows(page), r => r.Url == Sources.NvidiaDrivers);
        Assert.True(page.OpenLinkCommand.CanExecute(nvidia.Url));
        foreach (string url in new[] { "file:///C:/temp/file.txt", "ms-settings:appsfeatures", "https://example.invalid/",
            "https://www.nvidia.com/Download/driver.exe", nvidia.Url + "?download=1" })
        {
            Assert.False(page.OpenLinkCommand.CanExecute(url));
            page.OpenLinkCommand.Execute(url);
        }
        page.OnlyAttention = true;
        Assert.False(page.OpenLinkCommand.CanExecute(nvidia.Url));
        page.OpenLinkCommand.Execute(nvidia.Url);
        Assert.Empty(_svc.Opened);

        page.OnlyAttention = false;
        page.OpenLinkCommand.Execute(nvidia.Url);
        Assert.Equal(nvidia.Url, Assert.Single(_svc.Opened));
        _main.Session = new TuneSession { Profile = new SystemProfile() };
        Assert.Empty(page.Groups);
        Assert.False(page.HasOem);
        page.OpenLinkCommand.Execute(nvidia.Url);
        page.OpenOemCommand.Execute(null);
        _main.Session = null;
        Assert.Null(page.SnapshotText);
        Assert.False(page.OpenOptionalUpdatesCommand.CanExecute(null));
        page.OpenOptionalUpdatesCommand.Execute(null);
        Assert.Single(_svc.Opened);
        Assert.Empty(_svc.Journal.GetAll());
        Assert.False(_svc.Restarted);
    }
}
