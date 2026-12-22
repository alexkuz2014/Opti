using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class GameLoadProtectionEvidenceTests
{
    private const string Id = "GAME_LOAD_TIPS";

    private static SystemProfile GamingPc() => new()
    {
        Disks = [new DiskInfo { MediaType = DiskMediaType.Nvme, DriveLetters = ["D:"] }],
        Games = [new GameInfo { Name = "Game", InstallDir = @"D:\Games\Game" }],
    };

    private static Finding? LoadTips(SystemProfile p)
    {
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains(Id));
        return findings.SingleOrDefault(f => f.Id == Id);
    }

    [Fact]
    public void RegisteredSecurityProductAloneCannotTriggerGameLoadAdvice()
    {
        var p = GamingPc();
        Assert.Null(LoadTips(p));
        p.Security.AntiVirus.Add("Sample Protection");
        Assert.Null(LoadTips(p));
        Assert.Equal("Sample Protection", Assert.Single(p.Security.AntiVirus));
    }

    [Fact]
    public void MeasuredDiskActivityGuidanceIsIndependentOfTheProductList()
    {
        var p = GamingPc();
        p.DiskActivity = new DiskActivityInfo { BusyPercent = 85 };
        var before = Assert.IsType<Finding>(LoadTips(p));
        Assert.Contains(before.ManualSteps, s => s.Contains("Дисковая нагрузка во время анализа"));
        p.Security.AntiVirus.AddRange(["Windows Defender", "Sample Protection"]);
        var after = Assert.IsType<Finding>(LoadTips(p));
        Assert.Equal(before.Title, after.Title);
        Assert.Equal(before.Explanation, after.Explanation);
        Assert.Equal(before.Evidence, after.Evidence);
        Assert.Equal(before.ManualSteps, after.ManualSteps);
        Assert.Equal(before.Links, after.Links);
        Assert.Empty(after.FixIds);
        Assert.DoesNotContain(after.ManualSteps, s => s.Contains("исключени", StringComparison.OrdinalIgnoreCase));
    }
}
