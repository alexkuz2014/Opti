using System.Text;
using Opti.Core.Fixes;
using Opti.Fixes.Services;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class TechnicalPassportNamedActionsHtmlTests
{
    private const string Secret = "PRIVATE-NAME-EMAIL-PATH-123";
    private static readonly DateTimeOffset At = new(2026, 12, 30, 8, 0, 0, TimeSpan.Zero);

    private static TuneSession Session(params string[] ids) => new()
    { Id = Secret, Stage = SessionStage.Applied, AppliedAt = At, SelectedFixIds = ids.ToList() };

    private static ChangeRecord Record(long id, string fix) => new()
    { Id=id, FixId=fix, SessionId=Secret, Type=ChangeType.Registry, Target=Secret+"<script>",
      Before=StateValue.Str(Secret), Previous=StateValue.Str(Secret), After=StateValue.Str(Secret), Timestamp=At };

    [Fact]
    public void ActualAcceptedReceiptRendersHistoricalFixedNamesOutcomesAndNoRawValues()
    {
        var session = Session(FixIds.GameModeOn, FixIds.DisplayMaxHz, FixIds.ObsNoAdmin, FixIds.BcdTimersReset, Secret);
        session.AppliedFixIds = [FixIds.GameModeOn];
        var apply = new ApplyReport { SessionId=Secret, RestorePointWarning=Secret };
        apply.Results.Add(new(FixIds.GameModeOn,FixOutcome.Applied,[Record(1,FixIds.GameModeOn)]));
        apply.Results.Add(new(FixIds.DisplayMaxHz,FixOutcome.NothingToChange,[]));
        apply.Results.Add(new(FixIds.ObsNoAdmin,FixOutcome.Skipped,[]));
        var unknown = Record(2,FixIds.BcdTimersReset);
        apply.Results.Add(new(FixIds.BcdTimersReset,FixOutcome.Unverified,[unknown],Secret){Unverified=[unknown]});
        apply.Results.Add(new(Secret,FixOutcome.Failed,[Record(3,Secret)],Secret));
        var report=MonitoringPostActionReport.Capture(session,apply);
        Assert.Equal(ReportReceiptState.Accepted,report.ApplyState);
        var html=TechnicalPassportNamedActionsHtml.Render(report);
        Assert.Contains("на момент применения",html);
        Assert.Contains("не текущие настройки после отката",html);
        Assert.Contains("Игровой режим Windows",html);
        Assert.Contains("Подтверждено при применении",html);
        Assert.Contains("Без записи новых значений",html);
        Assert.Contains("Пропущено",html);
        Assert.Contains("Не подтверждено повторным чтением",html);
        Assert.Contains("Ошибка применения",html);
        Assert.Contains("восстановление не завершено",html);
        Assert.Contains("Другая настройка (название скрыто)",html);
        Assert.DoesNotContain(Secret,html);
        Assert.DoesNotContain(FixIds.GameModeOn,html);
        Assert.DoesNotContain("<script>",html);
        Assert.Empty(TechnicalPassportNamedActionsHtml.Render(MonitoringPostActionReport.Capture(session,null)));
    }

    [Fact]
    public void MaximumNamedRowsAndLargeAcceptedFailureReceiptRemainBounded()
    {
        var ids=Enumerable.Range(0,40).Select(i=>$"{Secret}-{i}").ToArray();
        var session=Session(ids);
        var apply=new ApplyReport{SessionId=Secret};
        long id=0;
        foreach(var fix in ids)
        {
            var rows=Enumerable.Range(0,100).Select(_=>Record(++id,fix)).ToArray();
            apply.Results.Add(new(fix,FixOutcome.Failed,rows,Secret){Unverified=rows});
        }
        var report=MonitoringPostActionReport.Capture(session,apply);
        Assert.Equal(ReportReceiptState.Accepted,report.ApplyState);
        Assert.Equal(40,report.Actions!.ReviewedFixes);
        Assert.Equal(32,report.NamedActions.Count);
        Assert.Equal(8,report.OmittedNamedActionRows);
        var html=TechnicalPassportNamedActionsHtml.Render(report);
        Assert.Equal(32,html.Split("<li>").Length-1);
        Assert.Contains("Дополнительных строк в сводке применения: 8",html);
        Assert.Contains("записей 100, не подтверждено 100",html);
        Assert.DoesNotContain(Secret,html);
        Assert.InRange(Encoding.UTF8.GetByteCount(html),1,TechnicalPassportNamedActionsHtml.MaximumUtf8Bytes);
        Console.WriteLine($"PASSPORT_NAMED_RENDER_BOUND bytes={Encoding.UTF8.GetByteCount(html)} rows={report.NamedActions.Count}");
    }
}
