using Opti.ViewModels;
using Opti.Workflow.Cleanup;

namespace Opti.Tests;

public sealed class DiskReadinessTests
{
    [Fact]
    public async Task RecycleBin_OnlyReadsTheEstimate_AndCannotClaimFreedSpace()
    {
        int queries = 0;
        ICleanupTarget bin = new RecycleBinTarget(() => { queries++; return (0, 3L << 30, 11); });

        Assert.False(bin.DefaultSelected);
        Assert.True(bin.IsManual);
        Assert.Equal("shell:RecycleBinFolder", bin.ManualUri);
        Assert.Equal("Открыть корзину", bin.ManualActionText);
        Assert.Equal(new CleanupEstimate(3L << 30, 11), await bin.EstimateAsync());

        var result = await bin.CleanAsync();
        Assert.Equal(1, queries);
        Assert.Equal(0, result.Deleted);
        Assert.Equal(0, result.FreedBytes);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public async Task RecycleBin_AnUnavailableSizeIsNotAnEmptyBin()
    {
        var unavailable = new RecycleBinTarget(() => (unchecked((int)0x80070005), 0, 0));
        var error = await Assert.ThrowsAsync<IOException>(() => unavailable.EstimateAsync());
        Assert.Contains("0x80070005", error.Message);

        var empty = new RecycleBinTarget(() => (0, 0, 0));
        Assert.Equal(new CleanupEstimate(0, 0), await empty.EstimateAsync());
    }

    [Theory]
    [InlineData(-1, 2)]
    [InlineData(200, -1)]
    public async Task RecycleBin_InvalidCountersAreNotShownAsAvailable(long bytes, long items)
    {
        var bin = new RecycleBinTarget(() => (0, bytes, items));
        await Assert.ThrowsAsync<InvalidDataException>(() => bin.EstimateAsync());
    }

    [Fact]
    public void MissingOrUnavailableFolders_NeverBecomeAutomaticCleanupTargets()
    {
        ICleanupTarget videos = new LargeFilesTarget("videos", "", "", () => Array.Empty<string>(), 1);
        ICleanupTarget manual = new ManualCleanupTarget("folder", "", "", () => Array.Empty<string>(),
            () => throw new UnauthorizedAccessException());

        Assert.Null(videos.ManualUri);
        Assert.True(videos.IsManual);
        Assert.True(manual.IsManual);
    }

    [Fact]
    public async Task CleanupPage_SelectAllExcludesRecycleBin_AndOnlyManualClickOpensIt()
    {
        var services = new ViewModelTests.FakeServices(
            Path.Combine(Path.GetTempPath(), "opti-disk-" + Guid.NewGuid().ToString("N")), "desktop-rtx", _ => 8);
        var cache = new FakeCache();
        var bin = new RecycleBinTarget(() => (0, 3L << 30, 11));
        services.Cleanup.AddRange([bin, cache]);
        var page = new MainViewModel(services).Cleanup;

        await page.EstimateCommand.ExecuteAsync(null);
        var manual = Assert.Single(page.ManualItems);
        Assert.Same(bin, manual.Target);
        Assert.Equal(3L << 30, manual.Bytes);
        Assert.Same(cache, Assert.Single(page.AutoItems).Target);
        Assert.False(page.CleanCommand.CanExecute(null));
        page.SelectAllCommand.Execute(null);
        Assert.False(manual.IsChecked);
        Assert.True(page.CleanCommand.CanExecute(null));

        await page.CleanCommand.ExecuteAsync(null);
        Assert.Equal(1, cache.Calls);
        Assert.Empty(services.Opened);
        page.OpenManualCommand.Execute(manual);
        Assert.Equal("shell:RecycleBinFolder", Assert.Single(services.Opened));
    }

    // Не использует файлы, оболочку Windows или настоящую корзину.
    private sealed class FakeCache : ICleanupTarget
    {
        public string Id => "test-cache";
        public string Title => "Тестовый кеш";
        public string Description => "";
        public bool DefaultSelected => false;
        public string? Caution => null;
        public string? ManualUri => null;
        public int Calls { get; private set; }

        public Task<CleanupEstimate> EstimateAsync(CancellationToken ct = default) =>
            Task.FromResult(Calls == 0 ? new CleanupEstimate(4096, 1) : new CleanupEstimate(0, 0));

        public Task<CleanupResult> CleanAsync(CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new CleanupResult { FreedBytes = 4096, Deleted = 1 });
        }
    }
}
