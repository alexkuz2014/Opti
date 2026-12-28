using System.Text.Json;
using Opti.Workflow.Stutter;

namespace Opti.Cli;

internal static class StutterEventsImportCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 2 || args[1].StartsWith("--", StringComparison.Ordinal))
            return Failure("Использование: opti-cli stutter-events <report.ndjson>");
        var result = await StuttometerReportFile.ReadEventStreamAsync(args[1]).ConfigureAwait(false);
        if (result is null) return Failure("Не удалось прочитать локальный отчёт NDJSON.");
        if (result.Status != StuttometerEventStreamImportStatus.Success || result.Summary is not { } summary)
        {
            return Failure(result.Status switch
            {
                StuttometerEventStreamImportStatus.UnsupportedSchema => "Версия формата событий пока не поддерживается.",
                StuttometerEventStreamImportStatus.TooLarge => "Файл превышает лимит размера.",
                StuttometerEventStreamImportStatus.LineTooLong => "Строка превышает лимит размера.",
                StuttometerEventStreamImportStatus.TooManyRows => "Файл содержит слишком много строк.",
                _ => "Повреждённый или неподдерживаемый отчёт NDJSON.",
            });
        }
        // Only independently recognized aggregate fields. Unknown source category names, raw timestamps,
        // PIDs/TIDs, payloads, and paths never reach the CLI projection.
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            source = summary.Source,
            schemaVersion = summary.SchemaVersion,
            metadataRows = summary.MetadataRows,
            eventRows = summary.EventRows,
            unknownCategoryRows = summary.UnknownCategoryRows,
            eventsWithoutUsableClock = summary.EventsWithoutUsableClock,
            eventsWithoutTimestamp = summary.EventsWithoutTimestamp,
            timestampRegressions = summary.TimestampRegressions,
            unusableClockMetadataRows = summary.UnusableClockMetadataRows,
            clockDiscontinuities = summary.ClockDiscontinuities,
            clockSegments = summary.ClockSegments,
            missingFinalLineTerminator = summary.MissingFinalLineTerminator,
            qpcFrequency = summary.QpcFrequency,
            categoryCounts = summary.CategoryCounts.Select(c => new { category = c.Category, recordCount = c.RecordCount }).ToArray(),
            reportedLostEvents = summary.ReportedLostEvents,
            captureComplete = summary.CaptureComplete,
            framesPerSecond = summary.FramesPerSecond,
            canAuthorizeActions = summary.CanAuthorizeActions,
        }));
        return 0;
    }

    private static int Failure(string message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }
}
