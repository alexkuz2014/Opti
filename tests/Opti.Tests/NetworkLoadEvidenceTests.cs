using System.Net;
using System.Threading.Channels;
using Opti.Analysis.Detectors;
using Opti.Core.Json;
using Opti.Core.Network;
using Opti.Core.Profile;
using Opti.Measure.Capture;

namespace Opti.Tests;

public sealed class NetworkLoadEvidenceTests
{
    private static List<Opti.Core.Findings.Finding> Findings(NetworkQuality q) =>
        DetectorCatalog.RunAll(new SystemProfile { NetQuality = q }, [new BufferbloatDetector()]);

    [Fact]
    public async Task CancelledOrInvalidRequest_StopsBeforeAnyProbe()
    {
        var cancelled = new CancellationToken(true);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NetworkTest.RunAsync(ct: cancelled));
        Assert.Equal(cancelled, error.CancellationToken);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => NetworkTest.RunAsync(pings: 0));
    }

    [Fact]
    public async Task NoLoad_StillReturnsIdleAndGatewayWithoutDownloading()
    {
        using var f = new Fixture { Idle = new([10, 14, 12], 1), Gateway = new([1, 1, 1, 1], 0) };
        var q = await f.RunAsync(loadUrl: null);
        Assert.Equal(12, q.IdlePingMs);
        Assert.Equal(3, q.IdleJitterMs);
        Assert.Equal(14, q.IdleMaxPingMs);
        Assert.Equal(25, q.PacketLossPercent);
        Assert.Equal("gateway.test", q.Gateway);
        Assert.Equal(1, q.GatewayPingMs);
        Assert.Null(q.LoadedPingMs);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task UnusableBaseline_NeverProducesNaNOrStartsDownloads()
    {
        using var f = new Fixture { Idle = new([], 4) };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => f.RunAsync());
        Assert.Contains("ICMP", error.Message);
        f.Idle = new([10, double.NaN, 12, 11], 0);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.RunAsync());
        f.Idle = new([10, 11, 12], 3);
        f.Gateway = new([], 6);
        var q = await f.RunAsync();
        Assert.Equal(50, q.PacketLossPercent);
        Assert.Null(q.LoadedPingMs);
        Assert.Null(q.GatewayPingMs);
        Assert.Empty(f.Requests);
        Assert.Empty(Findings(q));
        Assert.Equal(11, OptiJson.Deserialize<NetworkQuality>(OptiJson.Serialize(q)).IdlePingMs);
    }

    [Theory]
    [InlineData("single")]
    [InlineData("count-overflow")]
    [InlineData("mean-overflow")]
    [InlineData("jitter-overflow")]
    public async Task UnsupportedIdleSeries_CannotClaimZeroJitterOrStartLoading(string fault)
    {
        using var f = new Fixture
        {
            Idle = fault switch
            {
                "single" => new([10], 3),
                "count-overflow" => new([10, 11], int.MaxValue),
                "mean-overflow" => new([double.MaxValue, double.MaxValue], 2),
                "jitter-overflow" => new([0, double.MaxValue, 0], 1),
                _ => throw new ArgumentOutOfRangeException(nameof(fault)),
            },
        };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => f.RunAsync());
        Assert.Contains("ICMP", error.Message);
        Assert.Empty(f.Requests);
        Assert.Equal(0, f.LoadedProbes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OverflowInGatewaySummary_DoesNotInvalidateTheTarget(bool jitter)
    {
        using var f = new Fixture
        {
            Gateway = jitter ? new([0, double.MaxValue, 0], 1) : new([double.MaxValue, double.MaxValue], 2),
        };
        var q = await f.RunAsync(loadUrl: null);
        Assert.Equal(12, q.IdlePingMs);
        Assert.Null(q.Gateway);
        Assert.Null(q.GatewayPingMs);
        Assert.Null(q.GatewayLossPercent);
        Assert.Null(q.GatewayJitterMs);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.3)]
    public async Task OneGatewayReply_HasAnRttAndLossButNoJitter(double ms)
    {
        using var f = new Fixture { Gateway = new([ms], 3) };
        f.Delay = (_, _) => f.Bodies[0].SendAsync();
        var q = await f.RunAsync();
        Assert.Equal(180, q.LoadedPingMs);
        Assert.Equal(ms, q.GatewayPingMs);
        Assert.Equal(75, q.GatewayLossPercent);
        Assert.Null(q.GatewayJitterMs);
        Assert.Null(OptiJson.Deserialize<NetworkQuality>(OptiJson.Serialize(q)).GatewayJitterMs);
    }

    [Fact]
    public async Task TwoReplies_MayEstablishZeroJitterButDoNotQualifyForLoad()
    {
        using var f = new Fixture { Idle = new([0, 0], 2), Gateway = new([0, 0], 2) };
        var q = await f.RunAsync();
        Assert.Equal(0, q.IdlePingMs);
        Assert.Equal(0, q.IdleJitterMs);
        Assert.Equal(0, q.GatewayJitterMs);
        Assert.Equal(50, q.PacketLossPercent);
        Assert.Null(q.LoadedPingMs);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("http-error")]
    [InlineData("offline")]
    [InlineData("already-complete")]
    [InlineData("headers-only")]
    public async Task NoSuccessfulActiveBody_NoLoadedProbesOrDiagnosis(string state)
    {
        using var f = new Fixture();
        f.Response = state switch
        {
            "http-error" => () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StreamContent(f.AddBody()) },
            "offline" => () => throw new HttpRequestException(),
            "already-complete" => () => new HttpResponseMessage { Content = new ByteArrayContent(new byte[10000]) },
            _ => null,
        };
        f.Delay = (_, _) => Task.CompletedTask;
        var q = await f.RunAsync();
        Assert.Equal(4, f.Requests.Count);
        Assert.Equal(0, f.LoadedProbes);
        Assert.Equal(12, q.IdlePingMs);
        Assert.Null(q.LoadedPingMs);
        Assert.Empty(Findings(q));
        Assert.All(f.Bodies, body => Assert.False(body.CanRead));
    }

    [Theory]
    [InlineData("stalled")]
    [InlineData("trickle")]
    [InlineData("few-replies")]
    [InlineData("half-lost")]
    [InlineData("invalid-rtt")]
    [InlineData("mean-overflow")]
    public async Task AnOpenStreamOrASingleSuccessfulReplyIsNotEnough(string state)
    {
        using var f = new Fixture { Idle = new([12, 12, 12, 12, 12, 12], 0) };
        f.Reply = i => state switch
        {
            "few-replies" when i > 1 => null,
            "half-lost" when i > 3 => null,
            "invalid-rtt" when i == 4 => double.PositiveInfinity,
            "mean-overflow" => double.MaxValue,
            _ => 190,
        };
        f.Delay = (_, _) => state switch
        {
            "stalled" when f.LoadedProbes >= 3 => Task.CompletedTask,
            "trickle" when f.LoadedProbes > 0 => f.Bodies[0].SendAsync(1),
            _ => f.Bodies[0].SendAsync(),
        };
        var q = await f.RunAsync();
        Assert.True(f.LoadedProbes > 0);
        Assert.Null(q.LoadedPingMs);
        Assert.Empty(Findings(q));
        Assert.All(f.Bodies, body => Assert.False(body.CanRead));
    }

    [Fact]
    public async Task OnlyWholeIntervalsWithBodyTrafficCount_NotTheTailOnAFastLink()
    {
        using var f = new Fixture();
        f.Reply = i => i switch { 1 => 160, 2 => 180, 3 => 200, _ => 999 };
        f.Delay = (_, _) => f.Bodies[0].SendAsync(f.LoadedProbes == 4 ? 0 : 4096);
        var q = await f.RunAsync();
        Assert.Equal(4, f.LoadedProbes);
        Assert.Equal(180, q.LoadedPingMs);
        var finding = Assert.Single(Findings(q));
        Assert.False(finding.IsHardwareLimitation);
        Assert.Contains("не определяет", finding.Explanation);
        Assert.Contains("180", Assert.Single(finding.Evidence));
        Assert.All(f.Bodies, body => Assert.False(body.CanRead));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelDuringWarmupOrFailInsidePing_CleansUpEveryBody(bool cancel)
    {
        using var f = new Fixture();
        using var stop = new CancellationTokenSource();
        f.Delay = (_, token) =>
        {
            if (cancel) stop.Cancel();
            token.ThrowIfCancellationRequested();
            return f.Bodies[0].SendAsync();
        };
        f.Reply = _ => throw new InvalidOperationException("probe");
        if (cancel)
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.RunAsync(ct: stop.Token));
            Assert.Equal(stop.Token, error.CancellationToken);
        }
        else Assert.Equal("probe", (await Assert.ThrowsAsync<InvalidOperationException>(() => f.RunAsync())).Message);
        Assert.Equal(4, f.Bodies.Count);
        Assert.All(f.Bodies, body => Assert.False(body.CanRead));
    }

    [Fact]
    public async Task FourDownloadsShareTheAdvertisedBodyBudget_EvenIfTheServerSendsMore()
    {
        var streams = new List<Burst>();
        using var f = new Fixture();
        f.Response = () =>
        {
            var stream = new Burst();
            streams.Add(stream);
            return new HttpResponseMessage { Content = new StreamContent(stream) };
        };
        var q = await f.RunAsync();
        Assert.Equal(4, f.Requests.Count);
        Assert.All(f.Requests, uri => Assert.Equal("?bytes=50000000", uri.Query));
        Assert.Equal(200_000_000, streams.Sum(s => s.BytesRead));
        Assert.Null(q.LoadedPingMs);
    }

    [Theory]
    [InlineData(double.NaN, 180, 0)]
    [InlineData(-10, 180, 0)]
    [InlineData(0, 180, 0)]
    [InlineData(12, double.PositiveInfinity, 0)]
    [InlineData(12, double.NaN, 0)]
    [InlineData(12, 180, double.NaN)]
    [InlineData(12, 180, 50)]
    [InlineData(12, 112, 0)]
    public void ImportedProfile_InvalidOrAtThreshold_DoesNotTriggerBufferbloat(double idle, double loaded, double loss)
    {
        Assert.Empty(Findings(new NetworkQuality { Target = "target.test", IdlePingMs = idle, LoadedPingMs = loaded, PacketLossPercent = loss }));
    }

    private static IcmpRouteStamp RouteStamp(string address,uint index=1,bool gateway=false) => new(address,index,index,"192.0.2.2",
        address=="gateway.test" || !gateway ? "0.0.0.0" : "gateway.test","0.0.0.0",0,10,3,1);

    [Fact]
    public async Task UnknownPreferredRouteNeverStartsHttpButTargetStillMeasured()
    {
        using var f = new Fixture { Route = _ => null, Gateway = new([1,1,1,1],0) };
        var q = await f.RunAsync();
        Assert.Equal(12,q.IdlePingMs);
        Assert.Null(q.Gateway);
        Assert.Null(q.LoadedPingMs);
        Assert.Empty(f.Requests);
        Assert.Equal(IcmpLoadDisposition.RouteUnavailable,IcmpRouteScope.LoadForExactResult(q));
    }

    [Fact]
    public async Task PreferredRouteDriftBeforeHttpPreventsWastefulDownload()
    {
        int reads=0;
        using var f = new Fixture { Route = address => RouteStamp(address,++reads<=2 ? 1u : 2u) };
        var q = await f.RunAsync();
        Assert.Empty(f.Requests);
        Assert.Null(q.LoadedPingMs);
        Assert.Equal(IcmpLoadDisposition.RouteChanged,IcmpRouteScope.LoadForExactResult(q));
    }

    [Fact]
    public async Task RouteDriftDuringTransferWarmupStopsBeforeAnyLoadedProbe()
    {
        bool drift=false;
        using var f = new Fixture();
        f.Route = address => RouteStamp(address,drift?2u:1u);
        f.Delay = (_,_) => {drift=true;return Task.CompletedTask;};
        var q = await f.RunAsync();
        Assert.NotEmpty(f.Requests);
        Assert.Equal(0,f.LoadedProbes);
        Assert.Null(q.LoadedPingMs);
        Assert.Equal(IcmpLoadDisposition.RouteChanged,IcmpRouteScope.LoadForExactResult(q));
    }

    [Fact]
    public async Task RouteDriftDuringLoadedReplyRetiresComparisonAndStopsOwnedTransfer()
    {
        using var f = new Fixture();
        f.Route = address => RouteStamp(address,f.LoadedProbes==0 ? 1u : 2u);
        f.Delay = (_,_) => f.Bodies[0].SendAsync();
        var q = await f.RunAsync();
        Assert.NotEmpty(f.Requests);
        Assert.Equal(1,f.LoadedProbes);
        Assert.Null(q.LoadedPingMs);
        Assert.Equal(IcmpLoadDisposition.RouteChanged,IcmpRouteScope.LoadForExactResult(q));
    }

    private sealed class Fixture : HttpMessageHandler
    {
        public PingProbe.Series Idle = new([12, 12, 12, 12], 0);
        public PingProbe.Series? Gateway;
        public List<Uri> Requests { get; } = [];
        public List<Body> Bodies { get; } = [];
        public int LoadedProbes;
        public Func<HttpResponseMessage>? Response;
        public Func<int, double?> Reply = _ => 180;
        public Func<int, CancellationToken, Task>? Delay;
        public Func<string,IcmpRouteStamp?>? Route;
        public IcmpRouteStamp DefaultRoute(string address) => RouteStamp(address,1,Gateway is not null);

        public Body AddBody() { var body = new Body(); Bodies.Add(body); return body; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(Response?.Invoke() ?? new HttpResponseMessage { Content = new StreamContent(AddBody()) });
        }

        public async Task<NetworkQuality> RunAsync(string? loadUrl = NetworkTest.DefaultLoadUrl, CancellationToken ct = default)
        {
            using var http = new HttpClient(this, disposeHandler: false);
            return await NetworkTest.RunAsync("target.test", loadUrl, Idle.Sent, ct,
                http, Ping, Delay ?? ((_, _) => Task.CompletedTask), Route ?? DefaultRoute);
        }

        private Task<PingProbe.Series> Ping(string address, int count, CancellationToken ct)
        {
            if (address == "gateway.test") return Task.FromResult(Gateway!);
            Assert.Equal("target.test", address);
            if (count == Idle.Sent) return Task.FromResult(Idle);
            Assert.Equal(1, count);
            return Task.FromResult(Reply(++LoadedProbes) is { } ms ? new PingProbe.Series([ms], 0) : new PingProbe.Series([], 1));
        }
    }

    // Подтверждение следующего чтения означает, что сборщик уже учёл предыдущую порцию байтов.
    private sealed class Body : MemoryStream
    {
        private readonly Channel<(int Size, TaskCompletionSource Ack)> _chunks = Channel.CreateUnbounded<(int, TaskCompletionSource)>();
        private TaskCompletionSource? _ack;

        public Task SendAsync(int size = 4096)
        {
            var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _chunks.Writer.TryWrite((size, ack));
            return ack.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            _ack?.TrySetResult();
            var (size, ack) = await _chunks.Reader.ReadAsync(ct);
            _ack = ack;
            return size;
        }

        protected override void Dispose(bool disposing)
        {
            _ack?.TrySetResult();
            base.Dispose(disposing);
        }
    }

    private sealed class Burst : MemoryStream
    {
        public int BytesRead;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            int n = Math.Min(buffer.Length, 50_000_001 - BytesRead);
            BytesRead += n;
            return ValueTask.FromResult(n);
        }
    }
}
