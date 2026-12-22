using Opti.Analysis.Collectors;
using Opti.Core.Json;
using Opti.Core.Network;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class QuickNetworkSeriesEvidenceTests
{
    private const string Target = "target.test";
    private const string Gateway = "gateway.test";

    [Theory]
    [InlineData(0)]
    [InlineData(19)]
    public void OneTargetReply_CannotEstablishJitter(int lost)
    {
        var q = NetworkQualityCollector.Build(Target, new([9], lost), Gateway, new([1, 2], 0));
        Assert.Null(q);
    }

    [Theory]
    [InlineData(0.0, 0, 0.0)]
    [InlineData(0.3, 19, 95.0)]
    public void OneGatewayReply_RetainsItsRttAndLossButHasNoJitter(double ms, int lost, double percent)
    {
        var q = NetworkQualityCollector.Build(Target, new([10, 14, 12], 1), Gateway, new([ms], lost));
        Assert.NotNull(q);
        Assert.Equal(Gateway, q.Gateway);
        Assert.Equal(ms, q.GatewayPingMs);
        Assert.Equal(percent, q.GatewayLossPercent);
        Assert.Null(q.GatewayJitterMs);
        Assert.Equal(3, q.IdleJitterMs);
        Assert.Null(OptiJson.Deserialize<NetworkQuality>(OptiJson.Serialize(q)).GatewayJitterMs);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("no-list")]
    [InlineData("negative")]
    [InlineData("nan")]
    [InlineData("infinite")]
    [InlineData("negative-loss")]
    [InlineData("count-overflow")]
    [InlineData("mean-overflow")]
    [InlineData("jitter-overflow")]
    public void InvalidSeries_DoNotPoisonAnIndependentTargetOrBecomeAReportedZero(string fault)
    {
        PingProbe.Series invalid = fault switch
        {
            "empty" => new([], 4),
            "no-list" => new(null!, 4),
            "negative" => new([10, -1, 12], 1),
            "nan" => new([10, double.NaN, 12], 1),
            "infinite" => new([10, 12, double.PositiveInfinity], 1),
            "negative-loss" => new([10, 14, 12], -1),
            "count-overflow" => new([10, 14, 12], int.MaxValue),
            "mean-overflow" => new([double.MaxValue, double.MaxValue], 2),
            "jitter-overflow" => new([0, double.MaxValue, 0], 1),
            _ => throw new ArgumentOutOfRangeException(nameof(fault)),
        };
        var valid = new PingProbe.Series([10, 14, 12], 1);

        var q = NetworkQualityCollector.Build(Target, valid, Gateway, invalid);
        Assert.NotNull(q);
        Assert.Equal(Target, q.Target);
        Assert.Equal(12, q.IdlePingMs);
        Assert.Equal(14, q.IdleMaxPingMs);
        Assert.Equal(3, q.IdleJitterMs);
        Assert.Equal(25, q.PacketLossPercent);
        Assert.Null(q.Gateway);
        Assert.Null(q.GatewayPingMs);
        Assert.Null(q.GatewayJitterMs);
        Assert.Null(q.GatewayLossPercent);
        Assert.Null(NetworkQualityCollector.Build(Target, invalid, Gateway, valid));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void UnnamedSeries_AreNotCreditedToAnUnidentifiedAddress(string blank)
    {
        var valid = new PingProbe.Series([10, 12], 0);
        Assert.Null(NetworkQualityCollector.Build(blank, valid, Gateway, valid));
        var q = NetworkQualityCollector.Build(Target, valid, blank, valid);
        Assert.NotNull(q);
        Assert.Null(q.Gateway);
        Assert.Null(q.GatewayPingMs);
    }

    [Fact]
    public void GenuineZeroRttAndJitter_AreMeasurements()
    {
        var q = NetworkQualityCollector.Build(Target, new([0, 0], 0), Gateway, new([0, 0], 0));
        Assert.NotNull(q);
        Assert.Equal(0, q.IdlePingMs);
        Assert.Equal(0, q.IdleMaxPingMs);
        Assert.Equal(0, q.IdleJitterMs);
        Assert.Equal(0, q.PacketLossPercent);
        Assert.Equal(0, q.GatewayPingMs);
        Assert.Equal(0, q.GatewayJitterMs);
        Assert.Equal(0, q.GatewayLossPercent);
    }

    [Fact]
    public void TwoReplies_AllowMeasuredJitterEvenWhenMostProbesWereLost()
    {
        var q = NetworkQualityCollector.Build(Target, new([0, 20], 18), Gateway, new([3, 6], 18));
        Assert.NotNull(q);
        Assert.Equal(10, q.IdlePingMs);
        Assert.Equal(20, q.IdleMaxPingMs);
        Assert.Equal(20, q.IdleJitterMs);
        Assert.Equal(90, q.PacketLossPercent);
        Assert.Equal(4.5, q.GatewayPingMs);
        Assert.Equal(3, q.GatewayJitterMs);
        Assert.Equal(90, q.GatewayLossPercent);
    }
}
