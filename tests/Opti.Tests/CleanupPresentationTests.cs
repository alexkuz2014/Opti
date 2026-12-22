using Opti.ViewModels;
using Opti.Workflow.Cleanup;

namespace Opti.Tests;

public sealed class CleanupPresentationTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-clean-view-");
    private readonly ViewModelTests.FakeServices _svc;
    private readonly MainViewModel _main;
    private CleanupViewModel Page => _main.Cleanup;

    public CleanupPresentationTests()
    {
        _svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8);
        _main = new MainViewModel(_svc);
    }

    public void Dispose() => _dir.Delete(recursive: true);

    private sealed class Target(string id) : ICleanupTarget
    {
        public string Id => id;
        public string Title => id;
        public string Description => "";
        public bool DefaultSelected { get; init; } = true;
        public string? Caution { get; init; }
        public bool IsManual { get; init; }
        public string? ManualUri => null;
        public int CleanCalls { get; private set; }
        public Func<Task<CleanupEstimate>> Estimate { get; set; } = () => Task.FromResult(new CleanupEstimate(6144, 3));
        public CleanupResult Result { get; init; } = new();
        public IReadOnlyList<CleanupDetail> Details { get; init; } = [];
        public Task<CleanupEstimate> EstimateAsync(CancellationToken ct = default) => Estimate();
        public Task<CleanupResult> CleanAsync(CancellationToken ct = default)
        {
            CleanCalls++;
            return Task.FromResult(Result);
        }
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(0, true)]
    public void Space_PartialResultsShowTheUnlistedRemainderAndUseAllMeasuredBytes(int skipped, bool limited)
    {
        var scan = new SpaceScanResult([new(Path.Combine("nested", "video.mp4"), 450), new("notes.txt", 100)],
            FileCount: 11, Bytes: 750, Skipped: skipped, LimitReached: limited);
        var display = SpaceOverview.From(scan);

        Assert.Equal(Palette.Warn, display.Tone);
        Assert.Contains("частично", display.Title);
        Assert.Contains("750 Б", display.Summary);
        Assert.Contains(limited ? "подпапку" : "Пропущено объектов: 2", display.Summary);
        Assert.Equal("video.mp4", display.Files[0].Name);
        Assert.Equal("nested", display.Files[0].Subfolder);
        Assert.Equal(60, display.Files[0].Share);
        Assert.Contains("9 · 200 Б", display.Remainder);
    }

    [Fact]
    public void Space_NoEvidenceIsDifferentFromZeroLengthFilesAndFromEmptyFolder()
    {
        var unknown = SpaceOverview.From(new([], 0, 0, 1, true));
        var empty = SpaceOverview.From(new([], 0, 0, 0, false));
        var zero = SpaceOverview.From(new([new("empty.txt", 0)], 1, 0, 0, false));

        Assert.Contains("не удалось", unknown.Summary);
        Assert.DoesNotContain("не найдено", unknown.Summary);
        Assert.Contains("не найдено", empty.Summary);
        Assert.False(zero.HasSize);
        Assert.Equal("—", Assert.Single(zero.Files).ShareText);
        Assert.Equal("<0,1%", new SpaceFileRow("tiny", 1, 0.0002).ShareText);
    }

    [Fact]
    public async Task FailedRemeasure_ClearsStaleSizesAndDetailsAndDisablesCleanup()
    {
        var auto = new Target("cache");
        var manual = new Target("videos") { IsManual = true, Details = [new("video", "video.mkv", 6144)] };
        _svc.Cleanup.AddRange([auto, manual]);
        await Page.EstimateAsync();

        Assert.Equal(3, Assert.Single(Page.AutoItems).Files);
        Assert.Contains("6 КБ", Page.TotalText);
        var row = Assert.Single(Page.ManualItems);
        Assert.False(row.IsChecked);
        Assert.Single(row.Details);
        Assert.Contains("в списке: 1", row.CountText);
        auto.Estimate = () => throw new IOException("offline");
        manual.Estimate = () => throw new UnauthorizedAccessException();
        await Page.EstimateAsync();

        Assert.Contains("0 из 2", Page.CoverageText);
        Assert.All(Page.Items, item =>
        {
            Assert.False(item.Measured);
            Assert.False(item.CanSelect);
            Assert.False(item.IsChecked);
            Assert.Equal("Нет оценки", item.SizeText);
            Assert.Equal(0, item.Bytes);
            Assert.Equal(0, item.Files);
            Assert.Empty(item.Details);
        });
        Assert.Equal("Нет доступа", row.CountText);
        Assert.False(Page.SelectAllCommand.CanExecute(null));
        Assert.False(Page.CleanCommand.CanExecute(null));
        await Page.CleanCommand.ExecuteAsync(null);
        Assert.Equal(0, auto.CleanCalls + manual.CleanCalls);
    }

    [Fact]
    public async Task ManualOnly_EvenWhenLocationIsMissingOrThrows_NeverTurnsIntoACleanupCandidate()
    {
        _svc.Cleanup.Add(new LargeFilesTarget("video", "", "", () => [], 1));
        _svc.Cleanup.Add(new ManualCleanupTarget("downloads", "", "", () => [], () => throw new UnauthorizedAccessException()));
        await Page.EstimateAsync();

        Assert.Empty(Page.AutoItems);
        Assert.Equal(2, Page.ManualItems.Count);
        foreach (var item in Page.ManualItems) Page.OpenManualCommand.Execute(item);
        Assert.Empty(_svc.Opened);
        Assert.Equal(Palette.Bad, _main.ToastColor);
        Assert.False(Page.CleanCommand.CanExecute(null));
    }

    [Fact]
    public async Task Confirm_CoversOnlyMeasuredSelectionAndExplainsCategoryScopeBeforeDeletion()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_dir.FullName, "cache")).FullName;
        var file = Path.Combine(folder, "old.tmp");
        File.WriteAllBytes(file, new byte[3072]);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-3));
        var manual = new Target("manual") { IsManual = true };
        _svc.Cleanup.AddRange([
            new FolderCleanupTarget("cache", "Shader cache", "", () => [folder], TimeSpan.FromDays(1), caution: "Warm-up required"),
            manual, new Target("off") { DefaultSelected = false },
            new Target("zero") { Estimate = () => Task.FromResult(new CleanupEstimate(0, 0)) },
        ]);
        await Page.EstimateAsync();
        Assert.False(Page.CleanCommand.CanExecute(null));
        Page.AutoItems[0].IsChecked = true;
        Assert.Contains("1 из 2", Page.TotalText);
        Assert.Contains("объектов: 1", Page.TotalText);
        Assert.Contains("3 КБ", Page.TotalText);
        string? prompt = null;
        _svc.Confirm = (_, text) => { prompt = text; return Task.FromResult(false); };

        await Page.CleanCommand.ExecuteAsync(null);

        Assert.Contains("Shader cache: 3 КБ", prompt);
        Assert.Contains("Warm-up required", prompt);
        Assert.Contains("Состав и размер могут измениться", prompt);
        Assert.Contains("только для чтения", prompt);
        Assert.Contains("необратимо", prompt);
        Assert.DoesNotContain("manual", prompt);
        Assert.DoesNotContain("off", prompt);
        Assert.DoesNotContain("zero", prompt);
        Assert.True(File.Exists(file));
        Assert.Equal(0, manual.CleanCalls);
        Assert.Null(Page.ResultText);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingConsent_DisablesCompetingActionsAndRejectsStaleScope(bool switchPage)
    {
        var target = new Target("cache");
        _svc.Cleanup.Add(target);
        _main.Navigate(Page); // У этого эмулятора оценка сразу завершена.
        Assert.True(Page.CleanCommand.CanExecute(null));
        Page.SpacePath = _dir.FullName;
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _svc.Confirm = (_, _) => answer.Task;

        var clean = Page.CleanCommand.ExecuteAsync(null);
        try
        {
            Assert.True(Page.IsBusy);
            Assert.False(Page.CleanCommand.CanExecute(null));
            Assert.False(Page.EstimateCommand.CanExecute(null));
            Assert.False(Page.SelectAllCommand.CanExecute(null));
            Assert.False(Page.ScanSpaceCommand.CanExecute(null));
            _main.NavigateToCommand.Execute(_main.Nav[0]);
            Assert.Same(Page, _main.CurrentPage);
            if (switchPage) _main.Navigate(_main.History);
            else Assert.Single(Page.AutoItems).IsChecked = false;
        }
        finally { answer.SetResult(true); await clean; }

        Assert.Equal(0, target.CleanCalls);
        Assert.Equal(Palette.Bad, _main.ToastColor);
        Assert.True(Page.IsIdle);
        Assert.True(Page.ScanSpaceCommand.CanExecute(null));
        _main.NavigateToCommand.Execute(_main.Nav[0]);
        Assert.Same(_main.Home, _main.CurrentPage);
    }

    [Theory]
    [InlineData(true, Palette.Bad)]
    [InlineData(false, Palette.Warn)]
    public async Task Cleanup_PartialAndFailedOutcomesAreVisibleAfterRemeasure(bool error, string tone)
    {
        var result = new CleanupResult { FreedBytes = 2048, Deleted = 1, Skipped = 2 };
        if (error) result.Errors.Add("read failed");
        var chosen = new Target("cache") { Result = result };
        var manual = new Target("videos") { IsManual = true };
        _svc.Cleanup.AddRange([chosen, manual]);
        await Page.EstimateAsync();
        Page.SelectAllCommand.Execute(null);
        Assert.False(Page.CleanCommand.CanExecute(null));
        Page.SelectAllCommand.Execute(null);
        await Page.CleanCommand.ExecuteAsync(null);

        Assert.Equal(1, chosen.CleanCalls);
        Assert.Equal(0, manual.CleanCalls);
        Assert.Equal(tone, Page.ResultTone);
        Assert.Contains("Пропущено: 2", Page.ResultText);
        Assert.Contains("по оценке", Page.ResultText);
        Assert.DoesNotContain("занятых файлов: 2", Page.ResultText);
        Assert.Contains("пропущено: 2", Assert.Single(Page.AutoItems).LastResult);
        if (error) Assert.Contains("read failed", Page.AutoItems[0].LastResult);
        Assert.False(Assert.Single(Page.ManualItems).IsChecked);
    }
}
