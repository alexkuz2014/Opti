using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Findings;
using Opti.Core.Network;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class HighPingProbeEvidenceTests
{
    private static Finding? Check(NetworkQuality q, bool vpn = false, bool proxy = false)
    {
        var p = new SystemProfile { NetQuality = q };
        if (vpn) p.NetSettings.ActiveVpnAdapters.Add("Example Tunnel");
        p.NetSettings.ProxyEnabled = proxy;
        var result = SystemAnalyzer.FromProfile(p).Findings.SingleOrDefault(x => x.Id == "NET_HIGH_PING");
        Assert.DoesNotContain(p.CollectorErrors, error => error.Contains("NET_HIGH_PING"));
        if (result is null) return null;
        Assert.Equal(Severity.Advice, result.Severity);
        Assert.Empty(result.FixIds);
        Assert.False(result.IsHardwareLimitation);
        Assert.Contains("не определяет причину", result.Explanation);
        Assert.Contains("не предсказывает пинг", result.Explanation);
        Assert.DoesNotContain("провайдер", result.Explanation);
        Assert.All(result.ManualSteps, step => Assert.StartsWith("Если", step));
        Assert.DoesNotContain(result.ManualSteps, step => step.Contains("VPN") || step.Contains("прокси"));
        return result;
    }

    [Theory]
    [InlineData("1.1.1.1")]
    [InlineData("1.0.0.1")]
    [InlineData("8.8.8.8")]
    [InlineData("8.8.4.4")]
    public void FixedTarget_UsesSuccessfulReplyMean_NotGatewayOrLoadedPing(string target)
    {
        // Только сохранённые времена ответов. Build не выполняет сетевых запросов.
        var q = NetworkQualityCollector.Build(target, new PingProbe.Series([120, 130, 140], 1), null, null)!;
        q.GatewayPingMs = double.PositiveInfinity;
        q.LoadedPingMs = 250;
        var f = Assert.IsType<Finding>(Check(q));
        string row = Assert.Single(f.Evidence);
        Assert.Contains($"{target}: 130 мс", row);
        Assert.Contains("Ориентир Opti: 70 мс", row);
        Assert.DoesNotContain("250", row);
        Assert.DoesNotContain("∞", row);
        Assert.DoesNotContain("VPN", f.Explanation);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("example.test")]
    [InlineData("203.0.113.7")]
    [InlineData("8.8.8.8.example.test")]
    public void CustomOrUnknownTarget_HasNoUniversalThreshold(string? target) =>
        Assert.Null(Check(new NetworkQuality { Target = target, IdlePingMs = 180 }));

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(70)]
    [InlineData(1000.1)]
    public void MeanOutsideControlWindowOrAtThreshold_IsNotFlagged(double mean) =>
        Assert.Null(Check(new NetworkQuality { Target = "1.1.1.1", IdlePingMs = mean }));

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-1)]
    [InlineData(50)]
    [InlineData(100)]
    [InlineData(101)]
    public void InvalidLossOrNoMajorityOfReplies_DoesNotSupportAMeanAdvisory(double loss) =>
        Assert.Null(Check(new NetworkQuality { Target = "1.1.1.1", IdlePingMs = 100, PacketLossPercent = loss }));

    [Theory]
    [InlineData(99, 1)]
    [InlineData(120, 121)]
    [InlineData(1001, 3)]
    [InlineData(double.NaN, 0)]
    [InlineData(double.PositiveInfinity, 0)]
    [InlineData(120, double.NaN)]
    [InlineData(120, double.PositiveInfinity)]
    [InlineData(120, -1)]
    public void ImpossiblePeakOrJitter_DoesNotSupportTheReading(double max, double jitter) =>
        Assert.Null(Check(new NetworkQuality { Target = "1.1.1.1", IdlePingMs = 100, IdleMaxPingMs = max, IdleJitterMs = jitter }));

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void VpnOrProxySetting_IsNotRouteEvidence(bool vpn, bool proxy)
    {
        var q = new NetworkQuality { Target = "1.1.1.1", IdlePingMs = 1000 };
        var baseline = Assert.IsType<Finding>(Check(q));
        var f = Assert.IsType<Finding>(Check(q, vpn, proxy));
        Assert.Equal(baseline.Evidence, f.Evidence);
        Assert.Equal(baseline.ManualSteps, f.ManualSteps);
        Assert.Contains("нельзя установить маршрут", f.Explanation);
    }

    [Fact]
    public void RoundingNearThreshold_DoesNotDisplaySeventyAsExceedingSeventy()
    {
        var f = Assert.IsType<Finding>(Check(new NetworkQuality { Target = "8.8.4.4", IdlePingMs = 70.001 }));
        Assert.Contains(">70 мс", Assert.Single(f.Evidence));
    }
}
