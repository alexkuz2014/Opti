using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Network;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class BackgroundTrafficEvidenceTests
{
    private static Finding? Review(SystemProfile p)
    {
        var f = SystemAnalyzer.FromProfile(p).Findings.SingleOrDefault(x => x.Id == "NET_BACKGROUND_TRAFFIC");
        Assert.DoesNotContain(p.CollectorErrors, error => error.Contains("NET_BACKGROUND_TRAFFIC"));
        if (f is null) return null;
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Empty(f.FixIds);
        Assert.Empty(f.Links);
        Assert.Contains("По имени процесса нельзя определить", f.Explanation);
        Assert.Contains("не отделяет сетевой обмен", f.Explanation);
        Assert.All(f.Evidence, e => Assert.Contains("по имени запущенного процесса", e));
        Assert.All(f.ManualSteps, step => Assert.StartsWith("Если", step));
        Assert.Contains(f.ManualSteps, s => s.Contains("Диспетчер задач") && s.Contains("«Сеть»"));
        string text = string.Join(" ", f.ManualSteps.Concat(f.Evidence).Append(f.Title).Append(f.Explanation));
        foreach (var advice in new[] { "пауза", "паузу", "закройте", "отключите", "останов", "раздают", "пинг растёт", "МБ/с" })
            Assert.DoesNotContain(advice, text, StringComparison.OrdinalIgnoreCase);
        return f;
    }

    [Theory]
    [InlineData("OneDrive", "OneDrive")]
    [InlineData("qbittorrent", "qBittorrent")]
    [InlineData("GoogleDriveFS", "Google Диск")]
    [InlineData("IDMan", "Internet Download Manager")]
    public void RunningName_IsOnlyAnInvitationToCheckTraffic(string process, string label)
    {
        var p = new SystemProfile();
        p.Background.NetworkHeavyApps = NetworkApps.Match([process, "explorer"]).ToList();
        var f = Assert.IsType<Finding>(Review(p));
        Assert.EndsWith(label, Assert.Single(f.Evidence));
    }

    [Fact]
    public void DuplicatedAliasesAndCaseVariants_CountOnceWithoutTrustingArbitraryProfileText()
    {
        var p = new SystemProfile();
        p.Background.NetworkHeavyApps = NetworkApps.Match(["uTorrentie", "utorrent", "Dropbox"]).ToList();
        p.Background.NetworkHeavyApps.AddRange([" DropBox ", "unrecognized", null!, ""]);
        var f = Assert.IsType<Finding>(Review(p));
        Assert.Equal(2, f.Evidence.Count);
        Assert.Contains(f.Evidence, e => e.EndsWith("µTorrent"));
        Assert.Contains(f.Evidence, e => e.EndsWith("Dropbox"));
    }

    [Fact]
    public void MissingNamesOrAggregateIoAlone_DoNotProduceATrafficFinding()
    {
        var p = new SystemProfile
        {
            DiskActivity = new DiskActivityInfo { Top = { new DiskWriter { Name = "OneDrive", MbPerSec = 105 } } },
        };
        Assert.Null(Review(p));
        p.Background.NetworkHeavyApps = [null!, "  ", "OneDriveHelper", "Dropbox\nOther"];
        Assert.Null(Review(p));
        p.Background.NetworkHeavyApps = null!;
        Assert.Null(Review(p));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(120)]
    [InlineData(double.NaN)]
    public void AggregateIoCpuAndPing_CannotIdentifyPerProcessNetworkUse(double rate)
    {
        var p = new SystemProfile();
        p.Background.NetworkHeavyApps = NetworkApps.Match(["OneDrive"]).ToList();
        var baseline = Assert.IsType<Finding>(Review(p));
        p.DiskActivity = new DiskActivityInfo { Top = { new DiskWriter { Name = "OneDrive", MbPerSec = rate } } };
        p.Background.HeavyProcesses.Add(new ProcessUsage { Pid = 12, Name = "OneDrive", CpuPercent = 40 });
        p.NetQuality = new NetworkQuality { Target = "control.test", IdlePingMs = 150, PacketLossPercent = 20 };
        var f = Assert.IsType<Finding>(Review(p));
        Assert.Equal(baseline.Title, f.Title);
        Assert.Equal(baseline.Explanation, f.Explanation);
        Assert.Equal(baseline.Evidence, f.Evidence);
        Assert.Equal(baseline.ManualSteps, f.ManualSteps);
    }
}
