using System.Text.Json;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Findings;
using Opti.Core.Network;
using Opti.Core.Profile;
using Opti.Native;

namespace Opti.Tests;

public sealed class ServiceDnsEvidenceTests
{
    private const string Id = "NET_DNS_MISMATCH";

    private static ServiceCheck Row(string host = "game.test", bool control = false) =>
        new()
        {
            Host = host, Name = "Untrusted label", IsControl = control, TcpOk = true,
            SystemDnsOk = control, SystemDnsMs = control ? 15 : 0, PublicDnsOk = true, PublicDnsMs = 8,
        };

    private static ServiceCheck Control() => Row("control.test", control: true);

    private static Finding? Check(params ServiceCheck[] rows)
    {
        var profile = new SystemProfile();
        profile.NetSettings.Services.AddRange(rows);
        var findings = SystemAnalyzer.FromProfile(profile).Findings;
        Assert.DoesNotContain(profile.CollectorErrors, e => e.Contains("NET_SERVICES"));
        Assert.DoesNotContain(findings, f => f.Id == "NET_DNS_BROKEN");
        return findings.SingleOrDefault(f => f.Id == Id);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void MismatchReportsTwoDnsObservations_IndependentOfTcp(bool controlTcp, bool targetTcp)
    {
        var control = Control();
        var target = Row();
        control.TcpOk = controlTcp;
        target.TcpOk = targetTcp;
        target.PublicDnsMs = 0;
        var f = Assert.IsType<Finding>(Check(target, control));
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.Empty(f.FixIds);
        Assert.Empty(f.Links);
        Assert.Equal(2, f.Evidence.Count);
        Assert.Contains(f.Evidence, e => e.Contains("game.test") && e.Contains("не подтвердила ответ") && e.Contains("1.1.1.1"));
        Assert.Contains(f.Evidence, e => e.Contains("control.test") && e.Contains("обе проверки"));
        Assert.Contains("кэш", f.Explanation);
        Assert.StartsWith("Если", Assert.Single(f.ManualSteps));
        var text = string.Join(" ", f.Evidence.Concat(f.ManualSteps).Append(f.Title).Append(f.Explanation));
        foreach (var term in new[] { "Untrusted label", "TCP", "не ответил", "провайдер", "блокиров", "смените",
                                    "настройк", "8.8.8.8", "Clear-DnsClientCache", "быстрее", "пинг", " мс" })
            Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RequiresOneDistinctControlWithBothDnsResults()
    {
        Assert.Null(Check(Row()));
        Assert.Null(Check(Control(), Row("other.test", control: true), Row()));
        Assert.Null(Check(Control(), Row("CONTROL.TEST."), Row()));
        var control = Control();
        control.SystemDnsOk = false;
        Assert.Null(Check(control, Row()));
        control.SystemDnsOk = true;
        control.PublicDnsOk = false;
        Assert.Null(Check(control, Row()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://game.test/path")]
    [InlineData("host.test\nother")]
    [InlineData("192.0.2.5")]
    public void InvalidNameOnEitherSide_IsNotDnsEvidence(string host)
    {
        Assert.Null(Check(Control(), Row(host)));
        Assert.Null(Check(Row(host, control: true), Row()));
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, -1)]
    [InlineData(60_001, 0)]
    [InlineData(0, int.MaxValue)]
    public void OutOfRangeSampleOnEitherSide_IgnoresTheComparison(int system, int directed)
    {
        var target = Row();
        var control = Control();
        target.SystemDnsMs = control.SystemDnsMs = system;
        target.PublicDnsMs = control.PublicDnsMs = directed;
        Assert.Null(Check(target, Control()));
        Assert.Null(Check(Row(), control));
    }

    [Fact]
    public void OnlyDistinctTargetsWithTheRecordedAsymmetryAreIncluded()
    {
        var noResult = Row("neither.test");
        noResult.PublicDnsOk = false;
        var reverse = Row("reverse.test");
        reverse.SystemDnsOk = true;
        reverse.PublicDnsOk = false;
        var f = Assert.IsType<Finding>(Check(Control(), Row(), Row("GAME.TEST."), noResult, reverse, Row("other.test")));
        Assert.Equal(2, f.Evidence.Count);
        Assert.Contains(f.Evidence, e => e.Contains("other.test"));
        Assert.Contains(f.Evidence, e => e.Contains("control.test"));
    }

    [Fact]
    public void InjectedCollectorKeepsMeasuredDifference_ButDoesNotImplyConnectionFailure()
    {
        var reference = ServiceTargets.All[0];
        var service = ServiceTargets.All[1];
        var rows = JsonSerializer.Serialize(new[] { reference.Host, service.Host }.Select(host =>
            new { Host = host, SysOk = host == reference.Host, SysMs = 10, PubOk = true, PubMs = 4 }));
        var collector = new ServiceReachabilityCollector(
            (_, _, _) => new ProcessResult(0, rows, ""),
            (_, _, _) => Task.CompletedTask);
        var analysis = SystemAnalyzer.Collect([collector]);
        Assert.All(analysis.Profile.NetSettings.Services, row => Assert.True(row.TcpOk));
        var f = Assert.Single(analysis.Findings, x => x.Id == Id);
        Assert.Contains(f.Evidence, e => e.Contains(service.Host));
        Assert.Contains(f.Evidence, e => e.Contains(reference.Host));
        Assert.DoesNotContain(analysis.Findings, x => x.Id is "NET_SERVICE_TCP_UNCONFIRMED" or "NET_SERVICE_BLOCKED");
    }
}
