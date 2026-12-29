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

public sealed class RegistryPresetKeyTests : IDisposable
{
    private const string Cache = "LARGE_SYSTEM_CACHE", Paging = "DISABLE_PAGING_EXECUTIVE";
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("opti-preset-keys-");
    private readonly InMemoryBackend _registry = new(ChangeType.Registry);
    private readonly InMemoryChangeJournal _journal = new();
    private readonly RegistryPerfDefaultsFix _fix = new();
    private readonly TuneWorkflow _workflow;

    public RegistryPresetKeyTests()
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

    private TuneSession Archive(Dictionary<string, string> options)
    {
        var original = new TuneSession
        {
            Goal = UserGoal.MaxFps,
            Profile = new SystemProfile { RegistryAudit = { [Cache] = "1", [Paging] = "1" } },
            FixOptions = { [_fix.Id] = options },
        };
        _workflow.Store.Save(original);
        var saved = _workflow.Store.Load(original.Id)!;
        Assert.Equal(options.Count, saved.FixOptions[_fix.Id].Count);
        return saved;
    }

    [Theory]
    [InlineData("rule", null)]
    [InlineData("selection", "rules")]
    [InlineData("Rules", "rule")]
    [InlineData("Rules", "rules")]
    public void UnrecognizedOrAdditionalPresetKeysMustNotAuthoriseAnyRule(string first, string? second)
    {
        var options = new Dictionary<string, string> { [first] = Cache };
        if (second is not null) options.Add(second, Paging);
        var s = Archive(options);
        var report = _workflow.Apply(s, [_fix]);
        Assert.Equal(FixOutcome.Failed, Assert.Single(report.Results).Outcome);
        Assert.False(report.RebootRequired);
        Assert.Empty(s.AppliedFixIds);
        Assert.Single(s.FailedFixes);
        Assert.Empty(_registry.Writes);
        Assert.Empty(_journal.GetAll());
        Assert.Equal(StateValue.DWord(1), _registry.Read(Target(Cache)));
        Assert.Equal(StateValue.DWord(1), _registry.Read(Target(Paging)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptyMapRefusesAndOneKnownKeyRetainsOnlyTheReviewedChoice(bool selectOne)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (selectOne) options.Add("RuLeS", Paging.ToLowerInvariant());
        var s = Archive(options);
        var report = _workflow.Apply(s, [_fix]);
        if (!selectOne)
        {
            Assert.Equal(FixOutcome.Failed, Assert.Single(report.Results).Outcome);
            Assert.Empty(_registry.Writes);
            Assert.Empty(_journal.GetAll());
            Assert.Equal(StateValue.DWord(1), _registry.Read(Target(Cache)));
            Assert.Equal(StateValue.DWord(1), _registry.Read(Target(Paging)));
            return;
        }
        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        string[] expected = [Target(Paging)];
        Assert.Equal(expected, _registry.Writes.Select(w => w.Target));
        Assert.Equal(expected, _journal.GetAll().Select(r => r.Target));
        Assert.Equal(StateValue.DWord(selectOne ? 1u : 0u), _registry.Read(Target(Cache)));
        Assert.Equal(StateValue.DWord(0), _registry.Read(Target(Paging)));

        new RollbackService(_workflow.BackendsForRollback, _journal).RollbackAll();
        Assert.All(_registry.Writes, w => Assert.Contains(w.Target, expected));
        Assert.Equal(StateValue.DWord(1), _registry.Read(Target(Cache)));
        Assert.Equal(StateValue.DWord(1), _registry.Read(Target(Paging)));
    }
}
