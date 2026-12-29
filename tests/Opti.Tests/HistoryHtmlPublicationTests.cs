using Opti.ViewModels;
using Opti.Core.Fixes;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class HistoryHtmlPublicationTests : IDisposable
{
    private const string Id = "private-session";
    private const string Old = "previous complete report";
    private const string Note = "запись для локального отчёта";
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-history-html-");
    private readonly ViewModelTests.FakeServices _services;
    private readonly MainViewModel _main;
    private string Reports => _services.ReportsDir;
    private string PathOfReport => Path.Combine(Reports, $"report-{Id}.html");

    public HistoryHtmlPublicationTests()
    {
        _services = new(_dir.FullName, "desktop-rtx", _ => 8);
        _services.Workflow.Store.Save(new TuneSession { Id = Id, Notes = [Note] });
        _main = new MainViewModel(_services);
        _main.Navigate(_main.History);
    }

    public void Dispose() => _dir.Delete(recursive: true);

    private void Open()
    {
        var history = _main.History;
        var row = Assert.Single(history.Sessions);
        Assert.True(history.OpenReportCommand.CanExecute(row));
        history.OpenReportCommand.Execute(row);
    }

    private void AssertPublished()
    {
        Assert.Equal(PathOfReport, Assert.Single(_services.Opened));
        var html = File.ReadAllText(PathOfReport);
        Assert.StartsWith("<!doctype html>", html);
        Assert.Contains(Note, html);
        Assert.EndsWith("</html>", html);
        Assert.Empty(_services.Journal.GetAll());
    }

    private void AssertRejected()
    {
        Assert.Empty(_services.Opened);
        Assert.Equal(Palette.Bad, _main.ToastColor);
        Assert.Contains("Не удалось открыть отчёт", _main.Toast);
        Assert.DoesNotContain(Id, _main.Toast);
        Assert.DoesNotContain(_dir.FullName, _main.Toast);
        Assert.Empty(_services.Journal.GetAll());
    }

    [Fact]
    public void BrainHistoryDefaultHtmlHidesExactGpuPathButPreservesJournalOwnership()
    {
        const string privateTarget = @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences|D:\PRIVATE-GAME\game.exe";
        var prior = _services.Workflow.Store.Load(Id)!;
        var s = new TuneSession { Id = "brain-private-session", CreatedAt = prior.CreatedAt, Notes = [Note],
            BrainReviewOnly = true, MonitoringReviewOnly = true };
        _services.Workflow.Store.Save(s);
        _services.Journal.Append(new ChangeRecord { FixId = FixIds.GpuPrefDgpu, SessionId = s.Id,
            Type = ChangeType.Registry, Target = privateTarget, Before = StateValue.Missing,
            Previous = StateValue.Missing, After = StateValue.Str("GpuPreference=2;") });
        _main.History.RefreshCommand.Execute(null);
        var row = Assert.Single(_main.History.Sessions, x => x.Session.Id == s.Id);
        _main.History.OpenReportCommand.Execute(row);
        var html = File.ReadAllText(Path.Combine(Reports, $"report-{s.Id}.html"));
        Assert.Contains("сокращённая версия", html);
        Assert.Contains("Записей об изменениях: 1", html);
        Assert.DoesNotContain("PRIVATE-GAME", html);
        Assert.DoesNotContain(Note, html);
        Assert.Equal(privateTarget, Assert.Single(_services.Journal.GetAll()).Target);
    }

    [Fact]
    public void FirstOpenPublishesOnlyTheDisclosedFullReport()
    {
        Open();
        AssertPublished();
        Assert.Equal(PathOfReport, Assert.Single(Directory.GetFileSystemEntries(Reports)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplacementNeverTruncatesAnExistingReaderOrChangesOtherExports(bool shareDelete)
    {
        var share = Directory.CreateDirectory(Path.Combine(Reports, "share"));
        var copy = Path.Combine(share.FullName, "Opti-summary.html");
        File.WriteAllText(copy, "shortened");
        File.WriteAllText(PathOfReport + ".tmp", "other staging file");
        File.WriteAllText(PathOfReport, Old);
        var sharing = shareDelete ? FileShare.ReadWrite | FileShare.Delete : FileShare.ReadWrite;
        using var original = File.Open(PathOfReport, FileMode.Open, FileAccess.Read, sharing);

        Open();

        using var reader = new StreamReader(original);
        Assert.Equal(Old, reader.ReadToEnd());
        Assert.Equal("shortened", File.ReadAllText(copy));
        Assert.Equal("other staging file", File.ReadAllText(PathOfReport + ".tmp"));
        Assert.Equal(3, Directory.GetFileSystemEntries(Reports).Length);
        if (OperatingSystem.IsWindows() && !shareDelete)
        {
            AssertRejected();
            Assert.Equal(Old, File.ReadAllText(PathOfReport));
        }
        else AssertPublished();
    }

    [Fact]
    public void LockedDestinationNeverFallsBackToAnInPlaceWriteOrOpensStaleBytes()
    {
        Directory.CreateDirectory(Reports);
        File.WriteAllText(PathOfReport, Old);

        using (File.Open(PathOfReport, FileMode.Open, FileAccess.Read, FileShare.None)) Open();

        AssertRejected();
        Assert.Equal(Old, File.ReadAllText(PathOfReport));
        Assert.Equal(PathOfReport, Assert.Single(Directory.GetFileSystemEntries(Reports)));
    }

    [Fact]
    public void WritableFolderIsNotPermissionToReplaceAReadOnlyReport()
    {
        Directory.CreateDirectory(Reports);
        File.WriteAllText(PathOfReport, Old);
        var before = File.GetAttributes(PathOfReport);
        File.SetAttributes(PathOfReport, before | FileAttributes.ReadOnly);
        try
        {
            Open();

            AssertRejected();
            Assert.True(File.GetAttributes(PathOfReport).HasFlag(FileAttributes.ReadOnly));
            Assert.Equal(Old, File.ReadAllText(PathOfReport));
            Assert.Equal(PathOfReport, Assert.Single(Directory.GetFileSystemEntries(Reports)));
        }
        finally { File.SetAttributes(PathOfReport, before); }
    }

    [Fact]
    public void DirectoryAtDestinationRemainsUntouchedAndNoStagingFileIsLeft()
    {
        Directory.CreateDirectory(PathOfReport);
        Open();
        AssertRejected();
        Assert.Equal(PathOfReport, Assert.Single(Directory.GetFileSystemEntries(Reports)));
        Assert.Empty(Directory.GetFileSystemEntries(PathOfReport));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LinkedReportOrFolderDoesNotRedirectTheFullExport(bool linkedFolder)
    {
        var sibling = _dir.CreateSubdirectory("fixture").FullName;
        var original = Path.Combine(sibling, Path.GetFileName(PathOfReport));
        File.WriteAllText(original, Old);
        if (linkedFolder) Directory.CreateSymbolicLink(Reports, sibling);
        else
        {
            Directory.CreateDirectory(Reports);
            File.CreateSymbolicLink(PathOfReport, original);
        }

        Open();

        AssertRejected();
        Assert.Equal(Old, File.ReadAllText(original));
        Assert.True(File.GetAttributes(linkedFolder ? Reports : PathOfReport).HasFlag(FileAttributes.ReparsePoint));
        Assert.Single(Directory.GetFileSystemEntries(sibling));
        Assert.Single(Directory.GetFileSystemEntries(Reports));
    }
}
