using System.Net.Sockets;
using System.Text.Json;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Findings;
using Opti.Core.Network;
using Opti.Core.Profile;
using Opti.Native;

namespace Opti.Tests;

public sealed class ServiceTcpEvidenceTests
{
    private const string Id = "NET_SERVICE_TCP_UNCONFIRMED";

    private static ServiceCheck Row(string host = "game.test", bool control = false, bool tcp = false, int port = 443) =>
        new()
        {
            Host = host, Port = port, Name = "Untrusted label", IsControl = control,
            SystemDnsOk = true, SystemDnsMs = 12, PublicDnsOk = true, PublicDnsMs = 10, TcpOk = tcp,
        };

    private static ServiceCheck Control() => Row("control.test", control: true, tcp: true);

    private static Finding? Check(params ServiceCheck[] rows)
    {
        var p = new SystemProfile();
        p.NetSettings.Services.AddRange(rows);
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains("NET_SERVICES"));
        Assert.DoesNotContain(findings, f => f.Id == "NET_SERVICE_BLOCKED");
        return findings.SingleOrDefault(f => f.Id == Id);
    }

    [Fact]
    public void UnconfirmedConnection_ReportsActualPortAndControl_NotServiceOrInternetStatus()
    {
        var f = Assert.IsType<Finding>(Check(Row(port: 8443), Control(), Row("ok.test", tcp: true)));
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Empty(f.FixIds);
        Assert.Empty(f.Links);
        Assert.Equal(2, f.Evidence.Count);
        Assert.Contains(f.Evidence, e => e.Contains("game.test:8443") && e.Contains("не подтверждено"));
        Assert.Contains(f.Evidence, e => e.Contains("control.test:443") && e.Contains("установлено"));
        Assert.Contains("не доказывают блокировку", f.Explanation);
        Assert.StartsWith("Если", Assert.Single(f.ManualSteps));
        string text = string.Join(" ", f.Evidence.Concat(f.ManualSteps).Append(f.Title).Append(f.Explanation));
        foreach (string term in new[] { "Untrusted label", "Test-NetConnection", "VPN", "отключите", "файрвол", "антивирус", "провайдер", "порт закрыт" })
            Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ComparisonRequiresOneDistinctSuccessfulControl()
    {
        Assert.Null(Check(Row()));
        Assert.Null(Check(Row("control.test", control: true), Row()));
        Assert.Null(Check(Control(), Row("second.test", control: true, tcp: true), Row()));
        Assert.Null(Check(Control(), Row("CONTROL.TEST."), Row()));
        Assert.Null(Check(Control(), Row("CONTROL.TEST")));
        var control = Control();
        control.TcpMs = -1;
        Assert.Null(Check(control, Row()));
    }

    [Theory]
    [InlineData("", 443)]
    [InlineData("  ", 443)]
    [InlineData("https://game.test/path", 443)]
    [InlineData("host.test\nother", 443)]
    [InlineData("game.test", 0)]
    [InlineData("game.test", 65536)]
    public void MalformedHostOrPort_CannotAnchorEitherEndpoint(string host, int port)
    {
        Assert.Null(Check(Control(), Row(host, port: port)));
        Assert.Null(Check(Row(host, control: true, tcp: true, port: port), Row("other.test")));
    }

    [Fact]
    public void DuplicatedServiceDoesNotMaskAnIndependentObservation()
    {
        var f = Assert.IsType<Finding>(Check(Control(), Row(), Row("GAME.TEST.", tcp: true), Row("second.test")));
        Assert.DoesNotContain(f.Evidence, e => e.Contains("game.test", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(f.Evidence, e => e.Contains("second.test:443"));
    }

    [Fact]
    public void MalformedTimingOrNoSystemDnsAnswer_IsNotATcpFinding()
    {
        var service = Row();
        service.SystemDnsMs = -1;
        Assert.Null(Check(Control(), service));
        service.SystemDnsMs = 0;
        service.TcpMs = 12;
        Assert.Null(Check(Control(), service));
        service.TcpMs = 0;
        service.SystemDnsOk = false;
        Assert.Null(Check(Control(), service));
    }

    [Fact]
    public void InjectedCollectorRefusal_StillDoesNotEstablishABlockedPort()
    {
        var reference = ServiceTargets.All[0];
        var service = ServiceTargets.All[1];
        var fakeDns = JsonSerializer.Serialize(new[] { reference.Host, service.Host }.Select(host =>
            new { Host = host, SysOk = true, SysMs = 8, PubOk = true, PubMs = 9 }));
        var collector = new ServiceReachabilityCollector(
            (_, _, _) => new ProcessResult(0, fakeDns, ""),
            (host, _, _) => host == reference.Host ? Task.CompletedTask :
                Task.FromException(new SocketException((int)SocketError.ConnectionRefused)));
        var analysis = SystemAnalyzer.Collect([collector]);
        var f = Assert.Single(analysis.Findings, f => f.Id == Id);
        Assert.Contains(f.Evidence, e => e.Contains($"{service.Host}:{service.Port}"));
        Assert.Contains(f.Evidence, e => e.Contains($"{reference.Host}:{reference.Port}"));
        Assert.DoesNotContain(analysis.Findings, x => x.Id.StartsWith("NET_DNS", StringComparison.Ordinal));
    }
}
