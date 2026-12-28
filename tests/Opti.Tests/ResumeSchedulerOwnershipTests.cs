using System.Xml.Linq;
using Opti.Core.Fixes;
using Opti.Fixes.Journal;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

#pragma warning disable CA1416 // All scheduler calls here use only injected fake backend and identity.

public sealed class ResumeSchedulerOwnershipTests
{
    private static readonly ResumeNativeReceipt Missing = new(ResumeNativeState.Missing, ResumeTaskPhase.Lookup, unchecked((int)0x80070002));
    private static readonly ResumeNativeReceipt Denied = new(ResumeNativeState.Denied, ResumeTaskPhase.Lookup, unchecked((int)0x80070005));
    private static readonly ResumeNativeReceipt Ok = new(ResumeNativeState.Success, ResumeTaskPhase.Register);
    private static readonly ResumeNativeReceipt Deleted = new(ResumeNativeState.Success, ResumeTaskPhase.Delete);
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private static string Host => Environment.ProcessPath!;
    private static (string Path, string Sid, string Name) Owner => (Host, "S-1-5-21-100-200-300-1001", @"FIXTURE\owner");

    private static ResumeNativeReceipt Existing(string variant = "own")
    {
        var task = XElement.Parse(WindowsResumeScheduler.BuildXml(WindowsResumeScheduler.FullName, Owner, false));
        XElement Field(string name) => task.Descendants(Ns + name).First();
        string path = WindowsResumeScheduler.FullName;
        bool enabled = true;
        switch (variant)
        {
            case "other task": path = @"\other\Resume"; break;
            case "other URI": Field("URI").Value = @"\other\Resume"; break;
            case "optional URI": Field("URI").Remove(); break;
            case "quoted path": Field("Command").Value = "\"" + Host + "\""; break;
            case "other author": Field("Author").Value = "other"; break;
            case "group": Field("Principal").Add(new XElement(Ns + "GroupId", "group")); break;
            case "other user": Field("Principal").Element(Ns + "UserId")!.Value = "other"; break;
            case "other app": Field("Command").Value = Host + ".other"; break;
            case "other action": Field("Arguments").Value = "other"; break;
            case "extra action": Field("Actions").Add(new XElement(Ns + "Other")); break;
            case "ambiguous": task.Add(new XElement(Field("Actions"))); break;
            case "other trigger": Field("LogonTrigger").Name = Ns + "Other"; break;
            case "other trigger user": Field("LogonTrigger").Element(Ns + "UserId")!.Value = "other"; break;
            case "other logon": Field("LogonType").Value = "Password"; break;
            case "disabled": Field("Settings").Element(Ns + "Enabled")!.Value = "false"; enabled = false; break;
            case "inconsistent enabled": enabled = false; break;
            case "unreadable": return new(ResumeNativeState.Success, ResumeTaskPhase.Definition, Definition: new(path, "unreadable", true));
        }
        return new(ResumeNativeState.Success, ResumeTaskPhase.Definition, Definition: new(path, task.ToString(), enabled));
    }

    [Theory]
    [InlineData("other task", ResumeTaskMismatch.Path)]
    [InlineData("other URI", ResumeTaskMismatch.Registration)]
    [InlineData("other author", ResumeTaskMismatch.Registration)]
    [InlineData("group", ResumeTaskMismatch.Principal)]
    [InlineData("other user", ResumeTaskMismatch.Principal)]
    [InlineData("other app", ResumeTaskMismatch.Action)]
    [InlineData("other action", ResumeTaskMismatch.Action)]
    [InlineData("extra action", ResumeTaskMismatch.Xml)]
    [InlineData("ambiguous", ResumeTaskMismatch.Xml)]
    [InlineData("other trigger", ResumeTaskMismatch.Trigger)]
    [InlineData("other trigger user", ResumeTaskMismatch.Trigger)]
    [InlineData("other logon", ResumeTaskMismatch.Principal)]
    [InlineData("inconsistent enabled", ResumeTaskMismatch.Settings)]
    [InlineData("unreadable", ResumeTaskMismatch.Xml)]
    public void ANameAloneNeverAuthorizesRemovalOrReplacement(string variant, ResumeTaskMismatch expected)
    {
        var recorder = new Recorder(Existing(variant), Existing(variant));
        var scheduler = Probe(recorder);
        var cancel = Assert.Throws<ResumeSchedulerException>(scheduler.Cancel);
        Assert.Equal(ResumeTaskOutcome.IdentityMismatch, cancel.Receipt.Outcome);
        Assert.Equal(expected, cancel.Receipt.Mismatch);
        Assert.Throws<ResumeSchedulerException>(() => scheduler.ScheduleOnLogon(Host, "resume"));
        Assert.Equal(new[] { "Read", "Read" }, recorder.Calls);
    }

    [Theory]
    [InlineData("own")]
    [InlineData("optional URI")]
    [InlineData("quoted path")]
    [InlineData("disabled")]
    public void AuthoritativeExactPathAndMatchingDefinitionAllowOnlyVerifiedCleanup(string variant)
    {
        var entry = Existing(variant);
        var recorder = new Recorder(entry, Deleted, Missing);
        var scheduler = Probe(recorder);
        scheduler.Cancel();
        Assert.Equal(ResumeTaskOutcome.Removed, scheduler.LastReceipt!.Outcome);
        Assert.Equal(new[] { "Read", "Delete", "Read" }, recorder.Calls);
        Assert.Equal(entry.Definition, recorder.Expected);
    }

    [Fact]
    public void InvalidRecoveryRequestDoesNotQueryOrWrite()
    {
        var recorder = new Recorder();
        var scheduler = Probe(recorder);
        Assert.Throws<ArgumentException>(() => scheduler.ScheduleOnLogon(Host + ".other", "resume"));
        Assert.Throws<ArgumentException>(() => scheduler.ScheduleOnLogon(Host, "other"));
        Assert.Empty(recorder.Calls);
    }

    [Theory]
    [InlineData("own")]
    [InlineData("disabled")]
    public void ExistingExactEntryIsNeverOverwritten(string variant)
    {
        var recorder = new Recorder(Existing(variant));
        Assert.Equal(ResumeTaskOutcome.AlreadyPresent,
            Assert.Throws<ResumeSchedulerException>(() => Probe(recorder).ScheduleOnLogon(Host, "resume")).Receipt.Outcome);
        Assert.Equal(new[] { "Read" }, recorder.Calls);
    }

    [Fact]
    public void AccessDeniedIsNotAnAbsentTask()
    {
        var recorder = new Recorder(Denied, Denied, Denied);
        var scheduler = Probe(recorder);
        var error = Assert.Throws<ResumeSchedulerException>(() => scheduler.IsScheduled());
        Assert.Contains("80070005", error.Message);
        Assert.Equal(ResumeTaskOutcome.PermissionDenied, error.Receipt.Outcome);
        Assert.Throws<ResumeSchedulerException>(scheduler.Cancel);
        Assert.Throws<ResumeSchedulerException>(() => scheduler.ScheduleOnLogon(Host, "resume"));
        Assert.Equal(new[] { "Read", "Read", "Read" }, recorder.Calls);
    }

    [Fact]
    public void AbsentOrAlreadyRemovedDoesNotAttemptDeletion()
    {
        var recorder = new Recorder(Missing, Missing);
        var scheduler = Probe(recorder);
        Assert.False(scheduler.IsScheduled());
        scheduler.Cancel();
        Assert.Equal(ResumeTaskOutcome.AlreadyAbsent, scheduler.LastReceipt!.Outcome);
        Assert.Equal(new[] { "Read", "Read" }, recorder.Calls);
    }

    [Fact]
    public void RemovedBetweenReadAndDeleteRequiresPositiveAbsenceReadback()
    {
        var recorder = new Recorder(Existing(), Missing with { Phase = ResumeTaskPhase.Delete }, Missing);
        var scheduler = Probe(recorder);
        scheduler.Cancel();
        Assert.Equal(ResumeTaskOutcome.AlreadyAbsent, scheduler.LastReceipt!.Outcome);
        Assert.Equal(new[] { "Read", "Delete", "Read" }, recorder.Calls);
    }

    [Theory]
    [InlineData((int)ResumeNativeState.Denied, ResumeTaskOutcome.PermissionDenied)]
    [InlineData((int)ResumeNativeState.Changed, ResumeTaskOutcome.IdentityMismatch)]
    [InlineData((int)ResumeNativeState.Timeout, ResumeTaskOutcome.TimedOut)]
    public void UnconfirmedDeleteCannotClaimSuccess(int state, ResumeTaskOutcome outcome)
    {
        var recorder = new Recorder(Existing(), new ResumeNativeReceipt((ResumeNativeState)state, ResumeTaskPhase.Delete));
        var error = Assert.Throws<ResumeSchedulerException>(Probe(recorder).Cancel);
        Assert.Equal(outcome, error.Receipt.Outcome);
        Assert.Equal(new[] { "Read", "Delete" }, recorder.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DeleteAcknowledgmentIsNotVerifiedAbsence(bool stillPresent)
    {
        var recorder = new Recorder(Existing(), Deleted, stillPresent ? Existing() : Denied);
        var error = Assert.Throws<ResumeSchedulerException>(Probe(recorder).Cancel);
        Assert.Equal(stillPresent ? ResumeTaskOutcome.DeletionUnconfirmed : ResumeTaskOutcome.PermissionDenied, error.Receipt.Outcome);
        Assert.Equal(ResumeTaskPhase.Readback, error.Receipt.Phase);
        Assert.Equal(new[] { "Read", "Delete", "Read" }, recorder.Calls);
    }

    [Fact]
    public void RegistrationIsConfirmedOnlyByMatchingReadback()
    {
        var recorder = new Recorder(Missing, Ok, Existing("optional URI"));
        var scheduler = Probe(recorder);
        scheduler.ScheduleOnLogon(Host, "resume");
        Assert.Equal(ResumeTaskOutcome.Scheduled, scheduler.LastReceipt!.Outcome);
        Assert.Equal(new[] { "Read", "Create", "Read" }, recorder.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DurablePendingStatePrecedesRegistrationAndFailureRetainsManualRecovery(bool denied)
    {
        var dir = Directory.CreateTempSubdirectory("opti-resume-");
        try
        {
            var recorder = new Recorder(Missing, denied ? Denied : Ok, Missing);
            var store = new SessionStore(dir.FullName);
            var session = new TuneSession { Stage = SessionStage.Applied, AppliedAt = RebootHelper.LastBootTime.AddMinutes(-5) };
            recorder.OnCreate = () =>
            {
                var durable = store.Load(session.Id)!;
                Assert.Equal(SessionStage.AwaitingReboot, durable.Stage);
                Assert.True(durable.RebootRequired);
                Assert.Equal(session.AppliedAt, durable.AppliedAt);
                Assert.Equal(ResumeTaskOutcome.Unknown, durable.ResumeTaskScheduleReceipt!.Outcome);
            };
            var workflow = new TuneWorkflow(new OptiSettings(), store, new BackendRegistry([]),
                new InMemoryChangeJournal(), scheduler: Probe(recorder), catalog: []);
            workflow.RequireReboot(session, Host);
            var loaded = store.Load(session.Id)!;
            Assert.Equal(SessionStage.AwaitingReboot, loaded.Stage);
            Assert.Contains(loaded.Notes, n => n.Contains("вручную"));
            Assert.Contains(loaded.ResumeTaskScheduleReceipt!.Outcome, new[] {
                ResumeTaskOutcome.PermissionDenied, ResumeTaskOutcome.RegistrationUnconfirmed });
            Assert.Equal(denied ? new[] { "Read", "Create" } : new[] { "Read", "Create", "Read" }, recorder.Calls);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ExistingAbResumeAfterRebootDoesNotReapplyAndRecordsVerifiedAbsence()
    {
        var dir = Directory.CreateTempSubdirectory("opti-ab-resume-");
        try
        {
            var recorder = new Recorder(Missing);
            var store = new SessionStore(dir.FullName);
            var workflow = new TuneWorkflow(new OptiSettings(), store, new BackendRegistry([]),
                new InMemoryChangeJournal(), scheduler: Probe(recorder), catalog: []);
            var s = new TuneSession { AppliedAt = RebootHelper.LastBootTime.AddMinutes(-5),
                ResumeTaskScheduleReceipt = new(ResumeTaskOperation.Schedule, ResumeTaskOutcome.Scheduled, ResumeTaskPhase.Readback) };
            s.AbTests.Add(new AbTestRecord { FixId = FixIds.HagsAb, Phase = AbPhase.AwaitRebootB });
            store.Save(s);
            Assert.True(workflow.ResumeAbIfRebooted(s));
            var loaded = store.Load(s.Id)!;
            Assert.Equal(AbPhase.MeasureB, loaded.AbTests.Single().Phase);
            Assert.Equal(ResumeTaskOutcome.AlreadyAbsent, loaded.ResumeTaskCleanupReceipt!.Outcome);
            Assert.Equal(ResumeTaskOutcome.Scheduled, loaded.ResumeTaskScheduleReceipt!.Outcome);
            Assert.False(workflow.ResumeAbIfRebooted(loaded));
            Assert.Equal(new[] { "Read" }, recorder.Calls);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void PendingMismatchDoesNotTouchScheduler()
    {
        var dir = Directory.CreateTempSubdirectory("opti-resume-mismatch-");
        try
        {
            var recorder = new Recorder();
            var store = new SessionStore(dir.FullName);
            var workflow = new TuneWorkflow(new OptiSettings(), store, new BackendRegistry([]),
                new InMemoryChangeJournal(), scheduler: Probe(recorder), catalog: []);
            var s = new TuneSession { Stage = SessionStage.AwaitingReboot, AppliedAt = RebootHelper.LastBootTime.AddMinutes(-5) };
            // No saved exact pending owner. Independent setting verification still proceeds.
            Assert.NotNull(workflow.ResumeIfRebooted(s));
            Assert.Equal(ResumeTaskOutcome.PendingStateMismatch, store.Load(s.Id)!.ResumeTaskCleanupReceipt!.Outcome);
            Assert.Empty(recorder.Calls);
        }
        finally { dir.Delete(true); }
    }

    private static WindowsResumeScheduler Probe(Recorder recorder) => new(recorder, () => Owner);
    private sealed class Recorder(params ResumeNativeReceipt[] responses) : IResumeTaskBackend
    {
        public List<string> Calls { get; } = new();
        public ResumeTaskDefinition? Expected;
        public Action? OnCreate;
        private ResumeNativeReceipt Next(string method) { Calls.Add(method); return responses[Calls.Count - 1]; }
        public ResumeNativeReceipt Read() => Next("Read");
        public ResumeNativeReceipt Create(string xml, string userSid)
        {
            OnCreate?.Invoke();
            Assert.Equal(Owner.Sid, userSid);
            Assert.Equal(WindowsResumeScheduler.BuildXml(WindowsResumeScheduler.FullName, Owner, false), xml);
            return Next("Create");
        }
        public ResumeNativeReceipt Delete(ResumeTaskDefinition expected) { Expected = expected; return Next("Delete"); }
    }
}
