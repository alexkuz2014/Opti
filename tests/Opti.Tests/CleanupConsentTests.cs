using Opti.Fixes.Backends;
using Opti.ViewModels;
using Opti.Workflow.Cleanup;

namespace Opti.Tests;

public sealed class CleanupConsentTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-consent-");
    private readonly ViewModelTests.FakeServices _services;
    public CleanupConsentTests() => _services = new(_root.FullName, "desktop-rtx", _ => 8);
    public void Dispose() => _root.Delete(recursive: true);

    private (FolderCleanupTarget Target, string File) Add(string name, int bytes = 3072)
    {
        string dir = _root.CreateSubdirectory(name).FullName;
        string file = Path.Combine(dir, "cached.bin");
        File.WriteAllBytes(file, new byte[bytes]);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-8));
        var target = new FolderCleanupTarget(name, name, $"Назначение: {name}", () => [dir],
            TimeSpan.FromDays(1), caution: $"Последствия: {name}");
        _services.Cleanup.Add(target);
        return (target, file);
    }

    private async Task<CleanupViewModel> OpenAsync()
    {
        var main = new MainViewModel(_services);
        var page = main.Cleanup;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(page.IsBusy) && !page.IsBusy) ready.TrySetResult();
        };
        main.NavigateToCommand.Execute(main.Nav.Single(n => ReferenceEquals(n.Page(), page)));
        Assert.Same(page, main.CurrentPage);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return page;
    }

    [Fact]
    public async Task NavigationAndSelectionNeverAuthorizeEvenCaches_DecliningLastCancelsWholeBatch()
    {
        var (_, first) = Add("Кеш игры");
        var (_, second) = Add("Кеш браузера", 1024);
        var (_, other) = Add("Пропустить");
        _services.Cleanup.Add(new RecycleBinTarget(() => (0, 9000, 5)));
        var prompts = new List<string>();
        var intact = new List<bool>();
        _services.Confirm = (_, body) =>
        {
            prompts.Add(body);
            intact.Add(File.Exists(first) && File.Exists(second));
            return Task.FromResult(prompts.Count != 2);
        };

        var page = await OpenAsync();
        Assert.All(page.Items, item => Assert.False(item.IsChecked));
        Assert.False(page.CleanCommand.CanExecute(null));
        await page.CleanCommand.ExecuteAsync(null);
        Assert.Empty(prompts);
        page.SelectAllCommand.Execute(null);
        page.AutoItems[2].IsChecked = false;
        Assert.False(Assert.Single(page.ManualItems).IsChecked);
        await page.CleanCommand.ExecuteAsync(null);

        Assert.Equal(2, prompts.Count);
        Assert.All(intact, Assert.True);
        Assert.Contains("Категория 1 из 2", prompts[0]);
        Assert.Contains("Кеш игры: 3 КБ по оценке", prompts[0]);
        Assert.Contains("Кеш браузера: 1 КБ по оценке", prompts[1]);
        Assert.Contains("Назначение: Кеш игры", prompts[0]);
        Assert.Contains("Последствия: Кеш браузера", prompts[1]);
        Assert.All(prompts, body =>
        {
            Assert.Contains("необратимо", body);
            Assert.Contains("отменит весь выбор", body);
            Assert.DoesNotContain("Пропустить", body);
            Assert.DoesNotContain("Корзина", body);
        });
        Assert.True(File.Exists(first) && File.Exists(second) && File.Exists(other));
        Assert.Null(page.DiskSpaceObservation);
        Assert.Null(page.ResultText);

        // Первая галочка согласия тоже аннулирована: нужно получить оба ответа заново.
        await page.CleanCommand.ExecuteAsync(null);
        Assert.Equal(4, prompts.Count);
        Assert.All(intact, Assert.True);
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
        Assert.True(File.Exists(other));
        Assert.Contains("Удалено объектов: 2", page.ResultText);
        Assert.Contains("Размер удалённых файлов: 4 КБ", page.ResultText);
        Assert.All(page.Items, item => Assert.False(item.IsChecked));
    }

    [Fact]
    public async Task RawCallAndClonedSameSizeEstimateCannotDelete_ExplicitPreviewIsSingleUse()
    {
        var (target, file) = Add("Кеш");
        ICleanupTarget generic = target;
        Assert.NotEmpty((await generic.CleanAsync()).Errors);
        var preview = await target.EstimateAsync();
        Assert.NotEmpty((await generic.CleanAsync()).Errors);
        Assert.NotEmpty((await target.CleanPreviewAsync(preview with { })).Errors);
        Assert.True(File.Exists(file));
        Assert.True(target.IsCurrentPreview(preview));
        Assert.Equal(1, (await target.CleanPreviewAsync(preview)).Deleted);
        Assert.False(target.IsCurrentPreview(preview));
        Assert.NotEmpty((await target.CleanPreviewAsync(preview)).Errors);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SelectionRoundTripOrIdenticalRemeasureDuringPromptInvalidatesWholeBatch(bool remeasure)
    {
        var (target, first) = Add("Первый");
        var (_, second) = Add("Второй");
        var page = await OpenAsync();
        page.SelectAllCommand.Execute(null);
        int prompts = 0;
        _services.Confirm = async (_, _) =>
        {
            prompts++;
            if (remeasure) await target.EstimateAsync();
            else
            {
                page.AutoItems[1].IsChecked = false;
                page.AutoItems[1].IsChecked = true;
            }
            return true;
        };
        await page.CleanCommand.ExecuteAsync(null);
        Assert.Equal(1, prompts);
        Assert.True(File.Exists(first) && File.Exists(second));
        Assert.Null(page.DiskSpaceObservation);
        Assert.Null(page.ResultText);
    }

    [Fact]
    public async Task LaterScopeDriftStopsPendingCategoryEvenAfterAllDialogsWereApproved()
    {
        var (_, first) = Add("Первый");
        var (_, second) = Add("Второй");
        var page = await OpenAsync();
        page.SelectAllCommand.Execute(null);
        int prompts = 0;
        _services.Confirm = (_, _) => { prompts++; return Task.FromResult(true); };
        page.AutoItems[0].PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CleanupItem.LastResult)) page.AutoItems[1].IsChecked = false;
        };
        await page.CleanCommand.ExecuteAsync(null);
        Assert.Equal(2, prompts);
        Assert.False(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.Contains("Пропущено: 1", page.ResultText);
        Assert.Contains("Не обработано", page.AutoItems[1].LastResult);
        Assert.Equal(Palette.Warn, page.ResultTone);
    }

    [Fact]
    public async Task MissingConsentSurfaceFailsClosedBeforeAnyDiskObservation()
    {
        var (_, file) = Add("Кеш");
        var page = await OpenAsync();
        page.SelectAllCommand.Execute(null);
        _services.Confirm = (_, _) => throw new InvalidOperationException();
        await page.CleanCommand.ExecuteAsync(null);
        Assert.True(File.Exists(file));
        Assert.True(page.IsIdle);
        Assert.Null(page.ResultText);
        Assert.Null(page.DiskSpaceObservation);
    }

    [Theory]
    [InlineData(22, "+2 КБ")]
    [InlineData(20, "без изменений")]
    [InlineData(18, "−2 КБ")]
    public async Task LiveVolumeDeltaIsSeparateFromDeletedFileSizes(int after, string change)
    {
        var (_, file) = Add("Кеш");
        var events = new List<string>();
        _services.Confirm = (_, _) => { events.Add("consent"); return Task.FromResult(true); };
        var page = new CleanupViewModel(new MainViewModel(_services), () =>
        {
            bool before = File.Exists(file);
            events.Add(before ? "before" : "after");
            return new("D:", 100 * 1024, (before ? 20 : after) * 1024);
        });
        await page.EstimateCommand.ExecuteAsync(null);
        page.SelectAllCommand.Execute(null);
        await page.CleanCommand.ExecuteAsync(null);

        Assert.Equal(["consent", "before", "after"], events);
        Assert.Contains("Размер удалённых файлов: 3 КБ по оценке", page.ResultText);
        Assert.DoesNotContain("Освобождено", page.ResultText);
        Assert.Contains("Windows D:", page.DiskSpaceObservation);
        Assert.Contains("до: 20 КБ", page.DiskSpaceObservation);
        Assert.Contains($"после: {after} КБ", page.DiskSpaceObservation);
        Assert.Contains(change, page.DiskSpaceObservation);
        Assert.Contains("не размер удалённых файлов", page.DiskSpaceObservation);
        Assert.Contains("Другие диски не измерялись", page.DiskSpaceObservation);
    }

    [Fact]
    public async Task ReceiptKeepsTheOriginalEstimateSeparateFromWhatWasRemovedAndRescanned()
    {
        var (_, first) = Add("Кеш");
        var other = Path.Combine(Path.GetDirectoryName(first)!, "changed.bin");
        File.WriteAllBytes(other, new byte[1024]);
        File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(-8));
        var page = await OpenAsync();
        page.SelectAllCommand.Execute(null);
        _services.Confirm = (_, _) =>
        {
            File.WriteAllBytes(other, new byte[2048]);
            File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(-7));
            return Task.FromResult(true);
        };
        await page.CleanCommand.ExecuteAsync(null);

        Assert.False(File.Exists(first));
        Assert.True(File.Exists(other));
        Assert.Contains("Выбрано до очистки: 2 · ≈ 4 КБ", page.ResultText);
        Assert.Contains("Удалено объектов: 1", page.ResultText);
        Assert.Contains("Размер удалённых файлов: 3 КБ", page.ResultText);
        Assert.Contains("Пропущено: 1", page.ResultText);
        Assert.Equal(2048, Assert.Single(page.AutoItems).Bytes);
        Assert.False(page.CleanCommand.CanExecute(null));
    }

    [Fact]
    public async Task MissingVolumeEvidenceDoesNotHideCountOrInferFreedSpace()
    {
        var (_, file) = Add("Кеш");
        var page = new CleanupViewModel(new MainViewModel(_services), () =>
            File.Exists(file) ? new("D:", 1000, 300) : throw new UnauthorizedAccessException());
        await page.EstimateCommand.ExecuteAsync(null);
        page.SelectAllCommand.Execute(null);
        await page.CleanCommand.ExecuteAsync(null);
        Assert.False(File.Exists(file));
        Assert.Contains("Удалено объектов: 1", page.ResultText);
        Assert.Contains("Изменение неизвестно", page.DiskSpaceObservation);
        Assert.DoesNotContain("3 КБ", page.DiskSpaceObservation);
    }

    [Theory]
    [InlineData("D:", 1000, 800)]
    [InlineData("C:", 1200, 800)]
    [InlineData("C:", 1000, -1)]
    [InlineData("C:", 1000, 1100)]
    public void InvalidOrDifferentVolumeCannotProduceDelta(string letter, long capacity, long available)
    {
        var text = CleanupDiskReading.Describe(new("C:", 1000, 500), new(letter, capacity, available));
        Assert.Contains("Изменение неизвестно", text);
    }

    [Fact]
    public void TempRedirectAndForeignFilesAreOutsideDescribedScope()
    {
        string local = _root.CreateSubdirectory("Local").FullName;
        string temp = Path.Combine(local, "Temp");
        Assert.Equal(temp, Assert.Single(CleanupCatalog.UserTempRoots(local, temp + Path.DirectorySeparatorChar)));
        Assert.Empty(CleanupCatalog.UserTempRoots(local, Path.Combine(_root.FullName, "Documents", "Temp")));
        Assert.Empty(CleanupCatalog.UserTempRoots(local, "Temp"));
        Assert.True(CleanupCatalog.IsOldOptiReport(Path.Combine(OptiPaths.ReportsDir, "report-session.html")));
        Assert.True(CleanupCatalog.IsOldOptiReport(Path.Combine(OptiPaths.LogsDir, "opti-20261001.log")));
        Assert.False(CleanupCatalog.IsOldOptiReport(Path.Combine(OptiPaths.ReportsDir, "personal.html")));
        Assert.False(CleanupCatalog.IsOldOptiReport(Path.Combine(OptiPaths.ReportsDir, "report-review.pdf")));
        Assert.False(CleanupCatalog.IsOldOptiReport(Path.Combine(OptiPaths.LogsDir, "report-analysis.html")));
    }

    [Fact]
    public void WindowsCatalogEveryDeletionStartsUncheckedAndExplainsPurposeAndRisk()
    {
#pragma warning disable CA1416 // Конструируем только описания. Windows-запросы и делегаты обхода файлов не запускаются.
        var catalog = CleanupCatalog.ForWindows();
#pragma warning restore CA1416
        var destructive = catalog.Where(t => !t.IsManual).ToArray();
        Assert.Contains(destructive, t => t.Id == "shader-cache");
        Assert.Contains(destructive, t => t.Id == "app-caches");
        Assert.All(destructive, t =>
        {
            Assert.IsType<FolderCleanupTarget>(t);
            Assert.False(t.DefaultSelected);
            Assert.False(string.IsNullOrWhiteSpace(t.Description));
            Assert.False(string.IsNullOrWhiteSpace(t.Caution));
        });
        Assert.All(catalog.Where(t => t.Id is "recycle" or "downloads" or "wu-download" or "delivery-optimization"),
            t => Assert.True(t.IsManual));
    }
}
