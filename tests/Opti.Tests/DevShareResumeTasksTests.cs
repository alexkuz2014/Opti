using System.Reflection;
using System.Reflection.Emit;
using Opti.Analysis;
using Opti.Fixes.Services;
using System.Text.Json;
using System.Text.Json.Serialization;
using Opti.Workflow.Dev;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class DevShareResumeTasksTests
{
    private const int Missing = unchecked((int)0x80070002);
    private const int Denied = unchecked((int)0x80070005);
    private const int AlreadyExists = unchecked((int)0x800700B7);
    private static readonly ResumeTaskReceipt Scheduled = new(ResumeTaskOperation.Schedule,
        ResumeTaskOutcome.Scheduled, ResumeTaskPhase.Readback);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    [Fact]
    public void DevOnlyNewReceiptHasExactStageAndNoStaleContext()
    {
        var now = new DateTimeOffset(2031, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var owner = new TuneSession();
        var scope = DevShareResumeTasks.Begin(owner);
        owner.ResumeTaskCleanupReceipt = new(ResumeTaskOperation.Cancel, ResumeTaskOutcome.AlreadyAbsent,
            ResumeTaskPhase.Lookup, Missing);
        var receipt = Assert.IsType<DevShareResumeTasks>(scope.Complete(owner));
        DevShareBuildIdentity Identity(bool dev)
        {
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("resume"+Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.Run);
            assembly.SetCustomAttribute(new CustomAttributeBuilder(typeof(AssemblyMetadataAttribute).GetConstructor([typeof(string),typeof(string)])!,
                ["OptiDevBuild",dev?"true":"false"]));
            return DevShareBuildIdentity.FromAssembly(assembly);
        }
        var analysis = new AnalysisResult { Profile = new() { Label = "PRIVATE_SYNTHETIC_FIXTURE", CollectedAt = now }, Findings = [] };
        var apply = new ApplyReport { SessionId = "PRIVATE_SYNTHETIC_SESSION" };
        var rollback = new RollbackReport();
        DevShareReport Report(bool dev, DevShareStage stage, DevShareSections sections=DevShareSections.All,
            bool includeApply=false, bool includeRollback=false) => DevShareReport.Build(analysis,Identity(dev),now,now,sections,stage,
                applyReport:includeApply?apply:null,rollbackReport:includeRollback?rollback:null,resumeTasks:receipt);
        var report = Report(true,DevShareStage.ResumeTaskCompleted,includeApply:true,includeRollback:true);
        using var root = JsonDocument.Parse(report.ToJson());
        Assert.Equal("resumeTaskCompleted",root.RootElement.GetProperty("stage").GetString());
        foreach(var key in new[]{"analysisCollectedAtUtc","hardware","collectorStatus","diagnostics","measurements","actions","syntheticDemo","systemObservation"})
            Assert.Equal(JsonValueKind.Null,root.RootElement.GetProperty(key).ValueKind);
        Assert.Equal("alreadyAbsent",root.RootElement.GetProperty("resumeTasks").GetProperty("cleanup").GetProperty("outcome").GetString());
        Assert.DoesNotContain("PRIVATE_SYNTHETIC",report.ToJson());
        Assert.True(DevShareReportFile.Prepare(report).IsReady);
        Assert.DoesNotContain("resumeTasks\"",Report(false,DevShareStage.ResumeTaskCompleted).ToJson());
        Assert.DoesNotContain("resumeTasks\"",Report(true,DevShareStage.Startup).ToJson());
        Assert.DoesNotContain("resumeTasks\"",Report(true,DevShareStage.ResumeTaskCompleted,DevShareSections.None).ToJson());
        Assert.DoesNotContain("resumeTasks\"",Report(true,DevShareStage.ActionCompleted).ToJson());
        Assert.Contains("resumeTasks\"",Report(true,DevShareStage.ActionCompleted,includeApply:true).ToJson());
        Assert.Contains("resumeTasks\"",Report(true,DevShareStage.RollbackCompleted,includeRollback:true).ToJson());
    }

    [Fact]
    public void IntentionalRegistrationHardOffAppearsOnlyAsCurrentUnconfirmedInputInDevAction()
    {
        var owner = new TuneSession();
        var scope = DevShareResumeTasks.Begin(owner);
        owner.ResumeTaskScheduleReceipt = new(ResumeTaskOperation.Schedule,
            ResumeTaskOutcome.RegistrationUnconfirmed, ResumeTaskPhase.Input);
        var receipt = Assert.IsType<DevShareResumeTasks>(scope.Complete(owner));
        var now = new DateTimeOffset(2031, 2, 1, 0, 0, 0, TimeSpan.Zero);
        DevShareBuildIdentity Identity(bool dev)
        {
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("resume-gate"+Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.Run);
            assembly.SetCustomAttribute(new CustomAttributeBuilder(typeof(AssemblyMetadataAttribute).GetConstructor([typeof(string),typeof(string)])!,
                ["OptiDevBuild",dev?"true":"false"]));
            return DevShareBuildIdentity.FromAssembly(assembly);
        }
        var actual = new ApplyReport { SessionId = "PRIVATE_SYNTHETIC_SESSION", RebootRequired = true };
        DevShareReport Build(bool dev, DevShareStage stage) => DevShareReport.Build(null, Identity(dev), now,
            stage:stage, applyReport:actual, resumeTasks:receipt);
        var json = Build(true, DevShareStage.ActionCompleted).ToJson();
        using var root = JsonDocument.Parse(json);
        var section = root.RootElement.GetProperty("resumeTasks");
        var row = section.GetProperty("schedule");
        Assert.Equal("registrationUnconfirmed", row.GetProperty("outcome").GetString());
        Assert.Equal("input", row.GetProperty("phase").GetString());
        Assert.Equal("schedule", row.GetProperty("operation").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("nativeCode").ValueKind);
        Assert.Equal("none", row.GetProperty("mismatch").GetString());
        Assert.Equal(JsonValueKind.Null, section.GetProperty("cleanup").ValueKind);
        Assert.DoesNotContain("PRIVATE_SYNTHETIC_SESSION", json);
        Assert.DoesNotContain("resumeTasks", Build(false, DevShareStage.ActionCompleted).ToJson());
        Assert.DoesNotContain("resumeTasks", Build(true, DevShareStage.Startup).ToJson());
    }

    [Fact]
    public void CaptureOnlyChangedReceiptsAndNeverCopyOwnerOrOtherSessionContents()
    {
        var owner = new TuneSession
        {
            Id = "OWNER_PRIVATE_FIXTURE", Notes = ["PRIVATE_NOTE_FIXTURE", @"C:\synthetic\private-path.exe"],
            Profile = new() { Label = "PRIVATE_DEVICE_FIXTURE" },
            ResumeTaskScheduleReceipt = Scheduled,
        };
        var scope = DevShareResumeTasks.Begin(owner);
        owner.ResumeTaskCleanupReceipt = new(ResumeTaskOperation.Cancel, ResumeTaskOutcome.Removed,
            ResumeTaskPhase.Readback, Missing);
        var snapshot = Assert.IsType<DevShareResumeTasks>(scope.Complete(owner));
        Assert.Null(snapshot.Schedule); // prior schedule is not an output of the cleanup operation
        var cleanup = Assert.IsType<DevShareResumeTasks.Row>(snapshot.Cleanup);
        Assert.Equal(ResumeTaskOutcome.Removed, cleanup.Outcome);
        Assert.Equal(Missing, cleanup.NativeCode);
        Assert.Null(scope.Complete(owner)); // one publication only

        // Eager immutable copy, no later observation of mutated session or fields.
        owner.ResumeTaskCleanupReceipt = null;
        owner.Id = "OTHER_PRIVATE_FIXTURE";
        var json = JsonSerializer.Serialize(snapshot, JsonOptions);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(new[] { "cleanup", "schedule" }, doc.RootElement.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("schedule").ValueKind);
        var row = doc.RootElement.GetProperty("cleanup");
        Assert.Equal(new[] { "mismatch", "nativeCode", "operation", "outcome", "phase" },
            row.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("cancel", row.GetProperty("operation").GetString());
        Assert.Equal("removed", row.GetProperty("outcome").GetString());
        Assert.Equal("readback", row.GetProperty("phase").GetString());
        Assert.Equal(Missing, row.GetProperty("nativeCode").GetInt32());
        Assert.Equal("none", row.GetProperty("mismatch").GetString());
        Assert.DoesNotContain("PRIVATE", json);
        Assert.DoesNotContain("synthetic", json);
    }

    [Fact]
    public void BothNewReceiptsRemainIndependentEvenIfOneOperationWasUncertain()
    {
        var owner = new TuneSession();
        var scope = DevShareResumeTasks.Begin(owner);
        owner.ResumeTaskScheduleReceipt = new(ResumeTaskOperation.Schedule, ResumeTaskOutcome.RegistrationUnconfirmed,
            ResumeTaskPhase.Readback, Missing);
        owner.ResumeTaskCleanupReceipt = new(ResumeTaskOperation.Cancel, ResumeTaskOutcome.IdentityMismatch,
            ResumeTaskPhase.Definition, Mismatch: ResumeTaskMismatch.Action);
        var snapshot = Assert.IsType<DevShareResumeTasks>(scope.Complete(owner));
        Assert.Equal(ResumeTaskOutcome.RegistrationUnconfirmed, snapshot.Schedule!.Outcome);
        Assert.Equal(ResumeTaskOutcome.IdentityMismatch, snapshot.Cleanup!.Outcome);
        Assert.Equal(ResumeTaskMismatch.Action, snapshot.Cleanup.Mismatch);
        Assert.DoesNotContain("scheduled", JsonSerializer.Serialize(snapshot, JsonOptions));
    }

    [Fact]
    public void SameValueNewReceiptIsAllowedButUnchangedPriorAndResetAreNotNewEvidence()
    {
        var owner = new TuneSession { ResumeTaskScheduleReceipt = Scheduled };
        Assert.Null(DevShareResumeTasks.Begin(owner).Complete(owner));
        var cleared = DevShareResumeTasks.Begin(owner);
        owner.ResumeTaskScheduleReceipt = null;
        Assert.Null(cleared.Complete(owner));
        owner.ResumeTaskScheduleReceipt = Scheduled;
        var repeated = DevShareResumeTasks.Begin(owner);
        owner.ResumeTaskScheduleReceipt = Scheduled with { }; // same tuple, fresh actual operation receipt
        var snapshot = Assert.IsType<DevShareResumeTasks>(repeated.Complete(owner));
        Assert.Equal(ResumeTaskOutcome.Scheduled, snapshot.Schedule!.Outcome);
        Assert.Null(snapshot.Cleanup);
    }

    [Theory]
    [InlineData("different")]
    [InlineData("reload-same-id")]
    [InlineData("id-edited")]
    [InlineData("created-edited")]
    [InlineData("null")]
    public void DifferentOrChangedOwnerNeverProducesAReportSection(string change)
    {
        var owner = new TuneSession();
        var scope = DevShareResumeTasks.Begin(owner);
        owner.ResumeTaskScheduleReceipt = Scheduled;
        TuneSession? completed = owner;
        switch (change)
        {
            case "different":
                completed = new() { ResumeTaskScheduleReceipt = Scheduled };
                break;
            case "reload-same-id":
                completed = new() { Id = owner.Id, CreatedAt = owner.CreatedAt, ResumeTaskScheduleReceipt = Scheduled };
                break;
            case "id-edited":
                owner.Id = "changed";
                break;
            case "created-edited":
                owner.CreatedAt = owner.CreatedAt.AddSeconds(1);
                break;
            case "null": completed = null; break;
        }
        Assert.Null(scope.Complete(completed));
        Assert.Null(scope.Complete(owner));
    }

    public static IEnumerable<object[]> ValidReceipts()
    {
        yield return [new ResumeTaskReceipt(ResumeTaskOperation.Schedule, ResumeTaskOutcome.NotRequested, ResumeTaskPhase.Input)];
        yield return [Scheduled];
        yield return [new ResumeTaskReceipt(ResumeTaskOperation.Schedule, ResumeTaskOutcome.AlreadyPresent, ResumeTaskPhase.Lookup)];
        yield return [new ResumeTaskReceipt(ResumeTaskOperation.Schedule, ResumeTaskOutcome.AlreadyPresent, ResumeTaskPhase.Register, AlreadyExists)];
        yield return [new ResumeTaskReceipt(ResumeTaskOperation.Schedule, ResumeTaskOutcome.RegistrationUnconfirmed, ResumeTaskPhase.Input)];
        yield return [new ResumeTaskReceipt(ResumeTaskOperation.Schedule, ResumeTaskOutcome.RegistrationUnconfirmed, ResumeTaskPhase.Readback, Missing)];
        yield return [new ResumeTaskReceipt(ResumeTaskOperation.Schedule, ResumeTaskOutcome.PendingStateMismatch, ResumeTaskPhase.Input)];
        yield return [new ResumeTaskReceipt(ResumeTaskOperation.Cancel, ResumeTaskOutcome.AlreadyAbsent, ResumeTaskPhase.Lookup, Missing)];
        yield return [new ResumeTaskReceipt(ResumeTaskOperation.Cancel, ResumeTaskOutcome.AlreadyAbsent, ResumeTaskPhase.Readback, Missing)];
        yield return [new ResumeTaskReceipt(ResumeTaskOperation.Cancel, ResumeTaskOutcome.Removed, ResumeTaskPhase.Readback, Missing)];
        yield return [new ResumeTaskReceipt(ResumeTaskOperation.Cancel, ResumeTaskOutcome.DeletionUnconfirmed, ResumeTaskPhase.Readback)];
        foreach (var op in new[] { ResumeTaskOperation.Schedule, ResumeTaskOperation.Cancel })
        {
            yield return [new ResumeTaskReceipt(op, ResumeTaskOutcome.PermissionDenied, ResumeTaskPhase.Connection, Denied)];
            yield return [new ResumeTaskReceipt(op, ResumeTaskOutcome.Unknown, ResumeTaskPhase.Input)];
            yield return [new ResumeTaskReceipt(op, ResumeTaskOutcome.Unknown, ResumeTaskPhase.NativeCall, int.MinValue)];
            yield return [new ResumeTaskReceipt(op, ResumeTaskOutcome.TimedOut, ResumeTaskPhase.NativeCall)];
            yield return [new ResumeTaskReceipt(op, ResumeTaskOutcome.Busy, ResumeTaskPhase.NativeCall)];
            foreach (var mismatch in new[] { ResumeTaskMismatch.Path, ResumeTaskMismatch.Xml, ResumeTaskMismatch.Registration,
                ResumeTaskMismatch.Principal, ResumeTaskMismatch.Action, ResumeTaskMismatch.Trigger, ResumeTaskMismatch.Settings, ResumeTaskMismatch.Changed })
                yield return [new ResumeTaskReceipt(op, ResumeTaskOutcome.IdentityMismatch, ResumeTaskPhase.Definition, Mismatch: mismatch)];
        }
    }

    [Theory]
    [MemberData(nameof(ValidReceipts))]
    public void ExactClosedSchedulerReceiptKindsProjectWithoutChangingTheirMeaning(ResumeTaskReceipt receipt)
    {
        var owner = new TuneSession();
        var scope = DevShareResumeTasks.Begin(owner);
        if (receipt.Operation == ResumeTaskOperation.Schedule) owner.ResumeTaskScheduleReceipt = receipt;
        else owner.ResumeTaskCleanupReceipt = receipt;
        var summary = Assert.IsType<DevShareResumeTasks>(scope.Complete(owner));
        var row = receipt.Operation == ResumeTaskOperation.Schedule ? summary.Schedule : summary.Cleanup;
        Assert.Equal(receipt.Operation, row!.Operation);
        Assert.Equal(receipt.Outcome, row.Outcome);
        Assert.Equal(receipt.Phase, row.Phase);
        Assert.Equal(receipt.NativeCode, row.NativeCode);
        Assert.Equal(receipt.Mismatch, row.Mismatch);
    }

    public static IEnumerable<object[]> InvalidReceipts()
    {
        yield return [true, new ResumeTaskReceipt(ResumeTaskOperation.Inspect, ResumeTaskOutcome.Scheduled, ResumeTaskPhase.Lookup)];
        yield return [true, new ResumeTaskReceipt(ResumeTaskOperation.Cancel, ResumeTaskOutcome.Removed, ResumeTaskPhase.Readback)];
        yield return [false, Scheduled];
        yield return [true, Scheduled with { Operation = (ResumeTaskOperation)99 }];
        yield return [true, Scheduled with { Outcome = (ResumeTaskOutcome)99 }];
        yield return [true, Scheduled with { Phase = (ResumeTaskPhase)99 }];
        yield return [true, Scheduled with { Mismatch = (ResumeTaskMismatch)99 }];
        yield return [true, Scheduled with { Phase = ResumeTaskPhase.Register }];
        yield return [true, Scheduled with { NativeCode = Denied }];
        yield return [true, Scheduled with { Mismatch = ResumeTaskMismatch.Action }];
        yield return [true, Scheduled with { Outcome = ResumeTaskOutcome.Absent }];
        yield return [true, Scheduled with { Outcome = ResumeTaskOutcome.Disabled }];
        yield return [true, Scheduled with { Outcome = ResumeTaskOutcome.Removed }];
        yield return [true, Scheduled with { Outcome = ResumeTaskOutcome.DeletionUnconfirmed }];
        yield return [true, Scheduled with { Outcome = ResumeTaskOutcome.IdentityMismatch }];
        yield return [true, Scheduled with { Outcome = ResumeTaskOutcome.IdentityMismatch, Mismatch = ResumeTaskMismatch.Path }];
        yield return [true, Scheduled with { Outcome = ResumeTaskOutcome.IdentityMismatch, Mismatch = ResumeTaskMismatch.Changed, Phase = ResumeTaskPhase.Delete }];
        yield return [true, Scheduled with { Outcome = ResumeTaskOutcome.Unknown, NativeCode = int.MaxValue }];
        yield return [true, Scheduled with { Outcome = ResumeTaskOutcome.Unknown, NativeCode = 0 }];
        yield return [true, Scheduled with { Outcome = ResumeTaskOutcome.RegistrationUnconfirmed, NativeCode = Denied }];
        yield return [true, new ResumeTaskReceipt(ResumeTaskOperation.Schedule, ResumeTaskOutcome.RegistrationUnconfirmed, ResumeTaskPhase.Input, Denied)];
        yield return [true, new ResumeTaskReceipt(ResumeTaskOperation.Schedule, ResumeTaskOutcome.RegistrationUnconfirmed, ResumeTaskPhase.Input, Mismatch: ResumeTaskMismatch.Changed)];
        yield return [true, new ResumeTaskReceipt(ResumeTaskOperation.Schedule, ResumeTaskOutcome.RegistrationUnconfirmed, ResumeTaskPhase.Register)];
        yield return [false, new ResumeTaskReceipt(ResumeTaskOperation.Cancel, ResumeTaskOutcome.RegistrationUnconfirmed, ResumeTaskPhase.Input)];
        yield return [false, new ResumeTaskReceipt(ResumeTaskOperation.Cancel, ResumeTaskOutcome.AlreadyAbsent, ResumeTaskPhase.Register)];
        yield return [false, new ResumeTaskReceipt(ResumeTaskOperation.Cancel, ResumeTaskOutcome.Removed, ResumeTaskPhase.Delete)];
        yield return [false, new ResumeTaskReceipt(ResumeTaskOperation.Cancel, ResumeTaskOutcome.RegistrationUnconfirmed, ResumeTaskPhase.Readback)];
        yield return [false, new ResumeTaskReceipt(ResumeTaskOperation.Cancel, ResumeTaskOutcome.Removed, ResumeTaskPhase.Readback, Denied)];
        yield return [false, new ResumeTaskReceipt(ResumeTaskOperation.Cancel, ResumeTaskOutcome.TimedOut, ResumeTaskPhase.Delete)];
        yield return [false, new ResumeTaskReceipt(ResumeTaskOperation.Cancel, ResumeTaskOutcome.PendingStateMismatch, ResumeTaskPhase.Input, Denied)];
    }

    [Theory]
    [MemberData(nameof(InvalidReceipts))]
    public void ForgedMalformedOrContradictoryRowIsOmittedRatherThanReportedAsSuccess(bool schedule, ResumeTaskReceipt receipt)
    {
        var owner = new TuneSession();
        var scope = DevShareResumeTasks.Begin(owner);
        if (schedule) owner.ResumeTaskScheduleReceipt = receipt;
        else owner.ResumeTaskCleanupReceipt = receipt;
        Assert.Null(scope.Complete(owner));
    }

    [Fact]
    public void InvalidOneRowDoesNotInventOrEraseASeparateValidFailure()
    {
        var owner = new TuneSession();
        var scope = DevShareResumeTasks.Begin(owner);
        owner.ResumeTaskScheduleReceipt = Scheduled with { Phase = ResumeTaskPhase.Register };
        owner.ResumeTaskCleanupReceipt = new(ResumeTaskOperation.Cancel, ResumeTaskOutcome.PermissionDenied,
            ResumeTaskPhase.Connection, Denied);
        var summary = Assert.IsType<DevShareResumeTasks>(scope.Complete(owner));
        Assert.Null(summary.Schedule);
        Assert.Equal(ResumeTaskOutcome.PermissionDenied, summary.Cleanup!.Outcome);
    }
}
