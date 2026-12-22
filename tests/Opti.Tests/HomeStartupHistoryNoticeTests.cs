using Opti.ViewModels;

namespace Opti.Tests;

public sealed class HomeStartupHistoryNoticeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-home-startup-history-");
    public void Dispose() => _root.Delete(recursive: true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartupKeepsAnActionableNoticeWhenHistoryIsNotSafeToResume(bool unfinished)
    {
        var svc = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        var path = svc.Workflow.Store.PathOf("fixture") + (unfinished ? ".tmp" : "");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "{ unfinished fixture");
        var main = new MainViewModel(svc);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(main.InitializeAsync);
        Assert.Contains("автоматическое продолжение приостановлено", error.Message);
        Assert.DoesNotContain(_root.FullName, error.Message);
        Assert.False(string.IsNullOrWhiteSpace(main.Home.HistoryIssue));
        Assert.Null(main.Session);
        Assert.Empty(svc.Journal.GetAll());
        Assert.True(File.Exists(path));
    }
}
