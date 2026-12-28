using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ResumeCleanupNoteTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-resume-note-");
    private readonly InMemoryBackend _backend = new(ChangeType.Registry);
    private readonly InMemoryChangeJournal _journal = new();
    private readonly Scheduler _scheduler = new();
    private TuneWorkflow Workflow => new(new OptiSettings(), new SessionStore(_dir.FullName),
        new BackendRegistry([_backend]), _journal, scheduler: _scheduler);

    public void Dispose() => _dir.Delete(true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CleanupError_PersistsAlongsideIndependentSettingVerification(bool applied)
    {
        var workflow = Workflow;
        var s = new TuneSession { Stage = SessionStage.AwaitingReboot, AppliedAt = RebootHelper.LastBootTime.AddMinutes(-1) };
        var expected = StateValue.DWord(1);
        _journal.Append(new ChangeRecord
        {
            SessionId = s.Id, FixId = "fixture", Type = ChangeType.Registry, Target = "state",
            Before = StateValue.Missing, After = expected,
        });
        if (applied) _backend.Seed("state", expected);
        _scheduler.Failure = new ResumeSchedulerException(new(ResumeTaskOperation.Cancel, ResumeTaskOutcome.PermissionDenied, ResumeTaskPhase.Delete, unchecked((int)0x80070005)));

        var proof = workflow.ResumeIfRebooted(s);
        Assert.NotNull(proof);
        Assert.Equal(applied, proof.Healthy);
        Assert.Equal(applied ? 1 : 0, proof.Verified);
        Assert.Equal(applied ? 0 : 1, proof.NotApplied.Count);
        Assert.Empty(proof.ReadErrors);
        var loaded = workflow.Store.Load(s.Id)!;
        Assert.Equal(SessionStage.VerifiedAfterReboot, loaded.Stage);
        Assert.Equal(proof.Verified, loaded.PostReboot!.Verified);
        AssertWarning(loaded, "0x80070005");
        Assert.Contains("0x80070005", TuneWorkflow.ResumeWarningSince(loaded, 0));
        Assert.Null(TuneWorkflow.ResumeWarningSince(loaded, loaded.Notes.Count));
        Assert.Null(workflow.ResumeIfRebooted(loaded));
        Assert.Equal(1, _scheduler.Attempts);
        Assert.Empty(_backend.Writes);
    }

    [Fact]
    public void UnknownCleanupResult_DoesNotLeaveAbWaitingOrRepeatOnNextLaunch()
    {
        var workflow = Workflow;
        var s = new TuneSession { AppliedAt = DateTimeOffset.UtcNow.AddMinutes(5) };
        s.AbTests.Add(new AbTestRecord { FixId = FixIds.HagsAb, Phase = AbPhase.AwaitRebootB });
        _scheduler.Failure = new ResumeSchedulerException(new(ResumeTaskOperation.Cancel, ResumeTaskOutcome.TimedOut, ResumeTaskPhase.Delete));
        Assert.False(workflow.ResumeAbIfRebooted(s));
        Assert.Empty(s.Notes);
        Assert.Equal(0, _scheduler.Attempts);

        s.AppliedAt = RebootHelper.LastBootTime.AddMinutes(-1);
        Assert.True(workflow.ResumeAbIfRebooted(s));
        var loaded = workflow.Store.Load(s.Id)!;
        Assert.Equal(AbPhase.MeasureB, Assert.Single(loaded.AbTests).Phase);
        AssertWarning(loaded, "Истекло время ожидания");
        Assert.False(workflow.ResumeAbIfRebooted(loaded));
        Assert.Equal(1, _scheduler.Attempts);
    }

    [Fact]
    public void AbEarlyExit_RetainsTheSameUnconfirmedCleanupDiagnostic()
    {
        var workflow = Workflow;
        var s = new TuneSession { AppliedAt = DateTimeOffset.UtcNow };
        s.AbTests.Add(new AbTestRecord { FixId = FixIds.HagsAb, Phase = AbPhase.AwaitRebootB });
        _scheduler.Failure = new ResumeSchedulerException(new(ResumeTaskOperation.Cancel, ResumeTaskOutcome.DeletionUnconfirmed, ResumeTaskPhase.Readback));
        var decision = workflow.DecideAb(s, []);
        Assert.False(decision.Ab.KeptB);
        Assert.Equal(AbPhase.Decided, decision.Ab.Phase);
        AssertWarning(workflow.Store.Load(s.Id)!, "Не подтверждено отсутствие задачи");
        Assert.Equal(1, _scheduler.Attempts);
    }

    [Fact]
    public void NoFailure_DoesNotInventADiagnosticOrClaimRemoval()
    {
        var workflow = Workflow;
        var s = new TuneSession { Stage = SessionStage.AwaitingReboot, AppliedAt = RebootHelper.LastBootTime.AddMinutes(-1) };
        s.Notes.Add("existing");
        Assert.NotNull(workflow.ResumeIfRebooted(s));
        Assert.Equal("existing", Assert.Single(workflow.Store.Load(s.Id)!.Notes));
    }

    private static void AssertWarning(TuneSession s, string reason)
    {
        var note = Assert.Single(s.Notes);
        Assert.Contains("подтвердить отмену задачи продолжения", note);
        Assert.Contains(reason, note);
    }

    private sealed class Scheduler : IResumeScheduler
    {
        public Exception? Failure { get; set; }
        public int Attempts { get; private set; }
        public void Cancel()
        {
            Attempts++;
            if (Failure is not null) throw Failure;
        }
        public void ScheduleOnLogon(string exePath, string arguments) => throw new NotSupportedException();
        public bool IsScheduled() => throw new NotSupportedException();
    }
}
