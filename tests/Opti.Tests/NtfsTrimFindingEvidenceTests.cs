using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Fixes.Catalog;

namespace Opti.Tests;

public sealed class NtfsTrimFindingEvidenceTests
{
    private const string Id = "DISK_TRIM_OFF";

    private static Finding? Check(SystemProfile p)
    {
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains("DISK_HEALTH"));
        var finding = findings.SingleOrDefault(f => f.Id == Id);
        Assert.Equal(new TrimOnFix().IsApplicable(p), finding is not null);
        return finding;
    }

    [Theory]
    [InlineData(DiskMediaType.Ssd)]
    [InlineData(DiskMediaType.Nvme)]
    public void CoherentSettingProducesOneObservationNotOneDiagnosisPerDrive(DiskMediaType media)
    {
        var p = new SystemProfile
        {
            Disks =
            [
                new() { Model = "PrivateModel1", MediaType = media, TrimEnabled = false,
                    Volumes = [new() { Letter = "D:", SizeGb = 250, FreeGb = 50 }] },
                new() { MediaType = DiskMediaType.Hdd, TrimEnabled = true },
                new() { MediaType = DiskMediaType.Usb, TrimEnabled = null },
            ],
        };
        var single = Assert.IsType<Finding>(Check(p));
        p.Disks.Add(new() { Model = "PrivateModel2", MediaType = DiskMediaType.Nvme, TrimEnabled = false });
        var multiple = Assert.IsType<Finding>(Check(p));

        Assert.Equal(single.Evidence, multiple.Evidence);
        Assert.Contains("DisableDeleteNotify = 1", Assert.Single(multiple.Evidence));
        Assert.Contains("общая настройка NTFS", multiple.Explanation);
        Assert.Contains("не показывает", multiple.Explanation);
        Assert.Equal(Severity.Advice, multiple.Severity);
        Assert.False(multiple.IsHardwareLimitation);
        Assert.Equal(FixIds.TrimOn, Assert.Single(multiple.FixIds));
        var text = string.Join(" ", multiple.Evidence.Append(multiple.Title).Append(multiple.Explanation));
        foreach (var term in new[] { "PrivateModel", "D:", "износ", "скорость", "оптимизатор" })
            Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(50, p.Disks[0].Volumes.Single().FreeGb);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void EvenOneContradictoryOrUnknownCopyInvalidatesTheSharedObservation(bool? other)
    {
        var p = new SystemProfile
        {
            Disks =
            [
                new() { MediaType = DiskMediaType.Nvme, TrimEnabled = false },
                new() { MediaType = DiskMediaType.Ssd, TrimEnabled = false },
                new() { MediaType = DiskMediaType.Nvme, TrimEnabled = other },
            ],
        };
        Assert.Null(Check(p));
        p.Disks.Reverse();
        Assert.Null(Check(p));
    }

    [Theory]
    [InlineData(DiskMediaType.Unknown, false)]
    [InlineData(DiskMediaType.Usb, false)]
    [InlineData(DiskMediaType.Hdd, false)]
    [InlineData(DiskMediaType.Ssd, true)]
    [InlineData(DiskMediaType.Nvme, null)]
    public void MissingOrUnsupportedObservationCannotProduceTheFinding(DiskMediaType media, bool? state)
    {
        var p = new SystemProfile();
        Assert.Null(Check(p));
        p.Disks.Add(new() { MediaType = media, TrimEnabled = state });
        Assert.Null(Check(p));
    }
}
