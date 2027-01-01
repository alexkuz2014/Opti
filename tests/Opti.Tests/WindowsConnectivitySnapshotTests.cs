using System.Text.Json;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Profile;
using Opti.Native;
using Opti.Workflow;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class WindowsConnectivitySnapshotTests
{
    private static readonly Guid A = Guid.Parse("d9851c52-338b-4119-90c9-592f65285fc1");
    private static readonly Guid B = Guid.Parse("c15921e6-a490-42dc-b04a-6c8c0dccdf4f");
    private static object Adapter(Guid id, uint index, string status = "Up") => new { Guid = id.ToString("B"), Index = index, Status = status, Oper = status == "Up" ? 1 : status == "Down" ? 2 : 4, Media = "802.3" };
    private static object Status(uint index, string? v4, string? v6) => new { Index = index, V4 = v4, V6 = v6 };
    private static JsonElement Envelope(object? before, object? profiles, object? after) =>
        JsonSerializer.SerializeToElement(new { NcsiBefore = before, NcsiProfiles = profiles, Adapters = after });

    [Fact]
    public void SeparatelyReportsFamiliesOnExactIdentityNotFirstInterface()
    {
        var before = new[] { Adapter(A, 10), Adapter(B, 20) };
        var after = before.Reverse().ToArray();
        var result = WindowsConnectivitySnapshot.Read(Envelope(before,
            new[] { Status(20, "Internet", "NoTraffic"), Status(10, "LocalNetwork", "Subnet") }, after));
        Assert.Equal(new WindowsConnectivitySnapshot.Levels(WindowsConnectivityLevel.LocalNetwork, WindowsConnectivityLevel.Subnet), result[A]);
        Assert.Equal(new WindowsConnectivitySnapshot.Levels(WindowsConnectivityLevel.Internet, WindowsConnectivityLevel.NoTraffic), result[B]);
    }

    [Theory]
    [InlineData("Disconnected", WindowsConnectivityLevel.Disconnected)]
    [InlineData("NoTraffic", WindowsConnectivityLevel.NoTraffic)]
    [InlineData("Subnet", WindowsConnectivityLevel.Subnet)]
    [InlineData("LocalNetwork", WindowsConnectivityLevel.LocalNetwork)]
    [InlineData("Internet", WindowsConnectivityLevel.Internet)]
    public void AcceptsOnlyDocumentedStatuses(string status, WindowsConnectivityLevel expected)
    {
        var rows = new[] { Adapter(A, 10) };
        var exact = Assert.Single(WindowsConnectivitySnapshot.Read(Envelope(rows, new[] { Status(10, status, "999") }, rows)));
        Assert.Equal(expected, exact.Value.Ipv4);
        Assert.Null(exact.Value.Ipv6);
    }

    [Fact]
    public void UnavailableOrUnknownIsNotDisconnected()
    {
        var rows = new[] { Adapter(A, 10) };
        Assert.Empty(WindowsConnectivitySnapshot.Read(Envelope(rows, null, rows)));
        Assert.Empty(WindowsConnectivitySnapshot.Read(Envelope(null, new[] { Status(10, "Internet", "Internet") }, rows)));
        Assert.Empty(WindowsConnectivitySnapshot.Read(Envelope(rows, new[] { Status(10, "0", "invalid") }, rows)));
        Assert.Empty(WindowsConnectivitySnapshot.Read(Envelope(rows, new[] { Status(10, "Internet", "Internet") }, null)));
    }

    [Fact]
    public void IndexReuseChangedGuidDifferentIndexOrDownNeverAttributesOldStatus()
    {
        var before = new[] { Adapter(A, 10) };
        var profile = new[] { Status(10, "Internet", "Internet") };
        Assert.Empty(WindowsConnectivitySnapshot.Read(Envelope(before, profile, new[] { Adapter(B, 10) })));
        Assert.Empty(WindowsConnectivitySnapshot.Read(Envelope(before, profile, new[] { Adapter(A, 20) })));
        Assert.Empty(WindowsConnectivitySnapshot.Read(Envelope(before, profile, new[] { Adapter(A, 10, "Down") })));
        Assert.Empty(WindowsConnectivitySnapshot.Read(Envelope(new[] { Adapter(A, 10, "Down") }, profile, before)));
    }

    [Fact]
    public void DuplicatedProfilesIndexesAndGuidsNeverChooseFirst()
    {
        var exact = new[] { Adapter(A, 10) };
        var profile = new[] { Status(10, "Internet", "Internet") };
        Assert.Empty(WindowsConnectivitySnapshot.Read(Envelope(exact, new[] { profile[0], profile[0] }, exact)));
        Assert.Empty(WindowsConnectivitySnapshot.Read(Envelope(new[] { Adapter(A, 10), Adapter(B, 10) }, profile, exact)));
        Assert.Empty(WindowsConnectivitySnapshot.Read(Envelope(exact, profile, new[] { Adapter(A, 10), Adapter(A, 20) })));
    }

    [Fact]
    public void MissingMalformedOrTruncatedIdentityCoverageFailsClosed()
    {
        var exact = new[] { Adapter(A, 10) };
        var profile = new[] { Status(10, "Internet", "Internet") };
        Assert.Empty(WindowsConnectivitySnapshot.Read(Envelope(exact, profile, new[] { Adapter(Guid.Empty, 10) })));
        Assert.Empty(WindowsConnectivitySnapshot.Read(Envelope(exact, profile, new[] { Adapter(A, 0) })));
        Assert.Empty(WindowsConnectivitySnapshot.Read(Envelope(exact, profile, Enumerable.Repeat(Adapter(A, 10), 65).ToArray())));
        Assert.Empty(WindowsConnectivitySnapshot.Read(Envelope(exact, Enumerable.Repeat(profile[0], 65).ToArray(), exact)));
    }

    [Fact]
    public void MissingPhysicalUpRowOrChangedInventoryDisqualifiesAllFamilyEvidence()
    {
        var before = new[] { Adapter(A, 10), Adapter(B, 20) };
        var profile = new[] { Status(10, "LocalNetwork", "NoTraffic") };
        var after = new[] { Adapter(A, 10) };
        Assert.Empty(WindowsConnectivitySnapshot.Read(Envelope(before, profile, after)));
        var anonymous = Assert.Single(WindowsConnectivitySnapshot.ReadAnonymousPhysicalInventory(Envelope(before, profile, after))!);
        Assert.Null(anonymous.WindowsIpv4Connectivity);
        Assert.Null(anonymous.WindowsIpv6Connectivity);
    }

    [Fact]
    public void UnknownOrContradictoryOperationalStatusDoesNotDropAPotentiallyActiveRow()
    {
        var before = new[] { Adapter(A, 10), Adapter(B, 20, "Unknown") };
        var profiles = new[] { Status(10, "LocalNetwork", "NoTraffic") };
        Assert.Empty(WindowsConnectivitySnapshot.Read(Envelope(before, profiles, before)));
        Assert.Null(WindowsConnectivitySnapshot.ReadAnonymousPhysicalInventory(Envelope(before, profiles, before)));
        var mismatch = new[] { new { Guid = A, Index = 10, Oper = 1, Status = "Down" } };
        Assert.Empty(WindowsConnectivitySnapshot.Read(Envelope(mismatch, profiles, mismatch)));
        Assert.Null(WindowsConnectivitySnapshot.ReadAnonymousPhysicalInventory(Envelope(mismatch, profiles, mismatch)));
    }

    [Fact]
    public void ActualMonitoringPlanCollectorRetainsEveryUpRowAndNoIdentityOrProbe()
    {
        var rows = new[] { Adapter(A, 10), Adapter(B, 20), Adapter(Guid.NewGuid(), 30, "Down") };
        var resultJson = Envelope(rows, new[] { Status(10, "LocalNetwork", "NoTraffic") }, rows).GetRawText();
        int calls = 0;
        var collector = new WindowsConnectivityCollector((script, budget, token) =>
        {
            calls++;
            Assert.Equal(WindowsConnectivityCollector.Script, script);
            Assert.Equal(TimeSpan.FromSeconds(15), budget);
            Assert.False(token.IsCancellationRequested);
            return new ProcessResult(0, resultJson, "");
        });
        var plan = OrdinaryAnalysis.BuildMonitoringCollectors(collector);
        Assert.Same(collector, Assert.Single(plan.OfType<WindowsConnectivityCollector>()));
        Assert.DoesNotContain(plan, c => c is NetworkCollector or NetworkQualityCollector or ServiceReachabilityCollector);
        // Execute the actual registered collector through the same analysis entrypoint, isolating all other native collectors.
        var result = SystemAnalyzer.Collect(plan.Where(c => ReferenceEquals(c, collector)));
        Assert.Equal(1, calls);
        Assert.Equal("Состояние сети Windows", Assert.Single(result.Timings).Name);
        Assert.Null(result.Timings[0].Error);
        Assert.Equal(2, result.Profile.Network.Count);
        Assert.All(result.Profile.Network, adapter =>
        {
            Assert.True(adapter.IsUp);
            Assert.Equal(NetAdapterKind.Ethernet, adapter.Kind);
            Assert.Empty(adapter.Name);
            Assert.Null(adapter.InterfaceGuid);
            Assert.Null(adapter.Description);
            Assert.Null(adapter.LinkSpeedMbps);
        });
        Assert.Equal(WindowsConnectivityLevel.LocalNetwork, result.Profile.Network[0].WindowsIpv4Connectivity);
        Assert.Null(result.Profile.Network[1].WindowsIpv4Connectivity);
        Assert.Null(result.Profile.Network[1].WindowsIpv6Connectivity);
        Assert.Empty(result.Profile.NetSettings.Services);
        Assert.Equal(WindowsConnectivitySnapshotStatus.InventoryCaptured, result.Profile.NetSettings.WindowsConnectivityStatus);
        Assert.Null(result.Profile.NetQuality);
        Assert.Empty(result.Profile.CollectorErrors);
    }

    [Fact]
    public void DisabledProviderAndMalformedPayloadFailClosedWithoutRawOutput()
    {
        const string privateCanary = "PRIVATE-ADDRESS-CANARY";
        foreach (var response in new[] { new ProcessResult(1, "", privateCanary), new ProcessResult(0, privateCanary, "") })
        {
            var collector = new WindowsConnectivityCollector((_, _, _) => response);
            var result = SystemAnalyzer.Collect([collector]);
            Assert.Empty(result.Profile.Network);
            Assert.Equal(WindowsConnectivitySnapshotStatus.Unavailable, result.Profile.NetSettings.WindowsConnectivityStatus);
            Assert.Empty(result.Profile.CollectorErrors);
            Assert.DoesNotContain(privateCanary, JsonSerializer.Serialize(result.Profile));
        }
        var valid = new[] { Adapter(A, 10) };
        var invalid = Envelope(valid, new[] { Status(10, "Internet", "Internet") }, Enumerable.Repeat(Adapter(A, 10), 65).ToArray());
        Assert.Null(WindowsConnectivitySnapshot.ReadAnonymousPhysicalInventory(invalid));
        using var cts = new CancellationTokenSource(); cts.Cancel();
        var never = new WindowsConnectivityCollector((_, _, _) => throw new InvalidOperationException("must not run"));
        Assert.Throws<OperationCanceledException>(() => never.Collect(new SystemProfile(), cts.Token));
    }

    [Fact]
    public void OptionalUnavailableDoesNotPoisonExistingHardEvidenceGuard()
    {
        var unavailable = new WindowsConnectivityCollector((_, _, _) => throw new TimeoutException("PRIVATE-CANARY"));
        var result = SystemAnalyzer.Collect([new GraphicsFixture(), unavailable]);
        Assert.Equal(WindowsConnectivitySnapshotStatus.Unavailable, result.Profile.NetSettings.WindowsConnectivityStatus);
        Assert.False(result.Profile.Graphics.GameModeEnabled);
        Assert.Empty(result.Profile.CollectorErrors);
        Assert.True(AdaptiveSettingRecheck.CollectorOk(result, "Графические настройки Windows"));
        // Existing hard failure behavior remains fail closed; this test does not weaken the gate.
        result.Profile.CollectorErrors.Add("hard evidence failure");
        Assert.False(AdaptiveSettingRecheck.CollectorOk(result, "Графические настройки Windows"));
    }

    private sealed class GraphicsFixture : ICollector
    {
        public string Name => "Графические настройки Windows";
        public void Collect(SystemProfile p) => p.Graphics.GameModeEnabled = false;
    }

    [Fact]
    public void SourceProjectionIsLocalAndDoesNotCollectNamesOrProbeTargets()
    {
        string script = WindowsConnectivityCollector.Script;
        Assert.Contains("Get-NetConnectionProfile", script);
        Assert.Contains("Get-NetAdapter -Physical", script);
        Assert.Contains("Select-Object -First 65", script);
        foreach (string forbidden in new[] { "Set-Net", "Invoke-WebRequest", "Test-NetConnection", "Resolve-DnsName", "ping", "Name=", "InterfaceAlias", "SSID", "BSSID", "IPAddress" })
            Assert.DoesNotContain(forbidden, script, StringComparison.OrdinalIgnoreCase);
    }
}
