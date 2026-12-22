using System.Text.Json;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Games;
using Opti.Core.Json;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class VolumeByteEvidenceTests
{
    private const long TotalBytes = 100_000_000_000;
    private const string Unknown = "свободное место не определено";

    // Только чистое сопоставление заранее заданных чисел, без DriveInfo и WMI.
#pragma warning disable CA1416
    private static SystemProfile Sample(long available, bool peer = true)
    {
        var d = new DiskInfo { IsSystem = true, MediaType = DiskMediaType.Nvme, DriveLetters = ["C:", "D:"] };
        DiskCollector.SetSystemVolume(d, "C:", TotalBytes, available);
        if (peer) d.Volumes.Add(DiskCollector.VolumeReading("c:", TotalBytes, available));
        return new SystemProfile
        {
            Disks = [d],
            Games = [new() { Name = "Game", InstallDir = @"C:\Game" }],
        };
    }
#pragma warning restore CA1416

    private static void AssertUnknown(SystemProfile p)
    {
        Assert.Null(VolumeSpace.SystemReading(p));
        Assert.Equal(Unknown, VolumeSpace.SystemText(p));
        var drive = Assert.Single(GameStorage.Analyze(p));
        Assert.Null(drive.FreeGb);
        Assert.Null(drive.FreePercent);
        Assert.False(drive.IsNearlyFull);
        Assert.Equal(Unknown, drive.SpaceText);
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(findings, f => f.Id is "DISK_FULL" or "GAME_DISK_FULL");
        Assert.DoesNotContain(p.CollectorErrors, error => error.Contains("DISK_FULL"));
    }

    [Theory]
    [InlineData(0L, "0", "0 %")]
    [InlineData(1L, "менее 0,1", "менее 0,1 %")]
    [InlineData(1_000_000_000L, "1", "1 %")]
    [InlineData(1_234_567_890L, "≈1.23", "≈1.23 %")]
    public void CapturedBytesRoundTripWithDecimalUnitsAndMatchingEvidence(long bytes, string amount, string percent)
    {
        var json = OptiJson.Serialize(Sample(bytes));
        using var doc = JsonDocument.Parse(json);
        var system = doc.RootElement.GetProperty("disks")[0];
        foreach (var row in new[] { system, system.GetProperty("volumes")[0] })
        {
            Assert.Equal(bytes, row.GetProperty("availableFreeBytes").GetInt64());
            Assert.Equal(bytes / 1e9, row.GetProperty("freeGb").GetDouble());
            Assert.Equal(100, row.GetProperty("sizeGb").GetDouble());
        }

        var p = OptiJson.Deserialize<SystemProfile>(json);
        if (bytes == 1_234_567_890L)
        {
            amount = $"≈{1.23:0.##}";
            percent = $"{amount} %";
        }
        Assert.Equal($"доступно {amount} ГБ", VolumeSpace.SystemText(p));
        var drive = Assert.Single(GameStorage.Analyze(p));
        Assert.Equal(bytes / 1e9, drive.FreeGb);
        Assert.Equal($"свободно {amount} из 100 ГБ", drive.SpaceText);
        Assert.Equal(percent, drive.FreePercentText);
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        var windows = Assert.Single(findings, f => f.Id == "DISK_FULL");
        Assert.Contains(VolumeSpace.SystemText(p), Assert.Single(windows.Evidence));
        Assert.Empty(windows.FixIds);
        var games = Assert.Single(findings, f => f.Id == "GAME_DISK_FULL");
        Assert.Contains(drive.SpaceText, Assert.Single(games.Evidence));
        Assert.Contains(percent, Assert.Single(games.Evidence));
        Assert.Contains(findings.Single(f => f.Id == "GAME_LOAD_TIPS").ManualSteps, s => s.Contains(percent));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(10_000_000_000L)]
    public void ExplicitDirectReadingDoesNotRequireAnotherPartitionOrAssumeItsValues(long bytes)
    {
        var p = Sample(bytes, peer: false);
        p.Games.Add(new() { Name = "D", InstallDir = @"D:\Game" });
        var drives = GameStorage.Analyze(p);
        Assert.Equal(bytes / 1e9, drives.Single(d => d.Letter == "C:").FreeGb);
        Assert.Null(drives.Single(d => d.Letter == "D:").FreeGb);
        Assert.Equal(bytes < TotalBytes / 10, TestProfiles.Findings(p).Any(f => f.Id == "DISK_FULL"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(", \"freeGb\":0")]
    [InlineData(", \"freeGb\":0, \"availableFreeBytes\":null")]
    public void LegacyDefaultOrOmittedFreeSpaceCannotBecomeMeasuredZeroAfterResaving(string fields)
    {
        var json = "{\"disks\":[{\"isSystem\":true,\"driveLetter\":\"C:\",\"sizeGb\":100" + fields +
            ",\"volumes\":[{\"letter\":\"C:\",\"sizeGb\":100" + fields + "}]}]}";
        var p = OptiJson.Deserialize<SystemProfile>(json);
        p.Games.Add(new() { Name = "Game", InstallDir = @"C:\Game" });
        AssertUnknown(p);
        var saved = OptiJson.Serialize(p);
        Assert.DoesNotContain("availableFreeBytes", saved);
        AssertUnknown(OptiJson.Deserialize<SystemProfile>(saved));
    }

    [Fact]
    public void OlderPositiveGigabytesRemainUsableWithoutInventingAByteCount()
    {
        var p = OptiJson.Deserialize<SystemProfile>("""
            {"disks":[{"isSystem":true,"driveLetter":"C:","sizeGb":100,"freeGb":3,
             "volumes":[{"letter":"C:","sizeGb":100,"freeGb":4}]}]}
            """);
        p.Games.Add(new() { Name = "Game", InstallDir = @"C:\Game" });
        Assert.Equal("доступно 3 ГБ", VolumeSpace.SystemText(p));
        Assert.Equal(3, Assert.Single(GameStorage.Analyze(p)).FreeGb);
        Assert.Contains(TestProfiles.Findings(p), f => f.Id == "DISK_FULL");
        Assert.DoesNotContain("availableFreeBytes", OptiJson.Serialize(p));
    }

    [Theory]
    [InlineData(-1L, 0)]
    [InlineData(0L, 1)]
    [InlineData(1L, 0)]
    [InlineData(10_000_000_000L, 9)]
    [InlineData(101_000_000_000L, 101)]
    [InlineData(0L, double.NaN)]
    [InlineData(0L, double.PositiveInfinity)]
    public void AContradictionInEitherReadingCannotSupplySpace(long bytes, double gb)
    {
        var p = Sample(0);
        p.Disks[0].AvailableFreeBytes = bytes;
        p.Disks[0].FreeGb = gb;
        AssertUnknown(p);
        p = Sample(0);
        var peer = p.Disks[0].Volumes[0];
        peer.AvailableFreeBytes = bytes;
        peer.FreeGb = gb;
        AssertUnknown(p);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void ByteCountNeverEstimatesAMissingOrInvalidCapacity(double size)
    {
        var p = Sample(0, peer: false);
        p.Disks[0].SizeGb = size;
        AssertUnknown(p);
        Assert.Null(Assert.Single(GameStorage.Analyze(p)).SizeGb);
    }

    [Fact]
    public void ASecondSnapshotMustAgreeAboutZeroAndCannotBeAPlaceholder()
    {
        var p = Sample(0);
        var volume = p.Disks[0].Volumes[0];
        volume.AvailableFreeBytes = null;
        AssertUnknown(p);
        volume.AvailableFreeBytes = 1;
        volume.FreeGb = 1e-9;
        AssertUnknown(p);
        p = Sample(1);
        volume = p.Disks[0].Volumes[0];
        volume.AvailableFreeBytes = 0;
        volume.FreeGb = 0;
        AssertUnknown(p);
    }
}
