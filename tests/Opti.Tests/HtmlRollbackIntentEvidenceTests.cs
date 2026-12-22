using Opti.Core.Fixes;
using Opti.Core.Json;
using Opti.Measure.Stats;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class HtmlRollbackIntentEvidenceTests
{
    private const string Private = "private-recovery-fixture";

    private static MeasurementRun Run(int ms) => new()
    {
        Label = "контроль", Source = "Opti.Bench",
        Conditions = new() { ProcessName = "bench", OnAcPower = true },
        FrameTimesMs = Enumerable.Repeat((double)ms, 8000 / ms).ToList(),
    };

    private static TuneSession Session() => new()
    {
        Id = "sample", Stage = SessionStage.Compared, Outcome = SessionOutcome.Improved,
        ResumeSuppressedByRollback = true, Notes = [Private],
        Before = [Run(20), Run(20)], After = [Run(10), Run(10)],
    };

    private static ChangeRecord Row(TuneSession s, bool retired = false) => new()
    {
        SessionId = s.Id, FixId = "sample", Type = ChangeType.File, Target = Private,
        Before = StateValue.Str("old"), After = StateValue.Str("new"), RolledBack = retired,
    };

    private static string Report(TuneSession s, bool share, params ChangeRecord[] rows)
    {
        var result = new Comparer { BootstrapIterations = 20 }.Compare(s.Before, s.After);
        Assert.Equal(Verdict.Better, result.Overall);
        return HtmlReport.Build(new ReportData
        {
            Session = s, Comparison = result, Changes = rows, RedactPersonalData = share,
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RequestAloneDoesNotProveRollbackOrContinuedEffect(bool share, bool active)
    {
        var s = Session();
        var original = OptiJson.Serialize(s);
        var row = Row(s);
        var page = Report(s, share, active ? [row] : []);
        Assert.Contains("Откат запрошен", page);
        Assert.Contains("Значения только для справки", page);
        Assert.Contains("50 → <b>100</b>", page);
        Assert.DoesNotContain("Стало лучше", page);
        Assert.DoesNotContain("<div class=\"delta\">", page);
        Assert.DoesNotContain("Изменения откачены", page);
        Assert.DoesNotContain("В истории есть откат", page);
        if (share) Assert.DoesNotContain(Private, page);
        if (active) Assert.Contains(share ? "Снято с учёта: 0" : "ещё в журнале", page);
        Assert.Equal(original, OptiJson.Serialize(s));
        Assert.False(row.RolledBack);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetirementEvidenceStillTakesPriorityAndUnflaggedRunsStillCompare(bool share)
    {
        var s = Session();
        var retired = Report(s, share, Row(s, retired: true));
        Assert.Contains("В истории есть откат", retired);
        Assert.DoesNotContain("Откат запрошен", retired);
        Assert.DoesNotContain("<div class=\"delta\">", retired);

        s.ResumeSuppressedByRollback = false;
        var ordinary = Report(s, share, Row(s));
        Assert.Contains("+100 % · лучше, достоверно", ordinary);
        Assert.DoesNotContain("Откат запрошен", ordinary);
    }
}
