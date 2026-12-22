using System.Text.Json;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Findings;
using Opti.Core.Network;
using Opti.Core.Profile;
using Opti.Native;

namespace Opti.Tests;

public sealed class ServiceDnsTimingEvidenceTests
{
    private const string Id = "NET_DNS_TIMING_GAP";

    private static ServiceCheck Row(string host, int system = 100, int directed = 50, bool control = false) =>
        new()
        {
            Host = host, Name = "Untrusted label", IsControl = control, TcpOk = true,
            SystemDnsOk = true, SystemDnsMs = system, PublicDnsOk = true, PublicDnsMs = directed,
        };

    private static ServiceCheck Control() => Row("control.test", 12, 11, control: true);

    private static Finding? Check(params ServiceCheck[] rows)
    {
        var profile = new SystemProfile();
        profile.NetSettings.Services.AddRange(rows);
        var findings = SystemAnalyzer.FromProfile(profile).Findings;
        Assert.DoesNotContain(profile.CollectorErrors, e => e.Contains("NET_SERVICES"));
        Assert.DoesNotContain(findings, f => f.Id == "NET_DNS_SLOW");
        return findings.SingleOrDefault(f => f.Id == Id);
    }

    [Fact]
    public void SameNamePairs_ShowTheirOwnDurationsAndControl_NotServerRankingOrASettingsChange()
    {
        var f = Assert.IsType<Finding>(Check(Row("one.test"), Row("other.test", 120, 85), Control(), Row("two.test", 240, 40)));
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.Empty(f.FixIds);
        Assert.Empty(f.Links);
        Assert.Equal(3, f.Evidence.Count);
        Assert.Contains(f.Evidence, e => e.Contains("control.test") && e.Contains("12 мс") && e.Contains("11 мс"));
        Assert.Contains(f.Evidence, e => e.Contains("one.test") && e.Contains("100 мс") && e.Contains("50 мс"));
        Assert.Contains(f.Evidence, e => e.Contains("two.test") && e.Contains("240 мс") && e.Contains("40 мс"));
        Assert.Contains("кэш", f.Explanation);
        Assert.Contains("порядок", f.Explanation);
        Assert.Contains("нельзя сравнить", f.Explanation);
        Assert.StartsWith("Если", Assert.Single(f.ManualSteps));
        string text = string.Join(" ", f.Evidence.Concat(f.ManualSteps).Append(f.Title).Append(f.Explanation));
        foreach (var term in new[] { "other.test", "Untrusted label", "медлен", "быстрее", "пинг", "смените", "8.8.8.8", "настройк", "провайдер" })
            Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(99, 1)]
    [InlineData(100, 51)]
    [InlineData(101, 51)]
    [InlineData(1, 150)]
    [InlineData(0, 12)]
    [InlineData(120, 0)]
    [InlineData(-1, 30)]
    [InlineData(200, -1)]
    [InlineData(200, int.MaxValue)]
    [InlineData(int.MaxValue, 1)]
    public void OneValidPairAndOneUnusableOrBelowThresholdPair_DoNotQualify(int system, int directed) =>
        Assert.Null(Check(Control(), Row("one.test"), Row("two.test", system, directed)));

    [Fact]
    public void DistinctNamesAndOneTimedControlAreRequired()
    {
        var one = Row("one.test");
        var two = Row("two.test");
        Assert.Null(Check(one, two));
        Assert.Null(Check(one, two, Control(), Row("extra.test", control: true)));
        Assert.Null(Check(Control(), one, Row("ONE.TEST.")));
        Assert.Null(Check(Control(), one, Row("https://two.test/")));
        Assert.Null(Check(Control(), one, two, Row("CONTROL.TEST.")));
        Assert.Null(Check(Row("control.test", 0, 10, control: true), one, two));
        var control = Control();
        control.SystemDnsOk = false;
        Assert.Null(Check(control, one, two));
    }

    [Fact]
    public void FailuresAreNotTimings_AndAnObservedMismatchTakesPrecedence()
    {
        var incomplete = Row("incomplete.test");
        incomplete.PublicDnsOk = false;
        Assert.Null(Check(Control(), Row("one.test"), incomplete));
        var mismatch = Row("mismatch.test");
        mismatch.SystemDnsOk = false;
        Assert.Null(Check(Control(), Row("one.test"), Row("two.test"), mismatch));
    }

    [Fact]
    public void SequentialChecksShareTheCollectorsDeadline()
    {
        var one = Row("one.test", 29_000, 10);
        var two = Row("two.test", 30_000, 10);
        Assert.NotNull(Check(Control(), one, two));
        Assert.Null(Check(Control(), one, two, Row("other.test", 510, 500)));
        Assert.Null(Check(Control(), one, Row("two.test", 31_000, 10)));
    }

    [Fact]
    public void InjectedCollectorPreservesInvocationTimes_WhenTcpHasNotConnected()
    {
        var rows = JsonSerializer.Serialize(ServiceTargets.All.Take(3).Select((target, i) =>
            new { target.Host, SysOk = true, SysMs = i == 0 ? 15 : 140 + i, PubOk = true, PubMs = 20 + i }));
        var collector = new ServiceReachabilityCollector(
            (_, _, _) => new ProcessResult(0, rows, ""),
            (_, _, _) => Task.FromException(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.TimedOut)));
        var analysis = SystemAnalyzer.Collect([collector]);
        var f = Assert.Single(analysis.Findings, x => x.Id == Id);
        Assert.Contains(f.Evidence, e => e.Contains(ServiceTargets.All[1].Host) && e.Contains("141 мс") && e.Contains("21 мс"));
        Assert.Contains(f.Evidence, e => e.Contains(ServiceTargets.All[2].Host) && e.Contains("142 мс") && e.Contains("22 мс"));
        Assert.DoesNotContain(analysis.Findings, x => x.Id is "NET_DNS_MISMATCH" or "NET_SERVICE_TCP_UNCONFIRMED");
    }
}
