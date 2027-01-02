using System.Runtime.InteropServices;
using Opti.Analysis.Collectors;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class SoftwareCompatibilityTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-software-");
    private readonly ViewModelTests.FakeServices _svc;
    private readonly MainViewModel _main;

    public SoftwareCompatibilityTests()
    {
        _svc = new(_dir.FullName, "desktop-rtx", _ => 8);
        _main = new(_svc);
    }

    public void Dispose() => _dir.Delete(recursive: true);

    [Fact]
    public async Task DifferentArchitecturesStaySeparate_AndOnlyTheMissingOneGetsAnAppRequirementHint()
    {
        var page = new SoftwareViewModel(_main, () => RuntimeInventory.Inspect(Architecture.Arm64, (arch, view64) => arch switch
        {
            "ARM64" when view64 => throw new UnauthorizedAccessException(),
            "x64" => new(1, "v14.42.34438.0"),
            _ => null,
        }, _ => ["Microsoft Visual C++ 2013 Redistributable (x86)", null]));
        _main.Navigate(page);
        Assert.Contains("ещё не проверялись", page.RuntimeSummary);
        await page.CheckRuntimesCommand.ExecuteAsync(null);

        Assert.Contains("подтверждено: 1", page.RuntimeSummary);
        Assert.Contains("не найдено в реестре: 1", page.RuntimeSummary);
        Assert.Contains("неизвестно: 1", page.RuntimeSummary);
        var arm = Assert.Single(page.RuntimeRows, r => r.Architecture == "ARM64");
        Assert.Equal(RuntimeStatus.Unknown, arm.Status);
        Assert.Equal(Palette.Warn, arm.Tone);
        Assert.DoesNotContain("не найден", arm.Text);
        var x64 = Assert.Single(page.RuntimeRows, r => r.Architecture == "x64");
        Assert.Equal(RuntimeStatus.Installed, x64.Status);
        Assert.Contains("14.42.34438.0", x64.Text);
        var x86 = Assert.Single(page.RuntimeRows, r => r.Architecture == "x86");
        Assert.Equal(RuntimeStatus.Missing, x86.Status);
        Assert.Contains("32-разрядных", x86.AppliesTo);
        Assert.Contains("Для x86 сначала сверьте требования", page.RuntimeNote);
        Assert.DoesNotContain("Для ARM64", page.RuntimeNote);
        Assert.Contains("2013 x86", page.RuntimeNote);
        Assert.Contains("неполным", page.RuntimeNote);
        Assert.Empty(_svc.Opened);
        Assert.Empty(_svc.Journal.GetAll());
        Assert.Null(_main.Session);
    }

    [Fact]
    public async Task OnlyTheArchitecturesReportedByTheCollectorAreShown()
    {
        var page = new SoftwareViewModel(_main, () => RuntimeInventory.Inspect(Architecture.X86,
            (_, _) => new(1, "v14.40.33810"), _ => []));
        await page.CheckRuntimesCommand.ExecuteAsync(null);
        var row = Assert.Single(page.RuntimeRows);
        Assert.Equal("x86", row.Architecture);
        Assert.Equal(Palette.Good, row.Tone);
        Assert.Contains("неизвестно: 0", page.RuntimeSummary);
        Assert.Null(page.RuntimeNote);
        Assert.Empty(_svc.Opened);
    }

    [Fact]
    public async Task IncompleteOrContradictoryVersionIsNotPositiveOrMissingEvidence()
    {
        var page = new SoftwareViewModel(_main, () => new RuntimeInventory([
            new("x64", RuntimeStatus.Installed),
            new("x86", RuntimeStatus.Installed, new Version(12, 0, 10)),
            new("ARM64", RuntimeStatus.Missing, new Version(14, 0, 11))], [], false));
        await page.CheckRuntimesCommand.ExecuteAsync(null);
        Assert.All(page.RuntimeRows, row => Assert.Equal(RuntimeStatus.Unknown, row.Status));
        Assert.Contains("неизвестно: 3", page.RuntimeSummary);
        Assert.DoesNotContain("установлено: 0", page.RuntimeSummary);
        Assert.DoesNotContain("сверьте требования", page.RuntimeNote);
        Assert.Empty(_svc.Opened);
    }

    [Fact]
    public async Task UnavailableIsNotAZeroCount_AndOlderEvidenceSurvives()
    {
        var empty = _main.Software;
        await empty.CheckRuntimesCommand.ExecuteAsync(null);
        Assert.Empty(empty.RuntimeRows);
        Assert.Contains("неизвестен", empty.RuntimeSummary);
        Assert.DoesNotContain("подтверждено: 0", empty.RuntimeSummary);
        Assert.Contains("недоступна", empty.RuntimeNote);
        var older = new SoftwareViewModel(_main, () => new RuntimeInventory([], ["2010 x64"], true));
        await older.CheckRuntimesCommand.ExecuteAsync(null);
        Assert.Contains("неизвестен", older.RuntimeSummary);
        Assert.Contains("2010 x64", older.RuntimeNote);
        Assert.Contains("неполным", older.RuntimeNote);
        Assert.Empty(_svc.Opened);
    }

    [Fact]
    public async Task RefreshDropsOldSuccessAndOverlappingCheckCannotReplaceTheResult()
    {
        int calls = 0;
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var page = new SoftwareViewModel(_main, () =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                return new RuntimeInventory([new("x64", RuntimeStatus.Installed, new Version(14, 42, 123))], ["2013"], false);
            reading.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10));
            throw new IOException();
        });
        await page.CheckRuntimesCommand.ExecuteAsync(null);
        Assert.Single(page.RuntimeRows);
        var check = page.CheckRuntimesCommand.ExecuteAsync(null);
        try
        {
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(page.RuntimeRows);
            Assert.Null(page.RuntimeNote);
            Assert.True(page.IsChecking);
            Assert.False(page.CheckRuntimesCommand.CanExecute(null));
            await page.CheckRuntimesCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(page.CheckRuntimesCommand.CanExecute(null));
        }
        finally
        {
            release.Set();
            await check;
        }
        Assert.Equal(2, calls);
        Assert.False(page.IsChecking);
        Assert.True(page.CheckRuntimesCommand.CanExecute(null));
        Assert.Contains("неизвестен", page.RuntimeSummary);
        Assert.DoesNotContain("2013", page.RuntimeNote);
        Assert.Empty(page.RuntimeRows);
        Assert.Empty(_svc.Opened);
    }

    [Fact]
    public void OnlyExplicitCatalogLinksCanOpen_NotParameterSubstitutionsOrLocalFiles()
    {
        var page = _main.Software;
        Assert.All(page.Categories.SelectMany(c => c.Items), entry => Assert.True(page.OpenCommand.CanExecute(entry)));
        Assert.False(page.OpenCommand.CanExecute(null));
        page.OpenCommand.Execute(null);
        foreach (var url in new[] { "https://example.invalid/", "file:///C:/temp/readme.txt", "https://learn.microsoft.com/example" })
        {
            var other = page.RuntimeGuide with { Url = url };
            Assert.False(page.OpenCommand.CanExecute(other));
            page.OpenCommand.Execute(other);
        }
        Assert.Empty(_svc.Opened);
        Assert.Contains("learn.microsoft.com", page.GuideLabel);
        page.OpenCommand.Execute(page.RuntimeGuide);
        Assert.Equal(page.RuntimeGuide.Url, Assert.Single(_svc.Opened));
        Assert.Empty(_svc.Journal.GetAll());
    }

    [Fact]
    public void DirectDownloadRequiresCurrentSoftwarePageAndExactPinnedCatalogEntry()
    {
        var page = _main.Software;
        var entries = page.Categories.SelectMany(c=>c.Items).ToArray();
        var pinned = entries.Where(e=>e.HasDirectDownload).ToArray();
        Assert.Equal(4,pinned.Length);
        Assert.Equal("Софт",page.Title);
        Assert.False(page.DownloadCommand.CanExecute(pinned[0]));
        page.DownloadCommand.Execute(pinned[0]);
        Assert.Empty(_svc.Opened);
        _main.Navigate(page);
        Assert.All(entries.Where(e=>!e.HasDirectDownload), e=>Assert.False(page.DownloadCommand.CanExecute(e)));
        foreach(var entry in pinned)
        {
            var asset=entry.DirectDownload!;
            Assert.True(asset.Bytes>0);
            Assert.Equal(64,asset.Sha256.Length);
            Assert.Equal("Скачать через браузер",entry.DownloadLabel);
            Assert.Contains("Opti не проверяет",entry.DownloadDetails);
            Assert.True(page.DownloadCommand.CanExecute(entry));
            Assert.False(page.DownloadCommand.CanExecute(entry with {}));
            page.DownloadCommand.Execute(entry with {});
            Assert.False(page.DownloadCommand.CanExecute(entry with { DirectDownload=asset with { Url="https://example.invalid/evil.exe" } }));
            page.DownloadCommand.Execute(entry with { DirectDownload=asset with { Url="https://example.invalid/evil.exe" } });
        }
        Assert.Empty(_svc.Opened);
        page.DownloadCommand.Execute(pinned[0]);
        Assert.Equal(pinned[0].DirectDownload!.Url,Assert.Single(_svc.Opened));
        _main.Navigate(_main.Home);
        Assert.False(page.DownloadCommand.CanExecute(pinned[0]));
        page.DownloadCommand.Execute(pinned[0]);
        Assert.Single(_svc.Opened);
        Assert.Empty(_svc.Journal.GetAll());
    }
}
