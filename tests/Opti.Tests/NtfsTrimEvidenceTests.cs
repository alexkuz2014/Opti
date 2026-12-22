using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Profile;
using Opti.Fixes.Catalog;
using Opti.Native;

namespace Opti.Tests;

public sealed class NtfsTrimEvidenceTests
{
    private static SystemProfile Profile() => new()
    {
        Disks =
        {
            new DiskInfo { MediaType = DiskMediaType.Ssd, Model = "System SSD" },
            new DiskInfo { MediaType = DiskMediaType.Nvme, Model = "Game SSD" },
            new DiskInfo { MediaType = DiskMediaType.Hdd },
            new DiskInfo { MediaType = DiskMediaType.Usb },
        },
    };

    private static void Apply(SystemProfile profile, string stdout, int exit = 0, string stderr = "")
    {
#pragma warning disable CA1416 // Только разбор фиктивного ответа, без вызовов Windows.
        DiskCollector.ApplyNtfsTrim(profile.Disks, new ProcessResult(exit, stdout, stderr));
#pragma warning restore CA1416
    }

    [Theory]
    [InlineData("NTFS DisableDeleteNotify = 0", true)]
    [InlineData("NTFS DisableDeleteNotify = 1", false)]
    [InlineData("NTFS DisableDeleteNotify = 0  (Disabled)\r\nReFS DisableDeleteNotify = 1  (Enabled)\r\n", true)]
    [InlineData("ReFS DisableDeleteNotify = 0\r\n  NTFS\tDisableDeleteNotify=1  (Включено)  \r\n", false)]
    [InlineData("\nNTFS DisableDeleteNotify = 0 (Разрешает отправку команд TRIM)\n", true)]
    public void OneSuccessfulNtfsFlag_AppliesOnlyToSupportedMedia(string stdout, bool enabled)
    {
        var p = Profile();
        Apply(p, stdout);
        Assert.Equal(enabled, p.Disks[0].TrimEnabled);
        Assert.Equal(enabled, p.Disks[1].TrimEnabled);
        Assert.Null(p.Disks[2].TrimEnabled);
        Assert.Null(p.Disks[3].TrimEnabled);
        Assert.Equal(!enabled, SystemAnalyzer.FromProfile(p).Findings.Any(f => f.Id == "DISK_TRIM_OFF"));
        Assert.Equal(!enabled, new TrimOnFix().IsApplicable(p));
    }

    [Theory]
    [InlineData(1, "NTFS DisableDeleteNotify = 1")]
    [InlineData(-1, "NTFS DisableDeleteNotify = 0")]
    [InlineData(0, "NTFS DisableDeleteNotify = 2")]
    [InlineData(0, "NTFS DisableDeleteNotify = 10")]
    [InlineData(0, "NTFS DisableDeleteNotify = 01")]
    [InlineData(0, "NTFS DisableDeleteNotify = 1.0")]
    [InlineData(0, "NTFS DisableDeleteNotify = １")]
    [InlineData(0, "NTFS DisableDeleteNotify = \n1")]
    [InlineData(0, "NTFS DisableDeleteNotify = 1 (incomplete")]
    [InlineData(0, "NTFS DisableDeleteNotify = 1 / 0")]
    [InlineData(0, "diagnostic: NTFS DisableDeleteNotify = 1")]
    [InlineData(0, "NTFS DisableDeleteNotify = 1\nNTFS DisableDeleteNotify = 0")]
    [InlineData(0, "NTFS DisableDeleteNotify = 0\r\nNTFS DisableDeleteNotify = 1")]
    [InlineData(0, "NTFS DisableDeleteNotify = 1\rNTFS DisableDeleteNotify = 1")]
    [InlineData(0, "NTFS DisableDeleteNotify = 1\nNTFS DisableDeleteNotify = ?")]
    [InlineData(0, "ReFS DisableDeleteNotify = 1")]
    [InlineData(0, "")]
    public void UnconfirmedFlag_IsUnknownAndNeverSuggestsAChange(int exit, string stdout)
    {
        var p = Profile();
        Apply(p, stdout, exit);
        Assert.All(p.Disks, d => Assert.Null(d.TrimEnabled));
        Assert.DoesNotContain(SystemAnalyzer.FromProfile(p).Findings, f => f.Id == "DISK_TRIM_OFF");
        var fix = new TrimOnFix();
        Assert.False(fix.IsApplicable(p));
        Assert.False(fix.IsAlreadyApplied(p));
    }

    [Fact]
    public void ConflictingErrorOutput_WithZeroExitCodeIsNotConfirmation()
    {
        var p = Profile();
        Apply(p, "NTFS DisableDeleteNotify = 1", 0, "NTFS DisableDeleteNotify = 0");
        Assert.All(p.Disks, d => Assert.Null(d.TrimEnabled));
    }

    [Fact]
    public void FailureCannotRetainPriorAdviceOrReadAFlagFromTheErrorChannel()
    {
        var p = Profile();
        Apply(p, "NTFS DisableDeleteNotify = 1");
        Assert.True(new TrimOnFix().IsApplicable(p));
        Apply(p, "", 1, "NTFS DisableDeleteNotify = 0");
        Assert.All(p.Disks, d => Assert.Null(d.TrimEnabled));
        Assert.False(new TrimOnFix().IsApplicable(p));
    }
}
