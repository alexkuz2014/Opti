using Opti.Workflow;

namespace Opti.Tests;

public sealed class GuiInstanceGuardTests
{
    [Fact]
    public void SameDataFolderPermitsOnlyTheFirstOpenHandleAndNoFilesAreCreated()
    {
        var path = Path.Combine(Path.GetTempPath(), "opti-instance-" + Guid.NewGuid().ToString("N"));
        using (var first = GuiInstanceGuard.TryOpen(path))
        {
            Assert.NotNull(first);
            Assert.Null(GuiInstanceGuard.TryOpen(Path.Combine(path, ".")));
            Assert.Null(GuiInstanceGuard.TryOpen(path + Path.DirectorySeparatorChar));
            Assert.False(Directory.Exists(path));
        }

        using var reopened = GuiInstanceGuard.TryOpen(path);
        Assert.NotNull(reopened);
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void SeparatePortableDataFoldersCanBeOpenedIndependently()
    {
        var root = Path.Combine(Path.GetTempPath(), "opti-instance-" + Guid.NewGuid().ToString("N"));
        using var first = GuiInstanceGuard.TryOpen(Path.Combine(root, "first"));
        using var second = GuiInstanceGuard.TryOpen(Path.Combine(root, "second"));
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.False(Directory.Exists(root));
    }
}
