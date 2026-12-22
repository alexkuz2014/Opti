using System.Text.Json;
using Opti.Analysis;
using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Maximum;
using Opti.Workflow.Measuring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class TweakBuildBoundaryTests
{
    public static IEnumerable<object[]> Versioned() => TweakCatalog.All.Where(t => t.MinBuild > 0)
        .Select(t => new object[] { t.Id, t.MinBuild });

    [Theory, MemberData(nameof(Versioned))]
    public void CatalogMinimumIsInclusive_AndCannotBeBypassedByUnknownBuild(string id, int minimum)
    {
        var service = new TweakService(InMemoryBackend.CreateRegistry(out _), new InMemoryChangeJournal());
        var t = TweakCatalog.Find(id)!;
        Assert.False(service.IsAvailable(t, -1));
        Assert.False(service.IsAvailable(t, 0));
        Assert.False(service.IsAvailable(t, minimum - 1));
        Assert.True(service.IsAvailable(t, minimum));
        Assert.True(service.IsAvailable(t, minimum + 1));
    }

    [Fact]
    public async Task MaximumOnUnknownBuild_OnlyWritesUngatedSettings()
    {
        var journal = new InMemoryChangeJournal();
        var service = new TweakService(InMemoryBackend.CreateRegistry(out _), journal);
        var optimizer = new MaxOptimizer(service, 0, TestProfiles.Load("laptop-optimus"));
        Assert.True(optimizer.HasPendingTweaks());
        await optimizer.RunAsync("test", null, null, CancellationToken.None);
        Assert.NotEmpty(journal.GetAll());
        Assert.All(journal.GetAll(), r => Assert.Equal(0, TweakCatalog.All.Single(t => t.FixId == r.FixId).MinBuild));
    }

    // IAppServices.OsBuild по умолчанию равен 0 даже при наличии ранее сохранённого профиля.
    private sealed class UnknownBuild(ViewModelTests.FakeServices fake) : IAppServices
    {
        public TuneWorkflow Workflow => fake.Workflow;
        public OptiSettings Settings => fake.Settings;
        public IChangeJournal Journal => fake.Journal;
        public TweakService Tweaks => fake.Tweaks;
        public string AppVersion => fake.AppVersion;
        public string ReportsDir => fake.ReportsDir;
        public string DataDir => fake.DataDir;
        public string ResumeExePath => fake.ResumeExePath;
        public string? StartupNotice => null;
        public Task<AnalysisResult> AnalyzeAsync(IProgress<string> p, CancellationToken ct) => throw new NotSupportedException();
        public bool IsModeAvailable(MeasureMode mode) => false;
        public IMeasureRunner CreateRunner(MeasureMode mode) => throw new NotSupportedException();
        public void RestartComputer() => throw new NotSupportedException();
        public void OpenPath(string pathOrUrl) => throw new NotSupportedException();
        public Task<bool> ConfirmAsync(string title, string message) => throw new NotSupportedException();
        public Task<UpdateInfo?> CheckForUpdatesAsync() => throw new NotSupportedException();
        public IReadOnlyList<Opti.Workflow.Cleanup.ICleanupTarget> CleanupTargets() => [];
    }

    [Fact]
    public void UnknownBuild_ExportSkipsVersionedRowsInsteadOfAbortingAll()
    {
        var temp = Directory.CreateTempSubdirectory("opti-build-gate-");
        try
        {
            var fake = new ViewModelTests.FakeServices(temp.FullName, "desktop-rtx", _ => 8);
            var registry = fake.Map[ChangeType.Registry];
            foreach (var id in new[] { "FAST_MENUS", "CLASSIC_CONTEXT_MENU" })
            {
                var value = Assert.Single(TweakCatalog.Find(id)!.Values);
                registry.Seed(Targets.Reg(value.Key, value.Name), StateValue.Str(value.On));
            }
            var main = new MainViewModel(new UnknownBuild(fake));
            main.Navigate(main.Tweaks);
            main.Tweaks.ConfigPath = Path.Combine(temp.FullName, "preset.json");

            main.Tweaks.ExportConfigCommand.Execute(null);

            Assert.True(File.Exists(main.Tweaks.ConfigPath), main.Toast);
            var saved = JsonSerializer.Deserialize<string[]>(File.ReadAllText(main.Tweaks.ConfigPath))!;
            Assert.Equal("FAST_MENUS", Assert.Single(saved));
            Assert.Empty(registry.Writes);
            Assert.Empty(fake.Journal.GetSessions());
        }
        finally { temp.Delete(true); }
    }
}
