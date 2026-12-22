using System.Xml.Linq;
using Opti.Core.Profile;
using Opti.ViewModels;
using Opti.Workflow.Cleanup;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class MaintenanceCheckupTests
{
    private static SystemProfile Profile(int freeGb = 5, int startupCount = 0)
    {
        var p = new SystemProfile
        {
            CollectedAt = new DateTimeOffset(2025, 6, 12, 12, 0, 0, TimeSpan.Zero),
            Disks = [new DiskInfo
            {
                IsSystem = true, DriveLetter = "D:", SizeGb = 100, FreeGb = freeGb,
                AvailableFreeBytes = freeGb * 1_000_000_000L,
            }],
        };
        for (int i = 0; i < startupCount; ++i)
            p.Background.StartupItems.Add(UserEntry($"App{i}"));
        return p;
    }

    private static StartupItem UserEntry(string name, bool enabled = true) => new()
    {
        Name = name, Command = "private-command", Enabled = enabled,
        Location = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
        ApprovedKey = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run|" + name,
    };

    [Fact]
    public void Missing_ReadingsAndAmbiguousVolumesNeverBecomeZeroOrAdviceToDelete()
    {
        var empty = MaintenanceAssessment.Assess(null);
        Assert.Null(empty.WindowsVolume);
        Assert.Null(empty.AnalyzedAt);
        Assert.Null(empty.Startup);
        Assert.Equal(MaintenancePriority.NeedAnalysis, empty.Priority);

        var p = Profile(0);
        var disk = p.SystemDisk!;
        disk.AvailableFreeBytes = null;
        Assert.Null(MaintenanceAssessment.Assess(p).WindowsVolume);
        disk.AvailableFreeBytes = 0;
        var full = MaintenanceAssessment.Assess(p);
        Assert.Equal(0d, full.WindowsVolume!.FreeGb);
        Assert.Equal(10d, full.WindowsVolume.GapGb);
        Assert.Equal(MaintenancePriority.WindowsSpace, full.Priority);

        disk.AvailableFreeBytes = 1;
        Assert.Null(MaintenanceAssessment.Assess(p).WindowsVolume);
        disk.AvailableFreeBytes = 0;
        disk.Volumes.Add(new DiskVolume { Letter = "D:", SizeGb = 100, FreeGb = 30 });
        Assert.Null(MaintenanceAssessment.Assess(p).WindowsVolume);
        disk.Volumes.Clear();
        p.Disks.Add(new DiskInfo { DriveLetter = "d:", FreeGb = 0, SizeGb = 20 });
        Assert.Null(MaintenanceAssessment.Assess(p).WindowsVolume);
    }

    [Fact]
    public void WindowsGuideTakesPriorityWithoutAddingOverlappingEstimatesOrPredictingRecovery()
    {
        var standard = new MaintenanceCategory("Cache", 2L << 30, 2, false, false);
        var optional = new MaintenanceCategory("Shaders", 5L << 30, 10, false, true);
        var manual = new MaintenanceCategory("Downloads", 20L << 30, 30, true, false);
        var report = MaintenanceAssessment.Assess(Profile(5, 11),
            [new("Old logs", 128, 1, false, false), standard, optional, manual,
             new("Large videos", 10L << 30, 4, true, true), new("No estimate", -1, 0, false, false)]);
        Assert.Equal(MaintenancePriority.WindowsSpace, report.Priority);
        Assert.Equal(5d, report.WindowsVolume!.GapGb);
        Assert.Equal("D:", report.WindowsVolume.Letter);
        Assert.Same(standard, report.LargestStandard);
        Assert.Same(optional, report.LargestOptional);
        Assert.Same(manual, report.LargestManual);
        Assert.True(report.Startup!.WorthReview);

        var atGuide = MaintenanceAssessment.Assess(Profile(10, 10), [standard]);
        Assert.False(atGuide.WindowsVolume!.BelowGuide);
        Assert.Equal(0d, atGuide.WindowsVolume.GapGb);
        Assert.Equal(MaintenancePriority.ReviewSizes, atGuide.Priority);
        Assert.Equal(MaintenancePriority.NoPriority, MaintenanceAssessment.Assess(Profile(10, 10)).Priority);
        Assert.Equal(MaintenancePriority.Startup, MaintenanceAssessment.Assess(Profile(10, 11), [standard]).Priority);
    }

    [Fact]
    public void StartupSeparatesVisibleEnabledReviewableAndUnmeasuredEntries()
    {
        var p = Profile(25, 2);
        var rows = p.Background.StartupItems;
        rows[1].Impact = StartupImpact.High;
        rows.Add(UserEntry("app0", false)); // Duplicate, even when disabled: not safe to pick by name.
        rows[2].Impact = StartupImpact.High;
        rows.Add(new StartupItem { Name = "Shared", Impact = StartupImpact.High });
        rows.Add(new StartupItem { Name = "Common" });
        p.CollectorErrors.Add("Автозагрузка: список неполный.");
        var partial = MaintenanceAssessment.Assess(p);
        Assert.Equal(new MaintenanceStartup(5, 4, 1, 2, 2, true), partial.Startup);
        Assert.Equal(MaintenancePriority.NeedAnalysis, partial.Priority);
        rows[^1].Impact = StartupImpact.High;
        Assert.Equal(MaintenancePriority.Startup, MaintenanceAssessment.Assess(p).Priority);

        rows.Clear();
        Assert.Null(MaintenanceAssessment.Assess(p).Startup);
        rows.Add(UserEntry("Disabled", false));
        Assert.Equal(new MaintenanceStartup(1, 0, 0, 0, 0, true), MaintenanceAssessment.Assess(p).Startup);
    }

    private sealed class Target(string title, long? bytes) : ICleanupTarget
    {
        public string Id => title;
        public string Title => title;
        public string Description => "";
        public string? ManualUri => null;
        public bool IsManual { get; init; }
        public string? Caution { get; init; }
        public bool DefaultSelected { get; init; } = true;
        public long? Bytes { get; set; } = bytes;
        public int Estimates { get; private set; }
        public int Cleans { get; private set; }
        public Task<CleanupEstimate> EstimateAsync(CancellationToken ct = default)
        {
            ++Estimates;
            return Bytes is long value
                ? Task.FromResult(new CleanupEstimate(value, value > 0 ? 1 : 0))
                : Task.FromException<CleanupEstimate>(new UnauthorizedAccessException());
        }
        public Task<CleanupResult> CleanAsync(CancellationToken ct = default)
        {
            ++Cleans;
            throw new InvalidOperationException("The read-only checkup must never run cleanup.");
        }
    }

    private sealed class App : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-checkup-");
        public ViewModelTests.FakeServices Services { get; }
        public MainViewModel Main { get; }
        public CleanupViewModel Page => Main.Cleanup;

        public App(SystemProfile? profile, params Target[] targets)
        {
            Services = new(_dir.FullName, "desktop-rtx", _ => 8) { ConfirmAnswer = false };
            Services.Cleanup.AddRange(targets);
            Main = new(Services);
            if (profile is not null) Main.Session = new TuneSession { Profile = profile };
            Page.SpacePath = _dir.FullName;
            Main.Home.OpenCleanupCommand.Execute(null);
            Assert.Same(Page, Main.CurrentPage);
            Assert.False(Page.IsBusy);
        }

        public void Dispose() => _dir.Delete(true);
    }

    [Fact]
    public async Task BundledPc_AnalyzeThenOpenCleanupReusesTheMeasuredWindowsVolume()
    {
        var dir = Directory.CreateTempSubdirectory("opti-checkup-analysis-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "weak-pc", _ => 8) { ConfirmAnswer = false };
            var review = new Target("Manual", 90L << 30) { IsManual = true };
            services.Cleanup.Add(review);
            var main = new MainViewModel(services);
            main.Cleanup.SpacePath = dir.FullName;

            await main.Home.AnalyzeCommand.ExecuteAsync(null);
            Assert.Same(main.Analysis, main.CurrentPage);
            Assert.Contains(main.Session!.Findings, f => f.Id == "DISK_FULL");
            Assert.Equal(0, review.Estimates);
            main.Navigate(main.Home);
            main.Home.OpenCleanupCommand.Execute(null);

            Assert.Same(main.Cleanup, main.CurrentPage);
            var card = Assert.IsType<MaintenanceSummary>(main.Cleanup.Maintenance);
            Assert.Contains("45 ГБ из 1000 ГБ", card.WindowsSpace);
            Assert.Contains("не хватает 55 ГБ", card.WindowsSpace);
            Assert.Contains("нет данных", card.Startup);
            Assert.Contains("Только вручную: Manual", card.Categories);
            Assert.False(main.Cleanup.CleanCommand.CanExecute(null));
            Assert.Equal(1, review.Estimates);
            Assert.Equal(0, review.Cleans);
            Assert.Empty(services.Journal.GetAll());
            Assert.Empty(services.Opened);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task FromHomeUsesOnlyMeasuredGroupsAndKeepsExistingConsentAndSelection()
    {
        var targets = new Target[]
        {
            new("Cache", 2L << 30),
            new("Shaders", 5L << 30) { DefaultSelected = false, Caution = "Check first" },
            new("Downloads", 20L << 30) { IsManual = true },
            new("Unavailable", null),
        };
        using var app = new App(Profile(5, 11), targets);
        var page = app.Page;
        var card = Assert.IsType<MaintenanceSummary>(page.Maintenance);
        Assert.Contains("D:", card.NextStep);
        Assert.Contains("5 ГБ", card.NextStep);
        Assert.Contains("10 % не хватает 5 ГБ", card.WindowsSpace);
        Assert.Contains("включено 11 из 11", card.Startup);
        Assert.Contains("Влияние не оценено: 11", card.Startup);
        Assert.DoesNotContain("высокое влияние: 0", card.Startup);
        Assert.DoesNotContain("private-command", card.Startup);
        Assert.Contains("2025", card.Source);
        Assert.Contains("Оценка категорий", card.Source);
        Assert.Contains("Стандартные: Cache", card.Categories);
        Assert.Contains("С особыми условиями: Shaders", card.Categories);
        Assert.Contains("Только вручную: Downloads", card.Categories);
        Assert.DoesNotContain("Unavailable", card.Categories);
        Assert.Contains("2 ГБ", page.TotalText);
        Assert.Equal("Cache", Assert.Single(page.Items, i => i.IsChecked).Title);
        Assert.Null(page.Space);
        Assert.Empty(app.Services.Opened);

        string? confirmation = null;
        app.Services.Confirm = (_, body) =>
        {
            confirmation = body;
            Assert.False(page.ReviewStartupCommand.CanExecute(null));
            page.ReviewStartupCommand.Execute(null);
            Assert.Same(page, app.Main.CurrentPage);
            return Task.FromResult(false);
        };
        await page.CleanCommand.ExecuteAsync(null);
        Assert.Contains("необратимо", confirmation);
        Assert.Contains("Cache", confirmation);
        Assert.DoesNotContain("Shaders", confirmation);
        Assert.DoesNotContain("Downloads", confirmation);
        Assert.Same(card, page.Maintenance);
        Assert.All(targets, t => { Assert.Equal(1, t.Estimates); Assert.Equal(0, t.Cleans); });
        Assert.Empty(app.Services.Journal.GetAll());
    }

    [Fact]
    public async Task ReturningUsesNewProfileButNoSecondCrawlAndExplicitRefreshDropsFailedSizes()
    {
        var cache = new Target("Cache", 1L << 30);
        using var app = new App(null, cache);
        var page = app.Page;
        Assert.Contains("Cache", page.Maintenance!.NextStep);
        Assert.Contains("не подтверждено", page.Maintenance.WindowsSpace);
        Assert.Contains("нет данных", page.Maintenance.Startup);
        app.Main.Navigate(app.Main.Home);
        app.Main.Session = new TuneSession { Profile = Profile(5, 1) };
        app.Main.Home.OpenCleanupCommand.Execute(null);
        Assert.Contains("D:", page.Maintenance.NextStep);
        Assert.Equal(1, cache.Estimates);

        cache.Bytes = null;
        await page.EstimateCommand.ExecuteAsync(null);
        Assert.Equal(2, cache.Estimates);
        Assert.DoesNotContain("Cache", page.Maintenance.Categories);
        Assert.Contains("не удалось оценить", page.Maintenance.Categories);
        Assert.False(page.CleanCommand.CanExecute(null));

        cache.Bytes = 0;
        await page.EstimateCommand.ExecuteAsync(null);
        Assert.Equal(3, cache.Estimates);
        Assert.Contains("равна нулю", page.Maintenance.Categories);
        Assert.Equal(0, cache.Cleans);
    }

    [Fact]
    public void StartupPriorityOffersOnlyAGuardedPageTransition()
    {
        var p = Profile(10, 11);
        p.CollectorErrors.Add("Автозагрузка: список неполный.");
        using var app = new App(p);
        var page = app.Page;
        var card = Assert.IsType<MaintenanceSummary>(page.Maintenance);
        Assert.Contains("автозагрузку", card.Title);
        Assert.Contains("Влияние на запуск", card.NextStep);
        Assert.Contains("Список неполный", card.NextStep);
        page.IsScanning = true;
        Assert.False(page.ReviewStartupCommand.CanExecute(null));
        page.ReviewStartupCommand.Execute(null);
        Assert.Same(page, app.Main.CurrentPage);
        page.IsScanning = false;
        page.ReviewStartupCommand.Execute(null);
        Assert.Same(app.Main.Game, app.Main.CurrentPage);
        Assert.Empty(app.Services.Opened);
        Assert.Empty(app.Services.Journal.GetAll());
        Assert.All(p.Background.StartupItems, i => Assert.True(i.Enabled));
        app.Main.Navigate(app.Main.Home);
        page.ReviewStartupCommand.Execute(null);
        Assert.Same(app.Main.Home, app.Main.CurrentPage);
    }

    [Fact]
    public void CheckupCardHasOneNavigationActionAndNoSelectionOrDeletionControls()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "Opti.App", "Views", "CleanupView.xaml")))
            dir = dir.Parent;
        var view = XDocument.Load(Path.Combine(dir!.FullName, "src", "Opti.App", "Views", "CleanupView.xaml"));
        var card = Assert.Single(view.Descendants(), e => (string?)e.Attribute("AutomationProperties.Name") == "Проверка обслуживания");
        var action = Assert.Single(card.Descendants(), e => e.Attribute("Command") is not null);
        Assert.Equal("{Binding ReviewStartupCommand}", (string?)action.Attribute("Command"));
        Assert.DoesNotContain(card.Descendants(), e => e.Attribute("IsChecked") is not null || e.Name.LocalName == "CheckBox");
        foreach (var field in new[] { "Title", "NextStep", "Source", "WindowsSpace", "Startup", "Categories" })
        {
            var text = Assert.Single(card.Descendants(), e => (string?)e.Attribute("Text") == "{Binding Maintenance." + field + "}");
            Assert.Equal("Wrap", (string?)text.Attribute("TextWrapping"));
        }
    }
}
