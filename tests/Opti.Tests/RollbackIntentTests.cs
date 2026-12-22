using Opti.Core.Fixes;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class RollbackIntentTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-rollback-intent-");
    private readonly ViewModelTests.FakeServices _services;
    private TuneWorkflow Workflow => _services.Workflow;
    private SessionStore Store => Workflow.Store;

    public RollbackIntentTests() => _services = new(_dir.FullName, "desktop-rtx", _ => 8);
    public void Dispose() => _dir.Delete(true);

    private TuneSession Pending(string id = "test")
    {
        var s = new TuneSession
        {
            Id = id, Profile = _services.Profile, AutoMode = true, RebootRequired = true,
            Stage = SessionStage.AwaitingReboot, AppliedAt = RebootHelper.LastBootTime.AddMinutes(-1),
            Before = { new() { Label = "до" } },
        };
        Store.Save(s);
        return s;
    }

    private void Set(TuneSession s, string key) =>
        new ChangeContext(Workflow.BackendsForRollback, _services.Journal, s.Id, key, _services.Profile)
            .Set(ChangeType.Registry, key, StateValue.DWord(1));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneActiveChangeAfterRollback_RebootChecksItButWaitsForManualMeasurement(bool byFix)
    {
        var s = Pending();
        Set(s, "first");
        Set(s, "remaining");
        if (!byFix) _services.Map[ChangeType.Registry].FailWriteWhen = key => key == "remaining";

        var report = byFix ? Workflow.RollbackFix(s, "FIRST") : Workflow.RollbackSession(s);
        Assert.Equal("first", Assert.Single(report.Restored).Target);
        Assert.Equal(byFix ? 0 : 1, report.Errors.Count);
        Assert.False(s.AutoMode);
        var saved = Store.Load(s.Id)!;
        Assert.False(saved.AutoMode);
        Assert.False(saved.SkipMeasure);
        Assert.True(saved.RebootRequired);
        Assert.Equal(SessionStage.AwaitingReboot, saved.Stage);
        Assert.Equal(SessionOutcome.Unknown, saved.Outcome);

        var main = new MainViewModel(_services);
        await main.InitializeAsync();
        var apply = Assert.IsType<ApplyViewModel>(main.CurrentPage);
        Assert.True(apply.PostReboot!.Healthy);
        Assert.Equal(1, apply.PostReboot.Verified);
        Assert.Empty(main.Session!.After);
        apply.ContinueCommand.Execute(null);
        Assert.False(Assert.IsType<MeasureViewModel>(main.CurrentPage).AutoRun);
        Assert.False(_services.Restarted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void JournalFailure_SeesDurablePauseBeforeRead_AndCannotCancelOtherSessions(bool byFix)
    {
        var s = Pending();
        var other = Pending("test-other");
        var before = File.ReadAllText(Store.PathOf(other.Id));
        var journal = new FailingJournal(() => Store.Load(s.Id)!.AutoMode);
        var scheduler = new Scheduler();
        var wf = new TuneWorkflow(_services.Settings, Store, Workflow.BackendsForRollback, journal, scheduler: scheduler);

        var report = byFix ? wf.RollbackFix(s, "first") : wf.RollbackSession(s);
        Assert.False(journal.AutoAtRead);
        Assert.Contains("fixture-read", Assert.Single(report.Errors));
        Assert.Empty(report.Restored);
        var saved = Store.Load(s.Id)!;
        Assert.False(saved.AutoMode);
        Assert.Equal(SessionStage.AwaitingReboot, saved.Stage);
        Assert.Equal(SessionOutcome.Unknown, saved.Outcome);
        Assert.Contains(saved.Notes, note => note.Contains("fixture-read"));
        Assert.Equal(before, File.ReadAllText(Store.PathOf(other.Id)));
        Assert.Equal(0, scheduler.Calls);
    }

    [Fact]
    public void PauseSaveFailure_DoesNotWriteSettingsOrAssumeRetryIsSafe()
    {
        var s = Pending();
        Set(s, "first");
        var tmp = Directory.CreateDirectory(Store.PathOf(s.Id) + ".tmp");
        for (var i = 0; i < 2; i++)
        {
            var failed = Workflow.RollbackSession(s);
            Assert.NotEmpty(failed.Errors);
            Assert.Empty(failed.Restored);
            Assert.True(s.AutoMode);
            Assert.True(Store.Load(s.Id)!.AutoMode);
            Assert.False(Assert.Single(_services.Journal.GetAll()).RolledBack);
            Assert.Equal(StateValue.DWord(1), _services.Map[ChangeType.Registry].Read("first"));
        }

        tmp.Delete();
        var retry = Workflow.RollbackSession(s);
        Assert.Empty(retry.Errors);
        Assert.Single(retry.Restored);
        Assert.False(Store.Load(s.Id)!.AutoMode);
    }

    [Fact]
    public void ResultSaveFailure_DoesNotLoseVerifiedRestorationOrReenableAutomaticMeasurement()
    {
        var s = Pending();
        Set(s, "first");
        _services.Map[ChangeType.Registry].FailWriteWhen = _ =>
        {
            Directory.CreateDirectory(Store.PathOf(s.Id) + ".tmp");
            return false;
        };

        var report = Workflow.RollbackFix(s, "first");
        Assert.Single(report.Restored);
        Assert.Contains("сохранить", Assert.Single(report.Errors));
        Assert.True(Assert.Single(_services.Journal.GetAll()).RolledBack);
        Assert.False(Store.Load(s.Id)!.AutoMode);
    }

    [Theory]
    [InlineData(SessionStage.Applied)]
    [InlineData(SessionStage.AwaitingReboot)]
    [InlineData(SessionStage.VerifiedAfterReboot)]
    public void PauseForRollback_PersistsOnceAndPreservesManualVerification(SessionStage stage)
    {
        var s = Pending();
        s.Stage = stage;
        Store.Save(s);
        Workflow.PauseForRollback(s);
        Assert.False(Store.Load(s.Id)!.AutoMode);
        Directory.CreateDirectory(Store.PathOf(s.Id) + ".tmp");
        Workflow.PauseForRollback(s);  // Повторное сохранение не требуется.
        Assert.Equal(stage, Store.Load(s.Id)!.Stage);
    }

    [Fact]
    public void MissingFixId_CannotExpandToWholeSessionRollback()
    {
        var s = Pending();
        Set(s, "first");
        Assert.ThrowsAny<ArgumentException>(() => Workflow.RollbackFix(s, null!));
        Assert.True(Store.Load(s.Id)!.AutoMode);
        Assert.False(Assert.Single(_services.Journal.GetAll()).RolledBack);
    }

    private sealed class Scheduler : IResumeScheduler
    {
        public int Calls { get; private set; }
        public void ScheduleOnLogon(string exePath, string arguments) => Calls++;
        public void Cancel() => Calls++;
        public bool IsScheduled() { Calls++; return true; }
    }

    private sealed class FailingJournal(Func<bool> auto) : IChangeJournal
    {
        public bool? AutoAtRead { get; private set; }
        public IReadOnlyList<ChangeRecord> GetAll()
        {
            AutoAtRead = auto();
            throw new IOException("fixture-read");
        }

        public StateValue? GetActiveOriginal(ChangeType type, string target) => throw new NotSupportedException();
        public long Append(ChangeRecord record) => throw new NotSupportedException();
        public void Remove(long recordId) => throw new NotSupportedException();
        public void MarkRolledBack(long recordId, DateTimeOffset at) => throw new NotSupportedException();
        public void SaveSession(SessionInfo session) => throw new NotSupportedException();
        public IReadOnlyList<SessionInfo> GetSessions() => throw new NotSupportedException();
    }
}
