using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class AntivirusRegistrationEvidenceTests
{
    private const string Id = "AV_MULTIPLE";

    private static Finding? Check(params string[] names)
    {
        var p = new SystemProfile();
        p.Security.AntiVirus.AddRange(names);
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains(Id));
        Assert.Equal(names, p.Security.AntiVirus);
        return findings.SingleOrDefault(f => f.Id == Id);
    }

    [Fact]
    public void TwoDistinctNamesAreOnlyRegistrationEvidence()
    {
        var f = Assert.IsType<Finding>(Check("Windows Defender", " Sample A ", "sample a", "Sample B"));
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Empty(f.FixIds);
        Assert.Empty(f.Links);
        Assert.Equal(2, f.Evidence.Count);
        Assert.Contains(f.Evidence, e => e.EndsWith("Sample A", StringComparison.Ordinal));
        Assert.Contains(f.Evidence, e => e.EndsWith("Sample B", StringComparison.Ordinal));
        Assert.Contains("только названия", f.Explanation);
        Assert.Contains("нельзя определить", f.Explanation);
        Assert.Contains("Безопасность Windows", Assert.Single(f.ManualSteps));
        var text = string.Join(" ", f.Evidence.Concat(f.ManualSteps).Append(f.Title).Append(f.Explanation));
        foreach (var word in new[] { "установлен", "работают одновременно:", "сканируют", "удалите", "отключите", "исключени", "FPS" })
            Assert.DoesNotContain(word, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EmptyCaseVariantsMalformedAndFilteredLabelsCannotAddASecondName()
    {
        Assert.Null(Check());
        Assert.Null(Check("Sample A", " sample a ", "SAMPLE A", "", " ", "Bad\nLabel", null!));
        Assert.Null(Check("Windows Defender", "sample", "Microsoft Defender Antivirus"));
    }

    [Fact]
    public void ProductNamesCannotCreateLoadAdviceOrChangeExistingDiskEvidence()
    {
        var p = new SystemProfile
        {
            Games = [new GameInfo { Name = "Game", InstallDir = @"D:\Games\Game" }],
            Disks = [new DiskInfo { MediaType = DiskMediaType.Nvme, DriveLetters = ["D:"] }],
        };
        p.Security.AntiVirus.AddRange(["Sample A", "Sample B"]);
        var idle = SystemAnalyzer.FromProfile(p).Findings;
        Assert.Contains(idle, f => f.Id == Id);
        Assert.DoesNotContain(idle, f => f.Id is "DISK_BUSY" or "GAME_LOAD_TIPS");

        p.DiskActivity = new DiskActivityInfo { BusyPercent = 88 };
        var withProducts = SystemAnalyzer.FromProfile(p).Findings;
        p.Security.AntiVirus.Clear();
        var withoutProducts = SystemAnalyzer.FromProfile(p).Findings;
        foreach (string target in new[] { "DISK_BUSY", "GAME_LOAD_TIPS" })
        {
            var a = Assert.Single(withProducts, f => f.Id == target);
            var b = Assert.Single(withoutProducts, f => f.Id == target);
            Assert.Equal(a.Evidence, b.Evidence);
            Assert.Equal(a.ManualSteps, b.ManualSteps);
        }
    }
}
