using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Json;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class NetworkEndpointEvidenceTests
{
    private static Finding? Check(NetworkQuality q)
    {
        var p = new SystemProfile
        {
            NetQuality = q,
            Network = { new NetAdapterInfo { Kind = NetAdapterKind.WiFi, IsUp = true, AllowComputerToTurnOff = true } },
        };
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(p.CollectorErrors, error => error.Contains("NET_UNSTABLE"));
        Assert.DoesNotContain(findings, f => f.Id == "NET_ISP_UNSTABLE");
        var f = findings.SingleOrDefault(f => f.Id is "NET_LOCAL_UNSTABLE" or "NET_TARGET_UNSTABLE");
        if (f is null) return null;
        Assert.Empty(f.FixIds);
        Assert.False(f.IsHardwareLimitation);
        Assert.Contains("нельзя определить причину", f.Explanation);
        Assert.DoesNotContain("провайдер", f.Title + f.Explanation, StringComparison.OrdinalIgnoreCase);
        Assert.All(f.ManualSteps, step => Assert.StartsWith("Если", step));
        Assert.DoesNotContain(f.ManualSteps, step => step.Contains("перезагруз") || step.Contains("смените канал"));
        Assert.DoesNotContain(f.Evidence, row => row.Contains("NaN") || row.Contains("∞") || row.Contains("±"));
        return f;
    }

    [Theory]
    [InlineData(null, 12.0)]
    [InlineData("  ", 12.0)]
    [InlineData("https://example.test/path", 12.0)]
    [InlineData("host.test", double.NaN)]
    [InlineData("host.test", double.PositiveInfinity)]
    [InlineData("host.test", -1.0)]
    public void InvalidEndpointCannotEstablishAProbeOrHideTheOtherOne(string? address, double ping)
    {
        var q = new NetworkQuality
        {
            Target = address, IdlePingMs = ping, PacketLossPercent = 20,
            Gateway = address, GatewayPingMs = ping, GatewayLossPercent = 15,
        };
        Assert.Null(Check(q));
        q.Gateway = "gateway.test";
        q.GatewayPingMs = 2;
        var local = Assert.IsType<Finding>(Check(q));
        Assert.Equal("NET_LOCAL_UNSTABLE", local.Id);
        Assert.Contains("gateway.test", Assert.Single(local.Evidence));
        q.Gateway = address;
        q.GatewayPingMs = ping;
        q.Target = "target.test";
        q.IdlePingMs = 30;
        var target = Assert.IsType<Finding>(Check(q));
        Assert.Equal("NET_TARGET_UNSTABLE", target.Id);
        Assert.Contains("target.test", Assert.Single(target.Evidence));
        Assert.Contains("Нет данных для оценки участка до роутера", target.Explanation);
    }

    [Theory]
    [InlineData(-1.0, -1.0)]
    [InlineData(double.NaN, 101.0)]
    [InlineData(double.PositiveInfinity, double.PositiveInfinity)]
    [InlineData(0.0, double.NaN)]
    public void InvalidMetricsAreOmitted_ValidOnesRemainActionable(double jitter, double loss)
    {
        var q = new NetworkQuality
        {
            Target = "target.test", IdlePingMs = 30, IdleJitterMs = jitter, PacketLossPercent = loss,
            Gateway = "gateway.test", GatewayPingMs = 1, GatewayJitterMs = jitter, GatewayLossPercent = loss,
        };
        Assert.Null(Check(q));
        q.IdleJitterMs = 18;
        var target = Assert.IsType<Finding>(Check(q));
        Assert.Equal("NET_TARGET_UNSTABLE", target.Id);
        Assert.Contains(target.Evidence, row => row.Contains("джиттер 18 мс"));
        Assert.DoesNotContain(target.Evidence, row => row.Contains('%'));
        q.GatewayLossPercent = 12;
        var local = Assert.IsType<Finding>(Check(q));
        Assert.Equal("NET_LOCAL_UNSTABLE", local.Id);
        Assert.Contains(local.Evidence, row => row.Contains("gateway.test") && row.Contains("12 %") && !row.Contains("джиттер"));
    }

    [Fact]
    public void NoSuccessfulReplies_ContradictsANumericAverage()
    {
        Assert.Null(Check(new NetworkQuality
        {
            Target = "target.test", IdlePingMs = 30, IdleJitterMs = 20, PacketLossPercent = 100,
            Gateway = "gateway.test", GatewayPingMs = 15, GatewayLossPercent = 100,
        }));
    }

    [Fact]
    public void MissingMeansAndMeasuredZeroRemainDistinctAfterProfileLoad()
    {
        var q = OptiJson.Deserialize<NetworkQuality>("""
            {"target":"target.test","packetLossPercent":10,"gateway":"gateway.test","gatewayLossPercent":20}
            """);
        Assert.Null(Check(q));
        q.IdleMaxPingMs = 0;
        Assert.Equal("NET_TARGET_UNSTABLE", Check(q)?.Id);
        q.GatewayPingMs = 0;
        var f = Assert.IsType<Finding>(Check(q));
        Assert.Equal("NET_LOCAL_UNSTABLE", f.Id);
        Assert.All(f.Evidence, e => Assert.Contains("пинг 0 мс", e));
    }

    [Fact]
    public void ThresholdsAreStrict_AndElevatedMeanIsNotDescribedAsJitterOrLoss()
    {
        var q = new NetworkQuality
        {
            Target = "target.test", IdlePingMs = 30, IdleJitterMs = 15, PacketLossPercent = 5.1,
            Gateway = "gateway.test", GatewayPingMs = 10, GatewayJitterMs = 6, GatewayLossPercent = 5.1,
        };
        Assert.Null(Check(q));
        q.GatewayJitterMs = 7;
        Assert.Contains("время ответа заметно менялось", Assert.IsType<Finding>(Check(q)).Title);
        q.GatewayJitterMs = null;
        q.GatewayLossPercent = null;
        q.GatewayPingMs = 11;
        var f = Assert.IsType<Finding>(Check(q));
        Assert.Contains("среднее время ответа выше 10 мс", f.Title);
        Assert.Contains("Шлюз (gateway.test): средний пинг 11 мс", f.Evidence);
    }

    [Fact]
    public void SameEndpoint_IsNotEvidenceAboutTwoNetworkSegments()
    {
        var f = Assert.IsType<Finding>(Check(new NetworkQuality
        {
            Target = "host.test", IdlePingMs = 30, PacketLossPercent = 15,
            Gateway = " HOST.TEST ", GatewayPingMs = 0.02,
        }));
        Assert.Contains("один и тот же адрес", f.Explanation);
        Assert.Contains(f.Evidence, e => e.Contains("пинг <"));
    }

    [Fact]
    public void ExistingReportIdsRemainReadable()
    {
        var old = OptiJson.Deserialize<Finding>("""
            {"id":"NET_ISP_UNSTABLE","title":"Сохранённый отчёт","severity":"Important","explanation":"Старый текст"}
            """);
        Assert.Equal("NET_ISP_UNSTABLE", old.Id);
    }
}
