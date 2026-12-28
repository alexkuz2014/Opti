using System.Text.Json;
using Opti.Native;
using Opti.Workflow.Adaptive;
using Opti.Workflow.Adaptive.EcoQos;
using Opti.Workflow.Game;
using Xunit.Abstractions;

namespace Opti.Tests;

public sealed class EcoQosTrialLeasePortTests(ITestOutputHelper output)
{
    private sealed class Fixture : IDisposable
    {
        internal readonly EcoQosSyntheticTargetSource Source = new();
        internal readonly EcoQosSyntheticClock Clock = new();
        internal readonly EcoQosMemoryJournalFixture Disk = new();
        internal readonly EcoQosLeaseJournal Journal;
        internal readonly BackgroundActionGate Gate = new();
        internal readonly EcoQosTrialLeasePort Port;
        internal Fixture(IEcoQosJournalDirectory? disk = null)
        {
            Journal = new(disk ?? Disk); Port = new(Source, Journal, Gate, Clock);
        }
        internal EcoQosLeaseConsent Consent(TimeSpan? duration = null) => Assert.IsType<EcoQosLeaseConsent>(Port.Authorize(
            Assert.IsType<EcoQosLeaseReview>(Port.Review(Source.Target, duration ?? TimeSpan.FromSeconds(30))), true));
        internal async Task<EcoQosLeaseHandle> Start()
        {
            var start = await Port.ClaimAndApplyAsync(Consent());
            Assert.Equal(EcoQosLeaseOutcome.Active, start.Receipt.Outcome); Assert.True(start.Receipt.CanContinue);
            Assert.True(start.Receipt.IntentDurable); Assert.True(start.Receipt.AppliedReadbackConfirmed); Assert.True(start.Receipt.AppliedReceiptDurable);
            Assert.False(start.Receipt.IsNativeEvidence); Assert.False(start.Receipt.CanActivateProduct); Assert.False(start.Receipt.CanClaimPerformanceEffect);
            return Assert.IsType<EcoQosLeaseHandle>(start.Lease);
        }
        internal void NoActiveWrite() { Assert.Equal(0, Source.ApplyCalls); Assert.Equal(0, Source.RestoreCalls); }
        public void Dispose() => Port.Dispose();
    }

    [Fact]
    public async Task BeforeWriteAndBeforeRestoreReceiptsMustBeDurable_ExactSingleUseAndVerifiedRetirement()
    {
        using var f = new Fixture();
        f.Source.BeforeApply = () => Assert.Equal(EcoQosJournalPhase.Intent, f.Journal.Read().Latest!.Phase);
        f.Source.BeforeRestore = () => Assert.Equal(EcoQosJournalPhase.RestoreIntent, f.Journal.Read().Latest!.Phase);
        var handle = await f.Start();
        Assert.True(f.Gate.IsHeld); Assert.Equal(EcoQosPowerTuple.Applied, f.Source.Policy); Assert.Equal(1, f.Source.ApplyCalls);
        var active = await f.Port.PollAsync(handle, GameReserveRecoveryTrigger.ActiveForeground);
        Assert.True(active.CanContinue);
        var result = await f.Port.RestoreAsync(handle, GameReserveRecoveryTrigger.Stop);
        Assert.True(result.Restored); Assert.True(result.RestoreReadbackConfirmed); Assert.True(result.JournalRetired); Assert.False(result.PendingJournal);
        Assert.Equal(EcoQosPowerTuple.Original, f.Source.Policy); Assert.Null(f.Source.OwnedLease); Assert.False(f.Gate.IsHeld);
        Assert.Equal(1, f.Source.RestoreCalls); Assert.Equal(1, f.Source.Disposals);
        Assert.Equal(new[] { "Intent", "Applied", "RestoreIntent", "Retired" }, f.Disk.Events);
        Assert.Equal(EcoQosRetirement.Restored, f.Journal.Read().Latest!.Retirement);
        Assert.Equal(EcoQosLeaseOutcome.NotStarted, (await f.Port.RestoreAsync(handle, GameReserveRecoveryTrigger.Stop)).Outcome);
        await f.Port.ShutdownAsync(); Assert.Equal(1, f.Source.RestoreCalls);
        string safe = JsonSerializer.Serialize(result);
        Assert.DoesNotContain(f.Source.Target.ProcessId.ToString(), safe);
        Assert.DoesNotContain(f.Source.Owner.Owner.ToString(), safe);
        Assert.DoesNotContain(handle.Id.ToString(), safe);
        Assert.DoesNotContain("Window", safe); Assert.False(EcoQosTrialAvailability.ProductAvailable);
    }

    [Fact]
    public async Task RealOwnedLinuxFileJournalAndSyntheticTargetSameOrdering_NoNativeProcessAction()
    {
        if (!EcoQosOwnedLinuxJournalFixture.Supported) { output.WriteLine("OPTI_ECOQOS_LINUX_OWNED_FILE_FIXTURE_NOT_APPLICABLE"); return; }
        using var disk = EcoQosOwnedLinuxJournalFixture.Create(); using var f = new Fixture(disk);
        f.Source.BeforeApply = () => Assert.Equal(EcoQosJournalPhase.Intent, new EcoQosLeaseJournal(disk).Read().Latest!.Phase);
        f.Source.BeforeRestore = () => Assert.Equal(EcoQosJournalPhase.RestoreIntent, new EcoQosLeaseJournal(disk).Read().Latest!.Phase);
        var handle = await f.Start(); Assert.Equal(2, disk.ReadAll()!.Count);
        var result = await f.Port.RestoreAsync(handle, GameReserveRecoveryTrigger.Stop);
        Assert.True(result.Restored); Assert.Equal(4, disk.ReadAll()!.Count);
        Assert.Equal(EcoQosRetirement.Restored, new EcoQosLeaseJournal(disk).Read().Latest!.Retirement);
        output.WriteLine("OPTI_ECOQOS_OWNED_LINUX_FILE_SYNTHETIC_LIFECYCLE_POSITIVE");
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("expired-review")]
    [InlineData("expired-consent")]
    [InlineData("cancelled")]
    [InlineData("owner-change")]
    [InlineData("game-change")]
    [InlineData("focus-lost")]
    [InlineData("target-reused")]
    public async Task DeclinedStaleChangedOrCancelledConsentCannotWrite(string issue)
    {
        using var f = new Fixture();
        var review = Assert.IsType<EcoQosLeaseReview>(f.Port.Review(f.Source.Target, TimeSpan.FromSeconds(30)));
        if (issue == "expired-review") f.Clock.Advance(EcoQosTrialLeasePort.ReviewLifetime);
        var approval = f.Port.Authorize(review, issue != "decline");
        if (issue is "decline" or "expired-review") Assert.Null(approval);
        else
        {
            Assert.NotNull(approval);
            if (issue == "expired-consent") f.Clock.Advance(EcoQosTrialLeasePort.ConsentLifetime);
            if (issue == "owner-change") f.Source.Context = f.Source.Context with { Owner = f.Source.Owner with { Owner = Guid.NewGuid() } };
            if (issue == "game-change") f.Source.Context = f.Source.Context with { Game = f.Source.Game with { CreationToken = 99999 } };
            if (issue == "focus-lost") f.Source.Context = f.Source.Context with { ForegroundConfirmed = false };
            if (issue == "target-reused") f.Source.Target = f.Source.Target with { CreatedFileTime = 999999 };
            var start = await f.Port.ClaimAndApplyAsync(approval!, new CancellationToken(issue == "cancelled"));
            Assert.Null(start.Lease); Assert.False(start.Receipt.CanContinue);
        }
        f.NoActiveWrite(); Assert.Empty(f.Disk.ReadAll()!); Assert.False(f.Gate.IsHeld);
    }

    [Fact]
    public void UnsupportedScopeUnknownDutyOrDuplicateTargetHasNoReview()
    {
        using var f = new Fixture();
        Assert.Null(f.Port.Review(f.Source.Target, TimeSpan.FromSeconds(61)));
        Assert.Null(f.Port.Review(f.Source.Target, TimeSpan.Zero));
        Assert.Null(f.Port.Review(f.Source.Target with { App = (BackgroundFocusApp)999 }, TimeSpan.FromSeconds(30)));
        Assert.Null(f.Port.Review(f.Source.Target with { ProcessId = f.Source.Game.Pid }, TimeSpan.FromSeconds(30)));
        f.Source.DuplicateTargets = true; Assert.Null(f.Port.Review(f.Source.Target, TimeSpan.FromSeconds(30)));
        f.Source.DuplicateTargets = false; f.Source.SourceKind = EcoQosTrialSourceKind.Unavailable;
        Assert.Null(f.Port.Review(f.Source.Target, TimeSpan.FromSeconds(30)));
        f.NoActiveWrite(); Assert.Equal(0, f.Source.OpenCalls);
    }

    [Theory]
    [InlineData("foreign-original-policy")]
    [InlineData("unknown-policy")]
    [InlineData("foreground-optional-app")]
    [InlineData("unknown-background")]
    [InlineData("unknown-revision")]
    public async Task OriginalLiveStateMustBeExactSystemManagedAndBackground(string issue)
    {
        using var f = new Fixture(); var c = f.Consent();
        if (issue == "foreign-original-policy") f.Source.Policy = new EcoQosPowerTuple(1, 1, 0); // explicit other QoS is never changed
        if (issue == "unknown-policy") f.Source.Policy = null;
        if (issue == "foreground-optional-app") f.Source.Background = false;
        if (issue == "unknown-background") f.Source.Background = null;
        if (issue == "unknown-revision") f.Source.Revision = 0;
        Assert.Null((await f.Port.ClaimAndApplyAsync(c)).Lease); f.NoActiveWrite(); Assert.Empty(f.Disk.ReadAll()!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnconfirmedIntentNeverAllowsSetter(bool published)
    {
        var fault = published ? EcoQosFixturePublication.CommitThenUnconfirmed : EcoQosFixturePublication.RefuseBefore;
        using var f = new Fixture(); var approval = f.Consent();
        f.Disk.Publication = (_, phase) => phase == EcoQosJournalPhase.Intent ? fault : EcoQosFixturePublication.Accept;
        var result = await f.Port.ClaimAndApplyAsync(approval);
        Assert.Null(result.Lease); Assert.Equal(EcoQosLeaseOutcome.RecoveryRequired, result.Receipt.Outcome);
        f.NoActiveWrite(); Assert.Null(f.Port.Review(f.Source.Target, TimeSpan.FromSeconds(30)));
        Assert.Equal(fault == EcoQosFixturePublication.CommitThenUnconfirmed ? EcoQosJournalStatus.Pending : EcoQosJournalStatus.Available, f.Journal.Read().Status);
    }

    [Fact]
    public async Task CancellationBetweenDurableIntentAndSetterRetiresOnlyVerifiedOriginal()
    {
        using var f = new Fixture(); using var stop = new CancellationTokenSource(); var approval = f.Consent();
        f.Disk.OnPublished = (_, phase) => { if (phase == EcoQosJournalPhase.Intent) stop.Cancel(); };
        var result = await f.Port.ClaimAndApplyAsync(approval, stop.Token);
        Assert.Null(result.Lease); Assert.True(result.Receipt.JournalRetired); Assert.False(result.Receipt.PendingJournal);
        f.NoActiveWrite(); Assert.Equal(EcoQosRetirement.NoWriteOriginalVerified, f.Journal.Read().Latest!.Retirement);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("uncertain-write")]
    [InlineData("throw")]
    [InlineData("readback-missing")]
    [InlineData("same-value-external")]
    [InlineData("apply-race")]
    [InlineData("applied-receipt-failed")]
    [InlineData("applied-receipt-uncertain")]
    public async Task UnconfirmedApplyOrDurableAppliedReceiptRemainsPending_NoGuessedRestoreOrRetry(string issue)
    {
        using var f = new Fixture(); var approval = f.Consent();
        if (issue == "refused") f.Source.ApplyResult = EcoQosFixtureWrite.Refused;
        if (issue == "uncertain-write") f.Source.ApplyResult = EcoQosFixtureWrite.UnconfirmedAfterWrite;
        if (issue == "throw") f.Source.ApplyResult = EcoQosFixtureWrite.ThrowBefore;
        if (issue == "readback-missing") f.Source.AfterApply = () => f.Source.DenyRead = true;
        if (issue == "same-value-external") f.Source.AfterApply = () => f.Source.External(EcoQosPowerTuple.Applied);
        if (issue == "apply-race") f.Source.BeforeApply = () => f.Source.External(EcoQosPowerTuple.Applied);
        if (issue.StartsWith("applied-receipt", StringComparison.Ordinal)) f.Disk.Publication = (_, phase) => phase != EcoQosJournalPhase.Applied ? EcoQosFixturePublication.Accept :
            issue == "applied-receipt-uncertain" ? EcoQosFixturePublication.CommitThenUnconfirmed : EcoQosFixturePublication.RefuseBefore;
        var start = await f.Port.ClaimAndApplyAsync(approval);
        Assert.Null(start.Lease); Assert.Equal(EcoQosLeaseOutcome.RecoveryRequired, start.Receipt.Outcome); Assert.True(start.Receipt.PendingJournal);
        Assert.Equal(1, f.Source.ApplyCalls); Assert.Equal(0, f.Source.RestoreCalls); Assert.False(start.Receipt.AppliedReceiptDurable);
        Assert.Null(f.Port.Review(f.Source.Target, TimeSpan.FromSeconds(1)));
        Assert.Null((await f.Port.ClaimAndApplyAsync(approval)).Lease);
        await f.Port.ShutdownAsync(); Assert.Equal(0, f.Source.RestoreCalls); Assert.False(f.Gate.IsHeld);
        var restarted = new EcoQosTrialLeasePort(f.Source, new EcoQosLeaseJournal(f.Disk), f.Gate, f.Clock);
        int opened = f.Source.OpenCalls, reads = f.Source.ContextReads;
        var pending = restarted.ReviewStartup();
        Assert.Equal(EcoQosLeaseOutcome.RecoveryRequired, pending.Outcome); Assert.True(pending.PendingJournal);
        Assert.Equal(opened, f.Source.OpenCalls); Assert.Equal(reads, f.Source.ContextReads);
        Assert.Null(restarted.Review(f.Source.Target, TimeSpan.FromSeconds(1))); Assert.Equal(1, f.Source.ApplyCalls);
        restarted.Dispose(); Assert.Equal(0, f.Source.RestoreCalls);
    }

    [Theory]
    [InlineData("focus")]
    [InlineData("optional-app-foreground")]
    [InlineData("game-exit")]
    [InlineData("pause")]
    [InlineData("stop")]
    [InlineData("deadline")]
    [InlineData("clock-backward")]
    [InlineData("cancel")]
    [InlineData("shutdown")]
    public async Task EndTriggerRestoresOnlySameOwnedAppliedTupleOnce(string trigger)
    {
        using var f = new Fixture(); var handle = await f.Start();
        EcoQosLeaseReceipt result;
        if (trigger == "focus") f.Source.Context = f.Source.Context with { ForegroundConfirmed = false };
        if (trigger == "optional-app-foreground") f.Source.Background = false;
        if (trigger == "game-exit") f.Source.Context = f.Source.Context with { Game = null, ForegroundConfirmed = false };
        if (trigger == "deadline") f.Clock.Advance(TimeSpan.FromSeconds(30));
        if (trigger == "clock-backward") f.Clock.Utc -= TimeSpan.FromSeconds(1);
        if (trigger == "shutdown") result = await f.Port.ShutdownAsync();
        else if (trigger == "pause") result = await f.Port.PollAsync(handle, GameReserveRecoveryTrigger.Pause);
        else if (trigger == "stop") result = await f.Port.RestoreAsync(handle, GameReserveRecoveryTrigger.Stop);
        else result = await f.Port.PollAsync(handle, GameReserveRecoveryTrigger.ActiveForeground, new CancellationToken(trigger == "cancel"));
        Assert.True(result.Restored); Assert.Equal(1, f.Source.ApplyCalls); Assert.Equal(1, f.Source.RestoreCalls);
        Assert.False(f.Gate.IsHeld); Assert.Equal(EcoQosPowerTuple.Original, f.Source.Policy); Assert.Equal(EcoQosJournalStatus.Available, f.Journal.Read().Status);
        await f.Port.ShutdownAsync(); Assert.Equal(1, f.Source.RestoreCalls);
    }

    [Theory]
    [InlineData("same-value-external")]
    [InlineData("other-policy")]
    [InlineData("pid-reuse")]
    [InlineData("owner-drift")]
    [InlineData("session-drift")]
    [InlineData("boot-drift")]
    [InlineData("unreadable")]
    public async Task ExternalUnknownOrReusedLifetimeIsNeverOverwrittenOrRetiredAsRestored(string issue)
    {
        using var f = new Fixture(); var handle = await f.Start();
        if (issue == "same-value-external") f.Source.External(EcoQosPowerTuple.Applied, f.Source.OwnedLease); // revision changed even if value and token look same
        if (issue == "other-policy") f.Source.External(new EcoQosPowerTuple(1, 1, 0));
        if (issue == "pid-reuse") f.Source.Target = f.Source.Target with { CreatedFileTime = 333333 };
        if (issue == "owner-drift") f.Source.Context = f.Source.Context with { Owner = f.Source.Owner with { Owner = Guid.NewGuid() } };
        if (issue == "session-drift") f.Source.Context = f.Source.Context with { Owner = f.Source.Owner with { ControllerSession = Guid.NewGuid() } };
        if (issue == "boot-drift") f.Source.Context = f.Source.Context with { Owner = f.Source.Owner with { Boot = Guid.NewGuid() } };
        if (issue == "unreadable") f.Source.DenyRead = true;
        var result = await f.Port.RestoreAsync(handle, GameReserveRecoveryTrigger.Stop);
        Assert.Equal(EcoQosLeaseOutcome.RecoveryRequired, result.Outcome); Assert.True(result.PendingJournal); Assert.False(result.JournalRetired);
        Assert.Equal(0, f.Source.RestoreCalls); Assert.Equal(EcoQosJournalPhase.Applied, f.Journal.Read().Latest!.Phase);
        await f.Port.ShutdownAsync(); Assert.Equal(0, f.Source.RestoreCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerifiedOriginalOrOriginalLifetimeExitRetiresWithoutNewWrite(bool exited)
    {
        using var f = new Fixture(); var handle = await f.Start();
        if (exited) f.Source.Exited = true; else f.Source.External(EcoQosPowerTuple.Original);
        var receipt = await f.Port.PollAsync(handle, GameReserveRecoveryTrigger.ActiveForeground);
        Assert.Equal(exited ? EcoQosLeaseOutcome.ProcessExited : EcoQosLeaseOutcome.OriginalObserved, receipt.Outcome);
        Assert.True(receipt.JournalRetired); Assert.False(receipt.Restored); Assert.Equal(0, f.Source.RestoreCalls); Assert.False(f.Gate.IsHeld);
    }

    [Theory]
    [InlineData("restore-intent-failed")]
    [InlineData("restore-intent-uncertain")]
    [InlineData("restore-refused")]
    [InlineData("restore-uncertain")]
    [InlineData("restore-throw")]
    [InlineData("restore-readback-missing")]
    [InlineData("restore-race")]
    [InlineData("retirement-failed")]
    public async Task RestoreRequiresDurableIntentExactConditionalStateAndVerifiedRetirement_NoSecondSetter(string issue)
    {
        using var f = new Fixture(); var handle = await f.Start();
        if (issue.StartsWith("restore-intent", StringComparison.Ordinal)) f.Disk.Publication = (_, phase) => phase != EcoQosJournalPhase.RestoreIntent ? EcoQosFixturePublication.Accept :
            issue == "restore-intent-uncertain" ? EcoQosFixturePublication.CommitThenUnconfirmed : EcoQosFixturePublication.RefuseBefore;
        if (issue == "restore-refused") f.Source.RestoreResult = EcoQosFixtureWrite.Refused;
        if (issue == "restore-uncertain") f.Source.RestoreResult = EcoQosFixtureWrite.UnconfirmedAfterWrite;
        if (issue == "restore-throw") f.Source.RestoreResult = EcoQosFixtureWrite.ThrowBefore;
        if (issue == "restore-readback-missing") f.Source.AfterRestore = () => f.Source.DenyRead = true;
        if (issue == "restore-race") f.Source.BeforeRestore = () => f.Source.External(EcoQosPowerTuple.Applied);
        if (issue == "retirement-failed") f.Disk.Publication = (_, phase) => phase == EcoQosJournalPhase.Retired ? EcoQosFixturePublication.RefuseBefore : EcoQosFixturePublication.Accept;
        var receipt = await f.Port.RestoreAsync(handle, GameReserveRecoveryTrigger.Stop);
        Assert.Equal(EcoQosLeaseOutcome.RecoveryRequired, receipt.Outcome); Assert.True(receipt.PendingJournal); Assert.False(receipt.Restored);
        int calls = f.Source.RestoreCalls;
        Assert.Equal(issue.StartsWith("restore-intent", StringComparison.Ordinal) ? 0 : 1, calls);
        f.Source.DenyRead = false;
        await f.Port.RestoreAsync(handle, GameReserveRecoveryTrigger.Stop); await f.Port.ShutdownAsync();
        Assert.Equal(calls, f.Source.RestoreCalls); Assert.False(f.Gate.IsHeld);
        var startup = new EcoQosTrialLeasePort(f.Source, new(f.Disk), f.Gate, f.Clock).ReviewStartup();
        Assert.Equal(EcoQosLeaseOutcome.RecoveryRequired, startup.Outcome);
        Assert.True(startup.PendingJournal); Assert.Equal(calls, f.Source.RestoreCalls);
    }

    [Fact]
    public async Task CancellationAfterAcceptedAndDurableAppliedStillRestoresWithIndependentCleanup()
    {
        using var f = new Fixture(); using var stopping = new CancellationTokenSource(); var approval = f.Consent();
        f.Source.AfterApply = () => stopping.Cancel();
        var start = await f.Port.ClaimAndApplyAsync(approval, stopping.Token);
        Assert.Null(start.Lease); Assert.True(start.Receipt.Restored); Assert.Equal(1, f.Source.ApplyCalls); Assert.Equal(1, f.Source.RestoreCalls);
        Assert.False(f.Gate.IsHeld);
    }

    [Fact]
    public async Task DifferentHandleAndCompetingGateCannotTouchOwnedLease()
    {
        using var f = new Fixture(); var consent = f.Consent(); using var busy = f.Gate.TryAcquire();
        Assert.NotNull(busy); Assert.Equal(EcoQosLeaseReason.Busy, (await f.Port.ClaimAndApplyAsync(consent)).Receipt.Reason);
        f.NoActiveWrite(); busy!.Dispose();
        var handle = await f.Start();
        var wrong = new EcoQosLeaseHandle(handle.Id, handle.DeadlineUtc); // same values is not the held opaque object
        Assert.Equal(EcoQosLeaseOutcome.NotStarted, (await f.Port.RestoreAsync(wrong, GameReserveRecoveryTrigger.Stop)).Outcome);
        Assert.Equal(0, f.Source.RestoreCalls); Assert.True((await f.Port.RestoreAsync(handle, GameReserveRecoveryTrigger.Stop)).Restored);
    }
}
