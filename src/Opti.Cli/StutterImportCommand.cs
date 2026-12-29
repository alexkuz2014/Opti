using System.Text.Json;
using System.Text.Json.Serialization;
using Opti.Workflow.Stutter;

namespace Opti.Cli;

internal static class StutterImportCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 2 || args[1].StartsWith("--", StringComparison.Ordinal))
            return Failure("Использование: opti-cli stutter-import <report.json|report.txt>");

        // Dispatches before normal CLI startup; no consent, session creation, probes or changes.
        var result = await StuttometerReportFile.ReadAsync(args[1]).ConfigureAwait(false);
        if (result is null) return Failure("Не удалось прочитать локальный отчёт JSON (.json или .txt).");
        if (result.Status != StuttometerImportStatus.Success || result.Summary is not { } summary)
        {
            return Failure(result.Status switch
            {
                StuttometerImportStatus.UnsupportedSchema => "Версия формата отчёта пока не поддерживается.",
                StuttometerImportStatus.TooLarge => $"Файл превышает лимит {StuttometerSessionImport.MaximumBytes / (1024 * 1024)} МиБ.",
                StuttometerImportStatus.TooManyReports => $"В файле слишком много подробных записей (лимит {StuttometerSessionImport.MaximumReports}).",
                StuttometerImportStatus.TokenTooLarge => $"Отдельный элемент JSON превышает лимит буфера {StuttometerSessionImport.MaximumTokenBufferBytes / 1024} КиБ.",
                StuttometerImportStatus.TooManyTokens => "В файле слишком много элементов JSON.",
                StuttometerImportStatus.SourceChanged => "Файл изменился во время чтения. Откройте полностью сохранённый отчёт.",
                _ => "Повреждённый или неподдерживаемый отчёт JSON.",
            });
        }

        // Serialize an explicit publication allowlist, not the report or loader object.
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            source = "Stuttometer",
            schemaVersion = summary.SchemaVersion,
            toolVersion = summary.ToolVersion,
            exportedUtc = summary.ExportedUtc,
            detailCount = summary.DetailCount,
            detailCountKind = "exportedReportObjects",
            summaryCount = summary.SummaryCount,
            summaryCountKind = "reportedStutterTriggers",
            isPartial = summary.IsPartial,
            framesPerSecond = summary.FramesPerSecond,
            reportedBenchmark = summary.ReportedBenchmark,
            detailBreakdown = summary.LocalDetails is { } details ? new
            {
                // Explicit redacted allowlist: names, PIDs, arguments and raw paths are not serialized.
                details.FrameLikeReports, details.AudioReports, details.OtherOrUnrecognizedReports,
                details.NamedFrameReports, details.UnattributedFrameReports, details.OmittedFrameReports,
                details.AudioRowsWithKnownGlitchCount, details.SumReportedGlitchCount,
                audioEvidence = details.AudioEvidence is { } audio ? new
                {
                    audio.BufferUnderrunRows, audio.OtherOrUnknownReasonRows, audio.RankOneHypotheses, audio.UnknownHypothesisRows,
                } : null,
                details.DetailTimestampsKnown, details.ObservedDetailSpanSeconds,
                details.SuggestedFocus, details.SuggestedOrdinal, details.IsVerifiedTarget,
                processRows = details.Rows.Select(row => new { row.Ordinal, row.FrameLikeCount, row.KnownGapCount,
                    row.MaxReportedGapMs, row.Hypotheses, row.UnknownHypothesisCount }),
            } : null,
            diagnosticsOnly = true,
        }, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
        }));
        return 0;
    }

    private static int Failure(string message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }
}
