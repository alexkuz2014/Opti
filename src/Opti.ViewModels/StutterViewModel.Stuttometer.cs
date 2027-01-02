using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Workflow.Stutter;
using Opti.Workflow.Reports;
#if DEV
using Opti.Workflow.Dev;
#endif

namespace Opti.ViewModels;

public sealed partial class StutterViewModel
{
    private CancellationTokenSource? _stuttometerImport;
    private bool _stuttometerUserCancelled;
    private StuttometerImportSummary? _localStuttometerSummary;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StuttometerFocusText))]
    private StuttometerLocalProcessRow? _selectedStuttometerProcess;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanImportStuttometerReport)), NotifyCanExecuteChangedFor(nameof(OpenStuttometerHtmlCommand), nameof(StartCommand))]
    private bool _isSavingStuttometerHtml;
    public IReadOnlyList<StuttometerLocalProcessRow> StuttometerProcessOptions => _localStuttometerSummary?.LocalDetails?.Rows ?? [];
    public bool HasStuttometerLocalDetails => _localStuttometerSummary?.LocalDetails is not null;
    public bool HasStuttometerProcessRows => StuttometerProcessOptions.Count > 0;
    public string? StuttometerProcessOverview => _localStuttometerSummary?.LocalDetails is { } details
        ? StuttometerDetailPresentation.LocalOverview(details) : null;
    public string? StuttometerNextChecks => _localStuttometerSummary?.LocalDetails is { } details ? StuttometerDetailPresentation.NextChecks(details, _localStuttometerSummary?.ReportedBenchmark?.AudioGlitchCount) : null;
    partial void OnIsSavingStuttometerHtmlChanged(bool value) => OfflineLab.NotifyOwnerAvailability();
    private StuttometerLocalProcessRow? CurrentFocus => StuttometerProcessOptions.FirstOrDefault(row => ReferenceEquals(row, SelectedStuttometerProcess));
    public string? StuttometerFocusText => CurrentFocus is { } row
        ? StuttometerDetailPresentation.Focus(row) : HasStuttometerProcessRows ? "Выберите процесс из отчёта, чтобы рассмотреть только его записи. Идентичность запущенной игры не подтверждается." : null;

    private void SetLocalStuttometerSummary(StuttometerImportSummary? summary)
    {
        _localStuttometerSummary = summary;
        SelectedStuttometerProcess = null; // suggestion is never auto-selected or verified target
        OnPropertyChanged(nameof(StuttometerProcessOptions));
        OnPropertyChanged(nameof(HasStuttometerLocalDetails));
        OnPropertyChanged(nameof(HasStuttometerProcessRows));
        OnPropertyChanged(nameof(StuttometerProcessOverview));
        OnPropertyChanged(nameof(StuttometerNextChecks));
        OnPropertyChanged(nameof(StuttometerFocusText));
        OpenStuttometerHtmlCommand.NotifyCanExecuteChanged();
    }

    private bool CanOpenStuttometerHtml() => HasStuttometerLocalDetails && !IsSavingStuttometerHtml && CanImportStuttometerReport;

    // Nav[3] may temporarily resolve to Home too, while the comparison route is disabled.
    // Use the exact Home rail entry, not a lookup by arbitrary resolved page or title.
    private NavItem? StuttometerHomeRoute() => Main.Nav.Count > 0 && Main.Nav[0] is { IsEnabled: true } home &&
        ReferenceEquals(home.Page(), Main.Home) ? home : null;

    private bool HasCurrentStuttometerCheckContext => HasStuttometerLocalDetails && CanImportStuttometerReport;

    public bool CanOpenStuttometerBrainCheck => HasCurrentStuttometerCheckContext &&
        !Main.QuickMonitor.IsRunning && Main.CanBeginMonitoring() && StuttometerHomeRoute() is not null;

    [RelayCommand(CanExecute = nameof(CanOpenStuttometerBrainCheck))]
    private void OpenStuttometerBrainCheck()
    {
        if (!HasCurrentStuttometerCheckContext || Main.QuickMonitor.IsRunning ||
            StuttometerHomeRoute() is not { } home) return;
        // The standard rail gate handles any other busy operation or navigation refusal
        // that occurs between rendering and invoking the link. Never start the check here.
        Main.NavigateToCommand.Execute(home);
    }

    // Import evidence is a historical clue, never a current endpoint or an action approval.
    private bool HasReportedAudio => _localStuttometerSummary is { LocalDetails: { } details } summary &&
        (details.AudioReports > 0 || summary.ReportedBenchmark?.AudioGlitchCount is > 0);
    private bool _audioMixerRequestInProgress;
    private bool OwnAudioCheck => HasReportedAudio && HasCurrentStuttometerCheckContext &&
        !Main.QuickMonitor.IsRunning && Main.CanBeginMonitoring();
    public bool CanOpenStuttometerAudioMixer => OwnAudioCheck && !_audioMixerRequestInProgress;

    [RelayCommand(CanExecute = nameof(CanOpenStuttometerAudioMixer))]
    private void OpenStuttometerAudioMixer()
    {
        if (!CanOpenStuttometerAudioMixer || _localStuttometerSummary is not { } receipt) return;
        _audioMixerRequestInProgress = true;
        try
        {
            // Recheck after UI notifications, which may synchronously invalidate the import owner.
            NotifyStuttometerBrainCheck();
            if (!OwnAudioCheck || !ReferenceEquals(_localStuttometerSummary, receipt)) return;
            LocalReportOpenResult opened;
            try { opened = Main.Services.RequestOpenStuttometerAudioMixer(); }
            catch { opened = LocalReportOpenResult.Failed; }
            if (opened != LocalReportOpenResult.Requested && OwnAudioCheck && ReferenceEquals(_localStuttometerSummary, receipt))
                Main.ShowMessage("Не удалось открыть микшер Windows. Сведения отчёта сохранены; настройки не менялись.", error: true,
                    issue: Opti.Workflow.Dev.DevUiIssueCode.ExternalNavigationFailed);
        }
        finally
        {
            _audioMixerRequestInProgress = false;
            NotifyStuttometerBrainCheck();
        }
    }

    private NavItem? StuttometerDriversRoute() => Main.Nav.Count > 4 && Main.Nav[4] is { IsEnabled: true } drivers &&
        ReferenceEquals(drivers.Page(), Main.Drivers) ? drivers : null;

    // This opens the existing installed-package inventory, never a driver update or inferred active endpoint.
    public bool CanOpenStuttometerAudioDrivers => OwnAudioCheck && Main.Session?.Profile is { } profile &&
        profile.Drivers.Any(d => d is { Category: Opti.Core.Profile.DriverCategory.Audio } &&
            !string.IsNullOrWhiteSpace(d.DeviceName)) && StuttometerDriversRoute() is not null;

    [RelayCommand(CanExecute = nameof(CanOpenStuttometerAudioDrivers))]
    private void OpenStuttometerAudioDrivers()
    {
        if (!CanOpenStuttometerAudioDrivers || StuttometerDriversRoute() is not { } drivers ||
            Main.Session is not { Profile: { } profile } owner || _localStuttometerSummary is not { } receipt) return;

        // The standard rail gate remains authoritative. Only its single expected
        // page transition may hand off the audio view; a reentrant navigation or
        // session change (even a roundtrip) must not focus a different snapshot.
        int pageChanges = 0;
        bool stale = false;
        void ObserveNavigation(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainViewModel.Session)) stale = true;
            else if (e.PropertyName == nameof(MainViewModel.CurrentPage))
            {
                pageChanges++;
                if (pageChanges != 1 || !ReferenceEquals(Main.CurrentPage, Main.Drivers)) stale = true;
            }
        }
        Main.PropertyChanged += ObserveNavigation;
        try
        {
            if (!ReferenceEquals(_localStuttometerSummary, receipt) || !CanOpenStuttometerAudioDrivers) return;
            Main.NavigateToCommand.Execute(drivers);
            if (!stale && pageChanges == 1 && ReferenceEquals(Main.CurrentPage, Main.Drivers) &&
                ReferenceEquals(Main.Session, owner) && ReferenceEquals(owner.Profile, profile))
                Main.Drivers.TryShowAudioReview(profile);
        }
        finally { Main.PropertyChanged -= ObserveNavigation; }
    }

    private void NotifyStuttometerBrainCheck()
    {
        OnPropertyChanged(nameof(CanOpenStuttometerBrainCheck));
        OpenStuttometerBrainCheckCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanOpenStuttometerAudioMixer));
        OpenStuttometerAudioMixerCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanOpenStuttometerAudioDrivers));
        OpenStuttometerAudioDriversCommand.NotifyCanExecuteChanged();
    }

    private bool _stuttometerBrainCheckBound;
    private void BindStuttometerBrainCheck()
    {
        if (_stuttometerBrainCheckBound) return;
        _stuttometerBrainCheckBound = true;
        // These view models and rail items share the lifetime of Main. OnShown runs
        // only after Main has constructed QuickMonitor and its navigation collection.
        Main.Home.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(HomeViewModel.IsAnalyzing)) NotifyStuttometerBrainCheck();
        };
        Main.QuickMonitor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(QuickMonitorViewModel.IsRunning)) NotifyStuttometerBrainCheck();
        };
        Main.Nav[0].PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NavItem.IsEnabled)) NotifyStuttometerBrainCheck();
        };
        Main.Nav[4].PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NavItem.IsEnabled)) NotifyStuttometerBrainCheck();
        };
    }

    [RelayCommand(CanExecute = nameof(CanOpenStuttometerHtml))]
    private async Task OpenStuttometerHtmlAsync()
    {
        if (!CanOpenStuttometerHtml() || _localStuttometerSummary is not { } summary) return;
        int? focusedOrdinal = CurrentFocus?.Ordinal;
        var reportId = Guid.NewGuid().ToString("N");
        IsSavingStuttometerHtml = true;
        try
        {
            var html = StuttometerDetailPresentation.BuildRedactedHtml(summary, focusedOrdinal);
            string path = await Task.Run(() => FullHtmlReportFile.Save(Main.Services.ReportsDir, FullHtmlReportKind.StuttometerImport, reportId, html));
            if (!ReferenceEquals(Main.CurrentPage, this) || !ReferenceEquals(_localStuttometerSummary, summary) || IsRunning || IsImportingStuttometer || OfflineLab.IsBusy) return;
            var opened = Main.Services.RequestOpenFullReport(path, FullHtmlReportKind.StuttometerImport, reportId);
            Main.ShowMessage(opened == LocalReportOpenResult.Requested
                ? "Обезличенный HTML сохранён; запрос открытия передан браузеру."
                : "Обезличенный HTML сохранён, но не удалось передать запрос открытия; файл остаётся в локальной папке отчётов.");
        }
        catch (Exception)
        {
            if (ReferenceEquals(Main.CurrentPage, this) && ReferenceEquals(_localStuttometerSummary, summary)) Main.ShowMessage("Не удалось подтвердить сохранение отчёта HTML.", error: true);
        }
        finally { IsSavingStuttometerHtml = false; }
    }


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
        ReferenceEquals(Main.CurrentPage, this) && !IsRunning && !IsImportingStuttometer && !IsSavingStuttometerHtml && !OfflineLab.IsBusy;

    partial void OnIsImportingStuttometerChanged(bool value) { OfflineLab.NotifyOwnerAvailability(); OpenStuttometerHtmlCommand.NotifyCanExecuteChanged(); }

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
#if DEV
        DevUiIssueCode? importIssue = null;
#endif
        try
        {
            var path = choosePath();
            if (path is null || !OwnsStuttometerImport(import)) return;
            SetLocalStuttometerSummary(null);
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
            {
                SetLocalStuttometerSummary(result is { Status: StuttometerImportStatus.Success, Summary: { } parsed } ? parsed : null);
                ShowStuttometerFeedback(FormatStuttometerResult(result),
                    result is { Status: StuttometerImportStatus.Success, Summary: not null } ? "Отчёт прочитан." : null);
#if DEV
                importIssue = StuttometerImportIssue(result);
#endif
            }
        }
        catch (OperationCanceledException) when (import.IsCancellationRequested)
        {
            // Completion below presents explicit cancellation only for the current page.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or InvalidOperationException or System.ComponentModel.Win32Exception
            or System.Security.SecurityException)
        {
            if (OwnsStuttometerImport(import))
            {
                // In particular, a picker exception is not a canceled picker:
                // do not leave earlier details/actions next to a failed import.
                SetLocalStuttometerSummary(null);
                ShowStuttometerFeedback(StuttometerUnreadable);
#if DEV
                importIssue = DevUiIssueCode.StuttometerImportUnreadable;
#endif
            }
        }
        finally
        {
#if DEV
            // One terminal notification, only while this accepted import still owns the
            // visible page. The shared ledger limits immediate reports and counts repeats.
            // Neither the selected path, parsed contents nor exception text reach DEV.
            if (importIssue is { } issue && OwnsStuttometerImport(import))
                Main.RecordUiIssue(issue);
#endif
            if (_stuttometerUserCancelled && ReferenceEquals(Main.CurrentPage, this))
                ShowStuttometerFeedback("Чтение отчёта отменено.");
            _stuttometerImport = null;
            IsImportingStuttometer = false;
        }
    }

#if DEV
    private static DevUiIssueCode? StuttometerImportIssue(StuttometerImportResult? result)
    {
        if (result is { Status: StuttometerImportStatus.Success, Summary: not null }) return null;
        return result?.Status switch
        {
            StuttometerImportStatus.InvalidJson => DevUiIssueCode.StuttometerImportInvalidJson,
            StuttometerImportStatus.UnsupportedSchema => DevUiIssueCode.StuttometerImportUnsupportedSchema,
            StuttometerImportStatus.InvalidShape => DevUiIssueCode.StuttometerImportInvalidShape,
            StuttometerImportStatus.TooLarge => DevUiIssueCode.StuttometerImportTooLarge,
            StuttometerImportStatus.TooManyReports => DevUiIssueCode.StuttometerImportTooManyReports,
            StuttometerImportStatus.TokenTooLarge => DevUiIssueCode.StuttometerImportTokenTooLarge,
            StuttometerImportStatus.TooManyTokens => DevUiIssueCode.StuttometerImportTooManyTokens,
            StuttometerImportStatus.SourceChanged => DevUiIssueCode.StuttometerImportSourceChanged,
            _ => DevUiIssueCode.StuttometerImportUnreadable,
        };
    }
#endif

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
        SetLocalStuttometerSummary(null);
        StuttometerReportText = null;
        StuttometerReportAnnouncement = "Отчёт не выбран.";
        OnPropertyChanged(nameof(CanImportStuttometerReport));
        CancelStuttometerImportCommand.NotifyCanExecuteChanged();
    }

    private const string StuttometerUnreadable = "Не удалось открыть локальный отчёт JSON или TXT. Проверьте формат и доступ к файлу, затем выберите его снова.";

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
                + FormatReportedBenchmark(summary.ReportedBenchmark)
                + (summary.LocalDetails is { } details ? "\n\n" + StuttometerDetailPresentation.Coverage(details) : "");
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
        lines.AddRange(StuttometerDetailPresentation.SummaryEventCounts(benchmark));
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
        if (benchmark.Attributions?.Rows?.Any(row => row.Category == StuttometerReportedCategory.GameEngine) == true)
            lines.Add("«Игровой движок» (GAME_ENGINE) — метка классификатора, а не подтверждение того, что приложение является игрой.");
        return "\n\n" + string.Join("\n", lines);
    }

    private static string ReportedCategoryText(StuttometerReportedCategory category) => StuttometerDetailPresentation.CategoryText(category);

}
