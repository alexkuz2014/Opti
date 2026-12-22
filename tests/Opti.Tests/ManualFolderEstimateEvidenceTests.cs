using Opti.ViewModels;
using Opti.Workflow.Cleanup;

namespace Opti.Tests;

public sealed class ManualFolderEstimateEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-manual-evidence-");
    private readonly ViewModelTests.FakeServices _services;
    private readonly string _folder;
    private int _uriReads;

    public ManualFolderEstimateEvidenceTests()
    {
        _services = new(_dir.FullName, "desktop-rtx", _ => 8);
        _folder = _dir.CreateSubdirectory("private-folder").FullName;
    }

    public void Dispose() => _dir.Delete(recursive: true);

    private ManualCleanupTarget Manual(Func<IEnumerable<string>> paths) =>
        new("downloads", "Fixture", "", paths, () => { _uriReads++; return _folder; },
            warnAboveBytes: 3, warnText: "above");

    private CleanupViewModel Page(Func<IEnumerable<string>> paths)
    {
        _services.Cleanup.Add(Manual(paths));
        return new MainViewModel(_services).Cleanup;
    }

    private void NotMeasured(CleanupViewModel page, string reason = "Не удалось проверить")
    {
        var item = Assert.Single(page.ManualItems);
        Assert.False(item.Measured);
        Assert.False(item.IsChecked);
        Assert.False(item.CanSelect);
        Assert.Equal("Нет оценки", item.SizeText);
        Assert.Equal(reason, item.CountText);
        Assert.Null(item.Warning);
        Assert.Empty(item.Details);
        Assert.Equal(0, item.Bytes);
        Assert.Equal(0, item.Files);
        Assert.Contains("0 из 1", page.CoverageText);
        Assert.Empty(page.AutoItems);
        Assert.False(page.CleanCommand.CanExecute(null));
        Assert.Empty(_services.Opened);
        Assert.Equal(0, _uriReads);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("file")]
    [InlineData("none")]
    [InlineData("partial")]
    [InlineData("blank")]
    public async Task UnavailableRootsAreNotMeasuredEmptyOrPartiallyCounted(string cause)
    {
        var missing = Path.Combine(_dir.FullName, "unavailable");
        var file = Path.Combine(_folder, "fixture.bin");
        File.WriteAllBytes(file, new byte[12]);
        string[] paths = cause switch
        {
            "file" => [file],
            "none" => [],
            "partial" => [_folder, missing],
            "blank" => [" "],
            _ => [missing],
        };
        var page = Page(() => paths);

        await page.EstimateAsync();

        NotMeasured(page);
        Assert.Equal(12, new FileInfo(file).Length);
    }

    [Fact]
    public async Task SkippedSubtreeDoesNotPublishAnApparentlyCompleteEstimate()
    {
        File.WriteAllBytes(Path.Combine(_folder, "outside.bin"), new byte[8]);
        var deeper = _folder;
        for (int n = 0; n < 34; n++) deeper = Path.Combine(deeper, "d");
        Directory.CreateDirectory(deeper);
        File.WriteAllBytes(Path.Combine(deeper, "inside.bin"), new byte[10]);
        var page = Page(() => [_folder]);

        await page.EstimateAsync();

        NotMeasured(page);
    }

    [Fact]
    public async Task EmptyAndFullyMeasuredRootsKeepTheirRealCountsAndStayManual()
    {
        var page = Page(() => [_folder]);
        await page.EstimateAsync();
        var item = Assert.Single(page.ManualItems);
        Assert.True(item.Measured);
        Assert.Equal("0 Б", item.SizeText);
        Assert.Equal(0, item.Files);

        var child = Directory.CreateDirectory(Path.Combine(_folder, "child"));
        File.WriteAllBytes(Path.Combine(child.FullName, "a.bin"), new byte[5]);
        File.WriteAllBytes(Path.Combine(_folder, "b.bin"), new byte[7]);
        await page.EstimateAsync();

        Assert.True(item.Measured);
        Assert.Equal(12, item.Bytes);
        Assert.Equal(2, item.Files);
        Assert.Equal("above", item.Warning);
        Assert.Empty(item.Details);
        Assert.False(item.CanSelect);
        Assert.False(page.CleanCommand.CanExecute(null));
        Assert.Empty(_services.Opened);
        Assert.Equal(0, _uriReads);
    }

    [Fact]
    public async Task PermissionFailureClearsAnEarlierEstimateWithoutExposingTheDiagnostic()
    {
        File.WriteAllBytes(Path.Combine(_folder, "fixture.bin"), new byte[8]);
        bool denied = false;
        var page = Page(() => denied ? throw new UnauthorizedAccessException(_folder) : [_folder]);
        await page.EstimateAsync();
        Assert.Equal("above", Assert.Single(page.ManualItems).Warning);

        denied = true;
        await page.EstimateAsync();

        NotMeasured(page, "Нет доступа");
    }

    [Fact]
    public async Task PreCanceledEstimateDoesNotRequestAnyLocation()
    {
        var target = Manual(() => throw new InvalidOperationException("unexpected query"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            target.EstimateAsync(new CancellationToken(canceled: true)));
        Assert.Equal(0, _uriReads);
    }
}
