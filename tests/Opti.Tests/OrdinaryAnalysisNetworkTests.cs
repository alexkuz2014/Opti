using System.Text.Json;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Network;
using Opti.Core.Profile;
using Opti.Native;
using Opti.Workflow;
using Opti.Workflow.Dev;

namespace Opti.Tests;

public sealed class OrdinaryAnalysisNetworkTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-ordinary-network-");

    public void Dispose() => _root.Delete(true);

    private OptiSettings LoadSettings(string? json)
    {
        var path = Path.Combine(_root.FullName, "settings.json");
        if (json is not null) File.WriteAllText(path, json);
        return OptiSettings.Load(path);
    }

    [Fact]
    public void OmittedCollectorTargetDoesNotImplicitlyAuthorizeProbes()
    {
        var parameters = typeof(SystemAnalyzer).GetMethod(nameof(SystemAnalyzer.DefaultCollectors))!.GetParameters();
        var target = Assert.Single(parameters, p => p.Name == "networkTarget");
        Assert.True(target.HasDefaultValue);
        Assert.Null(target.DefaultValue);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"networkTarget":"ordinary-fixture.invalid"}""")]
    [InlineData("""{"networkCheckInAnalysis":false,"networkTarget":"ordinary-fixture.invalid"}""")]
    [InlineData("""{"networkCheckInAnalysis":true,"networkTarget":"   "}""")]
    public void DisabledOrUnspecifiedTargetRunsLocalInventoryWithoutActiveRequests(string? json)
    {
        var settings = LoadSettings(json);
        var probes = new RecordingProbes();
        var plan = OrdinaryAnalysis.CreateCollectors(settings, probes.BuildPlan);

        var result = SystemAnalyzer.Collect(plan);

        Assert.Equal("Local inventory", Assert.Single(result.Timings).Name);
        Assert.Equal(1, probes.LocalReads);
        Assert.Equal(0, probes.ActiveCollectorsCreated);
        Assert.Empty(probes.PingTargets);
        Assert.Empty(probes.DnsLimits);
        Assert.Empty(probes.TcpTargets);
        Assert.Null(result.Profile.NetQuality);
        Assert.Empty(result.Profile.NetSettings.Services);
    }

    [Theory]
    [InlineData("""{"networkCheckInAnalysis":true,"networkTarget":"  ordinary-fixture.invalid  ","obsConfigDir":"obs-fixture"}""", "ordinary-fixture.invalid")]
    [InlineData("""{"networkCheckInAnalysis":true,"obsConfigDir":"obs-fixture"}""", "1.1.1.1")]
    public void OrdinaryOptInSelectsOnlyTheCurrentIcmpAndDnsTcpCollectors(string json, string expectedTarget)
    {
        var settings = LoadSettings(json);
        var probes = new RecordingProbes();
        var plan = OrdinaryAnalysis.CreateCollectors(settings, probes.BuildPlan);

        Assert.Equal("obs-fixture", probes.ObsConfigDir);
        Assert.Equal(2, probes.ActiveCollectorsCreated);
        Assert.Empty(probes.PingTargets);
        Assert.Empty(probes.DnsLimits);
        Assert.Empty(probes.TcpTargets);

        var result = SystemAnalyzer.Collect(plan);

        Assert.Equal(new[] { "Local inventory", "ICMP fixture", "Доступность сервисов" }, result.Timings.Select(t => t.Name));
        Assert.Equal(1, probes.LocalReads);
        Assert.Equal(expectedTarget, Assert.Single(probes.PingTargets));
        Assert.Equal(TimeSpan.FromSeconds(60), Assert.Single(probes.DnsLimits));
        Assert.Equal(ServiceTargets.All.Select(t => (t.Host, t.Port)), probes.TcpTargets);
        Assert.Equal(ServiceTargets.All.Select(t => t.Host), result.Profile.NetSettings.Services.Select(t => t.Host));
        Assert.All(result.Profile.NetSettings.Services, t => Assert.True(t.TcpOk));
        Assert.Empty(result.Profile.CollectorErrors);
        // The ordinary choice never grants the separate DEV command-line permission.
        Assert.False(DevBundle.NetworkProbesRequested([]));
    }

    private sealed class RecordingProbes
    {
        public string? ObsConfigDir { get; private set; }
        public int LocalReads { get; private set; }
        public int ActiveCollectorsCreated { get; private set; }
        public List<string> PingTargets { get; } = [];
        public List<TimeSpan?> DnsLimits { get; } = [];
        public List<(string Host, int Port)> TcpTargets { get; } = [];

        public IReadOnlyList<ICollector> BuildPlan(string? obsConfigDir, string? target)
        {
            ObsConfigDir = obsConfigDir;
            return SystemAnalyzer.AppendNetworkCollectors([new RecordingCollector("Local inventory", () => LocalReads++)], target,
                ip =>
                {
                    ActiveCollectorsCreated++;
                    return new RecordingCollector("ICMP fixture", () => PingTargets.Add(ip));
                },
                () =>
                {
                    ActiveCollectorsCreated++;
                    return new ServiceReachabilityCollector(
                        (_, timeout, _) =>
                        {
                            DnsLimits.Add(timeout);
                            var hosts = ServiceTargets.All.Select(t => t.Host).Append("unlisted-fixture.invalid");
                            var rows = hosts.Select(host => new { Host = host, SysOk = true, SysMs = 14, PubOk = true, PubMs = 9 });
                            return new ProcessResult(0, JsonSerializer.Serialize(rows), "");
                        },
                        (host, port, _) =>
                        {
                            TcpTargets.Add((host, port));
                            return Task.CompletedTask;
                        });
                });
        }
    }

    private sealed class RecordingCollector(string name, Action read) : ICollector
    {
        public string Name => name;
        public void Collect(SystemProfile profile) => read();
    }
}
