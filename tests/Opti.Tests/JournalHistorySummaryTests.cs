using Opti.Core.Fixes;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class JournalHistorySummaryTests
{
    [Theory]
    [InlineData(SessionOutcome.Improved)]
    [InlineData(SessionOutcome.Worse)]
    [InlineData(SessionOutcome.NoEffect)]
    [InlineData(SessionOutcome.RolledBack)]
    public void RetiredOlderLayerIsNotLiveEvidence(SessionOutcome outcome)
    {
        var session = new TuneSession { Id = "old", Outcome = outcome };
        var first = Entry("old", 1, true);
        var newer = Entry("new", 2, false, 1);
        var summary = JournalHistorySummary.From(session, [first, newer]);
        Assert.Equal("записи сняты с учёта", summary.Status);
        Assert.Same(first, Assert.Single(summary.Entries));
        Assert.False(newer.RolledBack);
        Assert.Equal(outcome, session.Outcome);
    }

    [Theory]
    [InlineData(false, "откат запрошен; результат не подтверждён")]
    [InlineData(true, "откат запрошен; записи ещё в журнале")]
    public void RequestedRollbackTakesPriorityWithoutProvingAWrite(bool active, string expected)
    {
        var session = new TuneSession { Id = "old", Outcome = SessionOutcome.Improved, ResumeSuppressedByRollback = true };
        Assert.Equal(expected, JournalHistorySummary.From(session, active ? [Entry("old", 1, false)] : []).Status);
    }

    [Fact]
    public void SavedRolledBackVerdictCannotProveRestorationByItself()
    {
        var session = new TuneSession { Id = "old", Outcome = SessionOutcome.RolledBack };
        Assert.Equal("откат не подтверждён", JournalHistorySummary.From(session, [Entry("older", 1, true)]).Status);
        Assert.Equal("откат не завершён", JournalHistorySummary.From(session,
            [Entry("old", 1, true), Entry("old", 2, false)]).Status);
    }

    [Fact]
    public void HistoricalComparisonAndExactAbOwnerStillDisplayWhenEntriesRemain()
    {
        var session = new TuneSession { Id = "old", Outcome = SessionOutcome.Improved };
        var ab = new AbTestRecord { FixId = "sample" };
        session.AbTests.Add(ab);
        var exact = Entry("old-ab-sample", 2, false);
        var neighbor = Entry("old-ab-sample-extra", 3, true);
        var summary = JournalHistorySummary.From(session, [Entry("old", 1, true), exact, neighbor]);
        Assert.Equal("стало лучше", summary.Status);
        Assert.Equal(2, summary.Entries.Count);
        Assert.Same(exact, summary.Entries[1]);
    }

    private static ChangeRecord Entry(string session, long id, bool retired, long? parent = null) => new()
    {
        SessionId = session, Id = id, ParentId = parent, FixId = "sample", Type = ChangeType.Registry,
        Target = "disposable-setting", Before = StateValue.DWord(0), After = StateValue.DWord((uint)id), RolledBack = retired,
    };
}
