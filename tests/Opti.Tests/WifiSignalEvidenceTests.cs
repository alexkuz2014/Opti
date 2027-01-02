using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class WifiSignalEvidenceTests
{
    private static SystemProfile Snapshot(int? signal, double? band = null, string? mode = null) => new()
    {
        Network =
        {
            new NetAdapterInfo
            {
                Kind = NetAdapterKind.WiFi, IsUp = true, WifiSignalPercent = signal,
                WifiBandGhz = band, WifiRadioType = mode,
            },
        },
    };

    private static Finding? Wifi(SystemProfile p)
    {
        var result = TestProfiles.Findings(p).SingleOrDefault(f => f.Id is "NET_WIFI_WEAK" or "NET_WIFI_MODE_CHECK");
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains("NET_WIFI"));
        if (result is not null)
        {
            Assert.False(result.IsHardwareLimitation);
            Assert.Empty(result.FixIds);
            Assert.Contains("не показывают задержку или потери пакетов", result.Explanation);
            Assert.Contains(Sources.WifiSettings, result.Links);
            Assert.All(result.ManualSteps, step => Assert.StartsWith("Если", step));
            Assert.DoesNotContain(result.ManualSteps, step => step.Contains("включите") || step.Contains("перезагрузите"));
        }
        return result;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(59)]
    public void LowSignal_MeasuredOnce_TakesPrecedenceOverMode(int signal)
    {
        var f = Assert.IsType<Finding>(Wifi(Snapshot(signal, 2.4, "802.11n")));
        Assert.Equal("NET_WIFI_WEAK", f.Id);
        Assert.Equal(Severity.Important, f.Severity);
        Assert.Contains($"Уровень сигнала: {signal} %", f.Evidence);
        Assert.Contains("ниже 60 %", f.Explanation);
        Assert.Contains(f.ManualSteps, s => s.Contains("в той же сети"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(60)]
    [InlineData(100)]
    [InlineData(101)]
    public void UnavailableInvalidOrAboveThresholdSignals_AreNotLow(int? signal) =>
        Assert.Null(Wifi(Snapshot(signal, 5, "802.11ax")));

    [Theory]
    [InlineData(null, 2.4, null)]
    [InlineData(-1, 2.4, "802.11g")]
    [InlineData(101, 5.0, "802.11a")]
    [InlineData(60, 2.4, "802.11ax")]
    [InlineData(95, null, "802.11N")]
    public void ModeAndBandHints_KeepValidSignalOrExplicitUnknown(int? signal, double? band, string? mode)
    {
        var f = Assert.IsType<Finding>(Wifi(Snapshot(signal, band, mode)));
        Assert.Equal("NET_WIFI_MODE_CHECK", f.Id);
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.Contains(signal is >= 0 and <= 100 ? $"Уровень сигнала: {signal} %" : "Уровень сигнала неизвестен.", f.Evidence);
        if (mode is not null) Assert.Contains(f.Evidence, e => e.Contains(mode.ToLowerInvariant()));
        if (band == 2.4) Assert.Contains(f.Evidence, e => e.Contains("Номер канала сам по себе диапазон не определяет"));
        Assert.Contains(f.ManualSteps, s => s.Contains("свойствах текущей сети"));
    }

    [Theory]
    [InlineData(null, 5)]
    [InlineData(0.0, 1)]
    [InlineData(-2.0, 6)]
    [InlineData(2.4, 36)]
    [InlineData(6.0, 5)]
    public void ChannelAlone_OrConflictingBand_DoesNotImplyTwoPointFour(double? band, int channel)
    {
        var p = Snapshot(90, band, "802.11ax");
        p.Network[0].WifiChannel = channel;
        Assert.Null(Wifi(p));
    }

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(0.0, 20.0)]
    [InlineData(10.0, 20.0)]
    [InlineData(null, 20.0)]
    public void GatewayAndTargetProbeResults_DoNotTurnAModeIntoAWeakSignal(double? localLoss, double remoteLoss)
    {
        var p = Snapshot(88, 2.4);
        p.NetQuality = new NetworkQuality
        {
            Target = "control.test", IdlePingMs = 30, PacketLossPercent = remoteLoss,
            Gateway = localLoss.HasValue ? "gateway.test" : null,
            GatewayPingMs = localLoss.HasValue ? 3 : null,
            GatewayJitterMs = localLoss.HasValue ? 1 : null,
            GatewayLossPercent = localLoss,
        };
        var f = Assert.IsType<Finding>(Wifi(p));
        Assert.Equal("NET_WIFI_MODE_CHECK", f.Id);
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.DoesNotContain(f.Evidence, e => e.Contains("мс") || e.Contains("потери"));
        Assert.Contains(f.ManualSteps, s => s.Contains("до роутера и до контрольного адреса"));
        p.Network[0].WifiBandGhz = 5;
        Assert.Null(Wifi(p));
    }

    [Fact]
    public void MultipleRadios_DoNotAssociateTheFirstReadingWithTheActiveRoute()
    {
        var p = Snapshot(35, 2.4);
        p.Network.Add(new NetAdapterInfo { Kind = NetAdapterKind.WiFi, IsUp = true, WifiSignalPercent = 99 });
        Assert.Null(Wifi(p));
        p.Network[1].IsUp = false;
        Assert.NotNull(Wifi(p));
        p.Network[0].IsUp = false;
        Assert.Null(Wifi(p));
    }
}
