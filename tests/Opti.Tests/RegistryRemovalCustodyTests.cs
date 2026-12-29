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

public sealed class RegistryRemovalCustodyTests : IDisposable
{
    private const string Delay = "TDR_DELAY_HUGE", Level = "TDR_DISABLED", Cache = "LARGE_SYSTEM_CACHE";

    private sealed class Registry : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        public readonly InMemoryBackend Data = new(ChangeType.Registry);
        public readonly List<string> Reads = [];
        public string? Unreadable;
        public Action<string>? AfterRead, AfterWrite;

        public StateValue Read(string target)
        {
            Reads.Add(target);
            if (Unreadable == target) throw new IOException();
            var state = Data.Read(target);
            AfterRead?.Invoke(target);
            return state;
        }

        public void Write(string target, StateValue state)
        {
            Data.Write(target, state);
            AfterWrite?.Invoke(target);
        }
    }

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("opti-rule-custody-");
    private readonly Registry _registry = new();
    private readonly InMemoryChangeJournal _journal = new();
    private readonly RegistryPerfDefaultsFix _fix = new();
    private readonly TuneWorkflow _workflow;
    private InMemoryBackend Data => _registry.Data;

    public RegistryRemovalCustodyTests()
    {
        _workflow = new TuneWorkflow(new OptiSettings(), new SessionStore(_folder.FullName),
            new BackendRegistry([_registry]), _journal, catalog: [_fix]);
        Data.Seed(Target(Level), StateValue.DWord(0));
        Data.Seed(Target(Delay), StateValue.DWord(120));
        Data.Seed(Target(Cache), StateValue.DWord(1));
    }

    public void Dispose() => _folder.Delete(true);

    private static string Target(string id)
    {
        var rule = RegistryAuditCatalog.Find(id)!;
        Assert.Equal(RegistryRuleGroup.Performance, rule.Group);
        return Targets.Reg(rule.Key, rule.ValueName);
    }

    private TuneSession Archive(string? selection = Delay, string delay = "120")
    {
        var s = new TuneSession
        {
            Goal = UserGoal.MaxFps,
            Profile = new SystemProfile { RegistryAudit = { [Delay] = delay, [Level] = "0", [Cache] = "1" } },
        };
        if (selection is not null) s.FixOptions[_fix.Id] = new() { ["Rules"] = selection };
        _workflow.Store.Save(s);
        return _workflow.Store.Load(s.Id)!;
    }

    private void NoChanges(TuneSession s, FixOutcome outcome = FixOutcome.Failed)
    {
        var report = _workflow.Apply(s, [_fix]);
        var result = Assert.Single(report.Results);
        Assert.Equal(outcome, result.Outcome);
        Assert.Empty(result.Changes);
        Assert.False(report.RebootRequired);
        Assert.Empty(s.AppliedFixIds);
        Assert.Equal(outcome == FixOutcome.Failed, s.FailedFixes.Count != 0);
        Assert.Empty(_journal.GetAll());
        Assert.Empty(Data.Writes);
    }

    [Theory]
    [InlineData("shorter")]
    [InlineData("different-long")]
    [InlineData("text")]
    [InlineData("wide")]
    [InlineData("unreadable")]
    public void StaleOrOpaqueSelectedRemovalStopsTheGroupBeforeEarlierWrites(string change)
    {
        var s = Archive(selection: Cache + "," + Level + "," + Delay);
        var state = change switch
        {
            "shorter" => StateValue.DWord(15),
            "different-long" => StateValue.DWord(90),
            "text" => StateValue.Str("120"),
            "wide" => new StateValue(true, "QWord", "120"),
            _ => StateValue.DWord(120),
        };
        Data.Seed(Target(Delay), state);
        if (change == "unreadable") _registry.Unreadable = Target(Delay);
        NoChanges(s);
        Assert.Equal(state, Data.Read(Target(Delay)));
        Assert.Equal(StateValue.DWord(0), Data.Read(Target(Level)));
        Assert.Equal(StateValue.DWord(1), Data.Read(Target(Cache)));
    }

    [Theory]
    [InlineData("0120")]
    [InlineData("120 ")]
    public void AmbiguousArchivedTextCannotBeReinterpretedAsADword(string text) =>
        NoChanges(Archive(delay: text));

    [Theory]
    [InlineData(Delay)]
    [InlineData(Level)]
    public void AlreadyAbsentIsNeutralAndNeverAcquiresOwnership(string id)
    {
        Data.Seed(Target(id), StateValue.Missing);
        NoChanges(Archive(id), FixOutcome.NothingToChange);
        Assert.Equal(Target(id), Assert.Single(_registry.Reads));
    }

    [Fact]
    public void DeclaredSelectionDoesNotInspectUnselectedRulesAndUndoRestoresExactDword()
    {
        var s = Archive();
        _registry.Unreadable = Target(Level);
        var result = Assert.Single(_workflow.Apply(s, [_fix]).Results);
        Assert.Equal(FixOutcome.Applied, result.Outcome);
        Assert.All(_registry.Reads, key => Assert.Equal(Target(Delay), key));
        Assert.Equal((Target(Delay), StateValue.Missing), Assert.Single(Data.Writes));
        var row = Assert.Single(_journal.GetAll());
        Assert.Equal(StateValue.DWord(120), row.Before);
        Assert.Equal(row.Before, row.Previous);
        Assert.Equal(StateValue.Missing, row.After);

        var undo = new RollbackService(_workflow.BackendsForRollback, _journal).RollbackSession(s.Id);
        Assert.Single(undo.Restored);
        Assert.Equal(row.Before, Data.Read(Target(Delay)));
        Assert.Equal(2, Data.Writes.Count);
    }

    [Fact]
    public void OnlyChangedRuleIsOwnedAndALaterIndependentChoiceSurvivesUndo()
    {
        Data.Seed(Target(Delay), StateValue.Missing);
        var s = Archive(Level + "," + Delay);
        var result = Assert.Single(_workflow.Apply(s, [_fix]).Results);
        Assert.Equal(FixOutcome.Applied, result.Outcome);
        Assert.Equal(Target(Level), Assert.Single(result.Changes).Target);
        Data.Seed(Target(Level), StateValue.DWord(3));
        var undo = new RollbackService(_workflow.BackendsForRollback, _journal).RollbackSession(s.Id);
        Assert.Empty(undo.Restored);
        Assert.Single(undo.SkippedChangedExternally);
        Assert.Single(Data.Writes);
        Assert.Equal(StateValue.DWord(3), Data.Read(Target(Level)));
    }

    [Fact]
    public void ChangeAfterPreflightDoesNotBecomeANewBaseline()
    {
        _registry.AfterRead = target => Data.Seed(target, StateValue.DWord(15));
        NoChanges(Archive());
        Assert.Equal(StateValue.DWord(15), Data.Read(Target(Delay)));
    }

    [Fact]
    public void ConflictDuringGroupCompensatesOnlyTheEarlierConfirmedChange()
    {
        var s = Archive(Level + "," + Delay);
        _registry.AfterWrite = target =>
        {
            if (target == Target(Level)) Data.Seed(Target(Delay), StateValue.DWord(15));
        };
        var report = _workflow.Apply(s, [_fix]);
        var result = Assert.Single(report.Results);
        Assert.Equal(FixOutcome.Failed, result.Outcome);
        Assert.Empty(result.Changes);
        Assert.False(report.RebootRequired);
        Assert.Equal(Target(Level), Assert.Single(result.Compensation!.Restored).Target);
        Assert.True(Assert.Single(_journal.GetAll()).RolledBack);
        Assert.Equal(new[] { Target(Level), Target(Level) }, Data.Writes.Select(w => w.Target));
        Assert.Equal(StateValue.DWord(0), Data.Read(Target(Level)));
        Assert.Equal(StateValue.DWord(15), Data.Read(Target(Delay)));
    }
}
