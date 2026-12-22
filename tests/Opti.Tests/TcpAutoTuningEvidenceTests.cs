using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class TcpAutoTuningEvidenceTests
{
    private static Finding? Review(SystemProfile p)
    {
        var f = SystemAnalyzer.FromProfile(p).Findings.SingleOrDefault(
            x => x.Id.StartsWith("NET_AUTOTUNING_", StringComparison.Ordinal));
        Assert.DoesNotContain(p.CollectorErrors, error => error.Contains("NET_AUTOTUNING_"));
        return f;
    }

    [Theory]
    [InlineData(" disabled ", "Disabled", "отключена", "NET_AUTOTUNING_OFF")]
    [InlineData("RESTRICTED", "Restricted", "ограничена", "NET_AUTOTUNING_RESTRICTED")]
    [InlineData("HighlyRestricted", "HighlyRestricted", "сильно ограничена", "NET_AUTOTUNING_RESTRICTED")]
    public void ExactLocalMode_IsNotAnEffectivePolicyOrAMeasurement(string raw, string mode, string status, string id)
    {
        var p = new SystemProfile { NetSettings = { TcpAutoTuning = raw } };
        var f = Assert.IsType<Finding>(Review(p));
        Assert.Equal(id, f.Id);
        Assert.EndsWith($"локально {status}", f.Title);
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Empty(f.FixIds);
        string evidence = Assert.Single(f.Evidence);
        Assert.Contains("Internet", evidence);
        Assert.EndsWith($"AutoTuningLevelLocal: {mode}", evidence);
        Assert.Contains("Групповая политика", f.Explanation);
        Assert.Contains("нельзя определить режим конкретного соединения", f.Explanation);
        Assert.Contains("у администратора", Assert.Single(f.ManualSteps));
        Assert.EndsWith("/msft-nettcpsetting", Assert.Single(f.Links));
        string text = string.Join(" ", f.ManualSteps.Append(f.Title).Append(f.Explanation).Append(evidence));
        foreach (var ungrounded in new[] { "Мбит/с", "МБ/с", "netsh", "PowerShell", "включите", "установите", "отключите" })
            Assert.DoesNotContain(ungrounded, text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(raw, p.NetSettings.TcpAutoTuning);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t")]
    [InlineData("Normal")]
    [InlineData("Experimental")]
    [InlineData("Unknown")]
    [InlineData("Unrestricted")]
    [InlineData("NotRestricted")]
    [InlineData("RestrictedByPolicy")]
    [InlineData("Highly Restricted")]
    [InlineData("Normal\nRestricted")]
    [InlineData("Disabled/Restricted")]
    [InlineData("0")]
    public void MissingNormalOrAmbiguousText_IsNotARestriction(string? raw) =>
        Assert.Null(Review(new SystemProfile { NetSettings = { TcpAutoTuning = raw } }));

    [Fact]
    public void LinkSpeedAndIdleOrLoadedPing_DoNotValidateACauseOrBandwidthCap()
    {
        var p = new SystemProfile { NetSettings = { TcpAutoTuning = "Restricted" } };
        var baseline = Assert.IsType<Finding>(Review(p));
        p.Network.Add(new NetAdapterInfo { Kind = NetAdapterKind.Ethernet, IsUp = true, LinkSpeedMbps = 1000 });
        p.NetQuality = new NetworkQuality { Target = "control.test", IdlePingMs = 20, LoadedPingMs = 180 };
        var f = Assert.IsType<Finding>(Review(p));
        Assert.Equal(baseline.Id, f.Id);
        Assert.Equal(baseline.Title, f.Title);
        Assert.Equal(baseline.Explanation, f.Explanation);
        Assert.Equal(baseline.Evidence, f.Evidence);
        Assert.Equal(baseline.ManualSteps, f.ManualSteps);
    }
}
