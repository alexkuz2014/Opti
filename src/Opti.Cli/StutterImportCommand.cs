using System.Text.Json;
using Opti.Workflow.Stutter;

namespace Opti.Cli;

internal static class StutterImportCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 2 || args[1].StartsWith("--", StringComparison.Ordinal))
            return Failure("Использование: opti-cli stutter-import <report.json>");

        // Dispatches before normal CLI startup; no consent, session creation, probes or changes.
        var result = await StuttometerReportFile.ReadAsync(args[1]).ConfigureAwait(false);
        if (result is null) return Failure("Не удалось прочитать локальный отчёт JSON.");
        if (result.Status != StuttometerImportStatus.Success || result.Summary is not { } summary)
        {
            return Failure(result.Status switch
            {
                StuttometerImportStatus.UnsupportedSchema => "Версия формата отчёта пока не поддерживается.",
                StuttometerImportStatus.TooLarge => "Файл превышает лимит размера.",
                StuttometerImportStatus.TooManyReports => "В файле слишком много подробных записей.",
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
            summaryCount = summary.SummaryCount,
            framesPerSecond = summary.FramesPerSecond,
            diagnosticsOnly = true,
        }));
        return 0;
    }

    private static int Failure(string message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }
}
