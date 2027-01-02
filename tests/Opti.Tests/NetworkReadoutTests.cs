using Opti.Core.Profile;
using Opti.Core.Network;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class NetworkReadoutTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("opti-network-ui-").FullName;
    private readonly ViewModelTests.FakeServices _services;
    private readonly MainViewModel _main;
    private AnalysisViewModel Page => _main.Analysis;

    public NetworkReadoutTests()
    {
        _services = new ViewModelTests.FakeServices(_dir, "desktop-rtx", _ => 8);
        _main = new MainViewModel(_services);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private void Load(SystemProfile profile) => Page.Load(new TuneSession { Profile = profile }, new());

    [Fact]
    public void MissingProbe_IsNotZeroLoss_AndPartialDataStaysVisible()
    {
        Load(new SystemProfile
        {
            NetQuality = new NetworkQuality
            {
                Target = "example.test", IdlePingMs = 13, IdleJitterMs = 0, PacketLossPercent = 0,
                GatewayPingMs = null, GatewayLossPercent = 0, GatewayJitterMs = 0,
            },
        });

        var local = Page.NetworkRows[0];
        Assert.Equal("нет данных", local.Ping);
        Assert.Equal("нет данных", local.Jitter);
        Assert.Equal("нет данных", local.Loss);
        Assert.Contains("роутера", Page.NetworkHint);
        var target = Page.NetworkRows[1];
        Assert.Equal("example.test", target.Address);
        Assert.Equal("13 мс", target.Ping);
        Assert.Equal("0 мс", target.Jitter);
        Assert.Equal("0 %", target.Loss);
    }

    [Fact]
    public void InvalidSamples_DoNotProduceNaNOrFalseZeros()
    {
        Load(new SystemProfile
        {
            NetQuality = new NetworkQuality
            {
                Target = "example.test", IdlePingMs = double.NaN, PacketLossPercent = 100,
                Gateway = "192.168.1.1", GatewayPingMs = 0.02, GatewayJitterMs = double.PositiveInfinity, GatewayLossPercent = -1,
            },
        });
        Assert.StartsWith("<", Page.NetworkRows[0].Ping);
        Assert.Equal("нет данных", Page.NetworkRows[0].Jitter);
        Assert.Equal("нет данных", Page.NetworkRows[0].Loss);
        Assert.Equal("нет данных", Page.NetworkRows[1].Ping);
        Assert.Equal("нет данных", Page.NetworkRows[1].Loss);
        Assert.DoesNotContain("NaN", Page.NetworkSummary);
        Load(new SystemProfile { NetQuality = new NetworkQuality() });
        Assert.All(Page.NetworkRows, row => Assert.Equal("нет данных", row.Ping));
    }

    [Fact]
    public void OmittedIdleAverage_DiffersFromMeasuredZero()
    {
        var q = new NetworkQuality { Target = "example.test", IdleJitterMs = 0, PacketLossPercent = 0 };
        Load(new SystemProfile { NetQuality = q });
        Assert.Equal("нет данных", Page.NetworkRows[1].Ping);
        Assert.Equal("нет данных", Page.NetworkRows[1].Jitter);
        Assert.Equal("нет данных", Page.NetworkRows[1].Loss);

        q.IdleMaxPingMs = 0;
        Load(new SystemProfile { NetQuality = q });
        Assert.Equal("0 мс", Page.NetworkRows[1].Ping);
        Assert.Equal("0 мс", Page.NetworkRows[1].Jitter);
        Assert.Equal("0 %", Page.NetworkRows[1].Loss);
    }

    [Fact]
    public void SameEndpoint_IsNotPresentedAsSeparatePaths()
    {
        Load(new SystemProfile
        {
            NetQuality = new NetworkQuality { Target = "EXAMPLE.test", Gateway = "example.test",
                IdlePingMs = 12, GatewayPingMs = 6 },
        });
        Assert.Contains("одинаковый адрес", Page.NetworkHint);
        Assert.Equal("6 мс", Page.NetworkRows[0].Ping);
        Assert.Equal("12 мс", Page.NetworkRows[1].Ping);
    }

    [Fact]
    public void ContradictoryReplyEvidence_AndMissingAddressCannotConfirmLatency()
    {
        Load(new SystemProfile
        {
            NetQuality = new NetworkQuality { Target = "example.test", IdlePingMs = 12,
                PacketLossPercent = 100, GatewayPingMs = 6 },
        });
        Assert.All(Page.NetworkRows, row => Assert.Equal("нет данных", row.Ping));
        Assert.Contains("Нет данных", Page.NetworkHint);
    }

    [Fact]
    public void WifiSignalAndTcpChecks_AreNotPresentedAsLatency()
    {
        var profile = new SystemProfile
        {
            Network =
            {
                new NetAdapterInfo { IsUp = true, Kind = NetAdapterKind.WiFi, WifiSignalPercent = 46, WifiBandGhz = 5 },
                new NetAdapterInfo { IsUp = true, Kind = NetAdapterKind.Ethernet },
            },
        };
        profile.NetSettings.Services.Add(new ServiceCheck { Name = "Steam", TcpOk = true, TcpMs = 12 });
        profile.NetSettings.Services.Add(new ServiceCheck { Name = "Discord", TcpOk = false, TcpMs = 0 });
        Load(profile);
        Assert.Contains("46 %", Page.NetworkConnection);
        Assert.Contains("5 ГГц", Page.NetworkConnection);
        Assert.Contains("Ethernet", Page.NetworkConnection);
        Assert.Contains("неизвестно", Page.NetworkConnection);
        Assert.Contains("1 из 2", Page.NetworkServices);
        Assert.Contains("Discord", Page.NetworkServices);
        Assert.DoesNotContain("мс", Page.NetworkServices);
        Assert.All(Page.NetworkRows, row => Assert.Equal("нет данных", row.Ping));

        _services.Settings.NetworkCheckInAnalysis = false;
        Load(new SystemProfile());
        Assert.Contains("отключена", Page.NetworkSummary);
        Assert.Null(Page.NetworkServices);
        Assert.Empty(_services.Opened);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SeveralActiveAdaptersDoNotAttributeARouteToTheFirstWifi(bool reverse)
    {
        var weak = new NetAdapterInfo { Kind = NetAdapterKind.WiFi, IsUp = true, WifiSignalPercent = 30, WifiBandGhz = 2.4 };
        var strong = new NetAdapterInfo { Kind = NetAdapterKind.WiFi, IsUp = true, WifiSignalPercent = 85, WifiBandGhz = 5 };
        var profile = new SystemProfile
        {
            Network = [reverse ? strong : weak, reverse ? weak : strong, new() { Kind = NetAdapterKind.Ethernet, IsUp = true }],
        };
        Load(profile);
        Assert.Contains("несколько адаптеров Wi-Fi", Page.NetworkConnection);
        Assert.Contains("Ethernet", Page.NetworkConnection);
        Assert.Contains("неизвестно", Page.NetworkConnection);
        Assert.DoesNotContain("%", Page.NetworkConnection);
        Assert.DoesNotContain("ГГц", Page.NetworkConnection);
    }

    [Fact]
    public async Task Reanalyze_QualifiedLocalRouteShowsSameOrWithholdsKnownDrift()
    {
        const string target="203.0.113.1", gateway="192.0.2.1";
        async Task<NetworkQuality> Result(double rtt,uint index,bool changedWithin=false)
        {
            int targetReads=0;
            var pair=await IcmpRouteScope.MeasurePairAsync(target,4,default,
                (address,count,_)=>Task.FromResult(new PingProbe.Series(Enumerable.Repeat(rtt,count).ToList(),0)),
                address=>new IcmpRouteStamp(address,changedWithin && address==target && ++targetReads>1?index+1:index,index,
                    "192.0.2.2",address==gateway?"0.0.0.0":gateway,"0.0.0.0",0,10,3,1));
            var q=new NetworkQuality{Target=target,Gateway=pair.GatewayAddress,IdlePingMs=rtt,IdleMaxPingMs=rtt,IdleJitterMs=0,
                GatewayPingMs=pair.GatewayAddress is not null?rtt:null};
            IcmpRouteScope.Attach(q,pair.Bracket);
            return q;
        }
        _services.Profile.NetQuality=await Result(30,1);
        await _main.Home.AnalyzeCommand.ExecuteAsync(null);
        _services.Profile.NetQuality=await Result(22,1);
        await Page.ReanalyzeCommand.ExecuteAsync(null);
        Assert.Equal("30 → 22 мс",Page.NetworkRows[1].Ping);
        Assert.Contains("маршрут совпал",Page.NetworkComparison);
        _services.Profile.NetQuality=await Result(17,2);
        await Page.ReanalyzeCommand.ExecuteAsync(null);
        Assert.All(Page.NetworkRows,row=>Assert.False(row.Compared));
        Assert.Equal("17 мс",Page.NetworkRows[1].Ping);
        Assert.Contains("маршрут изменился",Page.NetworkComparison);
        _services.Profile.NetQuality=await Result(19,2,changedWithin:true);
        await Page.ReanalyzeCommand.ExecuteAsync(null);
        Assert.False(Page.NetworkRows[1].Compared);
        Assert.Equal("19 мс",Page.NetworkRows[1].Ping);
        Assert.Contains("маршрут изменился",Page.NetworkComparison);
        _services.Profile.NetQuality=await Result(20,2);
        await Page.ReanalyzeCommand.ExecuteAsync(null);
        Assert.False(Page.NetworkRows[1].Compared);
        Assert.Contains("маршрут изменился",Page.NetworkComparison);
        Assert.Empty(_services.Journal.GetAll());
    }

    [Fact]
    public async Task Reanalyze_UsesSnapshotOfTheSameAddresses_WithoutPairingUnrelatedAnalyses()
    {
        var q = _services.Profile.NetQuality = new NetworkQuality
        {
            Target = "example.test", IdlePingMs = 32, IdleJitterMs = 1, PacketLossPercent = 0,
            Gateway = "192.168.1.1", GatewayPingMs = 4, GatewayJitterMs = null,
        };
        await _main.Home.AnalyzeCommand.ExecuteAsync(null);
        Assert.All(Page.NetworkRows, row => Assert.False(row.Compared));

        q.IdlePingMs = 27;
        q.PacketLossPercent = 5;
        q.GatewayPingMs = 2;
        q.GatewayJitterMs = 1;
        await Page.ReanalyzeCommand.ExecuteAsync(null);
        Assert.Equal("4 → 2 мс", Page.NetworkRows[0].Ping);
        Assert.Equal("1 мс", Page.NetworkRows[0].Jitter);
        Assert.Equal("32 → 27 мс", Page.NetworkRows[1].Ping);
        Assert.Equal("0 → 5 %", Page.NetworkRows[1].Loss);
        Assert.Contains("предыдущий анализ", Page.NetworkComparison);
        _main.Home.OpenLastReportCommand.Execute(null);
        Assert.Equal("32 → 27 мс", Page.NetworkRows[1].Ping);

        q.Target = "different.test";
        q.IdlePingMs = 15;
        await Page.ReanalyzeCommand.ExecuteAsync(null);
        Assert.True(Page.NetworkRows[0].Compared);
        Assert.False(Page.NetworkRows[1].Compared);
        Assert.Equal("15 мс", Page.NetworkRows[1].Ping);

        await _main.Home.AnalyzeCommand.ExecuteAsync(null);
        Assert.All(Page.NetworkRows, row => Assert.False(row.Compared));
        Assert.Empty(_services.Journal.GetAll());
    }
}
