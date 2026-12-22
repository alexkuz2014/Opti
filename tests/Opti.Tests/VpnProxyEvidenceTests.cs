using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class VpnProxyEvidenceTests
{
    private static Finding? Review(SystemProfile p)
    {
        var f = SystemAnalyzer.FromProfile(p).Findings.SingleOrDefault(x => x.Id == "NET_VPN_PROXY");
        Assert.DoesNotContain(p.CollectorErrors, error => error.Contains("NET_VPN_PROXY"));
        if (f is null) return null;
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.Empty(f.FixIds);
        Assert.False(f.IsHardwareLimitation);
        Assert.Contains("нельзя определить маршрут", f.Explanation);
        Assert.Contains("или причину задержки", f.Explanation);
        Assert.NotEmpty(f.ManualSteps);
        Assert.All(f.ManualSteps, step => Assert.StartsWith("Если", step));
        string text = string.Join(" ", f.ManualSteps.Concat(f.Evidence).Concat(f.Links).Append(f.Title).Append(f.Explanation));
        foreach (string unsupported in new[] { "отключите", "выключите", "исключите", "туннелирование", "пинг вырастет", "весь трафик" })
            Assert.DoesNotContain(unsupported, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private-proxy.test", text);
        return f;
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public void StaleServerAndInvalidAdapterLabels_DoNotEstablishAnActiveSetting(bool? enabled)
    {
        var p = new SystemProfile();
        p.NetSettings.ProxyEnabled = enabled;
        p.NetSettings.ProxyServer = "private-proxy.test:9000";
        p.NetSettings.ActiveVpnAdapters = [null!, " ", "line\nbreak"];
        Assert.Null(Review(p));
    }

    [Theory]
    [InlineData("PPP adapter")]
    [InlineData("Example VPN Adapter")]
    public void AdapterMatch_IsNotATunnelOrProxyObservation(string adapter)
    {
        var p = new SystemProfile();
        p.NetSettings.ActiveVpnAdapters = [$" {adapter} ", adapter.ToUpperInvariant(), " "];
        p.NetSettings.ProxyServer = "private-proxy.test";
        var f = Assert.IsType<Finding>(Review(p));
        Assert.Equal($"Активный адаптер: {adapter}", Assert.Single(f.Evidence));
        Assert.Contains("не подтверждает подключение к VPN", f.Explanation);
        Assert.DoesNotContain("прокси", f.Title);
        Assert.Empty(f.Links);
        Assert.Contains("статус подключения", Assert.Single(f.ManualSteps));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https=private-proxy.test:443")]
    public void ProxyFlagOnly_IsScopedToTheUserAndDoesNotPublishServerDetails(string? server)
    {
        var p = new SystemProfile();
        p.NetSettings.ActiveVpnAdapters = null!;
        p.NetSettings.ProxyEnabled = true;
        p.NetSettings.ProxyServer = server;
        var f = Assert.IsType<Finding>(Review(p));
        Assert.Contains("профиле пользователя Windows", Assert.Single(f.Evidence));
        Assert.DoesNotContain("VPN", f.Title + f.Explanation);
        Assert.Equal(Sources.ProxySettings, Assert.Single(f.Links));
        Assert.Contains("Изменения не нужны", Assert.Single(f.ManualSteps));
    }

    [Fact]
    public void BothObservations_AreIndependentOfGameListAndMeasuredPing()
    {
        var p = new SystemProfile();
        p.NetSettings.ActiveVpnAdapters = ["Example tunnel"];
        p.NetSettings.ProxyEnabled = true;
        p.NetSettings.ProxyServer = "private-proxy.test";
        var baseline = Assert.IsType<Finding>(Review(p));
        Assert.Equal(2, baseline.Evidence.Count);
        Assert.Equal(2, baseline.ManualSteps.Count);
        Assert.Equal(Sources.ProxySettings, Assert.Single(baseline.Links));

        p.Games.Add(new GameInfo { Name = "Sample game", IsOnline = true });
        p.NetQuality = new NetworkQuality { Target = "target.test", IdlePingMs = 180, PacketLossPercent = 20 };
        var measured = Assert.IsType<Finding>(Review(p));
        Assert.Equal(baseline.Title, measured.Title);
        Assert.Equal(baseline.Explanation, measured.Explanation);
        Assert.Equal(baseline.Evidence, measured.Evidence);
        Assert.Equal(baseline.ManualSteps, measured.ManualSteps);
    }
}
