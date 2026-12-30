using System.Net;
using System.Text;
using Opti.Fixes.Services;

namespace Opti.Workflow.Reports;

// Renders only the immutable, accepted projection, not raw ApplyReport, catalog IDs,
// journal targets, errors or values. Fixed names are supplied by the accepted projection.
internal static class TechnicalPassportNamedActionsHtml
{
    internal const int MaximumUtf8Bytes = 8 * 1024;
    private const string Unavailable = "<p class=\"note\">Названия действий из отчёта применения не подтверждены.</p>";

    internal static string Render(MonitoringPostActionReport? report)
    {
        if (report is not { ApplyState: ReportReceiptState.Accepted, Actions: { } counts } ||
            (report.NamedActions.Count == 0 && report.OmittedNamedActionRows == 0)) return "";
        if (report.NamedActions.Count > MonitoringPostActionReport.MaximumNamedActionRows ||
            report.OmittedNamedActionRows < 0 ||
            (long)report.NamedActions.Count + report.OmittedNamedActionRows != counts.ReviewedFixes) return Unavailable;
        var html = new StringBuilder(4096);
        html.Append("<h4>Действия по названиям на момент применения</h4><p>Это записи прежнего отчёта, не текущие настройки после отката и не доказательство прироста FPS.</p><ul>");
        foreach (var row in report.NamedActions)
        {
            if (row.Title.Length is < 1 or > 48 || row.Title.Any(char.IsControl) ||
                !Enum.IsDefined(row.Outcome) || row.ChangeRecords is < 0 or > 4096 ||
                row.UnverifiedRecords < 0 || row.UnverifiedRecords > row.ChangeRecords ||
                row.CompensationIncomplete && row.Outcome != FixOutcome.Failed) return Unavailable;
            string outcome = row.Outcome switch
            {
                FixOutcome.Applied => "Подтверждено при применении",
                FixOutcome.NothingToChange => "Без записи новых значений",
                FixOutcome.Skipped => "Пропущено",
                FixOutcome.Unverified => "Не подтверждено повторным чтением",
                _ => "Ошибка применения"
            };
            html.Append("<li><strong>").Append(WebUtility.HtmlEncode(row.Title)).Append("</strong>: ")
                .Append(outcome).Append("; записей ").Append(row.ChangeRecords)
                .Append(", не подтверждено ").Append(row.UnverifiedRecords);
            if (row.CompensationIncomplete) html.Append("; восстановление не завершено");
            html.Append(".</li>");
        }
        html.Append("</ul>");
        if (report.OmittedNamedActionRows > 0)
            html.Append("<p>Дополнительных строк в сводке применения: ").Append(report.OmittedNamedActionRows)
                .Append(". Они учтены в общих количествах.</p>");
        var rendered = html.ToString();
        return Encoding.UTF8.GetByteCount(rendered) <= MaximumUtf8Bytes ? rendered : Unavailable;
    }
}
