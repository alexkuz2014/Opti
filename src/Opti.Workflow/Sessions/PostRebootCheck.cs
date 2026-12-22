using System.Runtime.Versioning;
using Opti.Core.Fixes;

namespace Opti.Workflow.Sessions;

/// <summary>Time по умолчанию означает неизвестное время. Такое событие не доказывает сбой после применения.</summary>
public sealed record CrashEvent(DateTimeOffset Time, int EventId, string Source, string Description);

public interface ICrashEventSource
{
    /// <summary>Аварийные события системы (BSOD, внезапное выключение) после указанного момента.</summary>
    IReadOnlyList<CrashEvent> Since(DateTimeOffset time);
}

public sealed class PostRebootReport
{
    public DateTimeOffset CheckedAt { get; set; } = DateTimeOffset.Now;
    public int Verified { get; set; }
    public List<string> NotApplied { get; set; } = new();
    public List<string> ReadErrors { get; set; } = new();
    public List<CrashEvent> Crashes { get; set; } = new();
    public bool Healthy => NotApplied.Count == 0 && ReadErrors.Count == 0 && Crashes.Count == 0;
    /// <summary>Рекомендуется предложить откат (были сбои системы).</summary>
    public bool SuggestRollback => Crashes.Count > 0;
}

/// <summary>
/// Самопроверка после перезагрузки: действительно ли применилось каждое изменение сессии
/// и не было ли после применения синих экранов / внезапных выключений.
/// </summary>
public sealed class PostRebootCheck
{
    private readonly IBackendRegistry _backends;
    private readonly IChangeJournal _journal;
    private readonly ICrashEventSource? _crashes;

    public PostRebootCheck(IBackendRegistry backends, IChangeJournal journal, ICrashEventSource? crashes)
    {
        _backends = backends;
        _journal = journal;
        _crashes = crashes;
    }

    public PostRebootReport Run(string sessionId, DateTimeOffset appliedAt)
    {
        var report = new PostRebootReport();
        IReadOnlyList<ChangeRecord> records;
        try { records = _journal.GetAll(); }
        catch (Exception ex)
        {
            // Недоступный журнал не равнозначен отсутствию изменений. Системные сбои проверяем независимо.
            report.ReadErrors.Add("Журнал изменений: " + ex.Message);
            records = [];
        }
        var active = records.Where(r => r.SessionId == sessionId && !r.RolledBack);
        // Для каждой настройки проверяем последнее значение, записанное сессией
        foreach (var rec in active.GroupBy(r => (r.Type, r.Target.ToLowerInvariant())).Select(g => g.OrderBy(r => r.Id).Last()))
        {
            try
            {
                var backend = _backends.Get(rec.Type);
                if (backend.IsCurrent(rec.Target, rec.After)) report.Verified++;
                else report.NotApplied.Add($"{rec.FixId}: {rec.Type} {rec.Target} — состояние отличается от записанного.");
            }
            catch (Exception ex) { report.ReadErrors.Add($"{rec.FixId}: {rec.Target}: {ex.Message}"); }
        }
        if (_crashes is not null)
        {
            try { ReadCrashWindow(_crashes, appliedAt, report); }
            catch (Exception ex) { report.ReadErrors.Add("Журнал событий: " + ex.Message); }
        }
        return report;
    }

    private static void ReadCrashWindow(ICrashEventSource source, DateTimeOffset appliedAt, PostRebootReport report)
    {
        // Не запрашиваем весь журнал от начала времён при повреждённой дате в файле сессии.
        if (appliedAt == default || appliedAt > DateTimeOffset.Now)
        {
            report.ReadErrors.Add("Журнал событий: время применения неизвестно или находится в будущем.");
            return;
        }

        var events = source.Since(appliedAt);
        report.CheckedAt = DateTimeOffset.Now;
        if (report.CheckedAt < appliedAt)
        {
            report.ReadErrors.Add("Журнал событий: время проверки оказалось раньше времени применения.");
            return;
        }

        // Запрос Windows округляет нижнюю границу вниз до миллисекунды. Сверяем сами моменты,
        // включая смещения часовых поясов. Не приписываем сессии старый сбой из той же миллисекунды.
        int uncertain = 0;
        foreach (var crash in events)
        {
            if (crash.Time == default || crash.Time == appliedAt || crash.Time > report.CheckedAt) uncertain++;
            else if (crash.Time > appliedAt) report.Crashes.Add(crash);
        }
        if (uncertain > 0)
            report.ReadErrors.Add($"Журнал событий: для части записей неясно, относятся ли они к периоду после применения. Неоднозначных записей: {uncertain}.");
    }
}

/// <summary>Журнал «Система»: 41 (Kernel-Power, внезапная перезагрузка), 1001 (BugCheck — синий экран), 6008 (неожиданное выключение).</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsCrashEventSource : ICrashEventSource
{
    public IReadOnlyList<CrashEvent> Since(DateTimeOffset time)
    {
        var since = time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
        var query = new System.Diagnostics.Eventing.Reader.EventLogQuery("System", System.Diagnostics.Eventing.Reader.PathType.LogName,
            $"*[System[(EventID=41 or EventID=1001 or EventID=6008) and TimeCreated[@SystemTime>='{since}']]]");
        var list = new List<CrashEvent>();
        using var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(query);
        for (var e = reader.ReadEvent(); e is not null; e = reader.ReadEvent())
        {
            using (e)
            {
                // 1001 пишут и другие источники (Windows Error Reporting) — берём только BugCheck
                if (e.Id == 1001 && !string.Equals(e.ProviderName, "Microsoft-Windows-WER-SystemErrorReporting", StringComparison.OrdinalIgnoreCase)
                                 && !string.Equals(e.ProviderName, "BugCheck", StringComparison.OrdinalIgnoreCase)) continue;
                string desc;
                try { desc = e.FormatDescription() ?? ""; } catch { desc = ""; }
                // Не подменяем неизвестное время текущим: иначе это будет ложный повод для отката.
                DateTimeOffset stamp = e.TimeCreated is { } timeCreated && timeCreated != default ? new DateTimeOffset(timeCreated) : default;
                list.Add(new CrashEvent(stamp, e.Id, e.ProviderName ?? "", desc.Length > 300 ? desc[..300] : desc));
            }
        }
        return list;
    }
}
