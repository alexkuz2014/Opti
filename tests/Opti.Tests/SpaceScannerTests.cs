using Opti.ViewModels;
using Opti.Workflow.Cleanup;

namespace Opti.Tests;

public sealed class SpaceScannerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("opti-space-").FullName;
    private readonly string _folder;

    public SpaceScannerTests() => _folder = Directory.CreateDirectory(Path.Combine(_dir, "chosen")).FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private string Make(string name, int size)
    {
        var path = Path.Combine(_folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[size]);
        return path;
    }

    [Fact]
    public async Task TopFiles_IncludeAllFileTypesAndSubfolders_NotSiblings()
    {
        for (int i = 1; i <= 20; i++) Make($"file-{i}.tmp", i);
        var large = Make("inside/archive.7z", 500);
        Make("example.exe", 500);
        File.WriteAllBytes(Path.Combine(_dir, "outside.iso"), new byte[1000]);
        var modified = File.GetLastWriteTimeUtc(large);

        var scan = await SpaceScanner.ScanAsync($"\"{_folder}\"");

        Assert.False(scan.LimitReached);
        Assert.Equal(22, scan.FileCount);
        Assert.Equal(1210, scan.Bytes);
        Assert.Equal(15, scan.Largest.Count);
        Assert.Equal("example.exe", scan.Largest[0].RelativePath);
        Assert.Equal(Path.Combine("inside", "archive.7z"), scan.Largest[1].RelativePath);
        Assert.Equal(8, scan.Largest[^1].Bytes);
        Assert.All(scan.Largest, f => Assert.False(Path.IsPathRooted(f.RelativePath)));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(large));
        Assert.Equal(500, new FileInfo(large).Length);
    }

    [Fact]
    public async Task Links_AreSkippedInResultsAndRejectedInTheSelectedPath()
    {
        Make("ordinary.bin", 3);
        var outside = Directory.CreateDirectory(Path.Combine(_dir, "elsewhere", "inner")).FullName;
        var secret = Path.Combine(outside, "unrelated.dat");
        File.WriteAllBytes(secret, new byte[99]);
        var link = Path.Combine(_folder, "shortcut");
        Directory.CreateSymbolicLink(link, Path.GetDirectoryName(outside)!);
        File.CreateSymbolicLink(Path.Combine(_folder, "file-link"), secret);
        Directory.CreateSymbolicLink(Path.Combine(_folder, "loop"), _folder);

        var scan = await SpaceScanner.ScanAsync(_folder);

        Assert.Equal("ordinary.bin", Assert.Single(scan.Largest).RelativePath);
        Assert.Equal(3, scan.Bytes);
        Assert.Equal(3, scan.Skipped);
        await Assert.ThrowsAsync<ArgumentException>(() => SpaceScanner.ScanAsync(link));
        await Assert.ThrowsAsync<ArgumentException>(() => SpaceScanner.ScanAsync(Path.Combine(link, "inner")));
        Assert.Equal(99, new FileInfo(secret).Length);
    }

    [Fact]
    public async Task Scan_RefusesRelativePathsDriveRootsNetworkAndDevices()
    {
        foreach (var path in new[] { "", ".", "folder", Path.GetPathRoot(_folder)!, @"\\server\share", "//server/share", @"\\?\C:\", @"\\.\C:", Make("file.txt", 1) })
            await Assert.ThrowsAsync<ArgumentException>(() => SpaceScanner.ScanAsync(path));
    }

    [Fact]
    public async Task EntryAndTimeLimits_ReturnExplicitlyPartialResults()
    {
        for (int i = 0; i < 10; i++) Make($"{i}.dat", 10);

        var limited = await SpaceScanner.ScanAsync(_folder, maxEntries: 4);
        Assert.True(limited.LimitReached);
        Assert.Equal(4, limited.FileCount);
        Assert.Equal(40, limited.Bytes);
        var expired = await SpaceScanner.ScanAsync(_folder, timeLimit: TimeSpan.Zero);
        Assert.True(expired.LimitReached);
        Assert.Empty(expired.Largest);
    }

    [Fact]
    public async Task DepthLimit_SkipsDeepTreeWithoutLosingOtherFiles()
    {
        Make(Path.Combine(Enumerable.Repeat("x", 35).Append("deep.iso").ToArray()), 1000);
        Make("near.txt", 25);

        var scan = await SpaceScanner.ScanAsync(_folder);

        Assert.Equal("near.txt", Assert.Single(scan.Largest).RelativePath);
        Assert.Equal(1, scan.Skipped);
        Assert.Equal(25, scan.Bytes);
    }

    [Fact]
    public async Task Cancellation_StopsBeforeInspectingTheDirectory()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SpaceScanner.ScanAsync(Path.Combine(_folder, "missing"), cts.Token));
    }

    [Fact]
    public async Task CleanupPage_ScanIsExplicitAndIndependentOfCleanupAndShellActions()
    {
        var a = Make("a.bin", 300);
        Make("b.dat", 100);
        var services = new ViewModelTests.FakeServices(_dir, "desktop-rtx", _ => 8.0);
        var page = new MainViewModel(services).Cleanup;
        page.SpacePath = _folder;
        await page.EstimateAsync();
        Assert.Empty(page.SpaceFiles);
        string? cleanupEstimate = page.TotalText;

        await page.ScanSpaceCommand.ExecuteAsync(null);

        Assert.Equal(2, page.SpaceFiles.Count);
        Assert.Equal("a.bin", page.SpaceFiles[0].RelativePath);
        Assert.Equal(75, page.SpaceFiles[0].Share);
        Assert.Contains("400 Б", page.SpaceSummary);
        Assert.False(page.ScanSpaceCancelCommand.CanExecute(null));
        Assert.Empty(page.Items);
        Assert.Equal(cleanupEstimate, page.TotalText);
        Assert.False(page.CleanCommand.CanExecute(null));
        Assert.Empty(services.Opened);
        Assert.Empty(services.Journal.GetAll());
        Assert.Equal(300, new FileInfo(a).Length);

        page.SpacePath = Path.Combine(_folder, "missing");
        Assert.Empty(page.SpaceFiles);
        Assert.Null(page.SpaceSummary);
        await page.ScanSpaceCommand.ExecuteAsync(null);
        Assert.Contains("не найдена", page.SpaceSummary);
        Assert.Empty(page.SpaceFiles);
    }
}
