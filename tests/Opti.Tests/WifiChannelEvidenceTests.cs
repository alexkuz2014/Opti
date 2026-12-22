using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class WifiChannelEvidenceTests
{
    private static SystemProfile Snapshot(int? channel, double? band = null)
    {
        var p = new SystemProfile
        {
            Network =
            {
                new NetAdapterInfo { Kind = NetAdapterKind.WiFi, IsUp = true, WifiChannel = channel, WifiBandGhz = band },
            },
        };
        foreach (int signal in new[] { 100, 72, 53, 40, 39, 0, -1, 101 })
            p.NetSettings.WifiNeighbors.Add(new WifiNeighbor { Channel = channel ?? 6, Signal = signal });
        return p;
    }

    private static Finding? Advisory(SystemProfile p)
    {
        var result = TestProfiles.Findings(p).SingleOrDefault(f => f.Id == "NET_WIFI_CROWDED");
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains("NET_WIFI_CROWDED"));
        return result;
    }

    [Theory]
    [InlineData(5, null)]
    [InlineData(5, 2.4)]
    [InlineData(5, 6.0)]
    [InlineData(149, 5.0)]
    [InlineData(149, 6.0)]
    public void MatchingNumbers_CountOnlyValidReadings_NotRivalsOrAirtime(int channel, double? band)
    {
        var p = Snapshot(channel, band);
        var f = Assert.IsType<Finding>(Advisory(p));
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Empty(f.FixIds);
        string evidence = Assert.Single(f.Evidence);
        Assert.Contains($"Канал подключения: {channel}.", evidence);
        Assert.Contains("от 40 %: 4", evidence);
        Assert.Contains("может быть и ваша сеть", f.Explanation);
        Assert.Contains("не показывает загрузку эфира", f.Explanation);
        Assert.DoesNotContain("ГГц", f.Title + f.Explanation + evidence);
        Assert.DoesNotContain("перегружен", f.Title);
        Assert.Contains(Sources.WifiSettings, f.Links);
        Assert.NotEmpty(f.ManualSteps);
        Assert.All(f.ManualSteps, step => Assert.StartsWith("Если", step));
        Assert.DoesNotContain(f.ManualSteps, s => s.Contains("смените") || s.Contains("1, 6 или 11"));
    }

    [Fact]
    public void NearbyNumbersAndInvalidSignals_DoNotPushThreeMatchesOverThreshold()
    {
        var p = Snapshot(5, 6);
        p.NetSettings.WifiNeighbors.Single(n => n.Signal == 40).Signal = 39;
        foreach (int other in new[] { 1, 4, 6, 9, 36 })
            p.NetSettings.WifiNeighbors.Add(new WifiNeighbor { Channel = other, Signal = 99 });
        Assert.Null(Advisory(p));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public void MissingOrInvalidChannel_DoesNotBecomeAMatch(int? channel) =>
        Assert.Null(Advisory(Snapshot(channel)));

    [Fact]
    public void UnattributedScan_DoesNotChooseAnInterfaceOrAnActiveRoute()
    {
        var p = Snapshot(36, 5);
        var second = new NetAdapterInfo { Kind = NetAdapterKind.WiFi, IsUp = true, WifiChannel = 36 };
        p.Network.Add(second);
        Assert.Null(Advisory(p));
        second.IsUp = false;
        Assert.NotNull(Advisory(p));
        p.Network[0].IsUp = false;
        Assert.Null(Advisory(p));
    }

    [Fact]
    public void MissingScan_IsNotAChannelFindingOrACollectorFailure()
    {
        var p = Snapshot(36);
        p.NetSettings.WifiNeighbors.Clear();
        Assert.Null(Advisory(p));
        p.NetSettings.WifiNeighbors = null!;
        Assert.Null(Advisory(p));
    }
}
