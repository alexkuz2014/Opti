using Opti.ViewModels;
using Opti.Workflow.Cleanup;

namespace Opti.Tests;

public sealed class DriverStagingFolderReviewTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-driver-review-");
    public void Dispose() => _root.Delete(true);

    [Fact]
    public async Task VendorNamedFolderCannotBecomeADeletionCandidateOrAnEstimatedSaving()
    {
        var folder = _root.CreateSubdirectory("NVIDIA").CreateSubdirectory("working-files");
        var oldDocument = Path.Combine(folder.FullName, "notes.txt");
        await File.WriteAllTextAsync(oldDocument, "work");
        File.SetLastWriteTimeUtc(oldDocument, DateTime.UtcNow.AddDays(-30));
        int resolves = 0;
        var target = new DriverStagingFolderReviewTarget("driver-installers", "NVIDIA",
            () => { resolves++; return folder.Parent!.FullName; });
        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        services.Cleanup.Add(target);
        var page = new MainViewModel(services).Cleanup;

        await page.EstimateAsync();
        Assert.Equal(0, resolves);
        Assert.Empty(page.AutoItems);
        var manual = Assert.Single(page.ManualItems);
        Assert.Equal("Только просмотр", manual.SizeText);
        Assert.False(manual.Measured);
        Assert.False(manual.IsChecked);
        Assert.False(manual.CanSelect);
        Assert.Contains("Пунктов только для просмотра: 1", page.CoverageText);
        Assert.False(page.CleanCommand.CanExecute(null));
        await page.CleanCommand.ExecuteAsync(null);
        Assert.Equal(0, (await target.CleanAsync()).Deleted);
        Assert.Equal("work", await File.ReadAllTextAsync(oldDocument));

        page.OpenManualCommand.Execute(manual);
        Assert.Equal(folder.Parent!.FullName, Assert.Single(services.Opened));
        Assert.Equal(1, resolves);
    }

    [Fact]
    public async Task DeliveryCacheRemainsWindowsManagedAndCannotBeAutomaticallyDeleted()
    {
        var target = new DeliveryOptimizationTarget();
        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        services.Cleanup.Add(target);
        var page = new MainViewModel(services).Cleanup;
        await page.EstimateAsync();

        Assert.Empty(page.AutoItems);
        var manual = Assert.Single(page.ManualItems);
        Assert.Equal("Только просмотр", manual.SizeText);
        Assert.False(manual.Measured);
        Assert.False(page.CleanCommand.CanExecute(null));
        Assert.Equal(0, (await target.CleanAsync()).Deleted);
        Assert.Empty(services.Opened);
        page.OpenManualCommand.Execute(manual);
        Assert.Equal("ms-settings:storagesense", Assert.Single(services.Opened));
    }

    [Fact]
    public async Task MissingVendorFolderDoesNotFallBackToOpeningTheSystemRoot()
    {
        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        services.Cleanup.Add(new DriverStagingFolderReviewTarget("driver-installers-amd", "AMD",
            () => Path.Combine(_root.FullName, "missing")));
        var main = new MainViewModel(services);
        await main.Cleanup.EstimateAsync();
        main.Cleanup.OpenManualCommand.Execute(Assert.Single(main.Cleanup.ManualItems));
        Assert.Empty(services.Opened);
        Assert.Contains("Не удалось открыть", main.Toast);
        Assert.Empty(main.Cleanup.AutoItems);
    }
}
