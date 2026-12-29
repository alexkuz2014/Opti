using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Workflow;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class HtmlRetiredJournalBannerTests
{
    private const string Target = "private-display-fixture";
    private const string Badge = "<span class=\"badge neutral\">Записи сняты с учёта</span>";

    private static ChangeRecord Row(string owner, long? parent = null) => new()
    {
        SessionId = owner, FixId = "display", Type = ChangeType.Display, Target = Target, ParentId = parent,
        Before = StateValue.Str("60"), Previous = StateValue.Str(parent is null ? "60" : "120"),
        After = StateValue.Str(parent is null ? "120" : "144"),
    };

    private static string Render(TuneSession session, IReadOnlyList<ChangeRecord> records, bool share) =>
        HtmlReport.Build(new ReportData { Session = session, Changes = records, RedactPersonalData = share });

    [Fact]
    public void SupersededSessionReportsRetiredRecordsWithoutClaimingTheValueWasRestored()
    {
        var dir = Directory.CreateTempSubdirectory("opti-retired-report-");
        try
        {
            var session = new TuneSession { Id = "first-session", Stage = SessionStage.Applied };
            var journal = new InMemoryChangeJournal();
            var first = journal.Append(Row(session.Id));
            var later = Row("later-session", first);
            journal.Append(later);
            var registry = InMemoryBackend.CreateRegistry(out var map);
            var display = map[ChangeType.Display];
            display.Seed(Target, later.After);
            var workflow = new TuneWorkflow(new OptiSettings(), new SessionStore(dir.FullName), registry, journal, catalog: []);

            var result = workflow.RollbackSession(session);

            Assert.Empty(result.Errors);
            Assert.Empty(result.Restored);
            Assert.Equal(first, Assert.Single(result.SkippedSupersededBy).Id);
            Assert.Equal(SessionOutcome.RolledBack, session.Outcome);
            var records = journal.GetAll().Where(row => TuneWorkflow.OwnsChange(session, row)).ToArray();
            Assert.True(Assert.Single(records).RolledBack);
            var local = Render(session, records, share: false);
            var share = Render(session, records, share: true);

            Assert.Empty(display.Writes);
            Assert.Equal(StateValue.Str("144"), display.Read(Target));
            Assert.False(later.RolledBack);
            Assert.Contains(Badge, local);
            Assert.Contains("восстановлено: 0.", local);
            Assert.Contains("Действуют более поздние изменения: 1.", local);
            Assert.Contains(Target, local);
            Assert.Contains("Записей об изменениях: 1. Снято с учёта: 1.", share);
            Assert.DoesNotContain(Target, share);
            Assert.DoesNotContain(session.Id, share);
            Assert.DoesNotContain("Действуют более поздние изменения", share);
            foreach (var html in new[] { local, share })
            {
                Assert.DoesNotContain("Изменения откачены", html);
                Assert.Contains("Замеры не описывают текущее состояние", html);
            }
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void MixedOrEmptyRecordsDoNotEarnARetirementBadge(bool mixed, bool share)
    {
        var session = new TuneSession { Id = "session", Outcome = SessionOutcome.RolledBack };
        var retired = Row(session.Id);
        retired.RolledBack = true;
        var html = Render(session, mixed ? [retired, Row(session.Id, 1)] : [], share);
        Assert.DoesNotContain(Badge, html);
        Assert.DoesNotContain("Изменения откачены", html);
        if (mixed) Assert.Contains(share ? "Записей об изменениях: 2. Снято с учёта: 1." : "ещё в журнале", html);
        else Assert.DoesNotContain(share ? "Записей об изменениях" : "Записи об изменениях Opti", html);
    }
}
