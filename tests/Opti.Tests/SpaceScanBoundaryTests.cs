using Opti.Workflow.Cleanup;

namespace Opti.Tests;

public sealed class SpaceScanBoundaryTests : IDisposable
{
    private readonly DirectoryInfo _sandbox = Directory.CreateTempSubdirectory("opti-scan-path-");
    public void Dispose() => _sandbox.Delete(recursive: true);

    [Fact]
    public async Task ExpiredBudget_StopsBeforeProbingAnUnresolvedFolder()
    {
        var missing = Path.Combine(_sandbox.FullName, "missing", "child");

        var result = await SpaceScanner.ScanAsync(missing, timeLimit: TimeSpan.Zero);

        Assert.True(result.LimitReached);
        Assert.Empty(result.Largest);
        Assert.Equal(0, result.FileCount);
        Assert.Equal(0, result.Bytes);
        Assert.Equal(0, result.Skipped);
        Assert.Empty(_sandbox.GetFileSystemInfos());
        await Assert.ThrowsAnyAsync<IOException>(() => SpaceScanner.ScanAsync(missing));
    }

    [Fact]
    public async Task ChosenFolderDepth_DoesNotConsumeDescendantOrEntryBudget()
    {
        var deep = Path.Combine(_sandbox.FullName, Path.Combine(Enumerable.Repeat("x", 36).ToArray()));
        var chosen = Directory.CreateDirectory(deep);
        File.WriteAllBytes(Path.Combine(chosen.Parent!.FullName, "outside.bin"), new byte[29]);
        File.WriteAllBytes(Path.Combine(chosen.FullName, "inside.bin"), new byte[13]);

        var result = await SpaceScanner.ScanAsync($"\"{deep}{Path.DirectorySeparatorChar}\"", maxEntries: 1);

        Assert.False(result.LimitReached);
        Assert.Equal("inside.bin", Assert.Single(result.Largest).RelativePath);
        Assert.Equal(13, result.Bytes);
    }

    [Fact]
    public async Task IntermediateLink_IsRejectedBeforeInspectingMissingDescendants()
    {
        var other = _sandbox.CreateSubdirectory("other");
        var prefix = _sandbox.CreateSubdirectory("a");
        var link = Path.Combine(prefix.FullName, "b");
        Directory.CreateSymbolicLink(link, other.FullName);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            SpaceScanner.ScanAsync(Path.Combine(link, "missing", "nested")));
        Assert.Empty(other.GetFileSystemInfos());
    }
}
