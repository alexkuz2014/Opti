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
        Assert.Equal("Не удалось открыть локальный файл JSON. Проверьте доступ к файлу и выберите его снова.", page.StuttometerReportText);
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
        var cancel = Assert.Single(card.Descendants(), e => (string?)e.Attribute("Command") == "{Binding CancelStuttometerImportCommand}");
        Assert.Equal("{Binding CancelStuttometerImportCommand}", (string?)cancel.Attribute("Command"));
        Assert.Equal("{StaticResource FocusRing}", (string?)cancel.Attribute("FocusVisualStyle"));
    }

    public void Dispose() => _temp.Delete(recursive: true);
}
