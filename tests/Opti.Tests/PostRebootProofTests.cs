using Opti.Core.Fixes;
using Opti.Measure.Stats;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class PostRebootProofTests
{
    [Fact]
    public void UnreadableJournal_PersistsFailedProofInsteadOfLeavingSessionWaiting()
    {
        var dir = Directory.CreateTempSubdirectory("opti-proof-");
        try
        {
            var store = new SessionStore(dir.FullName);
            var journal = new UnreadableJournal();
            var workflow = new TuneWorkflow(new OptiSettings(), store, new BackendRegistry([]), journal, catalog: []);
            var session = new TuneSession
            {
                Stage = SessionStage.AwaitingReboot,
                AppliedAt = RebootHelper.LastBootTime.AddMinutes(-1),
                RebootRequired = true,
            };
            store.Save(session);

            var proof = workflow.ResumeIfRebooted(store.Load(session.Id)!);
            Assert.NotNull(proof);
            Assert.False(proof.Healthy);
            Assert.Equal(0, proof.Verified);
            Assert.Empty(proof.NotApplied);
            Assert.Contains("Журнал изменений", Assert.Single(proof.ReadErrors));

            var reloaded = store.Load(session.Id)!;
            Assert.Equal(SessionStage.VerifiedAfterReboot, reloaded.Stage);
            Assert.NotNull(reloaded.PostReboot);
            Assert.False(reloaded.PostReboot.Healthy);
            Assert.Equal(proof.ReadErrors, reloaded.PostReboot.ReadErrors);
            Assert.Null(workflow.ResumeIfRebooted(reloaded));
            Assert.Equal(1, journal.Reads);

            // Даже убедительные замеры не доказывают эффект неподтверждённых изменений.
            reloaded.Before = [Run(12), Run(12)];
            reloaded.After = [Run(6), Run(6)];
            var result = TuneWorkflow.CompareMeasurements(reloaded);
            Assert.False(result.Reliable);
            Assert.Equal(Verdict.Insufficient, result.Overall);
            Assert.Contains(result.Warnings, w => w.Contains("не удалось подтвердить"));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnreadableJournal_StillChecksIndependentCrashEvidence(bool eventReadFails)
    {
        var since = DateTimeOffset.UtcNow.AddMinutes(-5);
        var events = new FakeEvents(eventReadFails);
        var check = new PostRebootCheck(new BackendRegistry([]), new UnreadableJournal(), events);
        var proof = check.Run("one-session", since);

        Assert.Equal(since, events.SinceTime);
        Assert.False(proof.Healthy);
        Assert.Contains(proof.ReadErrors, error => error.Contains("fixture-journal"));
        Assert.Equal(!eventReadFails, proof.SuggestRollback);
        if (eventReadFails)
        {
            Assert.Empty(proof.Crashes);
            Assert.Contains(proof.ReadErrors, error => error.Contains("fixture-events"));
        }
        else Assert.Equal(41, Assert.Single(proof.Crashes).EventId);
    }

    private static MeasurementRun Run(double ms) => new()
    {
        Label = "fixture",
        FrameTimesMs = Enumerable.Repeat(ms, 400).ToList(),
        Conditions = new RunConditions { ProcessName = "fixture", OnAcPower = true },
    };

    private sealed class FakeEvents(bool fail) : ICrashEventSource
    {
        public DateTimeOffset? SinceTime { get; private set; }
        public IReadOnlyList<CrashEvent> Since(DateTimeOffset time)
        {
            SinceTime = time;
            if (fail) throw new IOException("fixture-events");
            return [new CrashEvent(time.AddMinutes(1), 41, "fixture", "")];
        }
    }

    private sealed class UnreadableJournal : IChangeJournal
    {
        public int Reads { get; private set; }
        public IReadOnlyList<ChangeRecord> GetAll()
        {
            Reads++;
            throw new InvalidDataException("fixture-journal");
        }
        public StateValue? GetActiveOriginal(ChangeType type, string target) => throw new NotSupportedException();
        public long Append(ChangeRecord record) => throw new NotSupportedException();
        public void Remove(long recordId) => throw new NotSupportedException();
        public void MarkRolledBack(long recordId, DateTimeOffset at) => throw new NotSupportedException();
        public void SaveSession(SessionInfo session) => throw new NotSupportedException();
        public IReadOnlyList<SessionInfo> GetSessions() => throw new NotSupportedException();
    }
}
