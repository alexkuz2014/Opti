using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class HybridGpuStrategyTests
{
    [Theory]
    [InlineData(true, UserGoal.MaxFps, null)]
    [InlineData(false, UserGoal.MaxFps, "работает от батареи")]
    [InlineData(null, UserGoal.LowLatency, "источник питания ноутбука неизвестен")]
    [InlineData(true, UserGoal.QuietCool, "Тихо и холодно")]
    public void HybridLaptop_AutomaticGpuPreferenceRespectsPowerAndGoal(bool? onAc, UserGoal goal, string? reason)
    {
        var profile = TestProfiles.Load("laptop-optimus");
        profile.Power.OnAcPower = onAc;
        var plan = new StrategyEngine(FixCatalog.All()).Build(profile, TestProfiles.Findings(profile), goal);

        var gpu = Assert.Single(plan.Fixes, f => f.Fix.Id == FixIds.GpuPrefDgpu);
        Assert.True(AutoFixPolicy.IsCandidate(gpu));
        Assert.Equal(reason is null, gpu.Selected);
        Assert.Equal(reason is null, AutoFixPolicy.IsUnattended(gpu));
        if (reason is not null)
            Assert.Contains(gpu.Notes, n => n.Contains(reason, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task OnBattery_GuidedOptInStillAppliesOnlyToGamesWithoutAnExplicitPreference()
    {
        var dir = Directory.CreateTempSubdirectory("opti-hybrid-");
        try
        {
            var svc = new ViewModelTests.FakeServices(dir.FullName, "laptop-optimus", _ => 8);
            svc.Profile.Power.OnAcPower = false;
            var main = new MainViewModel(svc);
            await main.Home.AnalyzeCommand.ExecuteAsync(null);
            await main.Analysis.AutoFixCommand.ExecuteAsync(null);
            var setup = Assert.IsType<AutoSetupViewModel>(main.CurrentPage);
            var gpu = Assert.Single(setup.Fixes, f => f.Id == FixIds.GpuPrefDgpu);
            Assert.False(gpu.IsSelected);
            setup.ClearAllCommand.Execute(null);
            gpu.IsSelected = true;
            setup.SelectedLevel = setup.Levels.Single(level => level.Level == TestLevel.None);
            await setup.StartCommand.ExecuteAsync(null);

            var change = Assert.Single(svc.Journal.GetAll());
            Assert.Equal(FixIds.GpuPrefDgpu, change.FixId);
            Assert.EndsWith("cs2.exe", change.Target);
        }
        finally { dir.Delete(recursive: true); }
    }
}
