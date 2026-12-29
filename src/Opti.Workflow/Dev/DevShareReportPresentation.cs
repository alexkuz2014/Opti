namespace Opti.Workflow.Dev;

/// <summary>Local display only: the exact writer receipt, never folder contents or raw exceptions.
/// A prepared preview is not a confirmed file, and a past receipt is not a fresh folder inspection.</summary>
public sealed record DevShareReportPresentation(string Headline, string Detail, string PreviewLabel)
{
    public static DevShareReportPresentation From(DevShareReportSaveResult? receipt, bool hasPreview)
    {
        var headline = receipt?.Status switch
        {
            DevShareReportSaveStatus.Saved => "Последний снимок сохранён",
            DevShareReportSaveStatus.CapacityReached => $"Все {DevShareReportFile.MaximumSnapshots} мест для снимков заняты",
            DevShareReportSaveStatus.Incomplete => "Сохранение не подтверждено",
            DevShareReportSaveStatus.Cancelled => "Сохранение отменено",
            DevShareReportSaveStatus.InvalidReport => "Отчёт не подготовлен",
            DevShareReportSaveStatus.Ready => "Снимок подготовлен, но не сохранён",
            DevShareReportSaveStatus.InvalidDestination or DevShareReportSaveStatus.Failed => "Снимок не сохранён",
            _ => "Нет подтверждения сохранения отчёта",
        };
        var detail = receipt?.Status switch
        {
            DevShareReportSaveStatus.Saved when receipt.SnapshotFileName is { } name =>
                $"Файл {name} был записан в Opti.Dev-report. Откройте папку, чтобы проверить файл перед передачей.",
            DevShareReportSaveStatus.Saved => "Снимок был записан в Opti.Dev-report. Проверьте файл перед передачей.",
            DevShareReportSaveStatus.CapacityReached =>
                "Сохраните нужные проверенные снимки отдельно и освободите места вручную. Opti ничего не удаляет автоматически.",
            null => "Сведения о сохранении недоступны. Opti не использует другую папку.",
            _ => receipt?.SafeMessage ?? "Сведения о сохранении недоступны.",
        };
        var preview = !hasPreview ? "Подготовленного снимка нет. Просмотр не запускает сбор."
            : receipt?.Saved == true ? "Содержимое последнего сохранённого снимка на момент открытия"
            : "Подготовленный JSON — сохранение не подтверждено";
        return new(headline, detail, preview);
    }
}
