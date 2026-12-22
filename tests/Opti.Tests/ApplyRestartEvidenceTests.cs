using Opti.Core.Fixes;
using Opti.Fixes.Services;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ApplyRestartEvidenceTests
{
    private const string Pending = "записано, проверка после перезагрузки";
    private readonly ViewModelTests.FakeServices _svc = new(
        Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), "desktop-rtx", _ => 8);

    private static ChangeRecord Entry(string sessionId, string fixId) => new()
    {
        SessionId = sessionId, FixId = fixId, Target = "fixture",
        Type = fixId == FixIds.DisplayMaxHz ? ChangeType.Display : ChangeType.Registry,
        Before = StateValue.Str("before"), After = StateValue.Str("after"),
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameDeferredSettingWaitsForVerificationInOrdinaryAndMaximumPlans(bool maximum)
    {
        var session = new TuneSession { Maximum = maximum, Stage = SessionStage.AwaitingReboot };
        var main = new MainViewModel(_svc) { Session = session };
        var report = new ApplyReport { SessionId = session.Id, RebootRequired = true };
        report.Results.Add(new(FixIds.DisplayMaxHz, FixOutcome.Applied, [Entry(session.Id, FixIds.DisplayMaxHz)]));
        report.Results.Add(new(FixIds.MpoReset, FixOutcome.Applied, [Entry(session.Id, FixIds.MpoReset)]));

        var page = new ApplyViewModel(main, report);

        Assert.True(page.RebootRequired);
        Assert.Equal("применено", page.Log[0].Status);
        Assert.Equal(Palette.Good, page.Log[0].Color);
        Assert.Equal(Pending, page.Log[1].Status);
        Assert.Equal(Palette.Accent, page.Log[1].Color);
        Assert.Empty(page.PostRebootItems);
        Assert.Empty(_svc.Journal.GetAll());
        Assert.False(_svc.Restarted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AbTitleDoesNotDeclareBEffectiveBeforeRestartEvenAfterDeferral(bool deferred)
    {
        var ab = new AbTestRecord { FixId = FixIds.HagsAb, Phase = AbPhase.AwaitRebootB };
        var session = new TuneSession { AbTests = [ab] };
        var main = new MainViewModel(_svc) { Session = session };
        var report = new ApplyReport { SessionId = "fixture-b", RebootRequired = true };
        report.Results.Add(new(ab.FixId, FixOutcome.Applied, [Entry(report.SessionId, ab.FixId)]));

        var page = deferred ? new ApplyViewModel(main, null, abMode: true) { RebootRequired = true }
            : new ApplyViewModel(main, report, abMode: true);

        Assert.Contains("вариант B", page.Title);
        Assert.DoesNotContain("применён", page.Title);
        if (!deferred) Assert.Equal(Pending, Assert.Single(page.Log).Status);
        Assert.True(page.RebootRequired);
        Assert.Equal(AbPhase.AwaitRebootB, ab.Phase);
        Assert.Empty(_svc.Journal.GetAll());
        Assert.False(_svc.Restarted);
    }

    [Fact]
    public void RebootRequirementDoesNotTurnUnverifiedFailedOrNoOpResultsIntoSuccessfulWrites()
    {
        var session = new TuneSession();
        var main = new MainViewModel(_svc) { Session = session };
        var report = new ApplyReport { SessionId = session.Id, RebootRequired = true };
        var entry = Entry(session.Id, FixIds.MpoReset);
        report.Results.Add(new(entry.FixId, FixOutcome.Applied, [entry]) { Unverified = [entry] });
        report.Results.Add(new(entry.FixId, FixOutcome.Unverified, [entry]));
        report.Results.Add(new(entry.FixId, FixOutcome.Failed, []));
        report.Results.Add(new(entry.FixId, FixOutcome.NothingToChange, []));

        var page = new ApplyViewModel(main, report);

        Assert.Equal(new[] { Palette.Warn, Palette.Warn, Palette.Bad, Palette.Neutral }, page.Log.Select(i => i.Color));
        Assert.DoesNotContain(page.Log, row => row.Status == Pending);
    }
}
