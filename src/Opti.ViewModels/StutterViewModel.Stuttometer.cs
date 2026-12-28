using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Workflow.Stutter;

namespace Opti.ViewModels;

public sealed partial class StutterViewModel
{
    private CancellationTokenSource? _stuttometerImport;
    private bool _stuttometerUserCancelled;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanImportStuttometerReport)),
        NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(CancelStuttometerImportCommand))]
    private bool _isImportingStuttometer;

    [ObservableProperty] private string? _stuttometerReportText;

    public bool CanImportStuttometerReport =>
        ReferenceEquals(Main.CurrentPage, this) && !IsRunning && !IsImportingStuttometer && !OfflineLab.IsBusy;

    partial void OnIsImportingStuttometerChanged(bool value) => OfflineLab.NotifyOwnerAvailability();

    [RelayCommand]
    private Task OpenStuttometerReportAsync() => ImportStuttometerReportAsync(Main.Services.ChooseStuttometerReport);

    public async Task ImportStuttometerReportAsync(Func<string?> choosePath,
        Func<string, CancellationToken, Task<StuttometerImportResult?>>? readReport = null)
    {
        if (!CanImportStuttometerReport) return;
        readReport ??= StuttometerReportFile.ReadAsync;
        using var import = new CancellationTokenSource();
        _stuttometerImport = import;
        _stuttometerUserCancelled = false;
        IsImportingStuttometer = true;
        try
        {
            var path = choosePath();
            if (path is null || !OwnsStuttometerImport(import)) return;
            StuttometerReportText = "Читаем отчёт…";
            // Even the local file checks should not run on the UI thread.
            var result = await Task.Run(() => readReport(path, import.Token), import.Token);
            if (OwnsStuttometerImport(import)) StuttometerReportText = FormatStuttometerResult(result);
        }
        catch (OperationCanceledException) when (import.IsCancellationRequested)
        {
            // Completion below presents explicit cancellation only for the current page.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or InvalidOperationException or System.ComponentModel.Win32Exception
            or System.Security.SecurityException)
        {
            if (OwnsStuttometerImport(import)) StuttometerReportText = StuttometerUnreadable;
        }
        finally
        {
            if (_stuttometerUserCancelled && ReferenceEquals(Main.CurrentPage, this))
                StuttometerReportText = "Чтение отчёта отменено.";
            _stuttometerImport = null;
            IsImportingStuttometer = false;
        }
    }

    private bool OwnsStuttometerImport(CancellationTokenSource import) =>
        ReferenceEquals(_stuttometerImport, import) && !import.IsCancellationRequested && ReferenceEquals(Main.CurrentPage, this);

    private bool CanCancelStuttometerImport() => _stuttometerImport is { IsCancellationRequested: false };

    [RelayCommand(CanExecute = nameof(CanCancelStuttometerImport))]
    private void CancelStuttometerImport()
    {
        if (!CanCancelStuttometerImport()) return;
        _stuttometerUserCancelled = true;
        StuttometerReportText = "Отменяем чтение отчёта…";
        _stuttometerImport!.Cancel();
        CancelStuttometerImportCommand.NotifyCanExecuteChanged();
    }

    private void InvalidateStuttometerImport()
    {
        _stuttometerUserCancelled = false;
        _stuttometerImport?.Cancel();
        StuttometerReportText = null;
        OnPropertyChanged(nameof(CanImportStuttometerReport));
        CancelStuttometerImportCommand.NotifyCanExecuteChanged();
    }

    private const string StuttometerUnreadable = "Не удалось открыть локальный файл JSON.";

    private static string FormatStuttometerResult(StuttometerImportResult? result)
    {
        if (result is { Status: StuttometerImportStatus.Success, Summary: { } summary })
        {
            var schema = summary.SchemaVersion == "1.1" ? "Схема 1.1. " : "";
            var total = summary.SummaryCount is long count ? $"Всего событий по сводке: {count}." : "Число событий в сводке неизвестно.";
            var coverage = summary.SummaryCount switch
            {
                null => "Полноту подробных записей проверить нельзя.",
                long expected when summary.DetailCount < expected =>
                    "В файле есть только часть подробных записей. Остальные события не восстановлены.",
                long expected when summary.DetailCount > expected =>
                    "Число подробных записей не совпадает с числом событий в сводке.",
                _ => "",
            };
            var note = string.IsNullOrEmpty(coverage) ? "" : coverage + "\n";
            return $"{schema}{total} Подробных записей в файле: {summary.DetailCount}.\n"
                + note + "FPS: неизвестен. Импорт отчёта не устанавливает причину фризов.";
        }

        return result?.Status switch
        {
            StuttometerImportStatus.InvalidJson => "Не удалось прочитать отчёт: повреждённый или неполный JSON.",
            StuttometerImportStatus.UnsupportedSchema => "Эта версия отчёта не поддерживается. Сейчас можно открыть отчёт схемы 1.1.",
            StuttometerImportStatus.InvalidShape => "Файл не похож на отчёт Stuttometer схемы 1.1.",
            StuttometerImportStatus.TooLarge => "Файл слишком большой. Выберите более короткий отчёт.",
            StuttometerImportStatus.TooManyReports => "В файле слишком много подробных записей. Выберите более короткий отчёт.",
            _ => StuttometerUnreadable,
        };
    }
}
