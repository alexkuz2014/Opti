using Opti.Workflow.Monitoring;

namespace Opti.Workflow.Reports;

/// <summary>Compact local security findings. A provider detection and an idle-load clue are separate evidence.</summary>
public static class BrainSecurityResolution
{
    public static bool MatchesWindow(SecurityEvidenceReceipt? receipt, MonitoringResult window, DateTimeOffset now) =>
        receipt is not null && !window.Cancelled && window.EndedUtc <= receipt.ReadThroughUtc &&
        receipt.ReadThroughUtc <= now && now - window.EndedUtc <= TimeSpan.FromMinutes(2) &&
        receipt.ReadThroughUtc - window.EndedUtc <= TimeSpan.FromMinutes(2);

    public static PracticalResolutionCard? Project(SecurityEvidenceReceipt? receipt, MonitoringResult window, DateTimeOffset now)
    {
        if (!MatchesWindow(receipt, window, now) || receipt is null) return null;
        receipt = Normalize(receipt);
        var defender = receipt.Defender;
        var events = receipt.DefenderEvents24h;
        var center = receipt.SecurityCenter;
        if (defender is { ActiveTypes: > 0 and <= 256, Coverage: SecurityEvidenceCoverage.Complete or SecurityEvidenceCoverage.Partial })
            return new("Проверить находки Defender", $"На момент проверки Defender сообщил об активных типах угроз: {defender.ActiveTypes}{(defender.Coverage==SecurityEvidenceCoverage.Partial?" (неполное чтение)":"")}. Это данные антивируса, не вывод из загрузки ПК.",
                "Откройте «Безопасность Windows» → «Журнал защиты».", "Проверьте статус каждой находки.", "Opti не удалял файлы и не запускал сканирование.");
        if (events is { ActionFailureRecords: > 0 and <= 128, Coverage: SecurityEvidenceCoverage.CompleteRetained or SecurityEvidenceCoverage.Partial or SecurityEvidenceCoverage.LimitReached })
            return new("Проверить журнал защиты", $"За 24 ч получено записей об ошибках действий Defender: {events.ActionFailureRecords}{LowerBound(events.Coverage)}.",
                "Откройте «Безопасность Windows» → «Журнал защиты».", "Уточните состояние находок; запись не подтверждает активную угрозу сейчас.", "Opti только прочитал сводку.");
        if (events is { DetectionRecords: > 0 and <= 128, Coverage: SecurityEvidenceCoverage.CompleteRetained or SecurityEvidenceCoverage.Partial or SecurityEvidenceCoverage.LimitReached })
            return new("Недавние находки Defender", $"За 24 ч получено записей обнаружения: {events.DetectionRecords}{LowerBound(events.Coverage)}. Это число записей, не уникальных угроз.",
                "Проверьте «Журнал защиты» Windows.", "Историческое обнаружение не означает активное заражение.", "Оптимизация не меняла защиту.");
        if (center is { Coverage: SecurityEvidenceCoverage.Complete, Health: SecurityCenterAntivirusHealth.Poor or SecurityCenterAntivirusHealth.NotMonitored or SecurityCenterAntivirusHealth.Snoozed })
            return new("Проверить состояние защиты", $"Центр безопасности Windows: {Health(center.Health)}.",
                "Откройте «Безопасность Windows» и проверьте используемый антивирус.", "Статус защиты сам по себе не подтверждает заражение.", "Настройки защиты сохранены.");
        return null;
    }

    public static IEnumerable<string> DetailLines(SecurityEvidenceReceipt? receipt, MonitoringResult window, DateTimeOffset now)
    {
        if (!MatchesWindow(receipt, window, now) || receipt is null) yield break;
        receipt = Normalize(receipt);
        yield return $"Сводка прочитана около {receipt.ReadThroughUtc.ToUniversalTime():dd.MM.yyyy HH:mm:ss} UTC; это не текущее состояние при позднем просмотре.";
        if (receipt.SecurityCenter is { Coverage: SecurityEvidenceCoverage.Complete, Health: { } health } && Enum.IsDefined(health))
            yield return $"Центр безопасности Windows: {Health(health)}.";
        else yield return "Центр безопасности Windows: данные недоступны.";
        if (receipt.Defender is { ActiveTypes: >= 0 and <= 256, Coverage: SecurityEvidenceCoverage.Complete or SecurityEvidenceCoverage.Partial } d)
            yield return $"Defender: активных типов угроз по данным провайдера — {d.ActiveTypes}{(d.Coverage==SecurityEvidenceCoverage.Partial?" (неполное чтение)":"")}. Отсутствие находок не гарантирует безопасность.";
        else yield return "Defender: текущее число активных типов угроз неизвестно.";
        if (receipt.DefenderEvents24h is { Coverage: SecurityEvidenceCoverage.CompleteRetained or SecurityEvidenceCoverage.Partial or SecurityEvidenceCoverage.LimitReached } e)
        {
            static string Count(int? n) => n is >= 0 and <= 128 ? n.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "неизвестно";
            yield return $"Сохранённые события Defender, 24 ч: обнаружения {Count(e.DetectionRecords)}, действия {Count(e.ActionRecords)}, ошибки действий {Count(e.ActionFailureRecords)}{LowerBound(e.Coverage)}. Действие не равно успешному удалению угрозы.";
        }
        else yield return "События Defender за 24 ч: данные недоступны.";
        yield return "Это отдельная сводка; совпадение с нагрузкой ПК не доказывает её причину.";
    }

    internal static SecurityEvidenceReceipt Normalize(SecurityEvidenceReceipt receipt)
    {
        static SecurityEvidenceCoverage Coverage(SecurityEvidenceCoverage value) => Enum.IsDefined(value) ? value : SecurityEvidenceCoverage.Unavailable;
        var c = receipt.SecurityCenter;
        var center = c is { Coverage: SecurityEvidenceCoverage.Complete, Health: { } h } && Enum.IsDefined(h)
            ? c : new SecurityCenterEvidence(c is null || c.Coverage == SecurityEvidenceCoverage.Complete ? SecurityEvidenceCoverage.Unavailable : Coverage(c.Coverage), null);
        var d = receipt.Defender;
        var defender = d is { Coverage: SecurityEvidenceCoverage.Complete or SecurityEvidenceCoverage.Partial }
            ? d with { ActiveTypes = d.ActiveTypes is >= 0 and <= 256 ? d.ActiveTypes : null }
            : new DefenderCurrentEvidence(d is null ? SecurityEvidenceCoverage.Unavailable : Coverage(d.Coverage), null, null, null);
        if (defender.Coverage == SecurityEvidenceCoverage.Complete && (defender.Antivirus is null || defender.RealTime is null || defender.ActiveTypes is null))
            defender = defender with { Coverage = SecurityEvidenceCoverage.Partial };
        if (defender.Coverage == SecurityEvidenceCoverage.Partial && defender.Antivirus is null && defender.RealTime is null && defender.ActiveTypes is null)
            defender = defender with { Coverage = SecurityEvidenceCoverage.Unavailable };
        if (defender.Coverage == SecurityEvidenceCoverage.Partial && defender.ActiveTypes == 0)
            defender = defender with { ActiveTypes = null };
        var e = receipt.DefenderEvents24h;
        var coverage = e is null ? SecurityEvidenceCoverage.Unavailable : Coverage(e.Coverage);
        static bool Valid(int? n) => n is >= 0 and <= 128;
        if (coverage == SecurityEvidenceCoverage.CompleteRetained && e is not null &&
            (!Valid(e.DetectionRecords) || !Valid(e.ActionRecords) || !Valid(e.ActionFailureRecords))) coverage = SecurityEvidenceCoverage.Partial;
        int? Count(int? n) => Valid(n) && (coverage == SecurityEvidenceCoverage.CompleteRetained || n > 0) ? n : null;
        var events = e is not null && coverage is SecurityEvidenceCoverage.CompleteRetained or SecurityEvidenceCoverage.Partial or SecurityEvidenceCoverage.LimitReached
            ? new DefenderEventEvidence(coverage, Count(e.DetectionRecords), Count(e.ActionRecords), Count(e.ActionFailureRecords))
            : new DefenderEventEvidence(coverage, null, null, null);
        if ((events.DetectionRecords ?? 0) + (events.ActionRecords ?? 0) + (events.ActionFailureRecords ?? 0) > 128)
            events = new(SecurityEvidenceCoverage.Failed, null, null, null);
        return receipt with { SecurityCenter = center, Defender = defender, DefenderEvents24h = events };
    }

    private static string LowerBound(SecurityEvidenceCoverage coverage) => coverage == SecurityEvidenceCoverage.CompleteRetained ? "" : " (неполное чтение)";
    private static string Health(SecurityCenterAntivirusHealth? health) => health switch
    {
        SecurityCenterAntivirusHealth.Good => "состояние хорошее",
        SecurityCenterAntivirusHealth.NotMonitored => "состояние не отслеживается",
        SecurityCenterAntivirusHealth.Poor => "требуется проверка",
        SecurityCenterAntivirusHealth.Snoozed => "защита отложена",
        _ => "неизвестно",
    };
}
