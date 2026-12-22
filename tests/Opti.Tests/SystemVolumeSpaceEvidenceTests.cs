using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Json;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class SystemVolumeSpaceEvidenceTests
{
    private static SystemProfile Profile() => new()
    {
        Disks = [new() { IsSystem = true, DriveLetter = "c:", SizeGb = 400, FreeGb = 12 }],
    };

    private static Finding? Check(SystemProfile p)
    {
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains("DISK_FULL"));
        return findings.SingleOrDefault(f => f.Id == "DISK_FULL");
    }

    [Fact]
    public void AConfirmedWindowsVolumeIsNotTheWholePhysicalDiskOrADiagnosisOfSlowness()
    {
        var p = Profile();
        var d = p.Disks[0];
        d.DriveLetters = ["C:", "D:"];
        d.Volumes =
        [
            new() { Letter = "D:", SizeGb = 600, FreeGb = 350 },
            new() { Letter = "C:", SizeGb = 400, FreeGb = 13 }, // отдельный замер
        ];
        var f = Assert.IsType<Finding>(Check(p));
        Assert.Equal(Severity.Important, f.Severity);
        Assert.Equal("C: доступно 12 ГБ из 400 ГБ", Assert.Single(f.Evidence));
        Assert.Contains("не подтверждает причину", f.Explanation);
        Assert.Contains("Параметры", Assert.Single(f.ManualSteps));
        Assert.Empty(f.FixIds);
        Assert.False(f.IsHardwareLimitation);
        var text = string.Join(" ", f.Evidence.Concat(f.ManualSteps).Append(f.Title).Append(f.Explanation));
        foreach (string term in new[] { "D:", "замедля", "удал", "очистк", "подкачк" })
            Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("C")]
    [InlineData("1:")]
    [InlineData("С:")] // кириллица
    [InlineData("C: ")]
    public void AttachmentAndEvenAPartitionReadingCannotNameTheWindowsVolume(string? letter)
    {
        var p = Profile();
        p.Disks[0].DriveLetter = letter;
        p.Disks[0].DriveLetters = ["C:"];
        p.Disks[0].Volumes = [new() { Letter = "C:", SizeGb = 400, FreeGb = 12 }];
        Assert.Null(Check(p));
    }

    [Theory]
    [InlineData("second system")]
    [InlineData("same letter")]
    [InlineData("same attachment")]
    [InlineData("same partition")]
    [InlineData("ambiguous attachments")]
    [InlineData("conflicting attachments")]
    [InlineData("duplicate partition")]
    public void AmbiguousIdentityDoesNotDependOnInventoryOrder(string conflict)
    {
        var p = Profile();
        var d = p.Disks[0];
        var other = new DiskInfo();
        p.Disks.Add(other);
        switch (conflict)
        {
            case "second system": other.IsSystem = true; break;
            case "same letter": other.DriveLetter = "C:"; break;
            case "same attachment": other.DriveLetters = ["C:"]; break;
            case "same partition": other.Volumes = [new() { Letter = "C:" }]; break;
            case "ambiguous attachments": d.DriveLetters = ["C:", "c:"]; break;
            case "conflicting attachments": d.DriveLetters = ["D:"]; break;
            case "duplicate partition": d.Volumes = [new() { Letter = "C:", SizeGb = 400, FreeGb = 12 },
                                                    new() { Letter = "c:", SizeGb = 400, FreeGb = 10 }]; break;
            default: throw new ArgumentOutOfRangeException(nameof(conflict));
        }
        Assert.Null(Check(p));
        p.Disks.Reverse();
        Assert.Null(Check(p));
    }

    [Theory]
    [InlineData(400, -1)]
    [InlineData(400, 0)]
    [InlineData(400, 40)]
    [InlineData(400, 401)]
    [InlineData(400, double.NaN)]
    [InlineData(400, double.PositiveInfinity)]
    [InlineData(400, double.NegativeInfinity)]
    [InlineData(0, 1)]
    [InlineData(-1, 1)]
    [InlineData(double.NaN, 1)]
    [InlineData(double.PositiveInfinity, 1)]
    public void InvalidOrNonLowValuesNeverQualifyAsDirectReadingOrCorroboration(double size, double free)
    {
        var p = Profile();
        p.Disks[0].Volumes = [new() { Letter = "C:", SizeGb = size, FreeGb = free }];
        Assert.Null(Check(p));
        p.Disks[0].Volumes = [new() { Letter = "D:", SizeGb = 500, FreeGb = 1 }];
        p.Disks[0].SizeGb = size;
        p.Disks[0].FreeGb = free;
        Assert.Null(Check(p));
    }

    [Fact]
    public void MissingJsonFreeValuesAndConflictingCapacityAreNotEvidence()
    {
        var p = OptiJson.Deserialize<SystemProfile>("""
            {"disks":[{"isSystem":true,"driveLetter":"C:","sizeGb":400,"volumes":[{"letter":"C:","sizeGb":400}]}]}
            """);
        Assert.Null(Check(p));
        p.Disks[0].FreeGb = 8;
        Assert.Null(Check(p));
        p.Disks[0].Volumes[0].FreeGb = 8;
        p.Disks[0].Volumes[0].SizeGb = 600;
        Assert.Null(Check(p));
    }

    [Fact]
    public void APositiveDirectReadingNeedsNoDuplicateAndMustNotRoundToZero()
    {
        var p = Profile();
        p.Disks[0].FreeGb = 39.99;
        Assert.Contains($"{39.99:0.##} ГБ", Assert.Single(Assert.IsType<Finding>(Check(p)).Evidence));
        p.Disks[0].FreeGb = 39.9998;
        Assert.Contains("≈40 ГБ", Assert.Single(Assert.IsType<Finding>(Check(p)).Evidence));
        p.Disks[0].FreeGb = 0.004;
        var f = Assert.IsType<Finding>(Check(p));
        Assert.Contains("менее 0,1 ГБ", Assert.Single(f.Evidence));
    }
}
