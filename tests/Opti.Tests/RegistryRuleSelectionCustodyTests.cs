using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Registry;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class RegistryRuleSelectionCustodyTests : IDisposable
{
    private const string Cache = "LARGE_SYSTEM_CACHE", Paging = "DISABLE_PAGING_EXECUTIVE";
    private const string Option = RegistryDefaultsFixBase.RulesOption;
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("opti-rules-review-");
    private readonly InMemoryBackend _registry = new(ChangeType.Registry);
    private readonly InMemoryChangeJournal _journal = new();
    private readonly RegistryPerfDefaultsFix _fix = new();
    private readonly TuneWorkflow _workflow;

    public RegistryRuleSelectionCustodyTests()
    {
        _workflow = new TuneWorkflow(new OptiSettings(), new SessionStore(_folder.FullName),
            new BackendRegistry([_registry]), _journal, catalog: [_fix]);
        _registry.Seed(Target(Cache), StateValue.DWord(1));
        _registry.Seed(Target(Paging), StateValue.DWord(1));
    }

    public void Dispose() => _folder.Delete(true);

    private static string Target(string id)
    {
        var rule = RegistryAuditCatalog.Find(id)!;
        Assert.Equal(RegistryRuleGroup.Performance, rule.Group);
        return Targets.Reg(rule.Key, rule.ValueName);
    }

    private TuneSession Archive(string? selection, string key = Option)
    {
        var session = new TuneSession
        {
            Goal = UserGoal.MaxFps,
            Profile = new SystemProfile { RegistryAudit = { [Cache] = "1", [Paging] = "1" } },
        };
        // CLI option names are case-insensitive before the JSON round trip.
        if (selection is not null)
            session.FixOptions[_fix.Id] = new(StringComparer.OrdinalIgnoreCase) { [key] = selection };
        _workflow.Store.Save(session);
        return _workflow.Store.Load(session.Id)!;
    }

    private void RequireNewReview(TuneSession s)
    {
        var report = _workflow.Apply(s, [_fix]);
        var result = Assert.Single(report.Results);
        Assert.Equal(FixOutcome.Failed, result.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.False(report.RebootRequired);
        Assert.Empty(s.AppliedFixIds);
        Assert.Empty(_registry.Writes);
        Assert.Empty(_journal.GetAll());
    }

    [Theory]
    [InlineData("Rules")]
    [InlineData("RULES")]
    [InlineData("rules")]
    public void ReloadKeepsOnlyTheReviewedRuleRegardlessOfOptionCasing(string key)
    {
        var s = Archive(Cache.ToLowerInvariant(), key);
        var result = Assert.Single(_workflow.Apply(s, [_fix]).Results);
        Assert.Equal(FixOutcome.Applied, result.Outcome);
        Assert.Equal((Target(Cache), StateValue.DWord(0)), Assert.Single(_registry.Writes));
        Assert.Equal(Target(Cache), Assert.Single(_journal.GetAll()).Target);
        Assert.Equal(StateValue.DWord(1), _registry.Read(Target(Paging)));

        new RollbackService(_workflow.BackendsForRollback, _journal).RollbackAll();
        Assert.Equal(StateValue.DWord(1), _registry.Read(Target(Cache)));
        Assert.All(_registry.Writes, write => Assert.Equal(Target(Cache), write.Target));
    }

    [Fact]
    public void AnExplicitEmptySelectionIsNotPermissionToApplyAllRules() =>
        RequireNewReview(Archive(string.Join(',', Array.Empty<string>())));

    [Fact]
    public void ConflictingSelectionsAfterEditingAnOldSessionDoNotPickOneSilently()
    {
        var s = Archive(Cache, "Rules");
        s.FixOptions[_fix.Id][Option] = Paging;
        RequireNewReview(s);
    }

    [Fact]
    public void WhenAnEarlierSelectionNoLongerMatchesTheAuditDoNotApplyOnlyPart()
    {
        var s = Archive(string.Join(',', Cache, Paging));
        s.Profile!.RegistryAudit[Paging] = "0";
        _registry.Seed(Target(Paging), StateValue.DWord(0));
        RequireNewReview(s);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AbsentOptionRefusesAndExplicitCompleteSelectionRetainsReviewedScope(bool filtered)
    {
        var s = Archive(filtered ? string.Join(", ", Cache, Paging) : null);
        if (!filtered) { RequireNewReview(s); return; }
        var result = Assert.Single(_workflow.Apply(s, [_fix]).Results);
        Assert.Equal(FixOutcome.Applied, result.Outcome);
        Assert.Equal(new[] { Target(Cache), Target(Paging) }, _registry.Writes.Select(w => w.Target));
    }
}
