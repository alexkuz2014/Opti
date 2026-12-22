using Opti.Analysis;
using Opti.Core.Fixes;
using Opti.Fixes.Services;
using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Measuring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class CompareCsvPublicationTests : IDisposable
{
    private const string Id = "private-fixture";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-csv-");
    private readonly ViewModelTests.FakeServices _services;
    private readonly TuneSession _session = new()
    {
        Id = Id, Before = [Run(20.5)], After = [Run(10.25)]
    };

    public CompareCsvPublicationTests() => _services = new(_root.FullName, "desktop-rtx", _ => 8);
    public void Dispose() => _root.Delete(recursive: true);

    private static MeasurementRun Run(double ms) => new() { Label = Id, FrameTimesMs = [ms] };
    private string FileName(bool ab, string suffix = "") =>
        Path.Combine(_services.ReportsDir, $"frames-{Id}{(ab ? "-ab-option" : "")}{suffix}.csv");

    private CompareViewModel Page(bool ab = false, IAppServices? services = null, string fix = "option")
    {
        var main = new MainViewModel(services ?? _services);
        if (!ab) return CompareViewModel.ForSession(main, _session);
        var record = new AbTestRecord { FixId = fix, RunsA = _session.Before, RunsB = _session.After };
        return CompareViewModel.ForAb(main, _session, record, new ComparisonResult());
    }

    private void Failed(CompareViewModel page)
    {
        Assert.Equal(Palette.Bad, page.Main.ToastColor);
        Assert.Contains("CSV", page.Main.Toast);
        Assert.DoesNotContain("CSV сохранён", page.Main.Toast);
        Assert.DoesNotContain(Id, page.Main.Toast);
        Assert.DoesNotContain(_root.FullName, page.Main.Toast);
        Assert.Empty(_services.Opened);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirstSaveKeepsOriginalNameAndCompleteRows(bool ab)
    {
        var page = Page(ab);
        page.ExportCsvCommand.Execute(null);

        var path = Assert.Single(Directory.GetFileSystemEntries(_services.ReportsDir));
        Assert.Equal(FileName(ab), path);
        Assert.Equal("CSV сохранён: " + path, page.Main.Toast);
        Assert.Equal(new[] { "set,run,frame,frametime_ms", ab ? "A,1,0,20.5" : "before,1,0,20.5",
            ab ? "B,1,0,10.25" : "after,1,0,10.25" }, File.ReadAllLines(path));
        Assert.Empty(_services.Opened);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatSkipsOccupiedFileAndDirectoryAndReturnsTheNewName(bool ab)
    {
        var page = Page(ab);
        page.ExportCsvCommand.Execute(null);
        var original = File.ReadAllBytes(FileName(ab));
        Directory.CreateDirectory(FileName(ab, "-2"));
        _session.After[0].FrameTimesMs.Add(8.75);

        page.ExportCsvCommand.Execute(null);

        Assert.Equal(original, File.ReadAllBytes(FileName(ab)));
        Assert.Empty(Directory.GetFileSystemEntries(FileName(ab, "-2")));
        Assert.Equal("CSV сохранён: " + FileName(ab, "-3"), page.Main.Toast);
        Assert.Equal(ab ? "B,1,1,8.75" : "after,1,1,8.75", File.ReadLines(FileName(ab, "-3")).Last());
        Assert.Equal(3, Directory.GetFileSystemEntries(_services.ReportsDir).Length);
        Assert.Empty(_services.Opened);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedRowsKeepOldBytesAndLeaveNoPartialFile(bool ab)
    {
        var page = Page(ab);
        page.ExportCsvCommand.Execute(null);
        var original = File.ReadAllBytes(FileName(ab));
        // Сбой второй серии после нескольких уже записанных буферов первой.
        _session.Before[0].FrameTimesMs.AddRange(Enumerable.Repeat(10.0, 4096));
        _session.After.Add(null!);

        page.ExportCsvCommand.Execute(null);

        Failed(page);
        Assert.Equal(FileName(ab), Assert.Single(Directory.GetFileSystemEntries(_services.ReportsDir)));
        Assert.Equal(original, File.ReadAllBytes(FileName(ab)));
    }

    [Fact]
    public void OccupiedNamesStopAtTheBoundWithoutDeletingOrReplacingAnyFile()
    {
        Directory.CreateDirectory(_services.ReportsDir);
        for (int i = 1; i <= 100; i++)
            File.WriteAllText(FileName(false, i == 1 ? "" : $"-{i}"), "prior");
        var page = Page();

        page.ExportCsvCommand.Execute(null);

        Failed(page);
        Assert.Contains("свободное имя", page.Main.Toast);
        var files = Directory.GetFileSystemEntries(_services.ReportsDir);
        Assert.Equal(100, files.Length);
        Assert.All(files, file => Assert.Equal("prior", File.ReadAllText(file)));
    }

    [Fact]
    public void BlockedReportsFolderDoesNotFallbackOrTouchItsContents()
    {
        File.WriteAllText(_services.ReportsDir, "prior");
        var page = Page();

        page.ExportCsvCommand.Execute(null);

        Failed(page);
        Assert.Contains("доступ", page.Main.Toast);
        Assert.Equal("prior", File.ReadAllText(_services.ReportsDir));
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.csv", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlySingleLeafIdsAreAccepted(bool ab)
    {
        if (!ab) _session.Id = Id + "/part";
        var page = Page(ab, fix: "option/part");
        page.ExportCsvCommand.Execute(null);

        Failed(page);
        Assert.False(Directory.Exists(_services.ReportsDir));
    }

    [Fact]
    public void DeniedDestinationDoesNotExposePrivateErrorOrRetry()
    {
        var denied = new DeniedReports(_services);
        var page = Page(services: denied);
        page.ExportCsvCommand.Execute(null);

        Failed(page);
        Assert.Contains("доступ", page.Main.Toast);
        Assert.Equal(1, denied.Requests);
        Assert.False(Directory.Exists(_services.ReportsDir));
    }

    private sealed class DeniedReports(ViewModelTests.FakeServices fake) : IAppServices
    {
        public int Requests { get; private set; }
        public string ReportsDir
        {
            get { Requests++; throw new UnauthorizedAccessException(Id + fake.ReportsDir); }
        }

        public TuneWorkflow Workflow => fake.Workflow;
        public OptiSettings Settings => fake.Settings;
        public IChangeJournal Journal => fake.Journal;
        public TweakService Tweaks => fake.Tweaks;
        public string AppVersion => fake.AppVersion;
        public string DataDir => fake.DataDir;
        public string ResumeExePath => fake.ResumeExePath;
        public string? StartupNotice => null;
        public Task<AnalysisResult> AnalyzeAsync(IProgress<string> progress, CancellationToken ct) => throw new NotSupportedException();
        public bool IsModeAvailable(MeasureMode mode) => false;
        public IMeasureRunner CreateRunner(MeasureMode mode) => throw new NotSupportedException();
        public void RestartComputer() => throw new NotSupportedException();
        public void OpenPath(string pathOrUrl) => fake.OpenPath(pathOrUrl);
        public Task<bool> ConfirmAsync(string title, string message) => throw new NotSupportedException();
        public Task<UpdateInfo?> CheckForUpdatesAsync() => throw new NotSupportedException();
        public IReadOnlyList<Opti.Workflow.Cleanup.ICleanupTarget> CleanupTargets() => [];
    }
}
