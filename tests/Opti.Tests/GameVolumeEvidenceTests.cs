using Opti.Core.Games;
using Opti.Core.Profile;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class GameVolumeEvidenceTests
{
    private static SystemProfile SharedDisk() => new()
    {
        Disks =
        {
            new DiskInfo { Model = "Shared SSD", MediaType = DiskMediaType.Nvme, IsSystem = true,
                DriveLetter = "c:", DriveLetters = { "C:", "D:" }, SizeGb = 400, FreeGb = 4 },
        },
        Games =
        {
            new GameInfo { Name = "Game C", InstallDir = @"C:\Game" },
            new GameInfo { Name = "Game D", InstallDir = @"d:\Game" },
        },
    };

    [Fact]
    public void MissingPartitionData_PreservesMediaButNeverBorrowsWindowsVolumeSpace()
    {
        var p = SharedDisk();
        var drives = GameStorage.Analyze(p);
        var c = Assert.Single(drives, drive => drive.Letter == "C:");
        var d = Assert.Single(drives, drive => drive.Letter == "D:");
        Assert.Equal(4d, c.FreeGb);
        Assert.Equal(1d, c.FreePercent);
        Assert.True(c.IsNearlyFull);
        Assert.Equal(StorageKind.Nvme, d.Kind);
        Assert.Equal("Shared SSD", d.Model);
        Assert.Null(d.SizeGb);
        Assert.Null(d.FreeGb);
        Assert.Null(d.FreePercent);
        Assert.False(d.IsNearlyFull);

        var findings = TestProfiles.Findings(p);
        var warning = Assert.Single(findings, f => f.Id == "GAME_DISK_FULL");
        Assert.StartsWith("C:", Assert.Single(warning.Evidence));
        var tips = Assert.Single(findings, f => f.Id == "GAME_LOAD_TIPS");
        Assert.Contains(tips.Evidence, e => e.StartsWith("D:") && e.Contains("свободное место не определено"));
        Assert.Contains("свободное место не определено", new GameDriveItem(d).Detail);
    }

    [Fact]
    public void ExplicitVolume_WithZeroFreeSpace_IsNotUnknown()
    {
        var p = SharedDisk();
        var disk = Assert.Single(p.Disks);
        disk.DriveLetters.Clear();
        disk.Volumes.Add(new DiskVolume { Letter = "d:", SizeGb = 800, FreeGb = 0, AvailableFreeBytes = 0 });
        var d = Assert.Single(GameStorage.Analyze(p), drive => drive.Letter == "D:");
        Assert.Equal(StorageKind.Nvme, d.Kind);
        Assert.Equal(800d, d.SizeGb);
        Assert.Equal(0d, d.FreeGb);
        Assert.Equal(0d, d.FreePercent);
        Assert.True(d.IsNearlyFull);
        Assert.Contains("свободно 0 из 800 ГБ", new GameDriveItem(d).Detail);
    }

    [Fact]
    public void UnidentifiedWindowsVolume_CannotSupplyFreeSpaceToAnyPartition()
    {
        var p = SharedDisk();
        p.Disks[0].DriveLetter = null;
        Assert.All(GameStorage.Analyze(p), d =>
        {
            Assert.Equal(StorageKind.Nvme, d.Kind);
            Assert.Null(d.FreeGb);
            Assert.False(d.IsNearlyFull);
        });
        Assert.DoesNotContain(TestProfiles.Findings(p), f => f.Id == "GAME_DISK_FULL");
    }
}
