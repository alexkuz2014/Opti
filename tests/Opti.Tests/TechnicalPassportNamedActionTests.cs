using System.Text.Json;
using Opti.Core.Fixes;
using Opti.Fixes.Services;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class TechnicalPassportNamedActionTests
{
    private const string Secret = "PRIVATE-NAME-EMAIL-PATH-123";
    private static readonly DateTimeOffset At = new(2026, 12, 30, 8, 0, 0, TimeSpan.Zero);
    private static TuneSession Session(params string[] ids) => new()
    { Id = Secret, Stage = SessionStage.Applied, AppliedAt = At, SelectedFixIds = ids.ToList() };
    private static ChangeRecord Record(long id, string fix) => new()
    { Id=id, FixId=fix, SessionId=Secret, Type=ChangeType.Registry, Target=Secret,
      Before=StateValue.Str(Secret), Previous=StateValue.Str(Secret), After=StateValue.Str(Secret), Timestamp=At };

    [Fact]
    public void ActualAcceptedReceiptNamedRowsNeverExposeRawFields()
    {
        var session = Session(FixIds.GameModeOn, FixIds.DisplayMaxHz, FixIds.ObsNoAdmin, FixIds.BcdTimersReset, Secret);
        session.AppliedFixIds = [FixIds.GameModeOn];
        var apply = new ApplyReport { SessionId=Secret, RebootRequired=true, RestorePointWarning=Secret };
        apply.Results.Add(new(FixIds.GameModeOn,FixOutcome.Applied,[Record(1,FixIds.GameModeOn)]));
        apply.Results.Add(new(FixIds.DisplayMaxHz,FixOutcome.NothingToChange,[]));
        apply.Results.Add(new(FixIds.ObsNoAdmin,FixOutcome.Skipped,[]));
        var unknown = Record(2,FixIds.BcdTimersReset);
        apply.Results.Add(new(FixIds.BcdTimersReset,FixOutcome.Unverified,[unknown],Secret){Unverified=[unknown]});
        var failed=Record(3,Secret);
        apply.Results.Add(new(Secret,FixOutcome.Failed,[failed],Secret));
        var report=MonitoringPostActionReport.Capture(session,apply);
        Assert.Equal(ReportReceiptState.Accepted, report.ApplyState);
        Assert.Equal(5,report.NamedActions.Count);
        Assert.Equal("Игровой режим Windows",report.NamedActions[0].Title);
        Assert.Equal(FixOutcome.Applied,report.NamedActions[0].Outcome);
        Assert.Equal(1,report.NamedActions[0].ChangeRecords);
        Assert.Equal(FixOutcome.NothingToChange,report.NamedActions[1].Outcome);
        Assert.Equal(FixOutcome.Skipped,report.NamedActions[2].Outcome);
        Assert.Equal(1,report.NamedActions[3].UnverifiedRecords);
        Assert.Equal("Другая настройка (название скрыто)",report.NamedActions[4].Title);
        Assert.True(report.NamedActions[4].CompensationIncomplete);
        Assert.Equal(0,report.OmittedNamedActionRows);
        Assert.DoesNotContain(Secret,JsonSerializer.Serialize(report));
        Assert.DoesNotContain(FixIds.GameModeOn,JsonSerializer.Serialize(report.NamedActions));
        Assert.True(report.RequiresReview);
        Assert.Equal(ReportEffectState.UnknownNoComparison,report.Effect.State);
        apply.Results.Clear();
        Assert.Equal(5,report.NamedActions.Count);
    }

    [Fact]
    public void MissingOrMismatchedReceiptCannotProvideNames()
    {
        var s=Session(FixIds.GameModeOn);
        var wrong=new ApplyReport{SessionId="DIFFERENT"};
        wrong.Results.Add(new(FixIds.GameModeOn,FixOutcome.NothingToChange,[]));
        Assert.Empty(MonitoringPostActionReport.Capture(s,null).NamedActions);
        var rejected=MonitoringPostActionReport.Capture(s,wrong);
        Assert.Equal(ReportReceiptState.InvalidOrMismatched,rejected.ApplyState);
        Assert.Empty(rejected.NamedActions);
        Assert.Equal(0,rejected.OmittedNamedActionRows);
    }

    [Fact]
    public void BoundNamedRowsWhileKeepingTotalAndNoRawUnknownIds()
    {
        var ids=Enumerable.Range(0,40).Select(i=>$"{Secret}-{i}").ToArray();
        var session=Session(ids);
        var apply=new ApplyReport{SessionId=Secret};
        foreach(var id in ids) apply.Results.Add(new(id,FixOutcome.NothingToChange,[]));
        var report=MonitoringPostActionReport.Capture(session,apply);
        Assert.Equal(ReportReceiptState.Accepted,report.ApplyState);
        Assert.Equal(40,report.Actions!.ReviewedFixes);
        Assert.Equal(MonitoringPostActionReport.MaximumNamedActionRows,report.NamedActions.Count);
        Assert.Equal(8,report.OmittedNamedActionRows);
        Assert.All(report.NamedActions,row=>Assert.Equal("Другая настройка (название скрыто)",row.Title));
        Assert.DoesNotContain(Secret,JsonSerializer.Serialize(report));
    }
}
