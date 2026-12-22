using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class DiskActivityEvidenceTests
{
    private static SystemProfile GamingPc(DiskMediaType media) => new()
    {
        Disks = { new DiskInfo { MediaType = media, DriveLetters = { "D:" } } },
        Games = { new GameInfo { Name = "Game", InstallDir = @"D:\Games\Game" } },
        DiskActivity = new DiskActivityInfo { BusyPercent = 12, QueueLength = 2 },
    };

    [Theory]
    [InlineData(DiskMediaType.Nvme)]
    [InlineData(DiskMediaType.Ssd)]
    [InlineData(DiskMediaType.Unknown)]
    public void QueueAlone_DoesNotImplyAStorageBottleneck(DiskMediaType media)
    {
        var findings = TestProfiles.Findings(GamingPc(media));
        Assert.DoesNotContain(findings, f => f.Id == "DISK_BUSY");
        Assert.DoesNotContain(findings.Where(f => f.Id == "GAME_LOAD_TIPS").SelectMany(f => f.ManualSteps),
            step => step.Contains("во время анализа"));
    }

    [Fact]
    public void TwoDrives_TotalQueueCannotBeAssignedToTheSystemHddOrTheGameDrive()
    {
        var p = GamingPc(DiskMediaType.Nvme);
        p.Disks.Add(new DiskInfo { MediaType = DiskMediaType.Hdd, IsSystem = true, DriveLetter = "C:" });
        Assert.DoesNotContain(TestProfiles.Findings(p), f => f.Id is "DISK_BUSY" or "GAME_LOAD_TIPS");

        p.DiskActivity!.BusyPercent = 70;
        var findings = TestProfiles.Findings(p);
        var busy = Assert.Single(findings, f => f.Id == "DISK_BUSY");
        Assert.Equal(Severity.Advice, busy.Severity);
        Assert.Contains(busy.Evidence, e => e.Contains("Все диски"));
        Assert.Contains(Assert.Single(findings, f => f.Id == "GAME_LOAD_TIPS").ManualSteps, s => s.Contains(busy.Title));
    }

    [Fact]
    public void SingleHdd_KeepsQueueAndHighActivityWarnings()
    {
        var p = GamingPc(DiskMediaType.Hdd);
        Assert.Equal(Severity.Advice, Assert.Single(TestProfiles.Findings(p), f => f.Id == "DISK_BUSY").Severity);
        p.DiskActivity!.BusyPercent = 70;
        Assert.Equal(Severity.Important, Assert.Single(TestProfiles.Findings(p), f => f.Id == "DISK_BUSY").Severity);
    }

    [Fact]
    public void HighActivity_StaysVisibleWithoutBlamingUnrelatedProcesses()
    {
        var p = GamingPc(DiskMediaType.Nvme);
        p.DiskActivity = new DiskActivityInfo
        {
            BusyPercent = 92,
            Top = { new DiskWriter { Name = "steamwebhelper", MbPerSec = 16 }, new DiskWriter { Name = "MsMpEng", MbPerSec = 3 } },
        };
        var busy = Assert.Single(TestProfiles.Findings(p), f => f.Id == "DISK_BUSY");
        Assert.Equal(Severity.Important, busy.Severity);
        Assert.Contains(busy.Evidence, e => e.Contains("steamwebhelper") && e.Contains("сеть"));
        Assert.DoesNotContain(busy.ManualSteps, s => s.Contains("steam", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(busy.ManualSteps, s => s.Contains("Defender"));
        Assert.Empty(busy.FixIds);
    }
}
