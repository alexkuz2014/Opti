using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using System.Runtime.Versioning;
using Opti.Core.Network;
using Opti.Core.Profile;
using Opti.Native;

namespace Opti.Analysis.Collectors;

/// <summary>
/// Для каждого игрового сервиса: отвечает ли DNS (системный и публичный 1.1.1.1, через Resolve-DnsName) и открывается ли порт
/// (TCP, как Test-NetConnection -Port). Только диагностика; системный результат может включать уже закэшированный ответ.
/// </summary>
public sealed class ServiceReachabilityCollector(
    Func<string, TimeSpan?, CancellationToken, ProcessResult> runPowerShell,
    Func<string, int, CancellationToken, Task> connect) : ICollector
{
    [SupportedOSPlatform("windows")]
    public ServiceReachabilityCollector() : this(ProcessRunner.Instance.RunPowerShell, ConnectAsync) { }

    public string Name => "Доступность сервисов";

    // Если сам командлет недоступен или не отработал, это не отрицательный ответ DNS.
    private static string Script => "$out = foreach ($h in @(" + string.Join(",", ServiceTargets.All.Select(t => ProcessRunner.PsQuote(t.Host))) + ")) {" +
        " $r = [ordered]@{ Host=$h; SysOk=$null; SysMs=0; PubOk=$null; PubMs=0 };" +
        " try { $sw=[Diagnostics.Stopwatch]::StartNew(); $x = Resolve-DnsName $h -DnsOnly -Type A -ErrorAction Stop; $sw.Stop(); $r.SysOk=[bool]$x; $r.SysMs=[int]$sw.ElapsedMilliseconds }" +
        " catch { if ($_.FullyQualifiedErrorId -match '^(DNS_|ERROR_TIMEOUT)') { $r.SysOk=$false } }" +
        " try { $sw=[Diagnostics.Stopwatch]::StartNew(); $x = Resolve-DnsName $h -DnsOnly -Type A -Server 1.1.1.1 -ErrorAction Stop; $sw.Stop(); $r.PubOk=[bool]$x; $r.PubMs=[int]$sw.ElapsedMilliseconds }" +
        " catch { if ($_.FullyQualifiedErrorId -match '^(DNS_|ERROR_TIMEOUT)') { $r.PubOk=$false } }" +
        " [pscustomobject]$r }; @($out) | ConvertTo-Json -Compress";

    public void Collect(SystemProfile p) => Collect(p, CancellationToken.None);

    public void Collect(SystemProfile p, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var result = runPowerShell(Script, TimeSpan.FromSeconds(60), ct);
            ct.ThrowIfCancellationRequested();
            if (!result.Ok) throw new InvalidDataException($"Нет данных DNS: код выхода PowerShell {result.ExitCode}.");

            // Адреса и порты задаёт только каталог, а не вывод процесса. Неоднозначные записи пропускаем.
            var byHost = ParseDns(result.StdOut).ToLookup(c => c.Host, StringComparer.OrdinalIgnoreCase);
            var checks = new List<ServiceCheck>();
            foreach (var t in ServiceTargets.All)
            {
                var rows = byHost[t.Host];
                if (rows.Count() != 1) continue;
                var c = rows.Single();
                c.Host = t.Host;
                c.Name = t.Name;
                c.Port = t.Port;
                c.IsControl = t.Host == ServiceTargets.All[0].Host;
                checks.Add(c);
            }

            // ServiceCheck хранит bool, а не bool?. Без замера не подставляем выдуманные true или false.
            if (checks.Count == 0 || !checks[0].IsControl)
                throw new InvalidDataException("Нет данных DNS для контрольного сервиса. Доступность сервисов не оценивалась.");

            Task.WhenAll(checks.Select(c => ProbeTcpAsync(c, ct))).GetAwaiter().GetResult();
            ct.ThrowIfCancellationRequested();
            if (checks.Count < ServiceTargets.All.Count)
                p.CollectorErrors.Add($"DNS: доступны результаты для {checks.Count} из {ServiceTargets.All.Count} сервисов. Остальные не оценивались.");
            p.NetSettings.Services = checks;
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            p.NetSettings.Services = [];
            p.CollectorErrors.Add($"{Name}: {ex.Message}");
        }
    }

    private static async Task ConnectAsync(string host, int port, CancellationToken ct)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host, port, ct).ConfigureAwait(false);
    }

    private async Task ProbeTcpAsync(ServiceCheck c, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var sw = Stopwatch.StartNew();
            await connect(c.Host, c.Port, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            c.TcpOk = true;
            c.TcpMs = (int)sw.ElapsedMilliseconds;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested(); // истёк срок подключения, а не отменена вся проверка
        }
        catch (SocketException) { /* соединение не установлено */ }
    }

    /// <summary>Разбор вывода скрипта (объект или массив объектов); вынесен отдельно ради проверки без Windows.</summary>
    public static List<ServiceCheck> ParseDns(string json)
    {
        var list = new List<ServiceCheck>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        try
        {
            using var doc = JsonDocument.Parse(json.Trim());
            var items = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToList() : new() { doc.RootElement };
            foreach (var e in items)
            {
                if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("Host", out var h)
                    || h.ValueKind != JsonValueKind.String || h.GetString() is not { Length: > 0 } host
                    || !TrySample(e, "Sys", out var sysOk, out var sysMs)
                    || !TrySample(e, "Pub", out var pubOk, out var pubMs)) continue;
                list.Add(new ServiceCheck { Host = host, SystemDnsOk = sysOk, SystemDnsMs = sysMs, PublicDnsOk = pubOk, PublicDnsMs = pubMs });
            }
        }
        catch (JsonException) { /* вывода нет — DNS не оцениваем */ }
        return list;
    }

    private static bool TrySample(JsonElement row, string prefix, out bool ok, out int ms)
    {
        ok = false;
        ms = 0;
        if (!row.TryGetProperty(prefix + "Ok", out var flag) || flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !row.TryGetProperty(prefix + "Ms", out var elapsed) || elapsed.ValueKind != JsonValueKind.Number
            || !elapsed.TryGetInt32(out ms) || ms < 0) return false;
        ok = flag.GetBoolean();
        return true;
    }
}
