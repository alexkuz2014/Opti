using Opti.Core.Network;
using Opti.Core.Profile;

namespace Opti.Analysis.Collectors;

/// <summary>
/// Параллельные серии ICMP до роутера и выбранного адреса, без дополнительной нагрузки на канал.
/// По одним этим ответам нельзя определить причину задержек или потерь.
/// </summary>
public sealed class NetworkQualityCollector : ICollector
{
    private readonly string _target;
    private readonly int _pings;

    public NetworkQualityCollector(string target = "1.1.1.1", int pings = 20)
    {
        _target = string.IsNullOrWhiteSpace(target) ? "1.1.1.1" : target;
        _pings = pings;
    }

    public string Name => "Качество сети";

    public void Collect(SystemProfile p)
    {
        if (p.NetQuality is not null) return;
        var q = Task.Run(() => MeasureAsync(_target, _pings)).GetAwaiter().GetResult();
        if (q is not null) p.NetQuality = q;
    }

    public static async Task<NetworkQuality?> MeasureAsync(string target, int pings, CancellationToken ct = default)
    {
        var pair = await IcmpRouteScope.MeasurePairAsync(target,pings,ct,
            static (address,count,token) => PingProbe.RunAsync(address,count,150,1000,token),
            IcmpRouteScope.ReadPreferredIpv4);
        var result = Build(target,pair.Target,pair.GatewayAddress,pair.Gateway);
        if (result is not null) IcmpRouteScope.Attach(result,pair.Bracket);
        return result;
    }

    /// <summary>Джиттер до цели обязателен в профиле: по одному ответу его вычислить нельзя.</summary>
    public static NetworkQuality? Build(string target, PingProbe.Series internet, string? gateway, PingProbe.Series? local)
    {
        if (string.IsNullOrWhiteSpace(target) || Read(internet) is not { } remote || remote.Jitter is not { } jitter)
            return null;
        var q = new NetworkQuality
        {
            Target = target,
            IdlePingMs = remote.Mean,
            IdleJitterMs = jitter,
            IdleMaxPingMs = remote.Max,
            PacketLossPercent = remote.Loss,
        };
        // У роутера джиттер необязателен. Единственный ответ всё ещё даёт время и долю потерь.
        if (!string.IsNullOrWhiteSpace(gateway) && Read(local) is { } router)
        {
            q.Gateway = gateway;
            q.GatewayPingMs = router.Mean;
            q.GatewayJitterMs = router.Jitter;
            q.GatewayLossPercent = router.Loss;
        }
        return q;
    }

    private static (double Mean, double? Jitter, double Max, double Loss)? Read(PingProbe.Series? series)
    {
        if (series is not { Ok.Count: > 0, Lost: >= 0 } || series.Lost > int.MaxValue - series.Ok.Count ||
            series.Ok.Any(ms => !double.IsFinite(ms) || ms < 0)) return null;

        var mean = series.Ok.Average();
        double? jitter = series.Ok.Count > 1 ? series.Jitter : null;
        if (!double.IsFinite(mean) || jitter is { } j && !double.IsFinite(j)) return null;
        return (mean, jitter, series.Ok.Max(), series.LossPercent);
    }
}
