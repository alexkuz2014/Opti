using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class WifiGamingEvidenceTests
{
    private static SystemProfile Snapshot() => new()
    {
        Network =
        {
            new NetAdapterInfo { Kind = NetAdapterKind.WiFi, Name = "Wi-Fi", Description = "Test radio", IsUp = true },
        },
        Games = { new GameInfo { Name = "Sample game", IsOnline = true } },
    };

    private static Finding? Advisory(SystemProfile p)
    {
        var result = TestProfiles.Findings(p).SingleOrDefault(f => f.Id == "NET_WIFI_GAMING");
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains("NET_WIFI_GAMING"));
        return result;
    }

    [Fact]
    public void AdapterByItself_OrOfflineOnlyInventory_DoesNotSuggestAnOnlineSession()
    {
        var p = Snapshot();
        p.Games.Clear();
        Assert.Null(Advisory(p));
        p.Games.Add(new GameInfo { Name = "Single player" });
        Assert.Null(Advisory(p));
    }

    [Theory]
    [InlineData(NetAdapterKind.WiFi)]
    [InlineData(NetAdapterKind.Ethernet)]
    public void NoActiveRadioOrAmbiguousPath_DoesNotSelectAnAdapter(NetAdapterKind second)
    {
        var p = Snapshot();
        p.Network.Add(new NetAdapterInfo { Kind = second, IsUp = true });
        Assert.Null(Advisory(p));
        p.Network[1].IsUp = false;
        Assert.NotNull(Advisory(p));
        p.Network[0].IsUp = false;
        Assert.Null(Advisory(p));
    }

    [Fact]
    public void InstalledOnlineGame_IsAReasonToCompare_NotProofOfRouteLossOrHardwareTrouble()
    {
        var p = Snapshot();
        p.Network[0].WifiBandGhz = double.NaN;
        p.Network[0].LinkSpeedMbps = -1;
        p.Network[0].AllowComputerToTurnOff = true;

        var f = Assert.IsType<Finding>(Advisory(p));
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Empty(f.FixIds);
        Assert.Contains(f.Evidence, e => e.Contains("Test radio"));
        Assert.Contains(f.Evidence, e => e.Contains("признаки сетевого режима"));
        Assert.Contains("запущена ли игра", f.Explanation);
        Assert.Contains("какое подключение", f.Explanation);
        Assert.Contains("не показывают пинг и потери пакетов", f.Explanation);
        Assert.DoesNotContain(f.Evidence, e => e.Contains("NaN") || e.Contains("Мбит/с"));
        Assert.Contains(f.ManualSteps, s => s.Contains("Ethernet") && s.Contains("том же игровом сервере"));
        Assert.All(f.ManualSteps, s => Assert.StartsWith("Если", s));
        // Отдельная проверка энергосбережения не зависит от подсказки про игры.
        Assert.Contains(TestProfiles.Findings(p), x => x.Id == "NET_ADAPTER_POWER_SAVING"
            && x.FixIds.Contains(FixIds.NetAdapterPowerOff));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public void ControlHostProbe_IsNotAnInGameMeasurement(double loss)
    {
        var p = Snapshot();
        var baseline = Assert.IsType<Finding>(Advisory(p));
        p.NetQuality = new NetworkQuality { Target = "control.test", IdlePingMs = 20, PacketLossPercent = loss };
        var f = Assert.IsType<Finding>(Advisory(p));
        Assert.Equal(baseline.Severity, f.Severity);
        Assert.Equal(baseline.Title, f.Title);
        Assert.Equal(baseline.Explanation, f.Explanation);
        Assert.Equal(baseline.Evidence, f.Evidence);
        Assert.Equal(baseline.ManualSteps, f.ManualSteps);
    }
}
