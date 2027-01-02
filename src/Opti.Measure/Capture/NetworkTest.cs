using System.Runtime.CompilerServices;
using Opti.Core.Network;
using Opti.Core.Profile;

[assembly: InternalsVisibleTo("Opti.Tests")]

namespace Opti.Measure.Capture;

/// <summary>Пинг и джиттер в простое и во время скачивания.</summary>
public static class NetworkTest
{
    public const string DefaultTarget = "1.1.1.1";
    public const string DefaultLoadUrl = "https://speed.cloudflare.com/__down?bytes=50000000";
    private const int Streams = 4;
    private const int BytesPerStream = 50_000_000; // ~200 МБ за весь тест, а не на каждый поток
    private const int IntervalMs = 200;

    public static async Task<NetworkQuality> RunAsync(string target = DefaultTarget, string? loadUrl = DefaultLoadUrl,
        int pings = 30, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pings);
        using var http = new HttpClient();
        return await RunAsync(target, loadUrl, pings, ct, http,
            static (address, count, token) => PingProbe.RunAsync(address, count, IntervalMs, 1000, token), Task.Delay,
            IcmpRouteScope.ReadPreferredIpv4);
    }

    internal static async Task<NetworkQuality> RunAsync(string target, string? loadUrl, int pings, CancellationToken ct,
        HttpClient http, Func<string, int, CancellationToken, Task<PingProbe.Series>> ping,
        Func<int, CancellationToken, Task> delay, Func<string,IcmpRouteStamp?> readRoute)
    {
        // Обе серии завершаются до начала скачивания; шлюз только по маршруту цели.
        var pair = await IcmpRouteScope.MeasurePairAsync(target,pings,ct,ping,readRoute);
        var idle = pair.Target;
        var local = pair.Gateway;
        var gateway = pair.GatewayAddress;
        ct.ThrowIfCancellationRequested();
        if (Summarize(idle, pings) is not { } baseline || baseline.Jitter is not { } jitter)
            throw new InvalidOperationException("Для замера пинга и джиттера в простое нужны как минимум два корректных ответа ICMP от выбранного адреса.");

        var q = new NetworkQuality
        {
            Target = target,
            IdlePingMs = baseline.Mean,
            IdleJitterMs = jitter,
            IdleMaxPingMs = idle.Max,
            PacketLossPercent = idle.LossPercent,
        };
        if (local is not null && Summarize(local, pings) is { } router)
        {
            q.Gateway = gateway;
            q.GatewayPingMs = router.Mean;
            q.GatewayJitterMs = router.Jitter;
            q.GatewayLossPercent = local.LossPercent;
        }
        var disposition = IcmpLoadDisposition.NotRequested;
        if (loadUrl is not null)
        {
            var route = pair.Bracket.TargetCoverage;
            if (route == IcmpRouteCoverage.SampledStable) route = pair.Bracket.CheckTargetNow(target,readRoute);
            if (route != IcmpRouteCoverage.SampledStable)
                disposition = route == IcmpRouteCoverage.Changed ? IcmpLoadDisposition.RouteChanged : IcmpLoadDisposition.RouteUnavailable;
            else if (!EnoughReplies(idle.Ok.Count,pings)) disposition = IcmpLoadDisposition.InsufficientReplies;
            else
            {
                // No further route probes when a mismatch was observed. Local preferred route
                // checks bracket each accepted RTT; the HTTP transfer path itself is not attested.
                bool SameRoute()
                {
                    if (route != IcmpRouteCoverage.SampledStable) return false;
                    route = pair.Bracket.CheckTargetNow(target,readRoute);
                    return route == IcmpRouteCoverage.SampledStable;
                }
                q.LoadedPingMs = await MeasureLoadedAsync(loadUrl,pings,ct,http,() => ping(target,1,ct),delay,SameRoute);
                if (!SameRoute()) q.LoadedPingMs = null;
                disposition = route == IcmpRouteCoverage.Changed ? IcmpLoadDisposition.RouteChanged :
                    route == IcmpRouteCoverage.Unavailable ? IcmpLoadDisposition.RouteUnavailable :
                    q.LoadedPingMs is not null ? IcmpLoadDisposition.Measured : IcmpLoadDisposition.TransferOrReplyUnavailable;
            }
        }
        ct.ThrowIfCancellationRequested();
        IcmpRouteScope.Attach(q,pair.Bracket,disposition);
        return q;
    }

    private static bool Valid(PingProbe.Series series, int count) =>
        count > 0 && series is { Ok: not null, Lost: >= 0 } && series.Lost == count - series.Ok.Count &&
        series.Ok.All(rtt => double.IsFinite(rtt) && rtt >= 0);

    private static (double Mean, double? Jitter)? Summarize(PingProbe.Series series, int count)
    {
        if (!Valid(series, count) || series.Average is not { } mean || !double.IsFinite(mean)) return null;
        // Один успешный ответ даёт время, но не разницу между ответами.
        double? jitter = series.Ok.Count > 1 ? series.Jitter : null;
        if (jitter is { } j && !double.IsFinite(j)) return null;
        return (mean, jitter);
    }

    // Одна удачная попытка или ответы лишь на меньшую часть запросов — не основание сравнивать средние.
    private static bool EnoughReplies(int ok, int sent) => ok >= 3 && ok > sent / 2;

    private static async Task<double?> MeasureLoadedAsync(string url, int pings, CancellationToken ct,
        HttpClient http, Func<Task<PingProbe.Series>> ping, Func<int, CancellationToken, Task> delay, Func<bool> sameRoute)
    {
        ct.ThrowIfCancellationRequested();
        if (!sameRoute()) return null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        long bytes = 0;
        var load = Task.WhenAll(Enumerable.Range(0, Streams)
            .Select(_ => DownloadAsync(http, url, n => Interlocked.Add(ref bytes, n), stop.Token)));
        try
        {
            // Ждём начала передачи, а не только HTTP-заголовков. На быстром канале файл может закончиться за секунду.
            for (int i = 0; i < 8 && !load.IsCompleted; i++)
            {
                await delay(250, ct);
                if (!sameRoute()) return null;
                if (Interlocked.Read(ref bytes) > 0) break;
            }
            if (Interlocked.Read(ref bytes) == 0) return null;

            var replies = new List<double>();
            int sent = 0;
            while (sent < pings && !load.IsCompleted)
            {
                if (!sameRoute()) return null;
                long before = Interlocked.Read(ref bytes);
                var sample = await ping();
                await delay(IntervalMs, ct);
                if (!sameRoute()) return null;
                // Учитываем только целые интервалы с передачей тела ответа, без паузы или хвоста после загрузки.
                // 1 КиБ за интервал отсекает единичные байты, но не доказывает насыщение канала.
                if (load.IsCompleted || Interlocked.Read(ref bytes) - before < 1024) break;
                if (!Valid(sample, 1)) return null;
                sent++;
                replies.AddRange(sample.Ok);
            }
            if (!EnoughReplies(replies.Count, sent)) return null;
            double mean = replies.Average();
            return double.IsFinite(mean) ? mean : null;
        }
        finally
        {
            stop.Cancel();
            await load;
        }
    }

    private static async Task DownloadAsync(HttpClient http, string url, Action<int> received, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) return;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[1 << 16];
            int remaining = BytesPerStream;
            while (remaining > 0)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), ct);
                if (n == 0) return;
                received(n);
                remaining -= n;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            // Сбой одного потока не отменяет замер в простое. Отмену всего теста проверяет вызывающий код.
        }
    }

    /// <summary>Джиттер — среднее абсолютное изменение между соседними пингами (RFC 3550 в упрощённом виде).</summary>
    public static double Jitter(IReadOnlyList<double> rtts) => PingProbe.Jitter(rtts);
}
