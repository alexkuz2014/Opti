using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class MaximumReadinessNoticeTests
{
    [Theory]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 1)]
    [InlineData(true, true, 2)]
    [InlineData(false, false, 0)]
    public async Task OnlyUnverifiedOrAlreadySetChoicesDoNotStartAnEvidenceRun(
        bool wrongType, bool unfamiliarValue, int unverified)
    {
        using var dir = new TempDirectory();
        int runs = 0;
        var svc = new ViewModelTests.FakeServices(dir.Path, "laptop-optimus", _ => { runs++; return 8; });
        svc.Settings.ExcludedFixIds = svc.Workflow.Catalog.Select(f => f.Id).ToList();
        var registry = svc.Map[ChangeType.Registry];
        var gameBar = Target("NO_GAMEBAR_BUTTON");
        var transparency = Target("NO_TRANSPARENCY");
        var original = wrongType ? StateValue.Str("0") : StateValue.DWord(0);
        registry.Seed(gameBar, original);
        var priorTransparency = StateValue.DWord(unfamiliarValue ? 2u : 0u);
        registry.Seed(transparency, priorTransparency);

        var main = new MainViewModel(svc);
        await main.Home.MaximumCommand.ExecuteAsync(null);
        await ViewModelTests.WaitForPage<AnalysisViewModel>(main);
        var saved = svc.Workflow.Store.Load(main.Session!.Id)!;

        Assert.Equal(0, runs);
        Assert.Empty(saved.Before);
        Assert.Empty(saved.After);
        Assert.Empty(svc.Journal.GetAll());
        Assert.False(saved.AutoMode);
        Assert.False(svc.Awake);
        Assert.Null(main.Compare);
        Assert.Contains("Настройки не изменены", main.Toast);
        if (unverified > 0)
        {
            Assert.Contains($"Не удалось подтвердить исходные значения автотвиков: {unverified}", main.Toast);
            Assert.DoesNotContain("Автоматически исправлять нечего", main.Toast);
        }
        else
        {
            Assert.Contains("Автоматически исправлять нечего", main.Toast);
            Assert.DoesNotContain("не удалось подтвердить", main.Toast, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(original, registry.Read(gameBar));
        Assert.Equal(priorTransparency, registry.Read(transparency));
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("opti-max-readiness-").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }

    private static string Target(string id)
    {
        var value = Assert.Single(TweakCatalog.Find(id)!.Values);
        return Targets.Reg(value.Key, value.Name);
    }
}
