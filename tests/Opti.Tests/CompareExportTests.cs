using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class CompareExportTests : IDisposable
{
    private const string PrivateId = "FixtureZX";
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-export-");
    private readonly ViewModelTests.FakeServices _services;
    private readonly MainViewModel _main;

    public CompareExportTests()
    {
        _services = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8);
        _main = new MainViewModel(_services);
    }

    public void Dispose() => _dir.Delete(recursive: true);

    private static MeasurementRun Run(double ms) => new()
    {
        Label = PrivateId + "-run",
        Source = "ETW",
        FrameTimesMs = Enumerable.Repeat(ms, 400).ToList(),
        Conditions = new() { ProcessName = PrivateId, OnAcPower = true },
    };

    private static TuneSession Session() => new()
    {
        Id = PrivateId + "-session",
        Profile = new() { Label = PrivateId + "-host", Device = new() { Model = "Nexus V15" } },
        Notes = [@"C:\Users\FixtureZX\Documents\private.ini"],
        Before = [Run(20)], After = [Run(10)],
    };

    [Fact]
    public async Task SaveCreatesOnlyTheLimitedCopy_NoOpeningUntilExplicitReveal()
    {
        var vm = CompareViewModel.ForSession(_main, Session());
        _main.Navigate(vm);
        Assert.Null(vm.RevealCopyText);
        Assert.False(Directory.Exists(_services.ReportsDir));
        await vm.ExportRedactedHtmlCommand.ExecuteAsync(null);

        var copy = Assert.Single(Directory.GetFiles(_services.ReportsDir, "*", SearchOption.AllDirectories));
        Assert.Equal("Opti-summary.html", Path.GetFileName(copy));
        Assert.DoesNotContain(PrivateId, Path.GetRelativePath(_services.ReportsDir, copy));
        var html = File.ReadAllText(copy);
        Assert.Contains("сокращённая версия", html);
        Assert.Contains("Nexus V15", html);
        Assert.Contains("50 → <b>100</b>", html);
        Assert.DoesNotContain(PrivateId, html);
        Assert.Contains(Path.GetFileName(copy), vm.RevealCopyText);
        Assert.Empty(_services.Opened);

        vm.RevealRedactedCopyCommand.Execute(null);
        // В тестовой платформе RevealFile открывает папку, в Windows выделяет в ней файл.
        Assert.Equal(Path.GetDirectoryName(copy), Assert.Single(_services.Opened));
        File.Delete(copy);
        vm.RevealRedactedCopyCommand.Execute(null);
        Assert.Single(_services.Opened);
        Assert.Null(vm.RevealCopyText);
        Assert.Equal(Palette.Bad, _main.ToastColor);
    }

    [Fact]
    public void BlockedFullReportDirectoryShowsReasonRatherThanThrowingOrOpeningNothing()
    {
        var vm = CompareViewModel.ForSession(_main, Session());
        _main.Navigate(vm);
        File.WriteAllText(_services.ReportsDir, "occupied synthetic fixture");
        vm.ExportHtmlCommand.Execute(null);
        Assert.Contains("Не удалось сохранить полный HTML", _main.Toast);
        Assert.Empty(_services.Opened);
        Assert.Equal("occupied synthetic fixture", File.ReadAllText(_services.ReportsDir));
    }

    [Fact]
    public async Task RepeatedSavesKeepEarlierCopiesFullReportAndRawCsvSeparate()
    {
        var session = Session();
        var vm = CompareViewModel.ForSession(_main, session);
        _main.Navigate(vm);
        vm.ExportHtmlCommand.Execute(null);
        var fullPath = Assert.Single(_services.Opened);
        Assert.Equal($"report-{session.Id}.html", Path.GetFileName(fullPath));
        var full = File.ReadAllText(fullPath);
        Assert.Contains(PrivateId, full);
        vm.ExportCsvCommand.Execute(null);
        var csvPath = Assert.Single(Directory.GetFiles(_services.ReportsDir, "*.csv"));
        var csv = File.ReadAllText(csvPath);

        await vm.ExportRedactedHtmlCommand.ExecuteAsync(null);
        var folder = Path.Combine(_services.ReportsDir, "share");
        var first = Assert.Single(Directory.GetFiles(folder));
        File.WriteAllText(first, "earlier copy");
        await vm.ExportRedactedHtmlCommand.ExecuteAsync(null);

        Assert.Equal(2, Directory.GetFiles(folder).Length);
        Assert.Equal("earlier copy", File.ReadAllText(first));
        Assert.Contains("Opti-summary-2.html", vm.RevealCopyText);
        Assert.DoesNotContain(PrivateId, File.ReadAllText(Path.Combine(folder, "Opti-summary-2.html")));
        Assert.Equal(full, File.ReadAllText(fullPath));
        Assert.Equal(csv, File.ReadAllText(csvPath));
        Assert.Single(_services.Opened);
    }

    [Fact]
    public async Task AbCopyKeepsReadingsWithoutLabelsOrInventedSessionComparison()
    {
        var ab = new AbTestRecord
        {
            FixId = PrivateId, Summary = PrivateId, RunsA = [Run(20)], RunsB = [Run(10)],
            Phase = AbPhase.Decided, Verdict = Verdict.Insufficient,
        };
        var s = new TuneSession { Id = PrivateId, AbTests = [ab] };
        var result = new Comparer { BootstrapIterations = 10 }.Compare(ab.RunsA, ab.RunsB);
        var vm = CompareViewModel.ForAb(_main, s, ab, result);
        _main.Navigate(vm);
        string? preview = null;
        _services.Confirm = (_, message) => { preview = message; return Task.FromResult(true); };
        await vm.ExportRedactedHtmlCommand.ExecuteAsync(null);

        Assert.Contains("A/B: статус, средний FPS и 1 % low", preview);
        Assert.DoesNotContain("Показатели «до / после»", preview);
        Assert.DoesNotContain("Профиль ПК", preview);
        Assert.DoesNotContain("Графики фреймтайма", preview);
        Assert.DoesNotContain(PrivateId, preview);
        var html = File.ReadAllText(Assert.Single(Directory.GetFiles(_services.ReportsDir, "*", SearchOption.AllDirectories)));
        Assert.Contains("Средний FPS A → B: 50 → 100", html);
        Assert.DoesNotContain("Сравнение «до / после»", html);
        Assert.DoesNotContain(PrivateId, html);
        Assert.Empty(_services.Opened);
    }

    [Fact]
    public async Task BlockedOutputNeverFallsBackToFullReportOrOffersAStaleLink()
    {
        var vm = CompareViewModel.ForSession(_main, Session());
        _main.Navigate(vm);
        await vm.ExportRedactedHtmlCommand.ExecuteAsync(null);
        Assert.NotNull(vm.RevealCopyText);
        Directory.Move(_services.ReportsDir, _services.ReportsDir + "-old");
        File.WriteAllText(_services.ReportsDir, "occupied");

        await vm.ExportRedactedHtmlCommand.ExecuteAsync(null);

        Assert.Equal(Palette.Bad, _main.ToastColor);
        Assert.Null(vm.RevealCopyText);
        Assert.Empty(_services.Opened);
        Assert.Equal("occupied", File.ReadAllText(_services.ReportsDir));
        Assert.Single(Directory.GetFiles(_dir.FullName, "*.html", SearchOption.AllDirectories));
    }
    [Fact]
    public void FullReportShellRefusalKeepsVerifiedFileAndReportsActualFailure()
    {
        var session = Session();
        var vm = CompareViewModel.ForSession(_main, session);
        _main.Navigate(vm);
        _services.FullReportOpenResult = LocalReportOpenResult.Failed;
        vm.ExportHtmlCommand.Execute(null);
        Assert.Empty(_services.Opened);
        Assert.True(File.Exists(Path.Combine(_services.ReportsDir,$"report-{session.Id}.html")));
        Assert.Contains("HTML сохранён, но открыть его не удалось",_main.Toast);
        Assert.Equal(Palette.Bad,_main.ToastColor);
    }

}
