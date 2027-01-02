using System.Runtime.InteropServices;
using Opti.Core.Json;
using Opti.Core.Network;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class NetworkRouteScopeTests
{
    const string Target="203.0.113.1", Gateway="192.0.2.1", Source="192.0.2.2";
    static IcmpRouteStamp Stamp(string address,uint index=1,string source=Source) => new(address,index,index,source,
        address==Gateway?"0.0.0.0":Gateway,"0.0.0.0",0,10,3,1);
    static Task<PingProbe.Series> Responses(string address,int count,CancellationToken _) =>
        Task.FromResult(new PingProbe.Series(Enumerable.Repeat(address==Gateway?1d:12d,count).ToList(),0));

    [Fact]
    public async Task ExactTargetRouteSelectsOnlySameSourceOnLinkGateway()
    {
        List<string> called=[];
        Task<PingProbe.Series> Ping(string address,int count,CancellationToken token)
        { called.Add(address);return Responses(address,count,token); }
        var pair=await IcmpRouteScope.MeasurePairAsync(Target,4,default,Ping,address=>Stamp(address));
        Assert.Equal(new[]{Target,Gateway},called);
        Assert.Equal(Gateway,pair.GatewayAddress);
        Assert.Equal(IcmpRouteCoverage.SampledStable,pair.Bracket.TargetCoverage);
        Assert.Equal(IcmpRouteCoverage.SampledStable,pair.Bracket.GatewayCoverage);
        var wrong=await IcmpRouteScope.MeasurePairAsync(Target,4,default,Ping,address=>Stamp(address,address==Gateway?2u:1u));
        Assert.Equal(new[]{Target,Gateway,Target},called);
        Assert.Null(wrong.Gateway);
        Assert.Null(wrong.GatewayAddress);
        Assert.Equal(IcmpRouteCoverage.Unavailable,wrong.Bracket.GatewayCoverage);
    }

    [Fact]
    public async Task ChangedOrMissingRouteCannotResurrectAnOldGateway()
    {
        int reads=0;
        var pair=await IcmpRouteScope.MeasurePairAsync(Target,4,default,Responses,address=>Stamp(address,address==Target && ++reads>1?2u:1u));
        Assert.Equal(IcmpRouteCoverage.Changed,pair.Bracket.TargetCoverage);
        Assert.Null(pair.Gateway);
        Assert.Null(pair.GatewayAddress);
        var unavailable=await IcmpRouteScope.MeasurePairAsync(Target,4,default,Responses,_=>null);
        Assert.Equal(IcmpRouteCoverage.Unavailable,unavailable.Bracket.TargetCoverage);
        Assert.Equal(4,unavailable.Target.Sent);
        Assert.Null(unavailable.GatewayAddress);
    }

    [Fact]
    public async Task LocalReceiptNeverSerializesRouteIdentityOrSurvivesReconstructedResult()
    {
        var pair=await IcmpRouteScope.MeasurePairAsync(Target,4,default,Responses,address=>Stamp(address));
        var q=new NetworkQuality {Target=Target,IdlePingMs=12,IdleJitterMs=0,IdleMaxPingMs=12,Gateway=Gateway,GatewayPingMs=1};
        IcmpRouteScope.Attach(q,pair.Bracket,IcmpLoadDisposition.Measured);
        Assert.Same(pair.Bracket,IcmpRouteScope.ForExactResult(q));
        var json=OptiJson.Serialize(q);
        Assert.DoesNotContain(Source,json);
        Assert.DoesNotContain("InterfaceLuid",json);
        Assert.DoesNotContain("Route",json);
        Assert.Null(IcmpRouteScope.ForExactResult(OptiJson.Deserialize<NetworkQuality>(json)));
        q.IdlePingMs=99;
        Assert.Null(IcmpRouteScope.ForExactResult(q));
        q.IdlePingMs=12;
        Assert.Null(IcmpRouteScope.ForExactResult(q));
    }

    [Fact]
    public async Task SameDestinationDifferentSourceCannotBeQualifiedComparison()
    {
        var a=await IcmpRouteScope.MeasurePairAsync(Target,4,default,Responses,address=>Stamp(address));
        var b=await IcmpRouteScope.MeasurePairAsync(Target,4,default,Responses,address=>Stamp(address,1,"192.0.2.3"));
        var c=await IcmpRouteScope.MeasurePairAsync(Target,4,default,Responses,address=>Stamp(address));
        Assert.Equal(IcmpRouteCoverage.Changed,a.Bracket.CompareTarget(b.Bracket));
        Assert.Equal(IcmpRouteCoverage.SampledStable,a.Bracket.CompareTarget(c.Bracket));
        Assert.Equal(IcmpRouteCoverage.SampledStable,a.Bracket.CompareGateway(c.Bracket));
        Assert.Equal(IcmpRouteCoverage.Unavailable,a.Bracket.CompareTarget(null));
    }

    [Theory]
    [InlineData("example.test")]
    [InlineData("::1")]
    [InlineData("127.1")]
    [InlineData("127.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    public void UnsupportedTargetDoesNotEnterNativeRouteLookup(string address) => Assert.False(IcmpRouteScope.TryCanonicalIpv4(address,out _));

    [Fact]
    public void NativeStructuresHaveDocumentedX64LayoutAndRejectWrongScope()
    {
        Assert.Equal(28,Marshal.SizeOf<IcmpRouteScope.SockaddrInet>());
        Assert.Equal(32,Marshal.SizeOf<IcmpRouteScope.IpAddressPrefix>());
        Assert.Equal(104,Marshal.SizeOf<IcmpRouteScope.IpForwardRow2>());
        Assert.Equal(44,Marshal.OffsetOf<IcmpRouteScope.IpForwardRow2>(nameof(IcmpRouteScope.IpForwardRow2.NextHop)).ToInt32());
        Assert.Equal(76,Marshal.OffsetOf<IcmpRouteScope.IpForwardRow2>(nameof(IcmpRouteScope.IpForwardRow2.ValidLifetime)).ToInt32());
        Assert.True(IcmpRouteScope.TryCanonicalIpv4(Source,out uint rawSource));
        Assert.True(IcmpRouteScope.TryCanonicalIpv4(Gateway,out uint rawGateway));
        var row=new IcmpRouteScope.IpForwardRow2 {InterfaceIndex=1,InterfaceLuid=1,ValidLifetime=60,
            Prefix=new(){Address=new(){Family=2},Length=0},NextHop=new(){Family=2,Ipv4=rawGateway}};
        var source=new IcmpRouteScope.SockaddrInet{Family=2,Ipv4=rawSource};
        Assert.NotNull(IcmpRouteScope.ParseRoute(Target,1,row,source));
        Assert.Null(IcmpRouteScope.ParseRoute(Target,2,row,source));
        row.Prefix.Length=24;
        Assert.Null(IcmpRouteScope.ParseRoute(Target,1,row,source));
        row.Prefix.Length=0; row.ValidLifetime=0;
        Assert.Null(IcmpRouteScope.ParseRoute(Target,1,row,source));
    }
}
