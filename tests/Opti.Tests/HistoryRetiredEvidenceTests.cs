using Opti.Core.Fixes;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class HistoryRetiredEvidenceTests
{
    private static ChangeRecord Row(string owner, long id, bool retired, long? parent = null) => new()
    {
        SessionId = owner, Id = id, ParentId = parent, RolledBack = retired,
        Type = ChangeType.Display, Target = "fixture-display", FixId = "refresh",
        Before = StateValue.Str("60"), Previous = StateValue.Str(parent is null ? "60" : "120"),
        After = StateValue.Str(parent is null ? "120" : "144"),
    };

    [Theory]
    [InlineData(SessionOutcome.Improved)]
    [InlineData(SessionOutcome.Worse)]
    [InlineData(SessionOutcome.NoEffect)]
    [InlineData(SessionOutcome.Unknown)]
    [InlineData(SessionOutcome.RolledBack)]
    public void RetiredOlderLayerReportsJournalState_NotTheOldVerdictOrARestoredValue(SessionOutcome outcome)
    {
        var old = new TuneSession { Id = "first", Stage = SessionStage.Compared, Outcome = outcome };
        var newer = new TuneSession { Id = "first-new" };
        ChangeRecord[] journal = [Row(old.Id, 1, true), Row(newer.Id, 2, false, 1)];

        var item = SessionItem.From(old, journal);

        Assert.Equal("записи сняты с учёта", item.OutcomeText);
        Assert.Equal(Palette.Neutral, item.Color);
        Assert.Equal(1, item.RemovedCount);
        Assert.Equal(0, item.PendingCount);
        Assert.False(item.CanRollback);
        Assert.True(SessionItem.From(newer, journal).CanRollback);
        Assert.Equal(outcome, old.Outcome);
        Assert.True(journal[0].RolledBack);
        Assert.False(journal[1].RolledBack);
    }

    [Fact]
    public void OnlyDeclaredAbChildBelongsToTheRetiredSet()
    {
        var ab = new AbTestRecord { FixId = "refresh", Phase = AbPhase.Decided };
        var s = new TuneSession { Id = "sample", Outcome = SessionOutcome.Improved, AbTests = [ab] };
        var child = TuneWorkflow.AbSessionId(s, ab);
        var item = SessionItem.From(s, [Row(child, 1, true), Row(child + "-other", 2, false, 1)]);
        Assert.Equal("записи сняты с учёта", item.OutcomeText);
        Assert.Equal(1, item.RemovedCount);
        Assert.False(item.CanRollback);
    }

    [Fact]
    public void EmptyOrPartlyActiveJournalDoesNotImplyAllRecordsRetired()
    {
        var s = new TuneSession { Id = "sample", Outcome = SessionOutcome.Improved };
        var empty = SessionItem.From(s, [Row("sample-ab-other", 1, true)]);
        Assert.Equal("стало лучше", empty.OutcomeText);
        Assert.Equal(0, empty.RemovedCount);
        var mixed = SessionItem.From(s, [Row(s.Id, 1, true), Row(s.Id, 2, false, 1)]);
        Assert.True(mixed.CanRollback);
        Assert.Equal("стало лучше", mixed.OutcomeText);
        Assert.Equal(1, mixed.PendingCount);
    }

    [Fact]
    public void UnfinishedSaveAndOldUnprovenRollbackStillWarn()
    {
        var s = new TuneSession { Id = "sample", Outcome = SessionOutcome.RolledBack };
        var unfinished = SessionItem.From(s, [Row(s.Id, 1, true)], unresolved: true);
        Assert.Equal(Palette.Warn, unfinished.Color);
        Assert.Contains("сохранение", unfinished.OutcomeText);
        Assert.Equal(Palette.Warn, SessionItem.From(s, []).Color);
        var conflict = SessionItem.From(s, [Row(s.Id, 1, false)]);
        Assert.Equal(Palette.Warn, conflict.Color);
        Assert.True(conflict.CanRollback);
    }
}
