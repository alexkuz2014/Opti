using Opti.Analysis;
using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class StrategyScopeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("opti-strategy-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private async Task<(MainViewModel Main, ViewModelTests.FakeServices Services)> Open(string profile = "desktop-rtx", bool encrypted = false)
    {
        var svc = new ViewModelTests.FakeServices(_dir, profile, _ => 8);
        svc.Profile.Security.BitLockerOnSystemDrive = encrypted;
        var main = new MainViewModel(svc);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        main.NavigateToCommand.Execute(main.Nav[2]); // напрямую из меню, без перехода через «Без замера»
        Assert.Same(main.Strategy, main.CurrentPage);
        return (main, svc);
    }

    [Fact]
    public async Task SidebarLoadsCurrentPolicyAndKeepsChoicesUntilPlanChanges()
    {
        var (main, svc) = await Open();
        var page = main.Strategy;
        Assert.NotEmpty(page.AutomaticFixes);
        Assert.Equal(page.Plan!.Fixes.Where(AutoFixPolicy.IsUnattended).Select(p => p.Fix.Id),
                     page.SelectedFixes().Select(f => f.Id));
        Assert.All(page.OptionalFixes, f => Assert.False(f.IsSelected));
        Assert.Equal(0, page.SelectedOptionalCount);
        Assert.DoesNotContain(page.Fixes, item => item.IsAb);
        Assert.Contains(page.AbFixes, f => f.Id == FixIds.HagsAb);
        var bcd = page.OptionalFixes.Single(f => f.Id == FixIds.BcdTimersReset);
        var changed = new List<string?>();
        page.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        bcd.IsSelected = true;
        Assert.Equal(1, page.SelectedOptionalCount);
        Assert.Contains(nameof(StrategyViewModel.SelectedOptionalCount), changed);
        main.Navigate(main.Home);
        main.NavigateToCommand.Execute(main.Nav[2]);
        Assert.Contains(page.SelectedFixes(), f => f.Id == bcd.Id);
        Assert.Equal(1, page.SelectedOptionalCount);

        svc.Settings.ExcludedFixIds.Add(bcd.Id);
        main.NavigateToCommand.Execute(main.Nav[2]);
        Assert.DoesNotContain(page.Fixes, f => f.Id == bcd.Id);
        Assert.Equal(0, page.SelectedOptionalCount);
        Assert.Contains(page.Excluded, note => note.Contains("исключено в настройках"));
    }

    [Fact]
    public async Task BitLockerConsentDoesNotCrossSelectionsOrSessions()
    {
        var (main, _) = await Open(encrypted: true);
        var page = main.Strategy;
        var bcd = page.Fixes.Single(f => f.Id == FixIds.BcdTimersReset);
        bcd.IsSelected = true;
        page.BitLockerAcknowledged = true;
        bcd.IsSelected = false;
        bcd.IsSelected = true;
        Assert.False(page.BitLockerAcknowledged);
        Assert.False(page.ApplyCommand.CanExecute(null));
        page.BitLockerAcknowledged = true;

        main.Navigate(main.Home);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        main.NavigateToCommand.Execute(main.Nav[2]);
        Assert.False(page.BitLockerAcknowledged);
        Assert.False(page.Fixes.Single(f => f.Id == bcd.Id).IsSelected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacedSessionCannotReceiveConfirmedPlanOrAb(bool ab)
    {
        var (main, svc) = await Open();
        var first = main.Session!;
        var page = main.Strategy;
        svc.Confirm = (_, _) =>
        {
            main.Session = svc.Workflow.StartSession(SystemAnalyzer.FromProfile(svc.Profile), UserGoal.MaxFps);
            return Task.FromResult(true);
        };
        if (ab) await page.StartAbCommand.ExecuteAsync(page.AbFixes.First());
        else await page.ApplyCommand.ExecuteAsync(null);

        Assert.NotSame(first, main.Session);
        Assert.Empty(first.AbTests);
        Assert.Empty(main.Session!.AbTests);
        Assert.Empty(svc.Journal.GetAll());
        Assert.False(page.ApplyCommand.CanExecute(null));
        Assert.False(page.CanEdit);
    }

    [Fact]
    public async Task PendingRebootOrActiveVariantBBlocksNewWritesAndStaleCommands()
    {
        var (main, svc) = await Open();
        var page = main.Strategy;
        var session = main.Session!;
        session.Stage = SessionStage.AwaitingReboot;
        main.Navigate(page);
        int prompts = 0;
        svc.Confirm = (_, _) => { prompts++; return Task.FromResult(true); };
        Assert.False(page.ShowBatch);
        Assert.Contains("перезагрузите", page.Notice);
        Assert.False(page.StartAbCommand.CanExecute(page.AbFixes.First()));
        await page.ApplyCommand.ExecuteAsync(null);
        await page.StartAbCommand.ExecuteAsync(page.AbFixes.First());
        Assert.Empty(session.AbTests);
        session.Stage = SessionStage.Analyzed;
        session.AbTests.Add(new AbTestRecord { FixId = FixIds.HagsAb, Phase = AbPhase.MeasureB });
        main.Navigate(page);
        Assert.Contains("A/B", page.Notice);
        Assert.False(page.ApplyCommand.CanExecute(null));
        Assert.False(page.StartAbCommand.CanExecute(page.AbFixes.First()));
        Assert.Equal(0, prompts);
        Assert.Empty(svc.Journal.GetAll());
    }

    [Fact]
    public async Task AmbiguousOrMultilineNamesCannotExpandStartupSelection()
    {
        var (main, _) = await Open("laptop-igpu");
        var session = main.Session!;
        var items = session.Profile!.Background.StartupItems;
        items.Add(new() { Name = "tEaMs", Enabled = true, ApprovedKey = "secondary" });
        items.Add(new() { Name = "OneDrive\nSpotify", Enabled = true, ApprovedKey = "multiline" });
        main.Strategy.Load(session);

        Assert.Equal(new[] { "OneDrive", "Spotify" }, main.Strategy.StartupChoices.Select(c => c.Name));
        Assert.Contains(main.Strategy.Excluded, text => text.Contains("автозагрузки"));
    }

    [Fact]
    public async Task BitLockerConfirmationOnlyCoversTheSelectedBootFix()
    {
        var (main, svc) = await Open(encrypted: true);
        svc.Profile.Timers.BcdNumProc = 2;
        main.Navigate(main.Home);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        main.NavigateToCommand.Execute(main.Nav[2]);
        var page = main.Strategy;
        foreach (var f in page.Fixes) f.IsSelected = f.Id == FixIds.BcdBootLimitsReset;
        Assert.True(page.NeedsBitLockerAck);
        Assert.False(page.ApplyCommand.CanExecute(null));
        page.BitLockerAcknowledged = true;
        await page.ApplyCommand.ExecuteAsync(null);

        Assert.Equal("1", main.Session!.FixOptions[FixIds.BcdBootLimitsReset]["bitlockerAcknowledged"]);
        Assert.False(main.Session.FixOptions.ContainsKey(FixIds.BcdTimersReset));
    }

    [Fact]
    public async Task StartupNeedsExplicitNamesAndChangingThemInvalidatesConfirmation()
    {
        var (main, svc) = await Open("laptop-igpu");
        var page = main.Strategy;
        foreach (var f in page.Fixes) f.IsSelected = f.Id == FixIds.StartupDisable;
        Assert.True(page.ShowStartupChoices);
        Assert.False(page.ApplyCommand.CanExecute(null));
        var teams = page.StartupChoices.Single(c => c.Name == "Teams");
        var spotify = page.StartupChoices.Single(c => c.Name == "Spotify");
        teams.IsChecked = true;
        Assert.True(page.ApplyCommand.CanExecute(null));
        string? prompt = null;
        svc.Confirm = (_, message) =>
        {
            prompt = message;
            spotify.IsChecked = true;
            return Task.FromResult(true);
        };
        await page.ApplyCommand.ExecuteAsync(null);
        Assert.Contains("Teams", prompt);
        Assert.DoesNotContain("Spotify", prompt);
        Assert.Empty(main.Session!.FixOptions);
        Assert.Empty(svc.Journal.GetAll());
        spotify.IsChecked = false;
        svc.Confirm = null;
        await page.ApplyCommand.ExecuteAsync(null);
        Assert.Equal("Teams", main.Session.FixOptions[FixIds.StartupDisable]["items"]);
        Assert.Contains("Сравнение не выполнялось", Assert.IsType<ApplyViewModel>(main.CurrentPage).NextText);
    }
}
