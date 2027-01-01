using System.Buffers.Binary;
using Opti.Analysis.Collectors;
using Opti.Core.Profile;
using Opti.Native;

namespace Opti.Tests;

public sealed class WifiLinkQualityNativeTests
{
    private static byte[] Packet(uint phy = 10, uint signal = 68, uint frequencyKhz = 6_115_000,
        uint mlo = 0, int links = 1)
    {
        var bytes = new byte[24 + 272 * links];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, phy);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), signal);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), mlo);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), (uint)links);
        if (links > 0) BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), frequencyKhz);
        return bytes;
    }

    [Theory]
    [InlineData(0, 2_412_000, 2.4)]
    [InlineData(100, 5_180_000, 5.0)]
    [InlineData(35, 6_115_000, 6.0)]
    [InlineData(63, 6115, null)] // Mhz-looking value, documentation requires kHz
    [InlineData(63, 0, null)]
    public void DocumentedQualityAndSingleLinkFrequency(uint signal, uint frequency, double? band)
    {
        var result = Assert.IsType<WifiLinkQuality>(WifiLinkQualityNative.Decode(Packet(signal: signal, frequencyKhz: frequency)));
        Assert.Equal((int)signal, result.SignalPercent);
        Assert.Equal(band, result.BandGhz);
        Assert.Equal("802.11ax", result.RadioType);
    }

    [Fact]
    public void TruncatedTrailingInvalidOrFutureLayoutFailsClosed()
    {
        byte[] valid = Packet();
        Assert.Null(WifiLinkQualityNative.Decode(valid[..^1]));
        Assert.Null(WifiLinkQualityNative.Decode([..valid, 0]));
        Assert.Null(WifiLinkQualityNative.Decode(valid[..23]));
        Assert.Null(WifiLinkQualityNative.Decode(Packet(signal: 101)));
        Assert.Null(WifiLinkQualityNative.Decode(Packet(links: 0)));
        Assert.Null(WifiLinkQualityNative.Decode(Packet(links: 17, mlo: 1)));
        Assert.Null(WifiLinkQualityNative.Decode(Packet(links: 2, mlo: 0)));
        Assert.Null(WifiLinkQualityNative.Decode(Packet(mlo: 2)));
    }

    [Fact]
    public void MultiLinkAndUnknownPhyNeverSelectAnIndividualBand()
    {
        var mlo = Assert.IsType<WifiLinkQuality>(WifiLinkQualityNative.Decode(Packet(mlo: 1, links: 2)));
        Assert.Null(mlo.BandGhz);
        Assert.Equal(68, mlo.SignalPercent);
        var unknown = Assert.IsType<WifiLinkQuality>(WifiLinkQualityNative.Decode(Packet(phy: 0)));
        Assert.Null(unknown.BandGhz);
        Assert.Null(unknown.RadioType);
    }

    [Fact]
    public void CollectorReadsOnlyUniqueActiveGuidAndRetiresOldQualityOnUnavailable()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), duplicate = Guid.NewGuid();
        NetAdapterInfo Adapter(string? guid, bool up = true, NetAdapterKind kind = NetAdapterKind.WiFi) =>
            new() { InterfaceGuid = guid, IsUp = up, Kind = kind, WifiSignalPercent = 99, WifiBandGhz = 2.4, WifiChannel = 1, WifiRadioType = "802.11n", LinkSpeedMbps = 1200 };
        var first = Adapter(a.ToString("B")); var second = Adapter(b.ToString());
        var ambiguous = Adapter(duplicate.ToString()); var malformed = Adapter("invalid");
        var profile = new SystemProfile { Network = { first, second, ambiguous, malformed,
            Adapter(duplicate.ToString("B"), false), Adapter(Guid.NewGuid().ToString(), false),
            Adapter(Guid.NewGuid().ToString(), true, NetAdapterKind.Ethernet) } };
        profile.NetSettings.WifiNeighbors.Add(new WifiNeighbor { Channel = 1, Signal = 99 });
        var calls = new List<Guid>();
#pragma warning disable CA1416 // injected reader, no Windows API called
        NetworkCollector.CollectWifiQuality(profile, id => { calls.Add(id); return id == a ? new WifiLinkQuality(25, 6, "802.11be") : null; });
#pragma warning restore CA1416
        Assert.Equal(new[] { a, b }, calls);
        Assert.Equal(25, first.WifiSignalPercent);
        Assert.Equal(6d, first.WifiBandGhz);
        Assert.Equal("802.11be", first.WifiRadioType);
        Assert.Null(first.WifiChannel);
        Assert.Equal(1200, first.LinkSpeedMbps); // separate previously reported adapter speed unchanged
        foreach (var unqualified in new[] { second, ambiguous, malformed })
        {
            Assert.Null(unqualified.WifiSignalPercent);
            Assert.Null(unqualified.WifiBandGhz);
            Assert.Null(unqualified.WifiChannel);
            Assert.Null(unqualified.WifiRadioType);
        }
        Assert.Empty(profile.NetSettings.WifiNeighbors);
    }

    [Fact]
    public void IdentityChangesDuringReadDiscardObservation()
    {
        Guid a = Guid.NewGuid();
        var adapter = new NetAdapterInfo { InterfaceGuid = a.ToString(), IsUp = true, Kind = NetAdapterKind.WiFi };
        var profile = new SystemProfile { Network = { adapter } };
#pragma warning disable CA1416
        NetworkCollector.CollectWifiQuality(profile, id =>
        {
            Assert.Equal(a, id);
            adapter.InterfaceGuid = Guid.NewGuid().ToString();
            return new WifiLinkQuality(25, 6, "802.11be");
        });
#pragma warning restore CA1416
        Assert.Null(adapter.WifiSignalPercent);
        Assert.Null(adapter.WifiBandGhz);
        Assert.Null(adapter.WifiRadioType);
    }

    [Fact]
    public void EmptyGuidAndNonWindowsAreUnavailable()
    {
        Assert.Null(WifiLinkQualityNative.Read(Guid.Empty));
        if (!OperatingSystem.IsWindows()) Assert.Null(WifiLinkQualityNative.Read(Guid.NewGuid()));
    }
}
