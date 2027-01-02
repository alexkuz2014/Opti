using System.Text;
using System.Xml.Linq;
using Opti.ViewModels;
using Opti.Workflow.Stutter;

namespace Opti.Tests;

public sealed class StuttometerReadOnlyUiTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("opti-stuttometer-ui-");
    private MainViewModel Main()
    {
        var main = new MainViewModel(new ViewModelTests.FakeServices(_temp.FullName, "gta-majestic-pc", _ => 8.0));
        main.Navigate(main.Stutter);
        return main;
    }

    private static StuttometerImportResult Success() => new(StuttometerImportStatus.Success, new(2));

    [Fact]
    public async Task PresentationUsesOnlyAllowlistedValuesAndDoesNotPopulateTheDiagnostic()
    {
        var main = Main();
        var page = main.Stutter;
        await page.ImportStuttometerReportAsync(() => "private-user-private-file.json", async (_, ct) =>
        {
            const string sample = """
                {"session_schema":"1.1","fps":144,"reports":[{"window":"private-window","path":"private-profile"},{}]}
                """;
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sample));
            return await StuttometerSessionImport.ReadAsync(stream, ct);
        });
        Assert.Equal("Отчёт прочитан.", page.StuttometerReportAnnouncement);
        Assert.Equal(page.StuttometerReportText, page.StuttometerReportDetailText);
        Assert.Contains("Схема 1.1", page.StuttometerReportText);
        Assert.Contains("Подробных записей в файле: 2", page.StuttometerReportText);
        Assert.Contains("Число срабатываний фризов в сводке неизвестно", page.StuttometerReportText);
        Assert.Contains("Полноту подробных записей проверить нельзя", page.StuttometerReportText);
        Assert.Contains("FPS: неизвестен", page.StuttometerReportText);
        Assert.Contains("не устанавливает причину", page.StuttometerReportText);
        Assert.DoesNotContain("private-", page.StuttometerReportText);
        Assert.DoesNotContain("144", page.StuttometerReportText);
        Assert.Empty(page.Findings);
        Assert.Empty(page.Sources);
        Assert.Null(page.Headline);
        Assert.Null(page.NextStep);
        Assert.False(page.HasResult);
        Assert.False(page.IsRunning);
        Assert.Same(page, main.CurrentPage);
        Assert.Null(main.Session);
    }

    [Fact]
    public async Task VerifiedSummaryAndAvailableDetailsAreShownSeparately()
    {
        var main = Main();
        var page = main.Stutter;
        await page.ImportStuttometerReportAsync(() => "synthetic.json", async (_, ct) =>
        {
            const string sample = """
                {"session_schema":"1.1","tool_version":"0.16.2","reports":[{}],
                 "benchmark_summary":{"schema_version":"1.5","total_triggers":7,"total_frames":0,"duration_ms":0.0,"target_pid":0}}
                """;
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sample));
            return await StuttometerSessionImport.ReadAsync(stream, ct);
        });
        Assert.Contains("Срабатываний фризов по сводке Stuttometer: 7", page.StuttometerReportText);
        Assert.Contains("Подробных записей в файле: 1", page.StuttometerReportText);
        Assert.Contains("Сводка и подробные записи могут охватывать разные события", page.StuttometerReportText);
        Assert.Contains("Полноту подробных записей проверить нельзя", page.StuttometerReportText);
        Assert.DoesNotContain("Остальные события не восстановлены", page.StuttometerReportText);
        Assert.Contains("FPS: неизвестен", page.StuttometerReportText);
        Assert.Empty(page.Findings);
        Assert.Null(main.Session);
    }

    [Fact]
    public async Task ReportedClassifierAndNoTargetArePresentedWithoutDiagnosticClaims()
    {
        var main = Main(); var page = main.Stutter;
        await page.ImportStuttometerReportAsync(() => "synthetic.json", async (_, ct) =>
        {
            const string sample = """
                {"session_schema":"1.1","reports":[{}],"benchmark_summary":{"schema_version":"1.5",
                  "target_pid":0,"target_process":"private-name","total_frames":0,"duration_ms":0,"total_triggers":12,
                  "culprits":[{"hypothesis":"gpu_pipeline_stall","count":7,"top_driver":"private-driver"},
                              {"hypothesis":"vram_exhaustion_paging_stall","count":2}],
                  "tag_stats":[{"tag":"GAME_ENGINE","count":9}]}}
                """;
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sample));
            return await StuttometerSessionImport.ReadAsync(stream, ct);
        });
        Assert.Contains("Цель не закреплена", page.StuttometerReportText);
        Assert.Contains("Кадров в сводке: 0", page.StuttometerReportText);
        Assert.Contains("FPS: неизвестен", page.StuttometerReportText);
        Assert.Contains("Классификация Stuttometer (не доказанная причина)", page.StuttometerReportText);
        Assert.Contains("Графический конвейер: 7", page.StuttometerReportText);
        Assert.Contains("Подкачка видеопамяти: 2", page.StuttometerReportText);
        Assert.Contains("Игровой движок: 9", page.StuttometerReportText);
        Assert.DoesNotContain("private-", page.StuttometerReportText);
        Assert.False(page.HasResult);
        Assert.Empty(page.Findings);
        Assert.Null(main.Session);
    }

    [Fact]
    public async Task CancelledPickerKeepsCurrentSummaryButUnreadableSelectionReplacesIt()
    {
        var page = Main().Stutter;
        await page.ImportStuttometerReportAsync(() => "synthetic.json", (_, _) => Task.FromResult<StuttometerImportResult?>(Success()));
        var first = page.StuttometerReportText;
        await page.ImportStuttometerReportAsync(() => null, (_, _) => throw new Xunit.Sdk.XunitException("Picker was cancelled."));
        Assert.Equal(first, page.StuttometerReportText);
        Assert.Equal("Отчёт прочитан.", page.StuttometerReportAnnouncement);
        await page.ImportStuttometerReportAsync(() => "synthetic.json", (_, _) => throw new IOException("private-file-path"));
        Assert.Equal("Не удалось открыть локальный отчёт JSON или TXT. Проверьте формат и доступ к файлу, затем выберите его снова.", page.StuttometerReportText);
        Assert.Equal(page.StuttometerReportText, page.StuttometerReportAnnouncement);
        Assert.Null(page.StuttometerReportDetailText);
        Assert.DoesNotContain("private-file-path", page.StuttometerReportAnnouncement);
        Assert.False(page.IsImportingStuttometer);
        Assert.True(page.CanImportStuttometerReport);
    }

    [Theory]
    [InlineData(StuttometerImportStatus.InvalidJson, "повреждённый или неполный JSON")]
    [InlineData(StuttometerImportStatus.UnsupportedSchema, "не поддерживается")]
    [InlineData(StuttometerImportStatus.InvalidShape, "не похож на отчёт")]
    [InlineData(StuttometerImportStatus.TooLarge, "слишком большой")]
    [InlineData(StuttometerImportStatus.TooManyReports, "слишком много подробных записей")]
    [InlineData(StuttometerImportStatus.TokenTooLarge, "256 КиБ")]
    [InlineData(StuttometerImportStatus.TooManyTokens, "слишком много элементов JSON")]
    [InlineData(StuttometerImportStatus.SourceChanged, "изменился во время чтения")]
    public async Task ExpectedImportFailuresUseFixedLocalCopy(StuttometerImportStatus status, string message)
    {
        var page = Main().Stutter;
        await page.ImportStuttometerReportAsync(() => "synthetic.json",
            (_, _) => Task.FromResult<StuttometerImportResult?>(new(status)));
        Assert.Contains(message, page.StuttometerReportText);
        Assert.Equal(page.StuttometerReportText, page.StuttometerReportAnnouncement);
        Assert.Null(page.StuttometerReportDetailText);
    }

    [Fact]
    public async Task DistinctReportAndBenchmarkPopulationsRemainAReadOnlyPreview()
    {
        var main = Main();
        var page = main.Stutter;
        await page.ImportStuttometerReportAsync(() => "synthetic.json", async (_, ct) =>
        {
            const string sample = """
                {"session_schema":"1.1","reports":[{},{},{},{},{}],
                 "benchmark_summary":{"schema_version":"1.5","total_triggers":2,"total_frames":0,
                    "duration_ms":0,"target_pid":0,"audio_glitches_detected":3}}
                """;
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sample));
            return await StuttometerSessionImport.ReadAsync(stream, ct);
        });
        Assert.Contains("Срабатываний фризов по сводке Stuttometer: 2", page.StuttometerReportText);
        Assert.Contains("Подробных записей в файле: 5", page.StuttometerReportText);
        Assert.Contains("Аудиособытия по сводке: 3 (отдельный счётчик)", page.StuttometerReportText);
        Assert.Contains("Полноту подробных записей проверить нельзя", page.StuttometerReportText);
        Assert.Contains("FPS: неизвестен", page.StuttometerReportText);
        Assert.DoesNotContain("не похож на отчёт", page.StuttometerReportText);
        Assert.Empty(page.Findings);
        Assert.Null(main.Session);
        Assert.False(page.HasResult);
    }

    [Fact]
    public async Task ActualDefaultImportRouteAcceptsLargeLocalJsonWithoutStartingDiagnostics()
    {
        var path = Path.Combine(_temp.FullName, "synthetic-large.json");
        await StuttometerReportFileTests.WriteLargeFixtureAsync(path);
        var main = Main();
        var page = main.Stutter;
        await page.ImportStuttometerReportAsync(() => path);
        Assert.Contains("Срабатываний фризов по сводке Stuttometer: 1200", page.StuttometerReportText);
        Assert.Contains("Подробных записей в файле: 500", page.StuttometerReportText);
        Assert.Contains("Сводка и подробные записи могут охватывать разные события", page.StuttometerReportText);
        Assert.Contains("Полноту подробных записей проверить нельзя", page.StuttometerReportText);
        Assert.DoesNotContain("Остальные события не восстановлены", page.StuttometerReportText);
        Assert.Contains("FPS: неизвестен", page.StuttometerReportText);
        Assert.DoesNotContain("synthetic-large", page.StuttometerReportText);
        Assert.DoesNotContain("synthetic sample", page.StuttometerReportText);
        Assert.False(page.IsImportingStuttometer);
        Assert.True(page.CanImportStuttometerReport);
        Assert.False(page.HasResult);
        Assert.Empty(page.Findings);
        Assert.Null(main.Session);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingReadCannotOverlapAnotherAndCannotPublishAfterCancelOrContextChange(bool changeContext)
    {
        var main = Main();
        var page = main.Stutter;
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = page.ImportStuttometerReportAsync(() => "synthetic.json", async (_, ct) =>
        {
            started.SetResult(ct);
            // An uncooperative reader returning after the user left must not revive the old result.
            await release.Task.WaitAsync(Deadline);
            return Success();
        });
        try
        {
            var token = await started.Task.WaitAsync(Deadline);
            Assert.True(page.IsImportingStuttometer);
            Assert.Equal("Читаем отчёт…", page.StuttometerReportAnnouncement);
            Assert.Null(page.StuttometerReportDetailText);
            Assert.False(page.CanImportStuttometerReport);
            page.IsAvailable = true;
            Assert.False(page.StartCommand.CanExecute(null));
            Assert.True(page.CancelStuttometerImportCommand.CanExecute(null));
            await page.ImportStuttometerReportAsync(() => throw new Xunit.Sdk.XunitException("Opened a second picker."));
            await page.StartCommand.ExecuteAsync(null);
            Assert.False(page.IsRunning);

            if (changeContext)
            {
                main.Navigate(main.Home);
                main.Navigate(page);
                Assert.Null(page.StuttometerReportText);
                Assert.Equal("Отчёт не выбран.", page.StuttometerReportAnnouncement);
            }
            else
            {
                page.CancelStuttometerImportCommand.Execute(null);
                Assert.Equal("Отменяем чтение отчёта…", page.StuttometerReportText);
                Assert.Equal(page.StuttometerReportText, page.StuttometerReportAnnouncement);
            }
            Assert.True(token.IsCancellationRequested);
            Assert.False(page.CanImportStuttometerReport);
            Assert.False(page.CancelStuttometerImportCommand.CanExecute(null));
        }
        finally
        {
            release.TrySetResult();
            await read.WaitAsync(Deadline);
        }

        Assert.True(page.CanImportStuttometerReport);
        Assert.Equal(changeContext ? null : "Чтение отчёта отменено.", page.StuttometerReportText);
        Assert.Equal(changeContext ? "Отчёт не выбран." : "Чтение отчёта отменено.", page.StuttometerReportAnnouncement);
        Assert.Null(page.StuttometerReportDetailText);
    }

    [Fact]
    public async Task StaleOrRunningPageCanNotEvenOpenAFilePicker()
    {
        var main = Main();
        var page = main.Stutter;
        var pickerCalls = 0;
        string? Pick() { pickerCalls++; return null; }
        page.IsRunning = true;
        await page.ImportStuttometerReportAsync(Pick);
        page.IsRunning = false;
        main.Navigate(main.Home);
        await page.ImportStuttometerReportAsync(Pick);
        Assert.Equal(0, pickerCalls);
    }

    [Fact]
    public async Task LargeSummaryAndRetainedOnlyFrameRowsKeepAudioJudderAndGameLabelSeparate()
    {
        var main = Main(); var page = main.Stutter;
        var svc = (ViewModelTests.FakeServices)main.Services;
        // Synthetic count disparity and a classification tag that must not identify an actual game.
        const string frameA = """
            {"trigger":{"source":"DXGI_PRESENT_STUTTER","target_process":"ExampleRemote.exe","duration_ms":123},
             "attribution":{"tag":"GAME_ENGINE"},"raw_coverage":"none","timestamp_utc":"2026-01-02T03:04:05Z"}
            """;
        const string frameB = """
            {"trigger":{"source":"DXGI_PRESENT_STUTTER","target_process":"ExampleTool.exe","duration_ms":80},
             "timestamp_utc":"2026-01-02T03:04:55Z"}
            """;
        string rows = string.Join(",", Enumerable.Repeat(frameA, 350).Concat(Enumerable.Repeat(frameB, 150)));
        var summary = await StuttometerLocalDetailsTests.Read(rows, """
            "tool_version":"0.16.2","benchmark_summary":{"schema_version":"1.5","target_pid":0,"total_frames":0,"duration_ms":0,
            "total_triggers":40000,"audio_glitches_detected":7,"judder_episodes":3,"net_stall_ms":9000000,
            "tag_stats":[{"tag":"GAME_ENGINE","count":39000}]},
            """);
        var details = Assert.IsType<StuttometerLocalDetailBreakdown>(summary.LocalDetails);
        Assert.Equal(40000L, summary.SummaryCount);
        Assert.Equal(500, details.DetailCount);
        Assert.Equal(500, details.FrameLikeReports);
        Assert.Equal(0, details.AudioReports);
        Assert.Null(details.AudioEvidence);
        Assert.Equal(50d, details.ObservedDetailSpanSeconds);
        Assert.Null(summary.IsPartial);
        Assert.Null(summary.FramesPerSecond);
        Assert.Equal(StuttometerReportScope.NoFixedTarget, summary.ReportedBenchmark!.TargetScope);
        Assert.Null(summary.ReportedBenchmark.FrameSeriesDurationMs);
        Assert.Equal(StuttometerSuggestedFocus.None, details.SuggestedFocus);
        Assert.Equal(new[] { 350, 150 }, details.Rows.Select(row => row.FrameLikeCount));
        await page.ImportStuttometerReportAsync(() => "synthetic.txt", (_, _) => Task.FromResult<StuttometerImportResult?>(new(StuttometerImportStatus.Success, summary)));
        Assert.Null(page.SelectedStuttometerProcess);
        Assert.Contains("Подробных записей в файле: 500", page.StuttometerReportText);
        Assert.Contains("Аудиособытия по сводке: 7", page.StuttometerReportText);
        Assert.Contains("Эпизоды неровного ритма по сводке: 3", page.StuttometerReportText);
        Assert.Contains("не подтверждение того, что приложение является игрой", page.StuttometerReportText);
        Assert.Contains("не распределение всей сводки", page.StuttometerProcessOverview);
        Assert.Contains("подробных аудиозаписей в этом файле нет", page.StuttometerNextChecks);
        Assert.Contains("микшер OBS", page.StuttometerNextChecks);
        Assert.Contains("Драйверы → Звук", page.StuttometerNextChecks);
        Assert.Contains("выбранный выход", page.StuttometerNextChecks);
        Assert.True(page.OpenStuttometerHtmlCommand.CanExecute(null));
        await page.OpenStuttometerHtmlCommand.ExecuteAsync(null);
        string html = System.Net.WebUtility.HtmlDecode(File.ReadAllText(Assert.Single(svc.Opened)));
        Assert.Contains("Срабатывания по сводке Stuttometer: 40000", html);
        Assert.Contains("Подробных записей в файле: 500", html);
        Assert.Contains("Полноту подробных записей проверить нельзя", html);
        Assert.Contains("Аудиособытия по сводке: 7", html);
        Assert.Contains("Эпизоды неровного ритма по сводке: 3", html);
        Assert.Contains("подробных аудиозаписей в этом файле нет", html);
        Assert.Contains("не распределение всей сводки", html);
        Assert.Contains("Это не длительность сеанса", html);
        Assert.Contains("FPS неизвестен", html);
        Assert.DoesNotContain("ExampleRemote.exe", html);
        Assert.DoesNotContain("ExampleTool.exe", html);
        Assert.DoesNotContain("9000000", html);
        Assert.Null(main.Session);
        Assert.False(page.HasResult);
    }

    [Fact]
    public async Task ProcessFocusIsManualAndHtmlIsAnExplicitRedactedLocalAction()
    {
        var main = Main(); var page = main.Stutter;
        var svc = (ViewModelTests.FakeServices)main.Services;
        var summary = await StuttometerLocalDetailsTests.Read("""
            {"trigger":{"source":"DXGI_PRESENT_STUTTER","target_process":"GTA5.exe","duration_ms":33}},
            {"trigger":{"source":"AUDIO_GLITCH","glitch_count":2}}
            """);
        await page.ImportStuttometerReportAsync(() => "example.txt", (_,_) => Task.FromResult<StuttometerImportResult?>(new(StuttometerImportStatus.Success,summary)));
        Assert.True(page.HasStuttometerLocalDetails);
        Assert.True(page.HasStuttometerProcessRows);
        Assert.Null(page.SelectedStuttometerProcess);
        Assert.Contains("Выберите вручную",page.StuttometerProcessOverview);
        Assert.Contains("Аудио: 1 отдельных",page.StuttometerReportText);
        Assert.Contains("микшер OBS",page.StuttometerNextChecks);
        Assert.Empty(svc.Opened);
        page.SelectedStuttometerProcess = Assert.Single(page.StuttometerProcessOptions);
        Assert.Contains("GTA5.exe",page.StuttometerFocusText);
        Assert.True(page.OpenStuttometerHtmlCommand.CanExecute(null));
        await page.OpenStuttometerHtmlCommand.ExecuteAsync(null);
        var path = Assert.Single(svc.Opened);
        Assert.StartsWith("stuttometer-",Path.GetFileName(path));
        var html = System.Net.WebUtility.HtmlDecode(File.ReadAllText(path));
        Assert.DoesNotContain("GTA5.exe",html);
        Assert.Contains("Процесс 1 (выбран вручную)",html);
        Assert.Null(main.Session);
        Assert.False(page.HasResult);
        main.Navigate(main.Home);
        Assert.Null(page.SelectedStuttometerProcess);
        Assert.False(page.HasStuttometerLocalDetails);
        Assert.False(page.OpenStuttometerHtmlCommand.CanExecute(null));
    }

    [Fact]
    public async Task AudioOnlyShowsActionableLocalDetailsWithoutInventingAProcess()
    {
        var page = Main().Stutter;
        var summary = await StuttometerLocalDetailsTests.Read("""
            {"trigger":{"source":"AUDIO_GLITCH","glitch_count":2,"target_process":"GTA5.exe"}}
            """);
        await page.ImportStuttometerReportAsync(() => "example.txt", (_,_) => Task.FromResult<StuttometerImportResult?>(new(StuttometerImportStatus.Success,summary)));
        Assert.True(page.HasStuttometerLocalDetails);
        Assert.False(page.HasStuttometerProcessRows);
        Assert.Empty(page.StuttometerProcessOptions);
        Assert.Null(page.SelectedStuttometerProcess);
        Assert.Contains("источник аудио и причина неизвестны",page.StuttometerReportText);
        Assert.Contains("микшер Windows",page.StuttometerNextChecks);
        Assert.DoesNotContain("Кадровые срабатывания: повторите",page.StuttometerNextChecks);
        Assert.True(page.OpenStuttometerHtmlCommand.CanExecute(null));
    }

    private sealed class NeverStartMonitor : Opti.Workflow.Monitoring.IMonitoringService
    {
        public int Calls { get; private set; }
        public Task<Opti.Workflow.Monitoring.MonitoringResult> RunAsync(Opti.Workflow.Monitoring.MonitoringDuration duration,
            IProgress<Opti.Workflow.Monitoring.MonitoringProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new Xunit.Sdk.XunitException("Navigation must not start monitoring.");
        }
    }

    private static async Task ImportLocalDetails(StutterViewModel page)
    {
        var summary = await StuttometerLocalDetailsTests.Read(
            """{"trigger":{"source":"DXGI_PRESENT_STUTTER","target_process":"fixture.exe","duration_ms":33}}""");
        await page.ImportStuttometerReportAsync(() => "synthetic.txt", (_, _) =>
            Task.FromResult<StuttometerImportResult?>(new(StuttometerImportStatus.Success, summary)));
    }

    [Fact]
    public async Task ValidImportLinkNavigatesThroughExactHomeRailWithoutStartingAnything()
    {
        var main = Main();
        var page = main.Stutter;
        var host = (ViewModelTests.FakeServices)main.Services;
        var monitor = new NeverStartMonitor();
        host.SystemMonitoring = monitor;
        host.Confirm = (_, _) => throw new Xunit.Sdk.XunitException("Navigation must not ask for action consent.");
        Assert.False(page.CanOpenStuttometerBrainCheck);
        Assert.False(page.OpenStuttometerBrainCheckCommand.CanExecute(null));
        await ImportLocalDetails(page);
        Assert.True(page.CanOpenStuttometerBrainCheck);
        Assert.True(page.OpenStuttometerBrainCheckCommand.CanExecute(null));
        Assert.False(main.Nav[3].IsEnabled);
        Assert.Same(main.Home, main.Nav[3].Page()); // comparison placeholder is not the Home rail entry
        page.OpenStuttometerBrainCheckCommand.Execute(null);
        Assert.Same(main.Home, main.CurrentPage);
        Assert.True(main.Nav[0].IsActive);
        Assert.False(main.Nav[3].IsActive);
        Assert.False(page.CanOpenStuttometerBrainCheck);
        Assert.False(page.OpenStuttometerBrainCheckCommand.CanExecute(null));
        Assert.Null(main.Session);
        Assert.False(main.QuickMonitor.IsRunning);
        Assert.False(main.Home.IsAnalyzing);
        Assert.Equal(0, monitor.Calls);
        Assert.Empty(host.Journal.GetAll());
        Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
        Assert.Empty(host.Opened);
    }

    [Fact]
    public async Task LinkIsUnavailableForBusyDisabledOrStalePageAndFailedImport()
    {
        var main = Main();
        var page = main.Stutter;
        await ImportLocalDetails(page);

        void Unavailable()
        {
            Assert.False(page.CanOpenStuttometerBrainCheck);
            Assert.False(page.OpenStuttometerBrainCheckCommand.CanExecute(null));
            page.OpenStuttometerBrainCheckCommand.Execute(null); // direct late invocation also respects route gates
            Assert.Same(page, main.CurrentPage);
        }

        page.IsRunning = true;
        Unavailable();
        page.IsRunning = false;
        page.IsSavingStuttometerHtml = true;
        Unavailable();
        page.IsSavingStuttometerHtml = false;
        main.QuickMonitor.IsRunning = true;
        Unavailable();
        main.QuickMonitor.IsRunning = false;
        main.Home.IsAnalyzing = true;
        Unavailable();
        main.Home.IsAnalyzing = false;

        main.Nav[0].IsEnabled = false;
        Unavailable();
        main.Nav[0].IsEnabled = true;
        Assert.True(page.CanOpenStuttometerBrainCheck);

        // A canceled picker retains the last valid report but hides navigation
        // during the admitted picker operation.
        await page.ImportStuttometerReportAsync(() => { Unavailable(); return null; });
        Assert.True(page.CanOpenStuttometerBrainCheck);
        var demo = page.OfflineLab.StartDemoCommand.ExecuteAsync(null);
        try
        {
            Assert.True(page.OfflineLab.IsBusy);
            Unavailable();
        }
        finally
        {
            page.OfflineLab.CancelDemoCommand.Execute(null);
            await demo.WaitAsync(Deadline);
        }
        Assert.True(page.CanOpenStuttometerBrainCheck);
        await page.ImportStuttometerReportAsync(() => "synthetic.json", (_, _) =>
            Task.FromResult<StuttometerImportResult?>(new(StuttometerImportStatus.InvalidJson)));
        Unavailable();
        await ImportLocalDetails(page);
        await page.ImportStuttometerReportAsync(() => throw new IOException("PRIVATE_FIXTURE"));
        Assert.False(page.HasStuttometerLocalDetails);
        Unavailable();
        await ImportLocalDetails(page);
        main.Navigate(main.Home);
        Assert.False(page.OpenStuttometerBrainCheckCommand.CanExecute(null));
        page.OpenStuttometerBrainCheckCommand.Execute(null);
        Assert.Same(main.Home, main.CurrentPage);
        main.Navigate(page);
        Unavailable(); // a previous page's import can never revive the link
        Assert.Empty(main.Services.Journal.GetAll());
    }

    private static async Task ImportAudioEvidence(StutterViewModel page, bool detail, int summaryCount = 0, bool knownToolVersion = true)
    {
        string row = detail ? """{"trigger":{"source":"AUDIO_GLITCH","reason":"AUDIO_BUFFER_UNDERRUN","glitch_count":2,"audio_origin_pid":42,"device":"PRIVATE_ENDPOINT"}}""" : "{}";
        string version = knownToolVersion ? ",\"tool_version\":\"0.16.2\"" : "";
        string json = "{\"session_schema\":\"1.1\"" + version + ",\"reports\":[" + row + "],\"benchmark_summary\":{\"schema_version\":\"1.5\",\"audio_glitches_detected\":" + summaryCount + "}}";
        await page.ImportStuttometerReportAsync(() => "synthetic.json", async (_, ct) =>
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            return await StuttometerSessionImport.ReadAsync(stream, ct);
        });
        Assert.Equal("Отчёт прочитан.", page.StuttometerReportAnnouncement);
        Assert.Equal(knownToolVersion, page.HasStuttometerLocalDetails);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 8)]
    public async Task AudioReviewOpensOnlyFixedWindowsMixerAndPreservesCurrentReport(bool detail, int summaryCount)
    {
        var main = Main(); var page = main.Stutter;
        var host = (ViewModelTests.FakeServices)main.Services;
        host.Confirm = (_, _) => throw new Xunit.Sdk.XunitException("Read-only page navigation requires no change consent.");
        Assert.False(page.CanOpenStuttometerAudioMixer);
        await ImportAudioEvidence(page, detail, summaryCount);
        Assert.True(page.CanOpenStuttometerAudioMixer);
        Assert.False(page.CanOpenStuttometerAudioDrivers); // no local package snapshot
        Assert.DoesNotContain("PRIVATE_ENDPOINT", page.StuttometerReportText);
        var report = page.StuttometerReportText;
        page.OpenStuttometerAudioMixerCommand.Execute(null);
        Assert.Equal("ms-settings:apps-volume", Assert.Single(host.Opened));
        Assert.Equal(1, host.StuttometerAudioMixerRequests);
        Assert.Same(page, main.CurrentPage);
        Assert.Equal(report, page.StuttometerReportText);
        Assert.Null(main.Session);
        Assert.False(page.IsRunning);
        Assert.Empty(host.Journal.GetAll());
        Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));

        host.StuttometerAudioMixerResult = LocalReportOpenResult.Failed;
        page.OpenStuttometerAudioMixerCommand.Execute(null);
        Assert.Equal(2, host.StuttometerAudioMixerRequests);
        Assert.Single(host.Opened);
        Assert.Contains("настройки не менялись", main.Toast);
        Assert.Equal(report, page.StuttometerReportText);
    }

    [Fact]
    public async Task AudioRoutesRejectNoEvidenceBusyAndInvalidatedReport()
    {
        var main = Main(); var page = main.Stutter;
        var host = (ViewModelTests.FakeServices)main.Services;
        await ImportAudioEvidence(page, false);
        Assert.False(page.OpenStuttometerAudioMixerCommand.CanExecute(null));
        page.OpenStuttometerAudioMixerCommand.Execute(null);
        Assert.Equal(0, host.StuttometerAudioMixerRequests);
        await ImportAudioEvidence(page, true, 8, knownToolVersion: false);
        Assert.False(page.OpenStuttometerAudioMixerCommand.CanExecute(null));
        page.OpenStuttometerAudioMixerCommand.Execute(null);
        Assert.Equal(0, host.StuttometerAudioMixerRequests);
        await ImportAudioEvidence(page, true);
        page.IsSavingStuttometerHtml = true;
        Assert.False(page.OpenStuttometerAudioMixerCommand.CanExecute(null));
        page.OpenStuttometerAudioMixerCommand.Execute(null);
        page.IsSavingStuttometerHtml = false;
        main.QuickMonitor.IsRunning = true;
        page.OpenStuttometerAudioMixerCommand.Execute(null);
        main.QuickMonitor.IsRunning = false;
        Assert.Equal(0, host.StuttometerAudioMixerRequests);
        await page.ImportStuttometerReportAsync(() => "bad.json", (_, _) =>
            Task.FromResult<StuttometerImportResult?>(new(StuttometerImportStatus.InvalidJson)));
        page.OpenStuttometerAudioMixerCommand.Execute(null);
        Assert.Equal(0, host.StuttometerAudioMixerRequests);

        await ImportAudioEvidence(page, true);
        // Reentrant UI notification invalidates the owner before the service request.
        bool invalidated = false;
        page.PropertyChanged += (_, e) =>
        {
            if (!invalidated && e.PropertyName == nameof(page.CanOpenStuttometerAudioMixer))
            {
                invalidated = true;
                main.Navigate(main.Home);
            }
        };
        page.OpenStuttometerAudioMixerCommand.Execute(null);
        Assert.True(invalidated);
        Assert.Same(main.Home, main.CurrentPage);
        Assert.Equal(0, host.StuttometerAudioMixerRequests);
        main.Navigate(page);
        Assert.False(page.OpenStuttometerAudioMixerCommand.CanExecute(null));
        Assert.Empty(host.Opened);
        Assert.Empty(host.Journal.GetAll());
    }

    [Fact]
    public async Task ReportedAudioCanNavigateToExistingInstalledPackageSnapshotOnly()
    {
        var main = Main(); var page = main.Stutter;
        var host = (ViewModelTests.FakeServices)main.Services;
        main.Session = new Opti.Workflow.Sessions.TuneSession { Profile = new Opti.Core.Profile.SystemProfile
        {
            Drivers = { new() { Category = Opti.Core.Profile.DriverCategory.Audio, DeviceName = "Audio device", Provider = "Microsoft" } },
        }};
        // Nav enabled by real session lifecycle; do not bypass disabled route.
        Assert.True(main.Nav[4].IsEnabled);
        await ImportAudioEvidence(page, true);
        Assert.True(page.CanOpenStuttometerAudioDrivers);
        var audioPackage = Assert.Single(main.Session!.Profile!.Drivers);
        audioPackage.DeviceName = " ";
        Assert.False(page.CanOpenStuttometerAudioDrivers);
        page.OpenStuttometerAudioDriversCommand.Execute(null);
        Assert.Same(page, main.CurrentPage);
        audioPackage.DeviceName = "Audio device";
        Assert.True(page.CanOpenStuttometerAudioDrivers);
        // Existing attention filter belongs to the user: a temporary audio scope never resets it.
        main.Drivers.OnlyAttention = true;
        main.Nav[4].IsEnabled = false;
        page.OpenStuttometerAudioDriversCommand.Execute(null);
        Assert.Same(page, main.CurrentPage);
        main.Nav[4].IsEnabled = true;
        page.OpenStuttometerAudioDriversCommand.Execute(null);
        Assert.Same(main.Drivers, main.CurrentPage);
        Assert.True(main.Nav[4].IsActive);
        Assert.True(main.Drivers.OnlyAttention);
        Assert.True(main.Drivers.AudioReviewActive);
        Assert.False(main.Drivers.ShowAttentionFilter);
        Assert.Equal(Opti.Core.Profile.DriverCategory.Audio, Assert.Single(main.Drivers.Groups).Category);
        Assert.False(page.CanOpenStuttometerAudioDrivers);
        Assert.Empty(host.Opened);
        Assert.Empty(host.Journal.GetAll());
        Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
    }

    [Fact]
    public async Task ImportedAudioFocusRevealsActualPackagesAndOfficialLinksWithoutResettingFilter()
    {
        var main = Main(); var page = main.Stutter;
        var host = (ViewModelTests.FakeServices)main.Services;
        const string audioUrl = "https://pcsupport.lenovo.com/";
        var owner = new Opti.Workflow.Sessions.TuneSession { Profile = new Opti.Core.Profile.SystemProfile
        {
            Device = new() { IsLaptop = true, Manufacturer = "LENOVO" },
            Drivers = {
                new() { Category = Opti.Core.Profile.DriverCategory.Audio, DeviceName = "Realtek Audio", Provider = "Realtek",
                    Version = "6.0.1.1234", HardwareId = @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0256&SUBSYS_123410EC&REV_1001" },
                new() { Category = Opti.Core.Profile.DriverCategory.Display, DeviceName = "Other display", Provider = "Microsoft" },
            },
        }};
        main.Session = owner;
        main.Drivers.OnlyAttention = true;
        main.Navigate(main.Drivers);
        Assert.Empty(main.Drivers.Groups);
        main.Navigate(page);
        await ImportAudioEvidence(page, true);
        Assert.True(page.OpenStuttometerAudioDriversCommand.CanExecute(null));
        page.OpenStuttometerAudioDriversCommand.Execute(null);
        Assert.Same(main.Drivers, main.CurrentPage);
        Assert.Same(owner, main.Session);
        Assert.True(main.Drivers.AudioReviewActive);
        Assert.True(main.Drivers.OnlyAttention);
        Assert.False(main.Drivers.ShowAttentionFilter);
        var group = Assert.Single(main.Drivers.Groups);
        Assert.Equal(Opti.Core.Profile.DriverCategory.Audio, group.Category);
        var audio = Assert.Single(group.Rows);
        Assert.Equal(audioUrl, audio.Url);
        Assert.Contains("активный выход", audio.Details);
        Assert.DoesNotContain("VEN_", audio.Details);
        Assert.Empty(host.Opened); // navigation is not opening any external destination
        Assert.False(main.Drivers.OpenLinkCommand.CanExecute("https://example.invalid/"));
        Assert.True(main.Drivers.OpenLinkCommand.CanExecute(audio.Url));
        main.Drivers.OpenLinkCommand.Execute(audio.Url);
        Assert.Equal(audioUrl, Assert.Single(host.Opened));
        Assert.True(main.Drivers.ClearAudioReviewCommand.CanExecute(null));
        main.Drivers.ClearAudioReviewCommand.Execute(null);
        Assert.False(main.Drivers.AudioReviewActive);
        Assert.True(main.Drivers.ShowAttentionFilter);
        Assert.True(main.Drivers.OnlyAttention);
        Assert.Empty(main.Drivers.Groups);
        Assert.False(main.Drivers.OpenLinkCommand.CanExecute(audioUrl));

        // The temporary scope automatically retires on an ordinary navigation.
        main.Navigate(page);
        await ImportAudioEvidence(page, true);
        page.OpenStuttometerAudioDriversCommand.Execute(null);
        Assert.True(main.Drivers.AudioReviewActive);
        main.Navigate(main.Home);
        Assert.False(main.Drivers.AudioReviewActive);
        main.Navigate(main.Drivers);
        Assert.True(main.Drivers.OnlyAttention);
        Assert.Empty(main.Drivers.Groups);
        Assert.Single(host.Opened);
        Assert.Empty(host.Journal.GetAll());
        Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
    }

    [Fact]
    public async Task AudioFocusRejectsReentrantSessionRoundtripDuringNavigation()
    {
        var main = Main(); var page = main.Stutter;
        var host = (ViewModelTests.FakeServices)main.Services;
        var owner = new Opti.Workflow.Sessions.TuneSession { Profile = new Opti.Core.Profile.SystemProfile
        {
            Drivers = { new() { Category = Opti.Core.Profile.DriverCategory.Audio, DeviceName = "Audio package", Provider = "Microsoft" } },
        }};
        main.Session = owner;
        main.Drivers.OnlyAttention = true;
        await ImportAudioEvidence(page, true);
        bool changed = false;
        main.PropertyChanged += (_, e) =>
        {
            if (!changed && e.PropertyName == nameof(MainViewModel.CurrentPage) && ReferenceEquals(main.CurrentPage, main.Drivers))
            {
                changed = true;
                main.Session = new Opti.Workflow.Sessions.TuneSession { Profile = new Opti.Core.Profile.SystemProfile() };
                main.Session = owner;
            }
        };
        page.OpenStuttometerAudioDriversCommand.Execute(null);
        Assert.True(changed);
        Assert.Same(owner, main.Session);
        Assert.Same(main.Drivers, main.CurrentPage);
        Assert.False(main.Drivers.AudioReviewActive);
        Assert.True(main.Drivers.OnlyAttention);
        Assert.Empty(main.Drivers.Groups);
        Assert.Empty(host.Opened);
        Assert.Empty(host.Journal.GetAll());
        Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
    }

    [Fact]
    public void ReadOnlyImportIsASeparateKeyboardReachableCardAboveTheExistingResult()
    {
        static XElement Load()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "StutterView.xaml");
                if (File.Exists(path)) return XElement.Load(path);
            }
            throw new FileNotFoundException("StutterView.xaml");
        }
        var page = Load();
        var button = page.Descendants().Single(e => (string?)e.Attribute("Command") == "{Binding OpenStuttometerReportCommand}");
        Assert.Null(button.Attribute("Click"));
        Assert.Null(button.Attribute("CommandParameter"));
        Assert.Equal("{Binding CanImportStuttometerReport}", (string?)button.Attribute("IsEnabled"));
        Assert.Equal("{StaticResource FocusRing}", (string?)button.Attribute("FocusVisualStyle"));
        var card = button.Ancestors().First(e => e.Name.LocalName == "Border");
        Assert.Contains(card.Ancestors(), e => e.Name.LocalName == "ScrollViewer");
        Assert.Contains(card.Descendants(), e => (string?)e.Attribute("Text") == "Opti только читает выбранный файл. Настройки не меняются.");
        var result = card.Descendants().Single(e => (string?)e.Attribute("Text") == "{Binding StuttometerReportDetailText}");
        Assert.Equal("Wrap", (string?)result.Attribute("TextWrapping"));
        Assert.Null(result.Attribute("AutomationProperties.LiveSetting")); // Byte progress must not announce repeatedly.
        var live = card.Descendants().Single(e => (string?)e.Attribute("Text") == "{Binding StuttometerReportAnnouncement, NotifyOnTargetUpdated=True}");
        Assert.Equal("Polite", (string?)live.Attribute("AutomationProperties.LiveSetting"));
        Assert.Equal("OnImportStatusUpdated", (string?)live.Attribute("TargetUpdated"));
        Assert.Equal("True", (string?)live.Attribute("Focusable"));
        Assert.Equal("False", (string?)live.Attribute("KeyboardNavigation.IsTabStop"));
        Assert.True(XNode.DocumentOrderComparer.Compare(live,button)<0);
        Assert.Equal("OnImportOpenEnabledChanged", (string?)button.Attribute("IsEnabledChanged"));
        var overview = Assert.Single(card.Descendants(), e => (string?)e.Attribute("Text") == "{Binding StuttometerProcessOverview}");
        Assert.Contains(overview.Ancestors(), e => ((string?)e.Attribute("Visibility"))?.Contains("HasStuttometerLocalDetails") == true);
        Assert.DoesNotContain(overview.Ancestors(), e => ((string?)e.Attribute("Visibility"))?.Contains("HasStuttometerProcessRows") == true);
        var selector = Assert.Single(card.Descendants(), e => (string?)e.Attribute("ItemsSource") == "{Binding StuttometerProcessOptions}");
        Assert.Equal("False", (string?)selector.Attribute("IsSynchronizedWithCurrentItem"));
        Assert.Equal("{Binding CanImportStuttometerReport}", (string?)selector.Attribute("IsEnabled"));
        var next = Assert.Single(card.Descendants(), e => (string?)e.Attribute("Text") == "{Binding StuttometerNextChecks}");
        var homeLink = Assert.Single(card.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "StuttometerOpenBrainCheck");
        Assert.Equal("К проверке ПК", (string?)homeLink.Attribute("Content"));
        Assert.Equal("{StaticResource LinkButton}", (string?)homeLink.Attribute("Style"));
        Assert.Equal("{Binding OpenStuttometerBrainCheckCommand}", (string?)homeLink.Attribute("Command"));
        Assert.Equal("{Binding CanOpenStuttometerBrainCheck, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}", (string?)homeLink.Attribute("Visibility"));
        Assert.Equal("{StaticResource FocusRing}", (string?)homeLink.Attribute("FocusVisualStyle"));
        Assert.Contains("Переход не запускает проверку", (string?)homeLink.Attribute("AutomationProperties.HelpText"));
        Assert.Contains("FPS не измеряется", (string?)homeLink.Attribute("AutomationProperties.HelpText"));
        Assert.Contains(homeLink.Ancestors(), e => ((string?)e.Attribute("Visibility"))?.Contains("HasStuttometerLocalDetails") == true);
        Assert.True(XNode.DocumentOrderComparer.Compare(next, homeLink) < 0);
        Assert.Null(homeLink.Attribute("IsDefault"));
        Assert.Null(homeLink.Attribute("CommandParameter"));
        Assert.Null(homeLink.Attribute("Click"));
        foreach (var route in new[] { "AudioMixer", "AudioDrivers" })
        {
            var audioLink = Assert.Single(card.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == $"StuttometerOpen{route}");
            Assert.Equal($"{{Binding OpenStuttometer{route}Command}}", (string?)audioLink.Attribute("Command"));
            Assert.Equal($"{{Binding CanOpenStuttometer{route}, Converter={{StaticResource BoolToVis}}, FallbackValue=Collapsed}}", (string?)audioLink.Attribute("Visibility"));
            Assert.Equal("{StaticResource FocusRing}", (string?)audioLink.Attribute("FocusVisualStyle"));
            if(route == "AudioDrivers")
            {
                Assert.Equal("Драйверы звука", (string?)audioLink.Attribute("Content"));
                Assert.Contains("Фильтр сохранится", (string?)audioLink.Attribute("AutomationProperties.HelpText"));
            }
            Assert.Null(audioLink.Attribute("CommandParameter"));
            Assert.Null(audioLink.Attribute("Click"));
            Assert.Contains(audioLink.Ancestors(), e => ((string?)e.Attribute("Visibility"))?.Contains("HasStuttometerLocalDetails") == true);
        }
        var cancel = Assert.Single(card.Descendants(), e => (string?)e.Attribute("Command") == "{Binding CancelStuttometerImportCommand}");
        Assert.Equal("{Binding CancelStuttometerImportCommand}", (string?)cancel.Attribute("Command"));
        Assert.Equal("{StaticResource FocusRing}", (string?)cancel.Attribute("FocusVisualStyle"));
    }

    public void Dispose() => _temp.Delete(recursive: true);
}
