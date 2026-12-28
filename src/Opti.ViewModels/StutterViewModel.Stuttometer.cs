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

    // Keep progress details separate from the stable, concise live announcement.
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StuttometerReportDetailText))]
    private string? _stuttometerReportText;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StuttometerReportDetailText))]
    private string _stuttometerReportAnnouncement = "Отчёт не выбран.";
    public string? StuttometerReportDetailText => StuttometerReportText == StuttometerReportAnnouncement
        ? null : StuttometerReportText;

    private void ShowStuttometerFeedback(string detail, string? announcement = null)
    {
        StuttometerReportText = detail;
        StuttometerReportAnnouncement = announcement ?? detail;
    }

    public bool CanImportStuttometerReport =>
        ReferenceEquals(Main.CurrentPage, this) && !IsRunning && !IsImportingStuttometer && !OfflineLab.IsBusy;

    partial void OnIsImportingStuttometerChanged(bool value) => OfflineLab.NotifyOwnerAvailability();

    [RelayCommand]
    private Task OpenStuttometerReportAsync() => ImportStuttometerReportAsync(Main.Services.ChooseStuttometerReport);

    public async Task ImportStuttometerReportAsync(Func<string?> choosePath,
        Func<string, CancellationToken, Task<StuttometerImportResult?>>? readReport = null)
    {
        if (!CanImportStuttometerReport) return;
        using var import = new CancellationTokenSource();
        _stuttometerImport = import;
        _stuttometerUserCancelled = false;
        IsImportingStuttometer = true;
        try
        {
            var path = choosePath();
            if (path is null || !OwnsStuttometerImport(import)) return;
            ShowStuttometerFeedback("Читаем отчёт…");
            // Bounded progress is posted to the current WPF synchronization context only.
            // Late callbacks cannot replace the final result or a different page's state.
            IProgress<StuttometerImportProgress>? progress = readReport is null && SynchronizationContext.Current is not null
                ? new Progress<StuttometerImportProgress>(value =>
                {
                    if (OwnsStuttometerImport(import))
                    {
                        const double mib = 1024d * 1024;
                        StuttometerReportText = value.TotalBytes is int total && value.BytesRead <= total
                            ? $"Прочитано {value.BytesRead / mib:0.0} из {total / mib:0.0} МиБ"
                            : $"Прочитано {value.BytesRead / mib:0.0} МиБ";
                    }
                }) : null;
            // Even the local file checks should not run on the UI thread.
            var result = await Task.Run(() => readReport is null
                ? StuttometerReportFile.ReadAsync(path, progress, import.Token)
                : readReport(path, import.Token), import.Token);
            if (OwnsStuttometerImport(import))
                ShowStuttometerFeedback(FormatStuttometerResult(result),
                    result is { Status: StuttometerImportStatus.Success, Summary: not null } ? "Отчёт прочитан." : null);
        }
        catch (OperationCanceledException) when (import.IsCancellationRequested)
        {
            // Completion below presents explicit cancellation only for the current page.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or InvalidOperationException or System.ComponentModel.Win32Exception
            or System.Security.SecurityException)
        {
            if (OwnsStuttometerImport(import)) ShowStuttometerFeedback(StuttometerUnreadable);
        }
        finally
        {
            if (_stuttometerUserCancelled && ReferenceEquals(Main.CurrentPage, this))
                ShowStuttometerFeedback("Чтение отчёта отменено.");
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
        ShowStuttometerFeedback("Отменяем чтение отчёта…");
        _stuttometerImport!.Cancel();
        CancelStuttometerImportCommand.NotifyCanExecuteChanged();
    }

    private void InvalidateStuttometerImport()
    {
        _stuttometerUserCancelled = false;
        _stuttometerImport?.Cancel();
        StuttometerReportText = null;
        StuttometerReportAnnouncement = "Отчёт не выбран.";
        OnPropertyChanged(nameof(CanImportStuttometerReport));
        CancelStuttometerImportCommand.NotifyCanExecuteChanged();
    }

    private const string StuttometerUnreadable = "Не удалось открыть локальный файл JSON. Проверьте доступ к файлу и выберите его снова.";

    private static string FormatStuttometerResult(StuttometerImportResult? result)
    {
        if (result is { Status: StuttometerImportStatus.Success, Summary: { } summary })
        {
            var schema = summary.SchemaVersion == "1.1" ? "Схема 1.1. " : "";
            var total = summary.SummaryCount is long count
                ? $"Срабатываний фризов по сводке Stuttometer: {count}."
                : "Число срабатываний фризов в сводке неизвестно.";
            const string coverage = "Сводка и подробные записи могут охватывать разные события. Полноту подробных записей проверить нельзя.";
            return $"{schema}{total} Подробных записей в файле: {summary.DetailCount}.\n"
                + coverage + "\nFPS: неизвестен. Импорт отчёта не устанавливает причину фризов."
                + FormatReportedBenchmark(summary.ReportedBenchmark);
        }

        return result?.Status switch
        {
            StuttometerImportStatus.InvalidJson => "Не удалось прочитать отчёт: повреждённый или неполный JSON.",
            StuttometerImportStatus.UnsupportedSchema => "Эта версия отчёта не поддерживается. Сейчас можно открыть отчёт схемы 1.1.",
            StuttometerImportStatus.InvalidShape => "Файл не похож на отчёт Stuttometer схемы 1.1.",
            StuttometerImportStatus.TooLarge => $"Файл слишком большой (лимит {StuttometerSessionImport.MaximumBytes / (1024 * 1024)} МиБ). Выберите более короткий отчёт.",
            StuttometerImportStatus.TooManyReports => $"В файле слишком много подробных записей (лимит {StuttometerSessionImport.MaximumReports}). Выберите более короткий отчёт.",
            StuttometerImportStatus.TokenTooLarge => $"Отдельный элемент JSON слишком большой (лимит буфера {StuttometerSessionImport.MaximumTokenBufferBytes / 1024} КиБ).",
            StuttometerImportStatus.TooManyTokens => "В файле слишком много элементов JSON. Выберите более короткий отчёт.",
            StuttometerImportStatus.SourceChanged => "Файл изменился во время чтения. Дождитесь сохранения отчёта и откройте его снова.",
            _ => StuttometerUnreadable,
        };
    }
    private static string FormatReportedBenchmark(StuttometerReportedBenchmark? benchmark)
    {
        if (benchmark is null) return "";
        var lines = new List<string>
        {
            benchmark.TargetScope switch
            {
                StuttometerReportScope.NoFixedTarget => "Цель не закреплена: отчёт не подтверждает замер одной игры.",
                StuttometerReportScope.SingleTargetReported => "В отчёте указана цель; её идентичность не подтверждена.",
                _ => "Цель неизвестна.",
            },
            benchmark.FrameCount switch
            {
                0 => "Кадров в сводке: 0 (кадровый замер отсутствует).",
                long count => $"Кадров по сводке: {count}.",
                _ => "Число кадров неизвестно.",
            },
        };
        if (benchmark.FrameSeriesDurationMs is double duration)
            lines.Add($"Длительность кадровой серии по сводке: {duration / 1000:0.###} с.");
        if (benchmark.AudioGlitchCount is long audio) lines.Add($"Аудиособытия по сводке: {audio} (отдельный счётчик).");
        if (benchmark.JudderEpisodeCount is long judder) lines.Add($"Эпизоды неровного ритма по сводке: {judder} (отдельный счётчик).");
        void AddCounts(StuttometerReportedCounts? counts, string title)
        {
            if (counts is null) return;
            lines.Add(title);
            if (counts.Status != StuttometerReportedCountsStatus.Reported || counts.Rows is null)
            {
                lines.Add("Список категорий недоступен: неоднозначные данные или превышен лимит.");
                return;
            }
            if (counts.Rows.Count == 0) lines.Add("Нет распознанных записей в списке.");
            foreach (var row in counts.Rows) lines.Add($"• {ReportedCategoryText(row.Category)}: {row.Count}");
            if (counts.OmittedUnknownRows is > 0) lines.Add($"Нераспознанных строк пропущено: {counts.OmittedUnknownRows}.");
        }
        AddCounts(benchmark.Hypotheses, "Классификация Stuttometer (не доказанная причина):");
        AddCounts(benchmark.Attributions, "Группы атрибуции Stuttometer (не доказанная причина):");
        return "\n\n" + string.Join("\n", lines);
    }

    private static string ReportedCategoryText(StuttometerReportedCategory category) => category switch
    {
        StuttometerReportedCategory.DpcIsrSpike => "DPC/ISR",
        StuttometerReportedCategory.DiskIoStall => "Ввод-вывод диска",
        StuttometerReportedCategory.ContextSwitchInterference => "Переключение контекста",
        StuttometerReportedCategory.GpuPipelineStall => "Графический конвейер",
        StuttometerReportedCategory.DwmCompositorStall => "Композитор Windows",
        StuttometerReportedCategory.PageFaultStall => "Страничные ошибки памяти",
        StuttometerReportedCategory.ThermalThrottle => "Температурное ограничение",
        StuttometerReportedCategory.AntimalwareInterference => "Сканирование защиты",
        StuttometerReportedCategory.D3d12ShaderPsoCompilationStall => "Компиляция шейдеров/PSO D3D12",
        StuttometerReportedCategory.VramExhaustionPagingStall => "Подкачка видеопамяти",
        StuttometerReportedCategory.VirtualMemoryAllocationStall => "Выделение виртуальной памяти",
        StuttometerReportedCategory.LowMemoryWorkingSetTrimStall => "Сокращение рабочего набора памяти",
        StuttometerReportedCategory.PhysicalMemoryAllocationLatency => "Выделение физической памяти",
        StuttometerReportedCategory.FramePacingJudder => "Неровный ритм кадров",
        StuttometerReportedCategory.UnprofiledHardwareOrSmiStall => "Непрофилированная аппаратная пауза / SMI",
        StuttometerReportedCategory.InsufficientEvidence => "Недостаточно данных",
        StuttometerReportedCategory.OtherHypothesis => "Прочее по классификатору",
        StuttometerReportedCategory.GameEngine => "Игровой движок",
        StuttometerReportedCategory.DwmComposition => "Композиция рабочего стола",
        StuttometerReportedCategory.ExternalContention => "Внешняя нагрузка",
        StuttometerReportedCategory.UnknownAttribution => "Неизвестная атрибуция",
        _ => "Неизвестная категория",
    };

}
