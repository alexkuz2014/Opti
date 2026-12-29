using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class AutoSetupConsentTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-setup-");
    public void Dispose() => _dir.Delete(recursive: true);

    private async Task<(MainViewModel Main, ViewModelTests.FakeServices Services, AutoSetupViewModel Setup)> Open(
        string profile = "laptop-optimus", bool baseline = false)
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, profile, n => n < 2 ? 8.5 : 7);
        var main = new MainViewModel(svc);
        main.Home.SelectedGoal = GoalOption.All.Single(g => g.Goal == UserGoal.MaxFps);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        if (baseline)
        {
            main.Analysis.MeasureBeforeCommand.Execute(null);
            var before = Assert.IsType<MeasureViewModel>(main.CurrentPage);
            await before.StartCommand.ExecuteAsync(null);
            await before.FinishCommand.ExecuteAsync(null);
            main.Navigate(main.Analysis);
        }
        await main.Analysis.AutoFixCommand.ExecuteAsync(null);
        return (main, svc, Assert.IsType<AutoSetupViewModel>(main.CurrentPage));
    }

    private static void NoTest(AutoSetupViewModel setup) =>
        setup.SelectedLevel = setup.Levels.Single(l => l.Level == TestLevel.None);

    private static void NoChanges(ViewModelTests.FakeServices svc, TuneSession s)
    {
        Assert.Empty(svc.Journal.GetAll());
        Assert.False(svc.Restarted);
        Assert.False(s.AutoMode);
        Assert.False(s.SkipMeasure);
        Assert.Null(s.AutoFixIds);
        Assert.Empty(s.AppliedFixIds);
        Assert.Empty(s.After);
    }

    [Fact]
    public async Task DefaultsPartitionTheSamePolicy_AndNeverCheckOptionalItemsAsABatch()
    {
        var (main, svc, setup) = await Open();
        Assert.Contains(setup.ImmediateFixes, f => f.Id == FixIds.DisplayMaxHz);
        Assert.All(setup.ImmediateFixes, f => Assert.False(f.RequiresReboot));
        Assert.All(setup.RestartFixes, f => Assert.True(f.RequiresReboot));
        Assert.Equal(setup.Fixes.Count, setup.ImmediateFixes.Concat(setup.RestartFixes).Concat(setup.OptionalFixes).Distinct().Count());
        var optional = Assert.Single(setup.OptionalFixes, f => f.Id == FixIds.PowerThrottlingOff);
        Assert.False(optional.IsSelected);
        setup.ClearAllCommand.Execute(null);
        Assert.False(setup.StartCommand.CanExecute(null));
        optional.IsSelected = true;
        Assert.Contains("по вашему выбору: 1", setup.PlanText);
        setup.SelectRecommendedCommand.Execute(null);
        Assert.All(setup.OptionalFixes, f => Assert.False(f.IsSelected));
        Assert.Equal(main.RecommendedFixes(main.Session!).Select(f => f.Id), setup.Fixes.Where(f => f.IsSelected).Select(f => f.Id));
        NoChanges(svc, main.Session!);
    }

    [Fact]
    public async Task RestartPlanShowsExactScope_DeclineChangesNothing()
    {
        var (main, svc, setup) = await Open("desktop-rtx");
        Assert.Empty(setup.RestartFixes);
        var mpo = Assert.Single(setup.OptionalFixes, f => f.Id == FixIds.MpoReset);
        Assert.False(mpo.IsSelected);
        Assert.Contains("с перезагрузкой: 0", setup.PlanText);
        mpo.IsSelected = true;
        Assert.Contains("с перезагрузкой: 1", setup.PlanText);
        var reviews = new List<string>();
        svc.Confirm = (_, text) => { reviews.Add(text); return Task.FromResult(false); };
        await setup.StartCommand.ExecuteAsync(null);
        string review = Assert.Single(reviews);
        Assert.Contains("не перезагрузится сам", review);
        Assert.Contains("После замера «до»", review);
        Assert.Contains("удалить только найденное переопределение OverlayTestMode = 5", review);
        Assert.Contains("Если оно устраняет мерцание, сохраните его", review);
        Assert.All(setup.Fixes.Where(f => f.IsSelected), f => Assert.Contains(f.Title, review));
        Assert.Same(setup, main.CurrentPage);
        Assert.True(setup.CanEdit);
        Assert.Null(main.Session!.MeasureRuns);
        Assert.Null(main.Session.MeasureDurationSec);
        Assert.Empty(main.Session.Before);
        NoChanges(svc, main.Session);
    }

    [Fact]
    public async Task UnavailableTestNeverBecomesImplicitSkip_ExplicitRetryAppliesOnlyApprovedFixOnce()
    {
        var (main, svc, setup) = await Open();
        var s = main.Session!;
        svc.ModeAvailable = mode => mode == MeasureMode.Game;
        var reviews = new List<string>();
        svc.Confirm = (_, text) => { reviews.Add(text); return Task.FromResult(reviews.Count > 1); };
        Assert.False(setup.StartCommand.CanExecute(null));
        await setup.StartCommand.ExecuteAsync(null);
        Assert.Contains("3D-тест недоступен", setup.Notice);
        Assert.Empty(reviews);
        NoChanges(svc, s);

        setup.ClearAllCommand.Execute(null);
        var optional = Assert.Single(setup.OptionalFixes, f => f.Id == FixIds.PowerThrottlingOff);
        optional.IsSelected = true;
        NoTest(setup);
        Assert.Null(setup.Notice);
        await setup.StartCommand.ExecuteAsync(null);
        string review = Assert.Single(reviews);
        Assert.Contains(optional.Title, review);
        Assert.Contains(optional.RiskText, review);
        Assert.Contains("Без замеров", review);
        Assert.DoesNotContain(setup.ImmediateFixes.First().Title, review);
        NoChanges(svc, s);

        await setup.StartCommand.ExecuteAsync(null);
        Assert.IsType<ApplyViewModel>(main.CurrentPage);
        await setup.StartCommand.ExecuteAsync(null);
        Assert.Equal(2, reviews.Count);
        Assert.Equal(new[] { optional.Id }, s.AppliedFixIds);
        Assert.True(s.SkipMeasure);
        Assert.Empty(s.Before);
        Assert.False(svc.Restarted);
    }

    [Fact]
    public async Task ExistingBaselineOffersOnlyAfterOrSkip_BothRequireReviewBeforeImmediateApplication()
    {
        var (main, svc, setup) = await Open(baseline: true);
        var s = main.Session!;
        Assert.True(setup.HasBefore);
        Assert.DoesNotContain(setup.Levels, l => l.Level == TestLevel.Quick);
        Assert.False(setup.ShowTestSettings);
        Assert.Contains($"{s.Before.Count} × {svc.Settings.SyntheticDurationSec} с", setup.TestText);
        var reviews = new List<string>();
        svc.Confirm = (_, text) => { reviews.Add(text); return Task.FromResult(false); };
        await setup.StartCommand.ExecuteAsync(null);
        Assert.Contains("Сразу после подтверждения", Assert.Single(reviews));
        NoTest(setup);
        Assert.Contains("Замера «после» не будет", setup.TestText);
        await setup.StartCommand.ExecuteAsync(null);
        Assert.Equal(2, reviews.Count);
        Assert.Contains("Замера «после» не будет", reviews[1]);
        Assert.Equal(svc.Settings.MeasureRuns, s.Before.Count);
        NoChanges(svc, s);
    }

    [Theory]
    [InlineData("session")]
    [InlineData("goal")]
    [InlineData("power")]
    [InlineData("exclusion")]
    [InlineData("pending")]
    [InlineData("options")]
    public async Task AlreadyStaleSetupNeverStartsEvenTheDefaultMeasuredFlow(string change)
    {
        var (main, svc, setup) = await Open();
        var s = main.Session!;
        int prompts = 0;
        svc.Confirm = (_, _) => { prompts++; return Task.FromResult(true); };
        switch (change)
        {
            case "session": main.Session = new TuneSession { Profile = s.Profile, Id = s.Id }; break;
            case "goal": s.Goal = UserGoal.QuietCool; break;
            case "power": s.Profile!.Power.OnAcPower = false; break;
            case "exclusion": svc.Settings.ExcludedFixIds.Add(FixIds.DisplayMaxHz); break;
            case "pending": s.AbTests.Add(new AbTestRecord { FixId = "test", Phase = AbPhase.MeasureB }); break;
            case "options": s.FixOptions[FixIds.DisplayMaxHz] = new() { ["test"] = "other" }; break;
        }
        await setup.StartCommand.ExecuteAsync(null);
        Assert.Same(setup, main.CurrentPage);
        Assert.Equal(0, prompts);
        Assert.Contains("План изменился", setup.Notice);
        Assert.False(setup.StartCommand.CanExecute(null));
        if (change == "session") Assert.NotSame(s, main.Session);
        Assert.Empty(s.Before);
        NoChanges(svc, s);
    }

    [Theory]
    [InlineData("selection")]
    [InlineData("test")]
    [InlineData("session")]
    [InlineData("exclusion")]
    [InlineData("navigation")]
    public async Task PendingReviewDisallowsReentry_AndNeverAuthorizesADifferentChoice(string change)
    {
        var (main, svc, setup) = await Open();
        var s = main.Session!;
        NoTest(setup);
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int prompts = 0;
        svc.Confirm = (_, _) => { prompts++; return answer.Task; };
        var first = setup.StartCommand.ExecuteAsync(null);
        Assert.True(setup.IsBusy);
        Assert.False(setup.CanEdit);
        Assert.False(setup.StartCommand.CanExecute(null));
        Assert.False(setup.BackCommand.CanExecute(null));
        await setup.StartCommand.ExecuteAsync(null);
        Assert.Equal(1, prompts);
        switch (change)
        {
            case "selection": setup.Fixes.First(f => f.IsSelected).IsSelected = false; break;
            case "test": setup.SelectedLevel = setup.Levels.Single(l => l.Level == TestLevel.Quick); break;
            case "session": main.Session = new TuneSession { Profile = s.Profile }; break;
            case "exclusion": svc.Settings.ExcludedFixIds.Add(FixIds.DisplayMaxHz); break;
            case "navigation": main.Navigate(main.Home); break;
        }
        answer.SetResult(true);
        await first;
        Assert.False(setup.IsBusy);
        if (change is "selection" or "test") Assert.Contains("Выбор изменился", main.Toast);
        if (change == "session") Assert.NotSame(s, main.Session);
        if (change == "navigation") Assert.Same(main.Home, main.CurrentPage);
        NoChanges(svc, s);
    }
}
