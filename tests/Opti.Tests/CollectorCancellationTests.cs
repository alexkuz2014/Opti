using System.Text.Json;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Network;
using Opti.Core.Profile;
using Opti.Native;

namespace Opti.Tests;

public class CollectorCancellationTests
{
    private sealed class Legacy(Action<SystemProfile> collect) : ICollector
    {
        public string Name => "legacy";
        public void Collect(SystemProfile profile) => collect(profile);
    }

    private static object Row(string host, bool? sys = true, long elapsed = 10) =>
        new { Host = host, SysOk = sys, SysMs = elapsed, PubOk = true, PubMs = 12 };

    private static ProcessResult Dns(params object[] rows) => new(0, JsonSerializer.Serialize(rows), "");
    private static readonly string Control = ServiceTargets.All[0].Host;

    [Fact]
    public void LegacyCollectors_StillRunAndIndependentFailuresDoNotCancelAnalysis()
    {
        var result = SystemAnalyzer.Collect([
            new Legacy(_ => throw new OperationCanceledException("local timeout")),
            new Legacy(p => p.Label = "next"),
        ]);
        Assert.Equal("next", result.Profile.Label);
        Assert.Contains("local timeout", Assert.Single(result.Profile.CollectorErrors));
        Assert.Equal(2, result.Timings.Count);
    }

    [Fact]
    public void AlreadyCancelled_DoesNotEvenConstructDefaultWindowsCollectors()
    {
        var ct = new CancellationToken(true);
        Assert.Throws<OperationCanceledException>(() => SystemAnalyzer.Collect(null, null, ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LegacyCancellation_BlocksFollowingCollectorsAndNeverReturnsAPartialResult(bool another)
    {
        using var cts = new CancellationTokenSource();
        var calls = new List<string>();
        var collectors = new List<ICollector> { new Legacy(_ => { calls.Add("first"); cts.Cancel(); }) };
        if (another) collectors.Add(new Legacy(_ => calls.Add("second")));
        var ex = Assert.Throws<OperationCanceledException>(() => SystemAnalyzer.Collect(collectors, null, cts.Token));
        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.Equal("first", Assert.Single(calls));
    }

    [Fact]
    public void DnsReceivesTheCallerToken_AndCancellationDoesNotStartTcp()
    {
        using var cts = new CancellationTokenSource();
        var seen = CancellationToken.None;
        bool tcpStarted = false;
        var collector = new ServiceReachabilityCollector((_, _, ct) =>
        {
            seen = ct;
            cts.Cancel();
            return Dns(Row(Control));
        }, (_, _, _) => { tcpStarted = true; return Task.CompletedTask; });

        Assert.Throws<OperationCanceledException>(() => SystemAnalyzer.Collect([collector], null, cts.Token));
        Assert.Equal(cts.Token, seen);
        Assert.False(tcpStarted);
    }

    [Fact]
    public void CancelledTcp_DoesNotPublishIncompleteResultsOrStartTheNextConnection()
    {
        using var cts = new CancellationTokenSource();
        var profile = new SystemProfile();
        var previous = profile.NetSettings.Services;
        int calls = 0;
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var linked = CancellationToken.None;
        var collector = new ServiceReachabilityCollector((_, _, _) => Dns(Row(Control), Row("discord.com")), (_, _, ct) =>
        {
            calls++;
            linked = ct;
            cts.Cancel();
            return pending.Task; // имитация запоздалого завершения системного вызова
        });
        var ex = Assert.Throws<OperationCanceledException>(() => collector.Collect(profile, cts.Token));
        pending.SetResult();
        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.True(linked.IsCancellationRequested);
        Assert.Equal(1, calls);
        Assert.Same(previous, profile.NetSettings.Services);
        Assert.Empty(profile.CollectorErrors);
    }

    [Theory]
    [InlineData("no-output")]
    [InlineData("failed")]
    [InlineData("missing-control")]
    [InlineData("duplicate-control")]
    [InlineData("unavailable")]
    public void UnknownDns_NeverBecomesSuccessfulDnsOrABlockedService(string scenario)
    {
        int calls = 0;
        var collector = new ServiceReachabilityCollector((_, _, _) => scenario switch
        {
            "failed" => Dns(Row(Control), Row("discord.com")) with { ExitCode = 1 },
            "missing-control" => Dns(Row("discord.com")),
            "duplicate-control" => Dns(Row(Control), Row(Control.ToUpperInvariant()), Row("discord.com")),
            "unavailable" => Dns(Row(Control, null), Row("discord.com", null)),
            _ => new ProcessResult(0, "", ""),
        }, (_, _, _) => { calls++; return Task.CompletedTask; });

        var result = SystemAnalyzer.Collect([collector]);
        Assert.Equal(0, calls);
        Assert.Empty(result.Profile.NetSettings.Services);
        Assert.Contains("DNS", Assert.Single(result.Profile.CollectorErrors));
        Assert.DoesNotContain(result.Findings, f => f.Id.StartsWith("NET_DNS") || f.Id is "NET_SERVICE_BLOCKED" or "NET_SERVICE_TCP_UNCONFIRMED");
    }

    [Fact]
    public void OnlyConfiguredAndMeasuredHosts_AreCheckedOnce_AndMeasuredDnsFailureIsPreserved()
    {
        string? script = null;
        TimeSpan? limit = null;
        var connections = new List<(string, int)>();
        var collector = new ServiceReachabilityCollector((command, timeout, _) =>
        {
            script = command;
            limit = timeout;
            return Dns(Row(Control.ToUpperInvariant()), Row("discord.com", false, 0), Row("not-in-catalog.invalid"),
                Row("store.steampowered.com", elapsed: -1), Row("www.riotgames.com", elapsed: long.MaxValue),
                new { Host = "www.battle.net", PubOk = true }, new { Host = 123 }, "not an object");
        }, (host, port, _) => { connections.Add((host, port)); return Task.CompletedTask; });

        var result = SystemAnalyzer.Collect([collector]);
        Assert.Equal(TimeSpan.FromSeconds(60), limit);
        Assert.DoesNotContain("Clear-DnsClientCache", script);
        Assert.Equal(new[] { (Control, 443), ("discord.com", 443) }, connections);
        var checks = result.Profile.NetSettings.Services;
        Assert.True(checks[0].IsControl);
        Assert.False(checks[1].SystemDnsOk);
        Assert.True(checks[1].PublicDnsOk);
        Assert.Contains(result.Findings, f => f.Id == "NET_DNS_MISMATCH");
        Assert.Contains("DNS", Assert.Single(result.Profile.CollectorErrors));
    }
}
