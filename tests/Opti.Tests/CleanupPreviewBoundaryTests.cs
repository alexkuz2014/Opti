using Opti.ViewModels;
using Opti.Workflow.Cleanup;

namespace Opti.Tests;

public sealed class CleanupPreviewBoundaryTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("opti-preview-");
    private static readonly DateTime Old = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public void Dispose() => _temp.Delete(true);

    private static string OldFile(string directory, string name, int bytes)
    {
        string path = Path.Combine(directory, name);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, Old);
        return path;
    }

    private static FolderCleanupTarget Cache(Func<IEnumerable<string>> roots) =>
        new("cache", "Кеш", "", roots, TimeSpan.FromDays(2));

    [Fact]
    public async Task ConfirmingCategory_DoesNotApproveBackdatedFilesAddedDuringDialog()
    {
        string dir = _temp.CreateSubdirectory("cache").FullName;
        string listed = OldFile(dir, "listed.tmp", 1024);
        var services = new ViewModelTests.FakeServices(_temp.FullName, "desktop-rtx", _ => 8);
        services.Cleanup.Add(Cache(() => [dir]));
        var page = new MainViewModel(services).Cleanup;
        await page.EstimateCommand.ExecuteAsync(null);
        Assert.Equal(1, Assert.Single(page.AutoItems).Files);
        page.AutoItems[0].IsChecked = true;

        services.Confirm = (_, _) =>
        {
            OldFile(dir, "late.tmp", 4096);
            var empty = Directory.CreateDirectory(Path.Combine(dir, "late-folder"));
            empty.LastWriteTimeUtc = Old;
            return Task.FromResult(true);
        };

        await page.CleanCommand.ExecuteAsync(null);

        Assert.False(File.Exists(listed));
        Assert.True(File.Exists(Path.Combine(dir, "late.tmp")));
        Assert.True(Directory.Exists(Path.Combine(dir, "late-folder")));
        Assert.Contains("Размер удалённых файлов: 1 КБ", page.ResultText);
        Assert.Equal(4096, page.AutoItems[0].Bytes); // Следующая оценка видит новый файл.
    }

    [Fact]
    public async Task RootProviderChanges_DoesNotSwitchDeletionToAnUnreviewedLocation()
    {
        string original = _temp.CreateSubdirectory("old-profile").FullName;
        string replacement = _temp.CreateSubdirectory("new-profile").FullName;
        string first = OldFile(original, "cache.dat", 50);
        string second = OldFile(replacement, "cache.dat", 50);
        string current = original;
        var target = Cache(() => [current]);
        var estimate = await target.EstimateAsync();
        Assert.Equal(new CleanupEstimate(50, 1), estimate);

        current = replacement;
        var result = await target.CleanPreviewAsync(estimate);

        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.Equal(0, result.Deleted);
        Assert.Equal(0, result.FreedBytes);
        Assert.Equal(1, result.Skipped);
    }

    [Fact]
    public async Task MissingOrChangedObjects_CountAsSkipped_NotSuccessfullyCleaned()
    {
        string dir = _temp.CreateSubdirectory("cache").FullName;
        string unchanged = OldFile(dir, "same.tmp", 30);
        string changed = OldFile(dir, "changed.tmp", 40);
        string rewritten = OldFile(dir, "new-time.tmp", 50);
        string missing = OldFile(dir, "missing.tmp", 60);
        var target = Cache(() => [dir]);
        var estimate = await target.EstimateAsync();
        Assert.Equal(new CleanupEstimate(180, 4), estimate);

        OldFile(dir, "changed.tmp", 400); // Размер другой, дата совпадает.
        File.SetLastWriteTimeUtc(rewritten, Old.AddDays(1)); // Всё ещё старше порога.
        File.Move(missing, Path.Combine(_temp.FullName, "moved.tmp"));
        var result = await target.CleanPreviewAsync(estimate);

        Assert.False(File.Exists(unchanged));
        Assert.True(File.Exists(changed));
        Assert.True(File.Exists(rewritten));
        Assert.Equal(1, result.Deleted);
        Assert.Equal(30, result.FreedBytes);
        Assert.Equal(3, result.Skipped);
    }

    [Fact]
    public async Task OverlappingRoots_OneEstimateAndDeletionPerPath()
    {
        string dir = _temp.CreateSubdirectory("cache").FullName;
        string nested = Directory.CreateDirectory(Path.Combine(dir, "sub")).FullName;
        OldFile(nested, "shared.tmp", 75);
        var target = Cache(() => [dir, nested]);

        var estimate = await target.EstimateAsync();
        Assert.Equal(new CleanupEstimate(75, 1), estimate);
        var result = await target.CleanPreviewAsync(estimate);
        Assert.Equal(1, result.Deleted);
        Assert.Equal(75, result.FreedBytes);
        Assert.Equal(0, result.Skipped);
    }

    [Fact]
    public async Task EmptyOrConsumedPreview_DoesNotSilentlyAuthorizeAnotherBatch()
    {
        string dir = _temp.CreateSubdirectory("cache").FullName;
        var target = Cache(() => [dir]);
        var estimate = await target.EstimateAsync();
        Assert.Equal(new CleanupEstimate(0, 0), estimate);

        string added = OldFile(dir, "late.tmp", 64);
        Assert.Equal(0, (await target.CleanPreviewAsync(estimate)).Deleted);
        Assert.True(File.Exists(added));
        Assert.Equal(0, (await target.CleanPreviewAsync(estimate)).Deleted);
        Assert.True(File.Exists(added));

        estimate = await target.EstimateAsync();
        Assert.Equal(new CleanupEstimate(64, 1), estimate);
        Assert.Equal(1, (await target.CleanPreviewAsync(estimate)).Deleted);
        Assert.False(File.Exists(added));
    }

    [Fact]
    public async Task FailedNewEstimate_InvalidatesPriorApprovalUntilRemeasured()
    {
        string dir = _temp.CreateSubdirectory("cache").FullName;
        string file = OldFile(dir, "stable.tmp", 80);
        bool denied = false;
        var target = Cache(() => denied ? throw new UnauthorizedAccessException() : [dir]);

        var estimate = await target.EstimateAsync();
        Assert.Equal(new CleanupEstimate(80, 1), estimate);
        denied = true;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => target.EstimateAsync());
        denied = false;
        var blocked = await target.CleanPreviewAsync(estimate);
        Assert.Equal(0, blocked.Deleted);
        Assert.NotEmpty(blocked.Errors);
        Assert.True(File.Exists(file));

        estimate = await target.EstimateAsync();
        Assert.Equal(1, (await target.CleanPreviewAsync(estimate)).Deleted);
    }

    [Fact]
    public async Task RootAccessLostDuringConfirmation_ReportsUnverifiedBatchWithoutDeleting()
    {
        string dir = _temp.CreateSubdirectory("cache").FullName;
        string file = OldFile(dir, "stable.tmp", 80);
        bool denied = false;
        var target = Cache(() => denied ? throw new UnauthorizedAccessException() : [dir]);
        var estimate = await target.EstimateAsync();
        denied = true;

        var result = await target.CleanPreviewAsync(estimate);

        Assert.True(File.Exists(file));
        Assert.Equal(0, result.Deleted);
        Assert.Equal(0, result.FreedBytes);
        Assert.Equal(1, result.Skipped);
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public async Task NewlyProtectedFile_IsSkippedWithoutClearingReadOnlyAttribute()
    {
        string dir = _temp.CreateSubdirectory("cache").FullName;
        string file = OldFile(dir, "protected.tmp", 90);
        var target = Cache(() => [dir]);
        var estimate = await target.EstimateAsync();
        File.SetAttributes(file, FileAttributes.ReadOnly);

        try
        {
            var result = await target.CleanPreviewAsync(estimate);
            Assert.Equal(1, result.Skipped);
            Assert.Equal(0, result.Deleted);
            Assert.True(new FileInfo(file).IsReadOnly);
        }
        finally
        {
            if (File.Exists(file)) File.SetAttributes(file, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task CancellingRemeasure_DoesNotReuseThePreviousFileList()
    {
        string dir = _temp.CreateSubdirectory("cache").FullName;
        string file = OldFile(dir, "stable.tmp", 80);
        var target = Cache(() => [dir]);
        var estimate = await target.EstimateAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => target.EstimateAsync(new CancellationToken(true)));
        var result = await target.CleanPreviewAsync(estimate);

        Assert.True(File.Exists(file));
        Assert.Equal(0, result.Deleted);
        Assert.NotEmpty(result.Errors);
    }
}
