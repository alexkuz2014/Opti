using Opti.Workflow.Cleanup;

namespace Opti.Tests;

public sealed class CleanupRootSafetyTests : IDisposable
{
    private readonly string _sandbox = Directory.CreateTempSubdirectory("opti-clean-root-").FullName;
    public void Dispose() => Directory.Delete(_sandbox, recursive: true);

    private static string OldFile(string folder, string name, int bytes)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-10));
        return path;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkedRootOrAncestor_DoesNotCountOrCleanOutsideTheTarget(bool linkedAncestor)
    {
        var outside = Directory.CreateDirectory(Path.Combine(_sandbox, "unrelated", "Cache"));
        var document = OldFile(outside.FullName, "keep.docx", 99);
        var empty = outside.CreateSubdirectory("keep-empty");
        empty.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-10);
        var link = Path.Combine(_sandbox, "link");
        Directory.CreateSymbolicLink(link, linkedAncestor ? outside.Parent!.FullName : outside.FullName);
        string redirected = (linkedAncestor ? Path.Combine(link, "Cache") : link) + Path.DirectorySeparatorChar;

        var ordinary = Directory.CreateDirectory(Path.Combine(_sandbox, "ordinary")).FullName;
        var eligible = OldFile(ordinary, "old.tmp", 17);
        var target = new FolderCleanupTarget("temp", "", "", () => new[] { redirected, ordinary }, TimeSpan.FromDays(2));
        var estimate = await target.EstimateAsync();
        var result = await target.CleanPreviewAsync(estimate);

        Assert.True(File.Exists(document));
        Assert.True(Directory.Exists(empty.FullName));
        Assert.False(File.Exists(eligible));
        Assert.False(FolderCleanupTarget.IsSafeRoot(redirected));
        Assert.Equal(new CleanupEstimate(17, 1), estimate);
        Assert.Equal(1, result.Deleted);
        Assert.Equal(17, result.FreedBytes);
    }

    [Fact]
    public async Task RootReplacedWithLinkAfterEstimate_CannotRedirectDeletion()
    {
        var root = Directory.CreateDirectory(Path.Combine(_sandbox, "temporary")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(_sandbox, "unrelated")).FullName;
        OldFile(root, "old.tmp", 17);
        var document = OldFile(outside, "old.tmp", 99);
        var target = new FolderCleanupTarget("temp", "", "", () => new[] { root }, TimeSpan.FromDays(2));
        var estimate = await target.EstimateAsync();
        Assert.Equal(new CleanupEstimate(17, 1), estimate);

        Directory.Move(root, Path.Combine(_sandbox, "previous"));
        Directory.CreateSymbolicLink(root, outside);
        var result = await target.CleanPreviewAsync(estimate);

        Assert.True(File.Exists(document));
        Assert.Equal(0, result.Deleted);
        Assert.Equal(0, result.FreedBytes);
    }

    [Fact]
    public async Task CandidateReplacedByLinkDuringEnumeration_IsSkippedBeforeMutation()
    {
        var root = Directory.CreateDirectory(Path.Combine(_sandbox, "temporary")).FullName;
        var candidate = OldFile(root, "old.tmp", 17);
        var document = OldFile(_sandbox, "keep.docx", 99);
        var target = new FolderCleanupTarget("temp", "", "", () => new[] { root }, TimeSpan.FromDays(2),
            fileFilter: path =>
            {
                // Воспроизводим подмену детерминированно между чтением метаданных и удалением.
                File.Move(path, Path.Combine(_sandbox, "previous.tmp"));
                File.CreateSymbolicLink(path, document);
                return true;
            });

        var estimate = await target.EstimateAsync();
        var result = await target.CleanPreviewAsync(estimate);

        Assert.True(File.Exists(document));
        Assert.NotNull(new FileInfo(candidate).LinkTarget);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(0, result.Deleted);
        Assert.Equal(0, result.FreedBytes);
    }
}
