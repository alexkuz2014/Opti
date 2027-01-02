using System.Globalization;
using System.Management;
using System.Runtime.Versioning;
using Opti.Core.Software;

namespace Opti.Analysis.Collectors;

/// <summary>
/// Только агрегаты из локального провайдера Defender. ActiveTypes — разные ThreatID, а не файлы.
/// RecentTypes — пересечение с записями за неделю, не состояние защиты в прошлом.
/// null означает «неизвестно». Brain использует только отдельный маршрут текущих агрегатов без истории.
/// </summary>
public sealed record DefenderEvidence(DateOnly Through, bool? Antivirus, bool? RealTime,
    int? ActiveTypes, int? RecentTypes)
{
    private static readonly OwnedReadDrainGate ReadGate = new();
    /// <summary>Actual native-worker lifetime, including a late WMI return after caller timeout.</summary>
    public static bool CurrentReadInFlight => !ReadGate.IsIdle;
    /// <summary>Observe actual worker exit; no WMI read or authority to start a new one.</summary>
    public static Task WaitForCurrentReadDrainAsync() => ReadGate.WaitUntilIdleAsync();
    private const int MaxThreats = 256, MaxDetections = 1024;

    [SupportedOSPlatform("windows")]
    public static async Task<DefenderEvidence?> ReadWindowsAsync(DateOnly through)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        return await ReadBoundedAsync(ct => Inspect(through, TimeProvider.System,
            () => Query("SELECT AntivirusEnabled, RealTimeProtectionEnabled FROM MSFT_MpComputerStatus",
                row => (row["AntivirusEnabled"] as bool?, row["RealTimeProtectionEnabled"] as bool?), ct),
            () => Query("SELECT ThreatID, IsActive FROM MSFT_MpThreat",
                row => (row["ThreatID"] as long?, row["IsActive"] as bool?), ct),
            () => Query("SELECT ThreatID, InitialDetectionTime FROM MSFT_MpThreatDetection",
                row => (row["ThreatID"] as long?, row["InitialDetectionTime"] as string), ct)),
            limit.Token).ConfigureAwait(false);
    }

    /// <summary>Только текущие агрегаты, без истории обнаружений; общая блокировка WMI с предыдущим маршрутом.</summary>
    [SupportedOSPlatform("windows")]
    public static async Task<DefenderEvidence?> ReadCurrentWindowsAsync(CancellationToken cancellationToken = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        var through = DateOnly.FromDateTime(TimeProvider.System.GetLocalNow().Date);
        return await ReadBoundedAsync(ct => Inspect(through, TimeProvider.System,
            () => Query("SELECT AntivirusEnabled, RealTimeProtectionEnabled FROM MSFT_MpComputerStatus",
                row => (row["AntivirusEnabled"] as bool?, row["RealTimeProtectionEnabled"] as bool?), ct),
            () => Query("SELECT ThreatID, IsActive FROM MSFT_MpThreat",
                row => (row["ThreatID"] as long?, row["IsActive"] as bool?), ct),
            () => [], includeHistory: false), limit.Token).ConfigureAwait(false);
    }

    // Таймаут перечислителя WMI не покрывает зависание при подключении. После таймаута
    // перестаём ждать, но не начинаем новый сбор, пока предыдущий поток не вернулся.
    internal static async Task<DefenderEvidence?> ReadBoundedAsync(
        Func<CancellationToken, DefenderEvidence?> read, CancellationToken token)
    {
        var lease = ReadGate.TryAcquire();
        if (lease is null) return null;
        Task<DefenderEvidence?> pending;
        try
        {
            pending = Task.Run(() =>
            {
                try { return token.IsCancellationRequested ? null : read(token); }
                catch { return null; } // Не записываем в журнал исключения провайдера.
                finally { lease.Release(); }
            });
        }
        catch { lease.Release(); return null; }
        try { return await pending.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return null; }
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<T> Query<T>(string query, Func<ManagementBaseObject, T> project, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var search = new ManagementObjectSearcher(@"root\Microsoft\Windows\Defender", query,
            new System.Management.EnumerationOptions
            {
                Timeout = TimeSpan.FromSeconds(2), ReturnImmediately = true, Rewindable = false, BlockSize = 16
            });
        using var results = search.Get();
        ct.ThrowIfCancellationRequested();
        foreach (ManagementBaseObject row in results)
        {
            using (row)
            {
                ct.ThrowIfCancellationRequested();
                yield return project(row);
                ct.ThrowIfCancellationRequested();
            }
        }
    }

    internal static DefenderEvidence? Inspect(DateOnly through, TimeProvider clock,
        Func<IEnumerable<(bool? Antivirus, bool? RealTime)>> status,
        Func<IEnumerable<(long? Id, bool? Active)>> threats,
        Func<IEnumerable<(long? Id, string? Time)>> detections, bool includeHistory = true)
    {
        if (!RecentSoftwareInventory.ValidDay(through, DateOnly.FromDateTime(clock.GetLocalNow().Date))) return null;
        var result = new DefenderEvidence(through, null, null, null, null);
        try
        {
            var flags = status().Single();
            result = result with { Antivirus = flags.Antivirus, RealTime = flags.RealTime };
        }
        catch { /* Список угроз может быть доступен независимо от состояния защиты. */ }

        var active = new HashSet<long>();
        try
        {
            var states = new Dictionary<long, bool>();
            int count = 0;
            foreach (var (id, value) in threats())
            {
                if (++count > MaxThreats || id is not > 0 || value is null) return result;
                if (states.TryGetValue(id.Value, out bool seen) && seen != value.Value) return result;
                states[id.Value] = value.Value;
                if (value.Value) active.Add(id.Value);
            }
            result = result with { ActiveTypes = active.Count };
        }
        catch { return result; }
        if (active.Count == 0 || !includeHistory) return result;

        try
        {
            int count = 0;
            var recent = new HashSet<long>();
            foreach (var (id, text) in detections())
            {
                if (++count > MaxDetections || id is not > 0) return result;
                if (!active.Contains(id.Value)) continue;
                if (DetectionTime(text) is not { } at || at > clock.GetUtcNow()) return result;
                var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, clock.LocalTimeZone).Date);
                if (day >= through.AddDays(-6) && day <= through) recent.Add(id.Value);
            }
            return result with { RecentTypes = recent.Count };
        }
        catch { return result; }
    }

    // Дата CIM/DMTF с явным смещением в минутах. Не угадываем дату при '*' или пропусках.
    private static DateTimeOffset? DetectionTime(string? text)
    {
        if (text is not { Length: 25 } || text[21] is not ('+' or '-') ||
            !DateTime.TryParseExact(text.AsSpan(0, 21), "yyyyMMddHHmmss.ffffff", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time) ||
            !int.TryParse(text.AsSpan(22), NumberStyles.None, CultureInfo.InvariantCulture, out var offset) ||
            offset > 14 * 60) return null;
        return new DateTimeOffset(time, TimeSpan.FromMinutes(text[21] == '-' ? -offset : offset));
    }
}
