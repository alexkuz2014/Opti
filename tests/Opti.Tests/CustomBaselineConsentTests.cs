using Opti.Core.Fixes;
using Opti.Core.Registry;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class CustomBaselineConsentTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-baseline-consent-");
    public void Dispose() => _root.Delete(true);

    private const string PerfOne = "LARGE_SYSTEM_CACHE";
    private const string PerfTwo = "DISABLE_PAGING_EXECUTIVE";
    private const string SecurityOne = "WU_DISABLED_POLICY";
    private const string SecurityTwo = "WU_DRIVERS_EXCLUDED";
    private static readonly string[] RuleIds = [PerfOne, PerfTwo, SecurityOne, SecurityTwo];
    private static string Target(string id) => RegistryAuditCatalog.Find(id) is { } rule
        ? Targets.Reg(rule.Key, rule.ValueName) : throw new InvalidOperationException();
    private static string PageFileTarget => Targets.Reg(PageFileAutoFix.Key, "PagingFiles");
    private static readonly StateValue CustomPageFile = new(true, "MultiString", @"X:\fixture-pagefile.sys 2048 4096");
    private static StateValue TargetValue(RegistryRule rule) => rule.DefaultDword is { } value
        ? StateValue.DWord(value) : StateValue.Missing;

    private async Task<(MainViewModel Main, ViewModelTests.FakeServices Services)> Open(bool pageFileAbsent = false,
        string? malformedPerfTwo = null)
    {
        var services = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        var registry = services.Map[ChangeType.Registry];
        services.Profile.RegistryAudit.Clear();
        foreach (var id in RuleIds)
        {
            services.Profile.RegistryAudit[id] = id == PerfTwo && malformedPerfTwo is not null
                ? malformedPerfTwo : "1";
            registry.Seed(Target(id), StateValue.DWord(1));
        }
        services.Profile.Memory.PageFileDisabled = pageFileAbsent;
        registry.Seed(PageFileTarget, pageFileAbsent ? new StateValue(true, "MultiString", "") : CustomPageFile);
        var main = new MainViewModel(services);
        await main.Home.AnalyzeCommand.ExecuteAsync(null);
        main.NavigateToCommand.Execute(main.Nav[2]);
        Assert.Same(main.Strategy, main.CurrentPage);
        return (main, services);
    }

    private static FixItem Group(StrategyViewModel page, string fixId) =>
        Assert.Single(page.OptionalFixes, item => item.Id == fixId);

    private static RegistryRuleChoice Rule(FixItem group, string id) =>
        Assert.Single(group.RegistryChoices, c => c.Title == RegistryAuditCatalog.Find(id)!.Title);

    private static void ClearSelection(StrategyViewModel page)
    {
        foreach (var item in page.Fixes) item.IsSelected = false;
    }

    [Fact]
    public async Task CurrentCustomPageFileAndRegistryValuesAreNotSelectedOrTreatedAsOptiWrites()
    {
        var (main, svc) = await Open(malformedPerfTwo: " 1");
        var page = main.Strategy;
        var perf = Group(page, FixIds.RegistryPerfDefaults);
        var security = Group(page, FixIds.RegistrySecurityDefaults);
        Assert.DoesNotContain(page.Fixes.Concat(page.AbFixes), f => f.Id == FixIds.PageFileAuto);
        Assert.DoesNotContain(page.AutomaticFixes, f => f.IsRegistryGroup);
        // Unknown/ambiguous numeric representations cannot become visible write choices.
        Assert.Collection(perf.RegistryChoices, c => Assert.Equal(RegistryAuditCatalog.Find(PerfOne)!.Title, c.Title));
        Assert.Equal(2, security.RegistryChoices.Count);
        foreach (var group in new[] { perf, security })
        {
            Assert.False(group.IsSelected);
            Assert.All(group.RegistryChoices, c =>
            {
                Assert.False(c.IsRuleSelected);
                Assert.Contains("В снимке: 1.", c.Transition);
                Assert.Contains("Предлагается:", c.Transition);
            });
        }
        Assert.Equal(CustomPageFile, svc.Map[ChangeType.Registry].Read(PageFileTarget));
        Assert.Empty(svc.Journal.GetAll());
        Assert.Empty(svc.Map[ChangeType.Registry].Writes);
    }

    [Theory]
    [InlineData(FixIds.RegistryPerfDefaults, PerfOne, PerfTwo)]
    [InlineData(FixIds.RegistrySecurityDefaults, SecurityOne, SecurityTwo)]
    public async Task OnlyIndividuallyApprovedRuleReplacesOldGroupOptionsAndWritesItsOwnValue(string fixId,
        string chosen, string unchosen)
    {
        var (main, svc) = await Open();
        var page = main.Strategy;
        ClearSelection(page);
        var group = Group(page, fixId);
        var session = main.Session!;
        // Older saved choice is not consent for this review.
        session.FixOptions[fixId] = new() { [RegistryDefaultsFixBase.RulesOption] = unchosen };
        session.FixOptions["UNRELATED_FIXTURE"] = new() { ["option"] = "untouched" };
        group.IsSelected = true;
        Assert.False(page.ApplyCommand.CanExecute(null));
        Assert.Empty(page.SelectedFixes());
        group.IsSelected = false;
        Rule(group, chosen).IsRuleSelected = true;
        Assert.True(group.IsSelected);
        Assert.True(page.ApplyCommand.CanExecute(null));
        Assert.Equal(fixId, Assert.Single(page.SelectedFixes()).Id);
        Assert.Equal(1, page.SelectedOptionalCount);
        string? shown = null;
        svc.Confirm = (_, message) =>
        {
            shown = message;
            Assert.Empty(svc.Map[ChangeType.Registry].Writes);
            Assert.Empty(svc.Journal.GetAll());
            Assert.Equal(unchosen, session.FixOptions[fixId][RegistryDefaultsFixBase.RulesOption]);
            return Task.FromResult(true);
        };

        await page.ApplyCommand.ExecuteAsync(null);

        Assert.Contains(Rule(group, chosen).Transition, shown);
        Assert.Contains(Rule(group, chosen).Title, shown);
        Assert.DoesNotContain(Rule(group, unchosen).Title, shown);
        Assert.Contains("Только выбранные действия", shown);
        var options = session.FixOptions[fixId];
        Assert.Equal(chosen, Assert.Single(options).Value);
        Assert.Equal(RegistryDefaultsFixBase.RulesOption, Assert.Single(options).Key);
        Assert.Equal("untouched", session.FixOptions["UNRELATED_FIXTURE"]["option"]);
        var row = Assert.Single(svc.Journal.GetAll());
        Assert.Equal(Target(chosen), row.Target);
        Assert.Equal(StateValue.DWord(1), row.Before);
        Assert.Equal(TargetValue(RegistryAuditCatalog.Find(chosen)!), row.After);
        foreach (var id in RuleIds.Where(id => id != chosen))
            Assert.Equal(StateValue.DWord(1), svc.Map[ChangeType.Registry].Read(Target(id)));
        Assert.Equal(CustomPageFile, svc.Map[ChangeType.Registry].Read(PageFileTarget));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeclineOrChangingChosenRuleWhileDialogOpenDoesNotInstallOptionsOrWrite(bool decline)
    {
        var (main, svc) = await Open();
        var page = main.Strategy;
        ClearSelection(page);
        var group = Group(page, FixIds.RegistryPerfDefaults);
        var chosen = Rule(group, PerfOne);
        var other = Rule(group, PerfTwo);
        chosen.IsRuleSelected = true;
        svc.Confirm = (_, message) =>
        {
            Assert.Contains(chosen.Title, message);
            Assert.DoesNotContain(other.Title, message);
            if (!decline)
            {
                chosen.IsRuleSelected = false;
                other.IsRuleSelected = true;
            }
            return Task.FromResult(!decline);
        };
        await page.ApplyCommand.ExecuteAsync(null);
        Assert.Same(page, main.CurrentPage);
        Assert.Empty(main.Session!.FixOptions);
        Assert.Empty(svc.Journal.GetAll());
        Assert.Empty(svc.Map[ChangeType.Registry].Writes);
    }

    [Fact]
    public async Task OnlyConfirmedAbsentPageFileIsAnOptionalProposalAndDeclinePreservesIt()
    {
        var (main, svc) = await Open(pageFileAbsent: true);
        var page = main.Strategy;
        ClearSelection(page);
        var fix = Group(page, FixIds.PageFileAuto);
        Assert.False(fix.IsSelected);
        Assert.False(page.ApplyCommand.CanExecute(null));
        fix.IsSelected = true;
        svc.Confirm = (_, message) =>
        {
            Assert.Contains("файл подкачки отсутствовал в снимке", message);
            Assert.Contains("место на диске и перезагрузка", message);
            return Task.FromResult(false);
        };
        await page.ApplyCommand.ExecuteAsync(null);
        Assert.Empty(svc.Journal.GetAll());
        Assert.Empty(svc.Map[ChangeType.Registry].Writes);
        Assert.Equal(new StateValue(true, "MultiString", ""), svc.Map[ChangeType.Registry].Read(PageFileTarget));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoryRollbackUsesRecordedPreviousValueOrPreservesExternallyChangedValue(bool externalChange)
    {
        var svc = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8);
        var main = new MainViewModel(svc);
        var session = new TuneSession { Id = "custom-fixture-history", Stage = SessionStage.Applied };
        svc.Workflow.Store.Save(session);
        var backend = svc.Map[ChangeType.Registry];
        const string target = "synthetic-custom-preference";
        const string unrelated = "synthetic-unrelated-preference";
        backend.Seed(target, StateValue.DWord(17));
        backend.Seed(unrelated, StateValue.DWord(23));
        new ChangeContext(svc.Workflow.BackendsForRollback, svc.Journal, session.Id, "test", svc.Profile)
            .Set(ChangeType.Registry, target, StateValue.DWord(41));
        if (externalChange) backend.Seed(target, StateValue.DWord(59));
        backend.Writes.Clear();
        main.Navigate(main.History);
        var row = Assert.Single(main.History.Sessions);
        svc.Confirm = (_, message) =>
        {
            Assert.Contains("прежние значения из журнала, а не стандартные настройки Windows", message);
            Assert.Contains("текущее значение отличается", message);
            return Task.FromResult(true);
        };
        await main.History.RollbackSessionCommand.ExecuteAsync(row);
        Assert.Equal(StateValue.DWord(externalChange ? 59u : 17u), backend.Read(target));
        Assert.Equal(StateValue.DWord(23), backend.Read(unrelated));
        if (externalChange) Assert.Empty(backend.Writes);
        else Assert.Single(backend.Writes);
        Assert.Equal(!externalChange, Assert.Single(svc.Journal.GetAll()).RolledBack);
    }
}
