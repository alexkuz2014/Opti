using Opti.Core.Fixes;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class AnalysisScopeEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-analysis-scope-");
    public void Dispose() => _dir.Delete(recursive: true);

    [Fact]
    public async Task FiltersReflectRealPlan_ButCannotChangeItsSelection()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        var page = Assert.IsType<AnalysisViewModel>(main.CurrentPage);
        var recommended = main.RecommendedFixes(main.Session!).Select(f => f.Id).ToArray();
        var all = page.Findings.ToList();
        Assert.NotEmpty(recommended);
        Assert.Equal(recommended.Length, page.RecommendedCount);
        page.FilterFixable = true;
        Assert.Equal(page.FixableCount, page.Findings.Count);
        Assert.Equal(all.Where(row => row.Finding.FixIds.Any(recommended.Contains)), page.Findings);
        Assert.All(page.Findings.SelectMany(r => r.Fixes).Where(f => f.InAutoPlan), f =>
            Assert.Contains(f.Plan.Fix.Id, recommended));

        page.FilterManual = true;
        Assert.False(page.FilterFixable);
        Assert.Equal(page.ManualCount, page.Findings.Count);
        var choices = page.Findings.SelectMany(r => r.Fixes).ToList();
        var hags = Assert.Single(choices, f => f.Plan.Fix.Id == FixIds.HagsAb);
        Assert.False(hags.InAutoPlan);
        Assert.Contains("A/B", hags.Heading);
        Assert.Contains("зависит от ПК", hags.EvidenceHint);
        Assert.Contains(choices, f => f.Plan.Fix.Id == FixIds.BcdTimersReset && !f.InAutoPlan);
        Assert.Contains(page.Findings, f => !f.HasFix && f.Finding.ManualSteps.Count > 0);

        // Список отфильтрован, но на шаге согласования остаётся полный исходный выбор.
        await page.AutoFixCommand.ExecuteAsync(null);
        var setup = Assert.IsType<AutoSetupViewModel>(main.CurrentPage);
        Assert.Equal(recommended, setup.Fixes.Where(f => f.IsSelected).Select(f => f.Id));
        Assert.Empty(svc.Journal.GetAll());
    }

    [Fact]
    public async Task OnBatteryAndAfterExclusion_ManualStepsStayAvailableWithoutAutoClaims()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8);
        svc.Profile.Power.OnAcPower = false;
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        var page = main.Analysis;
        var gpu = Assert.Single(page.Findings.SelectMany(f => f.Fixes), f => f.Plan.Fix.Id == FixIds.GpuPrefDgpu);
        Assert.False(gpu.InAutoPlan);
        Assert.Contains("выбору", gpu.Heading);
        page.FilterFixable = true;
        var display = Assert.Single(page.Findings, f => f.Finding.Id == "DISP_LOW_HZ");
        Assert.True(display.HasManualSteps);
        Assert.Contains("не гарантирован", Assert.Single(display.Fixes).EvidenceHint);

        main.Navigate(main.Home);
        svc.Settings.ExcludedFixIds.Add(FixIds.DisplayMaxHz.ToLowerInvariant());
        main.NavigateToCommand.Execute(main.Nav[1]);
        Assert.False(page.IsFiltered);
        page.FilterFixable = true;
        Assert.DoesNotContain(page.Findings, f => f.Finding.Id == "DISP_LOW_HZ");
        page.FilterManual = true;
        display = Assert.Single(page.Findings, f => f.Finding.Id == "DISP_LOW_HZ");
        Assert.Empty(display.Fixes);
        Assert.Contains("исключено в настройках", Assert.Single(display.Excluded));
        Assert.Single(svc.Workflow.Store.All());
        Assert.Empty(svc.Journal.GetAll());
    }

    [Fact]
    public async Task RestoredPartialReport_IsNotAnAllClear_AndUnknownRefreshRateIsNotOneHertz()
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8);
        var p = svc.Profile;
        p.Gpus.Clear();
        p.Displays[0].CurrentHz = 1;
        p.Memory.TotalMb = 0;
        p.CollectorErrors.Add("Детектор: недостаточно данных");
        svc.Workflow.Store.Save(new TuneSession { Profile = p });
        var main = new MainViewModel(svc);
        await main.InitializeAsync();
        main.NavigateToCommand.Execute(main.Nav[1]);
        var page = Assert.IsType<AnalysisViewModel>(main.CurrentPage);
        Assert.Empty(page.Findings);
        Assert.Contains("неполная", page.Summary);
        Assert.Contains("недоступна", page.EmptyText);
        Assert.Contains("Детектор: недостаточно данных", page.Errors);
        Assert.Contains(page.Errors, line => line.StartsWith("Графика:"));
        Assert.Contains(page.Errors, line => line.StartsWith("Экран:"));
        Assert.Contains(page.Errors, line => line.StartsWith("Память:"));
        Assert.Contains(page.ProfileLines, line => line.Contains("частота в снимке: нет данных"));
        Assert.DoesNotContain(page.ProfileLines, line => line.Contains("частота в снимке: 1 Гц"));
        Assert.Contains(page.ProfileLines, line => line.Contains("макс. в списке режимов с той же глубиной: не подтверждено"));
        page.FilterManual = true;
        Assert.Contains("фильтр", page.EmptyText);
        page.ClearFilterCommand.Execute(null);
        Assert.Contains("недоступна", page.EmptyText);
        Assert.Empty(svc.Journal.GetAll());
    }

    [Theory]
    [InlineData(SessionStage.AwaitingReboot, null, false)]
    [InlineData(SessionStage.Analyzed, AbPhase.AwaitRebootB, false)]
    [InlineData(SessionStage.Analyzed, AbPhase.MeasureB, false)]
    [InlineData(SessionStage.Applied, null, true)]
    [InlineData(SessionStage.Compared, null, true)]
    public async Task SavedSnapshotCannotRestartEarlierPlanOrReplacePendingWork(SessionStage stage, AbPhase? phase, bool canRepeat)
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8);
        var fresh = new MainViewModel(svc);
        await fresh.Home.AnalyzeCommand.ExecuteAsync(null);
        var s = fresh.Session!;
        s.Stage = stage;
        if (phase.HasValue) s.AbTests.Add(new AbTestRecord { FixId = FixIds.HagsAb, Phase = phase.Value });
        svc.Workflow.Store.Save(s);

        var main = new MainViewModel(svc);
        await main.InitializeAsync();
        main.NavigateToCommand.Execute(main.Nav[1]);
        var page = Assert.IsType<AnalysisViewModel>(main.CurrentPage);
        Assert.Equal(s.Findings.Select(f => f.Id), page.Findings.Select(f => f.Finding.Id));
        Assert.NotEmpty(page.Findings);
        Assert.NotNull(page.PlanNotice);
        Assert.False(page.ShowPlanActions);
        Assert.False(page.AutoFixCommand.CanExecute(null));
        Assert.False(page.MeasureBeforeCommand.CanExecute(null));
        Assert.False(page.SkipToStrategyCommand.CanExecute(null));
        Assert.Equal(canRepeat, page.ReanalyzeCommand.CanExecute(null));
        await page.AutoFixCommand.ExecuteAsync(null);
        page.MeasureBeforeCommand.Execute(null);
        page.SkipToStrategyCommand.Execute(null);
        if (!canRepeat) await page.ReanalyzeCommand.ExecuteAsync(null);
        Assert.Same(page, main.CurrentPage);
        Assert.Equal(s.Id, main.Session!.Id);
        Assert.Single(svc.Workflow.Store.All());
        Assert.Empty(svc.Journal.GetAll());
        Assert.False(svc.Restarted);
    }
}
