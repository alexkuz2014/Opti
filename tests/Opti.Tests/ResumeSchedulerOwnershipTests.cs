using System.Xml.Linq;
using Opti.Core.Fixes;
using Opti.Fixes.Journal;
using Opti.Native;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ResumeSchedulerOwnershipTests
{
    private static readonly ProcessResult Missing = new(unchecked((int)0x80070002), "", "");
    private static readonly ProcessResult Denied = new(unchecked((int)0x80070005), "private output", "private error");
    private static readonly ProcessResult Ok = new(0, "", "");
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private static string Host => Environment.ProcessPath!;
    private static string User => Environment.UserDomainName + "\\" + Environment.UserName;

    // Только данные для чтения. Ни один тест не запускает процессы или задания Windows.
    private static ProcessResult Existing(string variant = "own")
    {
        var task = new XElement(Ns + "Task",
            new XElement(Ns + "RegistrationInfo", new XElement(Ns + "URI", @"\Opti\Resume")),
            new XElement(Ns + "Principals", new XElement(Ns + "Principal", new XElement(Ns + "UserId", User))),
            new XElement(Ns + "Triggers", new XElement(Ns + "LogonTrigger")),
            new XElement(Ns + "Actions", new XElement(Ns + "Exec",
                new XElement(Ns + "Command", Host), new XElement(Ns + "Arguments", "resume"))));
        XElement Field(string name) => task.Descendants(Ns + name).Single();
        switch (variant)
        {
            case "other task": Field("URI").Value = @"\other\Resume"; break;
            case "other author": Field("RegistrationInfo").Add(new XElement(Ns + "Author", "other")); break;
            case "group": Field("Principal").Add(new XElement(Ns + "GroupId", "group")); break;
            case "other user": Field("UserId").Value = "other"; break;
            case "other app": Field("Command").Value = Host + ".other"; break;
            case "other action": Field("Arguments").Value = "other"; break;
            case "extra action": Field("Actions").Add(new XElement(Ns + "Other")); break;
            case "ambiguous": task.Add(new XElement(Field("Actions"))); break;
            case "other trigger": Field("LogonTrigger").Name = Ns + "Other"; break;
            case "other trigger user": Field("LogonTrigger").Add(new XElement(Ns + "UserId", "other")); break;
            case "disabled": task.Add(new XElement(Ns + "Settings", new XElement(Ns + "Enabled", false))); break;
            case "unreadable": return new ProcessResult(0, "unreadable", "");
        }
        return new ProcessResult(0, task.ToString(), "");
    }

    [Theory]
    [InlineData("other task")]
    [InlineData("other author")]
    [InlineData("group")]
    [InlineData("other user")]
    [InlineData("other app")]
    [InlineData("other action")]
    [InlineData("extra action")]
    [InlineData("ambiguous")]
    [InlineData("other trigger")]
    [InlineData("other trigger user")]
    [InlineData("disabled")]
    [InlineData("unreadable")]
    public void ANameAloneNeverAuthorizesRemovalOrReplacement(string variant)
    {
        var recorder = new Recorder(Existing(variant), Existing(variant));
        var scheduler = Probe(recorder);
        Assert.Empty(recorder.Calls);
        Assert.Throws<IOException>(scheduler.Cancel);
        Assert.Throws<IOException>(() => scheduler.ScheduleOnLogon(Host, "resume"));
        Assert.Equal(new[] { "Query", "Query" }, recorder.Calls);
    }

    [Fact]
    public void InvalidRecoveryRequest_DoesNotEvenQueryTheScheduler()
    {
        var recorder = new Recorder();
        var scheduler = Probe(recorder);
        Assert.Throws<ArgumentException>(() => scheduler.ScheduleOnLogon(Host + ".other", "resume"));
        Assert.Throws<ArgumentException>(() => scheduler.ScheduleOnLogon(Host, "other"));
        Assert.Empty(recorder.Calls);
    }

    [Fact]
    public void ExistingRecognizedEntryIsNotReplaced()
    {
        var recorder = new Recorder(Existing());
        Assert.Throws<IOException>(() => Probe(recorder).ScheduleOnLogon(Host, "resume"));
        Assert.Equal(new[] { "Query" }, recorder.Calls);
    }

    [Fact]
    public void AccessDeniedIsNotMistakenForAnAbsentTask()
    {
        var recorder = new Recorder(Denied, Denied, Denied);
        var scheduler = Probe(recorder);
        var error = Assert.Throws<IOException>(() => scheduler.IsScheduled());
        Assert.Contains("80070005", error.Message);
        Assert.DoesNotContain("private", error.Message);
        Assert.Throws<IOException>(scheduler.Cancel);
        Assert.Throws<IOException>(() => scheduler.ScheduleOnLogon(Host, "resume"));
        Assert.Equal(new[] { "Query", "Query", "Query" }, recorder.Calls);
    }

    [Fact]
    public void NothingScheduledDoesNotAttemptAnyDeletion()
    {
        var recorder = new Recorder(Missing, Missing);
        var scheduler = Probe(recorder);
        Assert.False(scheduler.IsScheduled());
        scheduler.Cancel();
        Assert.Equal(new[] { "Query", "Query" }, recorder.Calls);
    }

    [Fact]
    public void CancellationFailureIsReportedEvenAfterAnOwnershipMatch()
    {
        var recorder = new Recorder(Existing(), Denied);
        var error = Assert.Throws<IOException>(Probe(recorder).Cancel);
        Assert.Contains("80070005", error.Message);
        Assert.Equal(new[] { "Query", "Delete" }, recorder.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingConfirmationOrRegistrationFailure_PreservesManualRecovery(bool denied)
    {
        var dir = Directory.CreateTempSubdirectory("opti-resume-");
        try
        {
            var recorder = new Recorder(Missing, denied ? Denied : Ok, Missing);
            var workflow = new TuneWorkflow(new OptiSettings(), new SessionStore(dir.FullName), new BackendRegistry([]),
                new InMemoryChangeJournal(), scheduler: Probe(recorder), catalog: []);
            var session = new TuneSession { Stage = SessionStage.Applied, AppliedAt = RebootHelper.LastBootTime.AddMinutes(-5) };

            workflow.RequireReboot(session, Host);
            var loaded = workflow.Store.Load(session.Id)!;
            Assert.Equal(SessionStage.AwaitingReboot, loaded.Stage);
            Assert.Contains(loaded.Notes, note => note.Contains("вручную"));
            Assert.DoesNotContain(loaded.Notes, note => note.Contains("private"));
            Assert.Equal(denied ? new[] { "Query", "Create" } : new[] { "Query", "Create", "Query" }, recorder.Calls);
            Assert.False(recorder.ForcedReplacement);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ExistingResumeEntryPoint_DoesNotTouchSchedulerBeforeReboot()
    {
        var dir = Directory.CreateTempSubdirectory("opti-await-");
        try
        {
            var recorder = new Recorder(Existing(), Ok);
            var workflow = new TuneWorkflow(new OptiSettings(), new SessionStore(dir.FullName), new BackendRegistry([]),
                new InMemoryChangeJournal(), scheduler: Probe(recorder), catalog: []);
            var s = new TuneSession { Stage = SessionStage.AwaitingReboot, AppliedAt = DateTimeOffset.UtcNow.AddMinutes(5) };
            Assert.Null(workflow.ResumeIfRebooted(s));
            Assert.Empty(recorder.Calls);
            s.AppliedAt = RebootHelper.LastBootTime.AddMinutes(-5);
            Assert.NotNull(workflow.ResumeIfRebooted(s));
            Assert.Null(workflow.ResumeIfRebooted(s));
            Assert.Equal(new[] { "Query", "Delete" }, recorder.Calls);
        }
        finally { dir.Delete(true); }
    }

    private static IResumeScheduler Probe(Recorder recorder)
    {
#pragma warning disable CA1416 // На всех платформах используется только подставной IProcessRunner.
        return new WindowsResumeScheduler(recorder);
#pragma warning restore CA1416
    }

    private sealed class Recorder(params ProcessResult[] responses) : IProcessRunner
    {
        public List<string> Calls { get; } = new();
        public bool ForcedReplacement { get; private set; }
        public ProcessResult Run(string fileName, string arguments, TimeSpan? timeout = null)
        {
            Assert.Equal("schtasks.exe", fileName);
            Assert.Contains(@"Opti\Resume", arguments);
            Assert.DoesNotContain("GameTune", arguments);
            var verb = arguments.Split(' ')[0].TrimStart('/');
            Calls.Add(verb);
            if (verb == "Create" && arguments.Contains(" /F ")) ForcedReplacement = true;
            return responses[Calls.Count - 1];
        }
    }
}
