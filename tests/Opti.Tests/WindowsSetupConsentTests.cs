using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Fixes.Backends;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class WindowsSetupConsentTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-setup-choice-");
    public void Dispose() => _dir.Delete(recursive: true);

    private async Task<(MainViewModel Main, ViewModelTests.FakeServices Svc, WindowsSetupViewModel Page)> Open(
        Action<ViewModelTests.FakeServices>? arrange = null, bool readOnly = false)
    {
        var svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8);
        var p = svc.Profile;
        p.Os.PendingReboot = false;
        p.ProblemDevices.Clear();
        p.Drivers.Add(new() { DeviceName = p.Gpus[0].Name, Category = DriverCategory.Display });
        p.Graphics.GameModeEnabled = false;
        p.Graphics.GameDvrEnabled = true;
        p.Graphics.WindowedOptimizationsEnabled = false;
        p.Graphics.VrrOptimizationsEnabled = true;
        arrange?.Invoke(svc);
        ProfileSeeder.Seed(p, svc.Map);
        var main = new MainViewModel(svc);
        if (readOnly) main.Home.ReportHistoryIssue();
        await main.Home.WindowsSetupCommand.ExecuteAsync(null);
        return (main, svc, Assert.IsType<WindowsSetupViewModel>(main.CurrentPage));
    }

    private static AutoSetupViewModel Review(WindowsSetupViewModel page)
    {
        Assert.True(page.HasGameChoices);
        Assert.True(page.ReviewGamesCommand.CanExecute(null));
        page.ReviewGamesCommand.Execute(null);
        var setup = Assert.IsType<AutoSetupViewModel>(page.Main.CurrentPage);
        Assert.Equal(0, setup.SelectedCount);
        Assert.False(setup.StartCommand.CanExecute(null));
        return setup;
    }

    private static void Untouched(ViewModelTests.FakeServices svc, TuneSession s)
    {
        Assert.All(svc.Map.Values, b => Assert.Empty(b.Writes));
        Assert.Empty(svc.Journal.GetAll());
        Assert.Empty(svc.Opened);
        Assert.False(svc.Restarted);
        Assert.False(s.Maximum);
        Assert.False(s.AutoMode);
        Assert.Null(s.AutoFixIds);
        Assert.Empty(s.Before);
        Assert.Empty(s.After);
        Assert.Empty(s.AppliedFixIds);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("unknown")]
    [InlineData("missing")]
    [InlineData("error")]
    [InlineData("basic")]
    [InlineData("empty")]
    [InlineData("partial")]
    [InlineData("graphics")]
    [InlineData("build")]
    [InlineData("already")]
    [InlineData("unobserved")]
    [InlineData("excluded")]
    [InlineData("history")]
    public async Task NoReviewWhenEvidenceOrAuthorityIsMissing(string reason)
    {
        var (main, svc, page) = await Open(s =>
        {
            var p = s.Profile;
            switch (reason)
            {
                case "pending": p.Os.PendingReboot = true; break;
                case "unknown": p.Os.PendingReboot = null; break;
                case "missing": p.ProblemDevices.Add(new() { ErrorCode = 28 }); break;
                case "error": p.ProblemDevices.Add(new() { ErrorCode = 43 }); break;
                case "basic": p.Gpus[0].UsingBasicDriver = true; break;
                case "empty": p.Drivers.Clear(); break;
                case "partial": p.CollectorErrors.Add("Устройства: недоступно"); break;
                case "graphics": p.CollectorErrors.Add("Графические настройки Windows: недоступно"); break;
                case "build": p.Os.Build = 0; break;
                case "already": p.Graphics.GameModeEnabled = p.Graphics.WindowedOptimizationsEnabled = true; break;
                case "unobserved": p.Graphics.GameModeEnabled = p.Graphics.VrrOptimizationsEnabled = null; break;
                case "excluded": s.Settings.ExcludedFixIds.AddRange([FixIds.GameModeOn, FixIds.WindowedOptimizations]); break;
            }
        }, readOnly: reason == "history");
        Assert.False(page.HasGameChoices);
        Assert.False(page.ReviewGamesCommand.CanExecute(null));
        page.ReviewGamesCommand.Execute(null);
        Assert.Same(page, main.CurrentPage);
        Assert.NotEmpty(page.SettingsSummary);
        Untouched(svc, main.Session!);
    }

    [Fact]
    public async Task FullTestIsNotConsentAndNoRiskyCandidatesAreExposed()
    {
        var (main, svc, page) = await Open();
        var session = main.Session!;
        var plan = svc.Workflow.BuildPlan(session);
        Assert.DoesNotContain(plan.Fixes, f => f.Fix.Id == FixIds.GameDvrOff);
        Assert.Contains(plan.AdviceOnly, f => f.Id == "GAME_DVR_ON" && f.FixIds.Count == 0);
        var review = Review(page);
        Assert.Equal(new[] { FixIds.GameModeOn, FixIds.WindowedOptimizations }.Order(), review.Fixes.Select(f => f.Id).Order());
        Assert.All(review.Fixes, f =>
        {
            Assert.False(f.IsSelected);
            Assert.False(f.RequiresReboot);
            Assert.Equal(RiskLevel.Safe, f.Fix.Risk);
        });
        Assert.Equal(TestLevel.Full, review.SelectedLevel.Level);
        var chosen = review.Fixes.Single(f => f.Id == FixIds.GameModeOn);
        chosen.IsSelected = true;
        review.SelectRecommendedCommand.Execute(null);
        Assert.Equal(0, review.SelectedCount);
        chosen.IsSelected = true;
        var prompts = new List<string>();
        svc.Confirm = (_, text) => { prompts.Add(text); return Task.FromResult(false); };
        await review.StartCommand.ExecuteAsync(null);
        string prompt = Assert.Single(prompts);
        Assert.Contains(chosen.Title, prompt);
        Assert.DoesNotContain(review.Fixes.Single(f => f.Id != chosen.Id).Title, prompt);
        Assert.Same(review, main.CurrentPage);
        review.BackCommand.Execute(null);
        Assert.Same(page, main.CurrentPage);
        Untouched(svc, session);
    }

    [Theory]
    [InlineData("choice")]
    [InlineData("exclusion")]
    [InlineData("device")]
    [InlineData("history")]
    public async Task ConfirmationCannotSurviveChangedInputs(string change)
    {
        var (main, svc, page) = await Open();
        var review = Review(page);
        review.Fixes[0].IsSelected = true;
        review.SelectedLevel = review.Levels.Single(l => l.Level == TestLevel.None);
        int calls = 0;
        svc.Confirm = (_, _) =>
        {
            calls++;
            switch (change)
            {
                case "choice": review.Fixes[1].IsSelected = true; break;
                case "exclusion": svc.Settings.ExcludedFixIds.Add(review.Fixes[0].Id); break;
                case "device": svc.Profile.ProblemDevices.Add(new() { ErrorCode = 28 }); break;
                case "history": main.Home.ReportHistoryIssue(); break;
            }
            return Task.FromResult(true);
        };
        await review.StartCommand.ExecuteAsync(null);
        Assert.Equal(1, calls);
        Assert.Same(review, main.CurrentPage);
        Untouched(svc, main.Session!);
    }

    [Fact]
    public async Task SettingRemovedFromExclusionsAfterAnalysis_DoesNotExpandReview()
    {
        var (main, svc, page) = await Open(s => s.Settings.ExcludedFixIds.Add(FixIds.GameModeOn));
        Assert.True(page.HasGameChoices);
        svc.Settings.ExcludedFixIds.Clear();
        page.ReviewGamesCommand.Execute(null);
        Assert.Same(page, main.CurrentPage);
        Assert.Contains("Повторите", main.Toast);
        Untouched(svc, main.Session!);
    }

    [Theory]
    [InlineData(FixIds.GameModeOn, false)]
    [InlineData(FixIds.WindowedOptimizations, false)]
    [InlineData(FixIds.WindowedOptimizations, true)]
    public async Task OnlyOneConfirmedSettingIsWrittenAndPersisted_RollbackRespectsDrift(string selection, bool changedExternally)
    {
        var (main, svc, page) = await Open();
        var review = Review(page);
        var chosen = review.Fixes.Single(f => f.Id == selection);
        chosen.IsSelected = true;
        review.SelectedLevel = review.Levels.Single(l => l.Level == TestLevel.None);
        var prompts = new List<string>();
        svc.Confirm = (_, text) => { prompts.Add(text); return Task.FromResult(true); };
        await review.StartCommand.ExecuteAsync(null);
        var applied = Assert.IsType<ApplyViewModel>(main.CurrentPage);
        var prompt = Assert.Single(prompts);
        Assert.Contains(chosen.Title, prompt);
        Assert.DoesNotContain(review.Fixes.Single(f => f.Id != selection).Title, prompt);
        Assert.Contains("Без замеров", prompt);
        var current = main.Session!;
        var saved = svc.Workflow.Store.Load(current.Id)!;
        Assert.Equal(new[] { selection }, saved.AutoFixIds);
        Assert.Equal(new[] { selection }, saved.AppliedFixIds);
        Assert.Equal(new[] { selection }, saved.SelectedFixIds);
        Assert.False(saved.Maximum);
        Assert.False(saved.RebootRequired);
        Assert.Empty(saved.Before);
        Assert.Empty(saved.After);
        Assert.Empty(svc.Opened);
        Assert.False(svc.Restarted);
        var row = Assert.Single(svc.Journal.GetAll());
        Assert.Equal(selection, row.FixId);
        Assert.Equal(ChangeType.Registry, row.Type);
        Assert.Single(svc.Map.Values.SelectMany(b => b.Writes));
        var registry = svc.Map[row.Type];
        Assert.Equal(row.After, registry.Read(row.Target));
        Assert.NotEqual(row.Before, row.After);
        var later = StateValue.Str("changed-outside-Opti");
        if (changedExternally) registry.Seed(row.Target, later);
        await applied.RollbackCommand.ExecuteAsync(null);
        Assert.Same(main.History, main.CurrentPage);
        Assert.Equal(changedExternally ? later : row.Before, registry.Read(row.Target));
        Assert.Equal(!changedExternally, Assert.Single(svc.Journal.GetAll()).RolledBack);
        Assert.Equal(changedExternally ? 1 : 2, registry.Writes.Count);
    }

    [Fact]
    public async Task FullTestCarriesOnlyConfirmedIdThroughBothFakeMeasurements()
    {
        var (main, svc, page) = await Open();
        var review = Review(page);
        var chosen = review.Fixes.Single(f => f.Id == FixIds.GameModeOn);
        chosen.IsSelected = true;
        var prompts = new List<string>();
        svc.Confirm = (_, text) => { prompts.Add(text); return Task.FromResult(true); };
        await review.StartCommand.ExecuteAsync(null);
        await ViewModelTests.WaitForPage<CompareViewModel>(main, timeoutMs: 30000);
        Assert.Contains(chosen.Title, Assert.Single(prompts));
        var saved = svc.Workflow.Store.Load(main.Session!.Id)!;
        Assert.Equal(svc.Settings.MeasureRuns, saved.Before.Count);
        Assert.Equal(svc.Settings.MeasureRuns, saved.After.Count);
        Assert.Equal(new[] { chosen.Id }, saved.AutoFixIds);
        Assert.Equal(new[] { chosen.Id }, saved.AppliedFixIds);
        Assert.Equal(chosen.Id, Assert.Single(svc.Journal.GetAll()).FixId);
        Assert.Single(svc.Map.Values.SelectMany(b => b.Writes));
        Assert.False(saved.Maximum);
        Assert.False(svc.Restarted);
        Assert.Empty(svc.Opened);
    }

    [Fact]
    public async Task AlreadyEnabledSinceAnalysis_IsNotOverwrittenOrCountedAsApplied()
    {
        var (main, svc, page) = await Open();
        var review = Review(page);
        review.Fixes.Single(f => f.Id == FixIds.GameModeOn).IsSelected = true;
        review.SelectedLevel = review.Levels.Single(l => l.Level == TestLevel.None);
        var registry = svc.Map[ChangeType.Registry];
        var key = Targets.Reg(@"HKCU\Software\Microsoft\GameBar", "AutoGameModeEnabled");
        svc.Confirm = (_, _) =>
        {
            registry.Seed(key, StateValue.DWord(1));
            return Task.FromResult(true);
        };
        await review.StartCommand.ExecuteAsync(null);
        Assert.Empty(svc.Journal.GetAll());
        Assert.All(svc.Map.Values, b => Assert.Empty(b.Writes));
        Assert.Empty(main.Session!.AppliedFixIds);
        Assert.Equal(StateValue.DWord(1), registry.Read(key));
        Assert.False(svc.Restarted);
    }

    [Fact]
    public async Task WriteFailureDoesNotExpandIntoOtherSettingsOrSuccess()
    {
        var (main, svc, page) = await Open();
        var review = Review(page);
        review.Fixes.Single(f => f.Id == FixIds.GameModeOn).IsSelected = true;
        review.SelectedLevel = review.Levels.Single(l => l.Level == TestLevel.None);
        svc.Map[ChangeType.Registry].FailWriteWhen = _ => true;
        await review.StartCommand.ExecuteAsync(null);
        Assert.IsType<ApplyViewModel>(main.CurrentPage);
        var session = main.Session!;
        Assert.Empty(session.AppliedFixIds);
        Assert.Contains(session.FailedFixes, f => f.Contains(FixIds.GameModeOn));
        Assert.False(session.AutoMode);
        Assert.Empty(session.After);
        Assert.Empty(svc.Map.Values.SelectMany(b => b.Writes));
        Assert.False(svc.Restarted);
    }
}
