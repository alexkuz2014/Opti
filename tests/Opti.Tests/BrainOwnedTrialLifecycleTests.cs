using System.Text.Json;
using Opti.Measure.Stats;
using Opti.Native;
using Opti.Workflow.Adaptive;
using Opti.Workflow.Adaptive.EcoQos;
using Opti.Workflow.Game;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;
using Xunit.Abstractions;

namespace Opti.Tests;

/// <summary>Composition tests for the actual coordinator, durable lease and binary journal.
/// Ordinary cases supply invented target/counter values, with one owned Linux file fixture.
/// The separately gated hosted Windows case uses one inert held child and physical byte witness,
/// but keeps all workload/effect evidence synthetic. Neither case establishes production custody.
/// </summary>
public sealed class BrainOwnedTrialLifecycleTests(ITestOutputHelper output)
{
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ReadWindow = TimeSpan.FromSeconds(8);
    private const AdaptiveProtectedWorkload Protected = AdaptiveProtectedWorkload.ActiveBrowser |
        AdaptiveProtectedWorkload.RemoteControl | AdaptiveProtectedWorkload.AudioPlayback |
        AdaptiveProtectedWorkload.Recording | AdaptiveProtectedWorkload.Streaming | AdaptiveProtectedWorkload.ActiveDownloads;

    // Deterministic one-shot WaitAsync timer. Never run a real monitoring window or sleep for 12 seconds.
    private sealed class TrialClock : TimeProvider
    {
        private static readonly DateTimeOffset Epoch = new(2031, 5, 6, 8, 0, 0, TimeSpan.Zero);
        private readonly object _sync = new();
        private readonly List<OneShot> _timers = [];
        private long _tick = TimeSpan.FromMinutes(10).Ticks;
        internal readonly TaskCompletionSource TimerArmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() { lock (_sync) return _tick; }
        public override DateTimeOffset GetUtcNow() => Epoch.AddTicks(GetTimestamp());
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new OneShot(this, callback, state);
            lock (_sync) { _timers.Add(timer); timer.Change(dueTime, period); }
            TimerArmed.TrySetResult();
            return timer;
        }
        internal void Advance(TimeSpan by)
        {
            OneShot[] due;
            lock (_sync)
            {
                _tick = checked(_tick + by.Ticks);
                due = _timers.Where(t => t.Due is long at && at <= _tick && !t.Disposed).ToArray();
                foreach (var t in due) t.Due = null;
            }
            foreach (var t in due) t.Fire();
        }
        private sealed class OneShot(TrialClock owner, TimerCallback callback, object? state) : ITimer
        {
            internal long? Due;
            internal bool Disposed;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (period != Timeout.InfiniteTimeSpan) throw new InvalidOperationException("Only one-shot fixture deadlines are supported.");
                lock (owner._sync)
                {
                    if (Disposed) return false;
                    Due = dueTime == Timeout.InfiniteTimeSpan ? null : checked(owner._tick + dueTime.Ticks);
                    return true;
                }
            }
            internal void Fire()
            {
                lock (owner._sync) { if (Disposed) return; }
                callback(state);
            }
            public void Dispose() { lock (owner._sync) { Disposed = true; Due = null; owner._timers.Remove(this); } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class RecordingDirectory(IEcoQosJournalDirectory inner, List<string> timeline) : IEcoQosJournalDirectory
    {
        public EcoQosJournalCustody Custody => inner.Custody;
        public IReadOnlyList<EcoQosStoredRecord>? ReadAll() => inner.ReadAll();
        public bool TryPublish(int slot, EcoQosJournalPhase phase, ReadOnlyMemory<byte> record)
        {
            bool confirmed = inner.TryPublish(slot, phase, record);
            if (confirmed) timeline.Add(phase.ToString());
            return confirmed;
        }
    }

    // Observes the actual binary journal at the exact held target seam. It never acquires another
    // process or substitutes a policy value; every native action remains in the reviewed adapter.
    private sealed class JournalAuditedSource(IEcoQosTrialSource inner, EcoQosLeaseJournal journal,
        List<string> timeline) : IEcoQosTrialSource
    {
        public EcoQosTrialSourceKind Kind => inner.Kind;
        public EcoQosTrialContext? ReadContext() => inner.ReadContext();
        public IReadOnlyList<BackgroundFocusProcess>? ReviewTargets() => inner.ReviewTargets();
        public IEcoQosLeaseTarget? OpenExact(BackgroundFocusProcess expected) => inner.OpenExact(expected) is { } held
            ? new AuditedTarget(held, journal, timeline) : null;

        private sealed class AuditedTarget(IEcoQosLeaseTarget held, EcoQosLeaseJournal journal,
            List<string> timeline) : IEcoQosLeaseTarget
        {
            public BackgroundFocusProcess Identity => held.Identity;
            public EcoQosTargetObservation? Read() => held.Read();
            private void Verify(EcoQosTargetObservation expected, Guid lease, EcoQosJournalPhase phase)
            {
                var pending = journal.Read();
                Assert.Equal(EcoQosJournalStatus.Pending, pending.Status);
                var record = Assert.IsType<EcoQosJournalRecord>(pending.Latest);
                Assert.Equal(phase, record.Phase);
                // No identifying values in assertion diagnostics, even on a failed hosted proof.
                Assert.True(record.Intent.Lease == lease && record.Intent.Target == EcoQosDurableTarget.From(Identity) &&
                    expected.Identity == Identity && record.Intent.Owner == expected.Owner && held.Read() == expected,
                    "The independently read held target and exact durable phase must agree before the sole setter.");
            }
            public BackgroundFocusWrite EnableFromSystemManaged(EcoQosTargetObservation expected, Guid lease)
            {
                Verify(expected, lease, EcoQosJournalPhase.Intent);
                Assert.Equal(EcoQosPowerTuple.Original, expected.Policy);
                timeline.Add("apply"); return held.EnableFromSystemManaged(expected, lease);
            }
            public BackgroundFocusWrite RestoreSystemManaged(EcoQosTargetObservation expected, Guid lease)
            {
                Verify(expected, lease, EcoQosJournalPhase.RestoreIntent);
                Assert.Equal(EcoQosPowerTuple.Applied, expected.Policy);
                timeline.Add("restore"); return held.RestoreSystemManaged(expected, lease);
            }
            public void Dispose() => held.Dispose();
        }
    }

    public enum EvidenceMode { Relief, NoGain, ProtectedRegression, MissingTarget, Delayed }
    private sealed class EvidenceSource(TrialClock clock, Func<BackgroundFocusProcess> currentTarget,
        Func<EcoQosPowerTuple?> currentPolicy, Func<Guid?>? currentLease,
        EcoQosLeaseJournal journal, List<string> timeline) : IClosedLoopObservationPort, IDisposable
    {
        private readonly Guid _scene = Guid.NewGuid(), _quality = Guid.NewGuid(), _heldReader = Guid.NewGuid();
        internal readonly CancellationTokenSource ScopeLost = new();
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<ClosedLoopResourceWindow?> _late = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ClosedLoopResourceWindow? _lateValue;
        public bool IsReady { get; set; } = true;
        internal EvidenceMode Mode { get; set; }
        internal bool Disjoint { get; set; } = true;
        internal int BaselineReads, CandidateReads, HoldReads;
        internal CancellationToken LastToken;

        private ClosedLoopResourceWindow Make(ClosedLoopTrialScope scope, ClosedLoopObservationStage stage,
            DateTimeOffset start, DateTimeOffset end, long startTick, long endTick, bool applied)
        {
            ClosedLoopProtectedMetric[] metrics =
            [new(AdaptiveAuxMetric.ProtectedBrowserResponseMs, 175), new(AdaptiveAuxMetric.RemoteControlInputLatencyMs,
                applied && Mode == EvidenceMode.ProtectedRegression ? 36 : 27),
             new(AdaptiveAuxMetric.RemoteControlUpdateRateHz, 35), new(AdaptiveAuxMetric.ProtectedNetworkRttMs, 19),
             new(AdaptiveAuxMetric.ProtectedNetworkLossPercent, 0), new(AdaptiveAuxMetric.ProtectedAudioGlitchesPerMinute, 0),
             new(AdaptiveAuxMetric.ObsRenderLagFramesPerMinute, 0), new(AdaptiveAuxMetric.ObsEncodeLagFramesPerMinute, 0),
             new(AdaptiveAuxMetric.ObsNetworkDroppedFramesPerMinute, 0), new(AdaptiveAuxMetric.ObsDeliveredBitrateKbps, 5000),
             new(AdaptiveAuxMetric.ProtectedDownloadThroughputMbps, 12)];
            return new(scope, stage, Guid.NewGuid(), _scene, _quality, start, end, startTick, endTick, 4, 0,
                applied ? BackgroundEfficiency.EcoQoS : BackgroundEfficiency.SystemManaged,
                IndependentHeldRead: true, SameSceneAndQualityVerified: true, ForegroundContinuityVerified: true,
                PowerContinuousVerified: true, OnAcPower: true, ThermalState: AdaptiveThermalState.IndependentlyCheckedNoThrottle,
                ProtectedScopeVerified: true, ProtectedContinuityVerified: true, TargetDisjointFromProtectedVerified: Disjoint,
                OtherAppsUnchangedVerified: true, ProtectedWorkloads: Protected,
                SystemBusyPercent: applied && Mode != EvidenceMode.NoGain ? 86 : 97,
                GameSharePercent: 29, TargetSharePercent: applied ? 7 : 17, ProtectedMetrics: metrics)
                { HeldReadSourceKey = _heldReader };
        }

        public ClosedLoopBaseline? TryReadAcceptedBaseline(ClosedLoopTrialScope scope)
        {
            BaselineReads++;
            var now = clock.GetUtcNow(); var tick = clock.GetTimestamp();
            var a = Make(scope, ClosedLoopObservationStage.BaselineFirst, now.AddSeconds(-24), now.AddSeconds(-16),
                tick - TimeSpan.FromSeconds(24).Ticks, tick - TimeSpan.FromSeconds(16).Ticks, false);
            var b = Make(scope, ClosedLoopObservationStage.BaselineSecond, now.AddSeconds(-14), now.AddSeconds(-6),
                tick - TimeSpan.FromSeconds(14).Ticks, tick - TimeSpan.FromSeconds(6).Ticks, false);
            return new(a, b, ScopeLost.Token);
        }

        public ValueTask<ClosedLoopResourceWindow?> ObserveAsync(ClosedLoopTrialScope scope, ClosedLoopObservationStage stage,
            TimeSpan maximumDuration, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.InRange(maximumDuration, TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(12));
            // Actual persisted and independently read applied state must precede every comparison read.
            var persisted = Assert.IsType<EcoQosJournalRecord>(journal.Read().Latest);
            Assert.Equal(EcoQosJournalPhase.Applied, persisted.Phase);
            Assert.True(currentTarget() == scope.Target, "The exact scoped target must remain current.");
            Assert.Equal(EcoQosPowerTuple.Applied, currentPolicy());
            if (currentLease is not null)
                Assert.True(persisted.Intent.Lease == currentLease(), "The synthetic owner lease must remain exact.");
            Assert.True(EcoQosDurableTarget.From(scope.Target) == persisted.Intent.Target, "The durable target must match this exact scope.");
            timeline.Add(stage.ToString()); LastToken = token;
            if (stage == ClosedLoopObservationStage.Retention) HoldReads++; else CandidateReads++;
            if (Mode == EvidenceMode.MissingTarget) return ValueTask.FromResult<ClosedLoopResourceWindow?>(null);
            var now = clock.GetUtcNow(); var tick = clock.GetTimestamp();
            if (Mode == EvidenceMode.Delayed)
            {
                // The invented source deliberately ignores cancellation and can return a structurally
                // usable old window after termination. No actual background task or native read.
                _lateValue = Make(scope, stage, now, now + ReadWindow, tick, tick + ReadWindow.Ticks, true);
                Entered.TrySetResult(); return new(_late.Task);
            }
            clock.Advance(ReadWindow);
            return ValueTask.FromResult<ClosedLoopResourceWindow?>(Make(scope, stage, now, clock.GetUtcNow(), tick, clock.GetTimestamp(), true));
        }
        internal void FinishLate() => _late.TrySetResult(_lateValue);
        public void Dispose() { FinishLate(); ScopeLost.Dispose(); }
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly TrialClock Clock = new();
        internal readonly EcoQosSyntheticTargetSource Target = new();
        internal readonly EcoQosMemoryJournalFixture Memory = new();
        internal readonly BackgroundActionGate Gate = new();
        internal readonly List<string> Timeline = [];
        internal readonly EcoQosLeaseJournal Journal;
        internal readonly EcoQosTrialLeasePort Lease;
        internal readonly EvidenceSource Evidence;
        internal readonly ClosedLoopTrialCoordinator Coordinator;
        internal readonly CancellationTokenSource OwnerLifetime = new();
        internal readonly ClosedLoopTrialAdmission Admission;
        internal bool OwnerCurrent = true;
        internal int EligibilityTakes;
        internal Fixture(IEcoQosJournalDirectory? directory = null)
        {
            Journal = new(new RecordingDirectory(directory ?? Memory, Timeline));
            Lease = new(Target, Journal, Gate, Clock);
            Evidence = new(Clock, () => Target.Target, () => Target.Policy, () => Target.OwnedLease, Journal, Timeline);
            Coordinator = new(Lease, Evidence, Clock);
            Target.BeforeApply = () => { Assert.Equal(EcoQosJournalPhase.Intent, Journal.Read().Latest!.Phase); Timeline.Add("apply"); };
            Target.BeforeRestore = () => { Assert.Equal(EcoQosJournalPhase.RestoreIntent, Journal.Read().Latest!.Phase); Timeline.Add("restore"); };
            Admission = NewAdmission();
        }
        internal ClosedLoopTrialAdmission NewAdmission() => CreateAdmission(Clock,
            new ForegroundGame("SyntheticGame", Target.Game.Pid, Target.Game.CreationToken, Target.Owner.InteractiveSession, (nint)88),
            () => Target.Target, () => OwnerCurrent, OwnerLifetime.Token, () => EligibilityTakes++);
        internal ClosedLoopTrialOffer Offer() => Assert.IsType<ClosedLoopTrialOffer>(Coordinator.Prepare(Admission));
        internal void NoWrites()
        {
            Assert.Equal(0, Target.ApplyCalls); Assert.Equal(0, Target.RestoreCalls); Assert.Equal(0, Evidence.CandidateReads);
            Assert.Equal(EcoQosPowerTuple.Original, Target.Policy);
        }
        internal void Restored(ClosedLoopTrialReceipt receipt)
        {
            Assert.True(receipt.ApplyReadbackConfirmed); Assert.Equal(ClosedLoopTrialRestoration.Restored, receipt.Restoration);
            Assert.False(receipt.PendingJournal || receipt.IsNativeEvidence || receipt.CanClaimFps || receipt.CanKeepAutomatically);
            Assert.Equal(EcoQosPowerTuple.Original, Target.Policy); Assert.Null(Target.OwnedLease);
            Assert.Equal(1, Target.ApplyCalls); Assert.Equal(1, Target.RestoreCalls); Assert.Equal(1, Target.Disposals);
            Assert.False(Gate.IsHeld); Assert.False(Coordinator.IsActive);
            Assert.Equal(EcoQosJournalPhase.Retired, Journal.Read().Latest!.Phase);
            Assert.Equal(EcoQosRetirement.Restored, Journal.Read().Latest!.Retirement);
        }
        public void Dispose() { Lease.Dispose(); Evidence.Dispose(); OwnerLifetime.Dispose(); }
    }

    // The accepted Brain report, workload, timestamps and quality are invented for orchestration
    // testing. A successful native own-child tuple read does not qualify these as real measurements.
    private static ClosedLoopTrialAdmission CreateAdmission(TrialClock clock, ForegroundGame game,
        Func<BackgroundFocusProcess> currentTarget, Func<bool> ownerCurrent, CancellationToken ownerLifetime,
        Action acceptedEligibility)
    {
        var end = clock.GetUtcNow(); var start = end.AddMinutes(-5);
        var rows = Enum.GetValues<MonitoringMetric>().Select(m => m == MonitoringMetric.GpuUtilizationPercent ?
            new MonitoringMetricSummary(m, MonitoringAvailability.Unavailable, 0, 60, 0, 0, null, null, null, 0) :
            new MonitoringMetricSummary(m, MonitoringAvailability.Available, 60, 0, 0, 0, 20, m == MonitoringMetric.CpuPercent ? 97 : 60, 100, 100)).ToArray();
        var final = new MonitoringResult(MonitoringDuration.Minutes5, start, end, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5), 60, 60, 0, false, rows);
        var reliability = new ReliabilityResult(end, start, end, Enum.GetValues<ReliabilitySource>().Select(s =>
            new ReliabilitySourceSummary(s, ReliabilityQueryState.CompleteRetained, [])).ToArray());
        var brain = new BrainObservationResult(BrainObservationReason.QualifiedSystemEvidence, 1, TimeSpan.FromMinutes(5), final, [], false, start, end);
        var report = Assert.IsType<BrainMonitoringReport>(BrainMonitoringReport.Capture(brain, null, final, reliability, end));
        Assert.Equal(BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds, report.Quality);
        var decision = DiagnosticDecisionEngine.Evaluate(new(final, reliability, null, end, DiagnosticDecisionScope.SystemMonitorAll));
        bool taken = false;
        bool Take(out ForegroundGame selectedGame, out BackgroundFocusProcess selectedTarget)
        {
            selectedGame = game; selectedTarget = currentTarget(); acceptedEligibility();
            if (taken) return false;
            taken = true; return true;
        }
        return new(new object(), brain, final, reliability, report, decision, ownerCurrent, ownerLifetime, Take);
    }

    private enum ProofPhase
    {
        None, Gate, ProductionOff, JournalPreflight, ChildCreate, OriginalRead, Review,
        ApplyComparisonRestore, TerminalWitness, Shutdown, ChildRetire, CloseFixtureHandles
    }
    private enum ProofCheck
    {
        None, Request, Authorize, ProductionDisabled, CreateJournal, JournalCustody, JournalEmpty,
        JournalByteWitness, CreateChild, Compose, OriginalPolicy, Admission, Offer, PreApprovalZero,
        Approve, Result, ActualReadback, EvidenceOrder, TerminalWitness, TerminalJournal, OfferReuse,
        Shutdown, Retire, CloseHandles, ReceiptInvariants
    }
    private enum ProofGate { Denied, Passed, NotRequested }
    private enum ProofDisposition { NotReached, Confirmed, Failed }
    private enum ProofOutcome { Passed, Failed, NotRun }

    // Test-only diagnostic state. Instance-owned, fixed enums, no exception messages, identities,
    // paths, timestamps or raw payload. The primary failure survives independent cleanup failures.
    private sealed class OwnedProofReceipt
    {
        internal readonly OwnedEcoQosFixtureDiagnostics Journal = new(), Child = new();
        internal ProofGate Gate = ProofGate.Denied;
        internal ProofPhase LastEntered { get; private set; }
        private ProofCheck _enteredCheck;
        internal ProofPhase FirstFailure { get; private set; }
        internal ProofCheck FirstCheck { get; private set; }
        internal ProofDisposition Shutdown { get; private set; }
        internal ProofDisposition Retire { get; private set; }
        internal ProofDisposition Cleanup { get; private set; }
        internal int? ApplyAttempts, RestoreAttempts, PolicyReadbacks, JournalFiles, JournalReadbacks;

        internal void Enter(ProofPhase phase, ProofCheck check) => (LastEntered, _enteredCheck) = (phase, check);
        private void FailCurrent()
        {
            if (FirstFailure == ProofPhase.None) (FirstFailure, FirstCheck) = (LastEntered, _enteredCheck);
        }
        private static bool Ordinary(Exception ex) => ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException);
        internal async Task RunBodyAsync(Func<Task> body)
        {
            try { await body(); }
            catch (Exception ex) when (Ordinary(ex)) { FailCurrent(); }
        }
        private async Task<ProofDisposition> TryCleanupAsync(ProofPhase phase, ProofCheck check, Func<Task> body)
        {
            Enter(phase, check);
            try { await body(); return ProofDisposition.Confirmed; }
            catch (Exception ex) when (Ordinary(ex)) { FailCurrent(); return ProofDisposition.Failed; }
        }
        internal async Task ShutdownAsync(Func<Task> body) =>
            Shutdown = await TryCleanupAsync(ProofPhase.Shutdown, ProofCheck.Shutdown, body);
        internal async Task RetireAsync(Func<Task> body) =>
            Retire = await TryCleanupAsync(ProofPhase.ChildRetire, ProofCheck.Retire, body);
        internal void CloseHandles(params IDisposable?[] handles)
        {
            if (!handles.Any(h => h is not null)) return;
            Enter(ProofPhase.CloseFixtureHandles, ProofCheck.CloseHandles);
            Cleanup = ProofDisposition.Confirmed;
            // Preserve nested using/finally semantics: later owned handles are closed even if
            // an earlier disposal throws. Ordinary failures are recorded without raw messages.
            void CloseAt(int index)
            {
                if (index >= handles.Length) return;
                try { handles[index]?.Dispose(); }
                catch (Exception ex) when (Ordinary(ex)) { FailCurrent(); Cleanup = ProofDisposition.Failed; }
                finally { CloseAt(index + 1); }
            }
            CloseAt(0);
        }
        internal void CaptureCounts(int? apply, int? restore, int? policyReadbacks, int? files, int? fileReadbacks)
        {
            static int? Bound(int? value, int max) => value is int n && n >= 0 && n <= max ? n : null;
            ApplyAttempts = Bound(apply, 1); RestoreAttempts = Bound(restore, 1);
            PolicyReadbacks = Bound(policyReadbacks, 256);
            JournalFiles = Bound(files, 4); JournalReadbacks = Bound(fileReadbacks, 4);
        }
        internal ProofOutcome Finish()
        {
            if (Gate == ProofGate.NotRequested) return ProofOutcome.NotRun;
            if (FirstFailure != ProofPhase.None) return ProofOutcome.Failed;
            // A passing test body alone cannot substitute for explicit cleanup and actual witnesses.
            if (Gate == ProofGate.Passed && LastEntered == ProofPhase.CloseFixtureHandles &&
                Shutdown == ProofDisposition.Confirmed && Retire == ProofDisposition.Confirmed && Cleanup == ProofDisposition.Confirmed &&
                ApplyAttempts == 1 && RestoreAttempts == 1 && PolicyReadbacks is >= 5 and <= 256 &&
                JournalFiles == 4 && JournalReadbacks == 4 && Journal.FirstFailureToken == "none" &&
                Journal.CleanupFailureToken == "none" && Child.FirstFailureToken == "none" && Child.CleanupFailureToken == "none" &&
                !Journal.ProgressToken.Split(',').Contains("over", StringComparer.Ordinal) &&
                !Child.ProgressToken.Split(',').Contains("over", StringComparer.Ordinal))
                return ProofOutcome.Passed;
            Enter(ProofPhase.CloseFixtureHandles, ProofCheck.ReceiptInvariants); FailCurrent();
            return ProofOutcome.Failed;
        }

        private static string Token(ProofPhase value) => value switch
        {
            ProofPhase.None => "none", ProofPhase.Gate => "gate", ProofPhase.ProductionOff => "production-off",
            ProofPhase.JournalPreflight => "journal-preflight", ProofPhase.ChildCreate => "child-create",
            ProofPhase.OriginalRead => "original-read", ProofPhase.Review => "review",
            ProofPhase.ApplyComparisonRestore => "apply-comparison-restore", ProofPhase.TerminalWitness => "terminal-witness",
            ProofPhase.Shutdown => "shutdown", ProofPhase.ChildRetire => "child-retire",
            ProofPhase.CloseFixtureHandles => "close-fixture-handles", _ => throw new InvalidOperationException("Unknown proof phase.")
        };
        private static string Token(ProofCheck value) => value switch
        {
            ProofCheck.None => "none", ProofCheck.Request => "request", ProofCheck.Authorize => "authorize",
            ProofCheck.ProductionDisabled => "production-disabled", ProofCheck.CreateJournal => "create-journal",
            ProofCheck.JournalCustody => "journal-custody", ProofCheck.JournalEmpty => "journal-empty",
            ProofCheck.JournalByteWitness => "journal-byte-witness", ProofCheck.CreateChild => "create-child",
            ProofCheck.Compose => "compose", ProofCheck.OriginalPolicy => "original-policy", ProofCheck.Admission => "admission",
            ProofCheck.Offer => "offer", ProofCheck.PreApprovalZero => "pre-approval-zero", ProofCheck.Approve => "approve",
            ProofCheck.Result => "result", ProofCheck.ActualReadback => "actual-readback", ProofCheck.EvidenceOrder => "evidence-order",
            ProofCheck.TerminalWitness => "terminal-witness", ProofCheck.TerminalJournal => "terminal-journal", ProofCheck.OfferReuse => "offer-reuse",
            ProofCheck.Shutdown => "shutdown", ProofCheck.Retire => "retire", ProofCheck.CloseHandles => "close-handles",
            ProofCheck.ReceiptInvariants => "receipt-invariants", _ => throw new InvalidOperationException("Unknown proof check.")
        };
        private static string Token(ProofDisposition value) => value switch
        {
            ProofDisposition.NotReached => "notReached", ProofDisposition.Confirmed => "confirmed", ProofDisposition.Failed => "failed",
            _ => throw new InvalidOperationException("Unknown proof cleanup disposition.")
        };
        internal string ToJson(ProofOutcome outcome) => JsonSerializer.Serialize(new
        {
            schema = "opti.ecoqos.owned-child.coordinator.v1",
            gate = Gate switch { ProofGate.Passed => "passed", ProofGate.Denied => "denied", ProofGate.NotRequested => "notRequested", _ => throw new InvalidOperationException("Unknown proof gate.") },
            outcome = outcome switch { ProofOutcome.Passed => "passed", ProofOutcome.Failed => "failed", ProofOutcome.NotRun => "notRun", _ => throw new InvalidOperationException("Unknown proof outcome.") },
            lastEntered = Token(LastEntered), firstFailure = Token(FirstFailure), firstCheck = Token(FirstCheck),
            shutdown = Token(Shutdown), retire = Token(Retire), cleanup = Token(Cleanup),
            applyAttempts = ApplyAttempts, restoreAttempts = RestoreAttempts, policyReadbacks = PolicyReadbacks,
            journalFiles = JournalFiles, journalReadbacks = JournalReadbacks,
            journaldiag = Journal.FirstFailureToken, journalcleanup = Journal.CleanupFailureToken, journalprogress = Journal.ProgressToken,
            childdiag = Child.FirstFailureToken, childcleanup = Child.CleanupFailureToken, childprogress = Child.ProgressToken
        });
    }

    [Fact]
    public Task ActualHostedWindowsOwnedChildCoordinatorRoundTrip() => ActualHostedWindowsOwnedChildCoordinatorRoundTripCore(false);

    [Fact]
    public Task ActualHostedWindowsStableOwnedChildCoordinatorRoundTrip() => ActualHostedWindowsOwnedChildCoordinatorRoundTripCore(true);

    private async Task ActualHostedWindowsOwnedChildCoordinatorRoundTripCore(bool stableChild)
    {
        var receipt = new OwnedProofReceipt();
        WindowsOwnedEcoQosJournalFixture? disk = null;
        WindowsOwnedEcoQosTrialSource? child = null;
        EcoQosTrialLeasePort? lease = null;
        EvidenceSource? evidence = null;
        CancellationTokenSource? owner = null;
        ClosedLoopTrialCoordinator? coordinator = null;
        try
        {
            await receipt.RunBodyAsync(async () =>
            {
                receipt.Enter(ProofPhase.Gate, ProofCheck.Request);
                if (!(stableChild ? WindowsOwnedEcoQosStableChildFixtureGate.Requested : WindowsOwnedEcoQosFixtureGate.Requested)) { receipt.Gate = ProofGate.NotRequested; return; }
                receipt.Enter(ProofPhase.Gate, ProofCheck.Authorize);
                if (!OperatingSystem.IsWindows() || !(stableChild ? WindowsOwnedEcoQosStableChildFixtureGate.TryClaim() : WindowsOwnedEcoQosFixtureGate.Authorized))
                    throw new InvalidOperationException("The exact isolated hosted Windows fixture is not authorized.");
                receipt.Gate = ProofGate.Passed;
                receipt.Enter(ProofPhase.ProductionOff, ProofCheck.ProductionDisabled);
                Assert.Null(ClosedLoopTrialCoordinator.CreateProduction());
                Assert.False(EcoQosTrialAvailability.ProductAvailable);

                // Preflight the actual fresh private byte witness before a child is even created. This is
                // synthetic journal authority + real file flush/no-replace/readback, not native crash durability.
                receipt.Enter(ProofPhase.JournalPreflight, ProofCheck.CreateJournal);
                disk = WindowsOwnedEcoQosJournalFixture.CreateAuthorized(receipt.Journal, stableChild);
                receipt.Enter(ProofPhase.JournalPreflight, ProofCheck.JournalCustody);
                Assert.Equal(EcoQosJournalCustody.SyntheticMemoryFixture, disk.Custody);
                Assert.False(disk.NamespaceCrashDurabilityProved);
                receipt.Enter(ProofPhase.JournalPreflight, ProofCheck.JournalEmpty);
                Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<EcoQosStoredRecord>>(disk.ReadAll()));
                receipt.Enter(ProofPhase.JournalPreflight, ProofCheck.JournalByteWitness);
                Assert.True(disk.VerifyActualBytes());

                // Only the adapter's own fixed inert child, held from creation, guarded by its anonymous job.
                receipt.Enter(ProofPhase.ChildCreate, ProofCheck.CreateChild);
                child = WindowsOwnedEcoQosTrialSource.CreateAuthorized(receipt.Child, stableChild);
                receipt.Enter(ProofPhase.ChildCreate, ProofCheck.Compose);
                var clock = new TrialClock(); // intentionally synthetic observation times, not real capture or FPS
                var timeline = new List<string>();
                var journal = new EcoQosLeaseJournal(new RecordingDirectory(disk, timeline));
                var gate = new BackgroundActionGate();
                lease = new EcoQosTrialLeasePort(new JournalAuditedSource(child, journal, timeline), journal, gate, clock);
                evidence = new EvidenceSource(clock, () => child.Target, child.ActualPolicy, null, journal, timeline);
                owner = new CancellationTokenSource();
                coordinator = new ClosedLoopTrialCoordinator(lease, evidence, clock);

                receipt.Enter(ProofPhase.OriginalRead, ProofCheck.OriginalPolicy);
                // Actual independent GetProcessInformation on the exact child. An unconfirmed or
                // non-original policy cannot be normalized just to make this engineering proof pass.
                Assert.Equal(EcoQosPowerTuple.Original, child.ActualPolicy());
                receipt.Enter(ProofPhase.Review, ProofCheck.Admission);
                var game = new ForegroundGame("SyntheticGame", child.Game.Pid, child.Game.CreationToken,
                    child.Context.Owner.InteractiveSession, (nint)2);
                int acceptedEligibility = 0;
                var admission = CreateAdmission(clock, game, () => child.Target, () => !owner.IsCancellationRequested,
                    owner.Token, () => acceptedEligibility++);
                receipt.Enter(ProofPhase.Review, ProofCheck.Offer);
                var offer = Assert.IsType<ClosedLoopTrialOffer>(coordinator.Prepare(admission));
                Assert.Equal(1, acceptedEligibility);
                receipt.Enter(ProofPhase.Review, ProofCheck.PreApprovalZero);
                Assert.Equal(0, child.ApplyAttempts); Assert.Equal(0, child.RestoreAttempts);
                Assert.Equal(0, disk.ActualFileCount); Assert.Equal(0, disk.ActualWriteReadbacks);
                receipt.Enter(ProofPhase.ApplyComparisonRestore, ProofCheck.Approve);
                var result = await coordinator.ApproveAsync(offer, true).WaitAsync(TestDeadline);
                receipt.Enter(ProofPhase.ApplyComparisonRestore, ProofCheck.Result);
                Assert.Equal(ClosedLoopTrialOutcome.Completed, result.Outcome);
                Assert.Equal(ClosedLoopTrialEffect.RepeatedResourceRelief, result.Effect); // invented fixture metrics only
                Assert.Equal(ClosedLoopTrialRestoration.Restored, result.Restoration);
                Assert.True(result.ApplyReadbackConfirmed); Assert.Equal(2, result.ComparablePairs);
                Assert.True(result.RetainedWithinLease); Assert.False(result.PendingJournal);
                Assert.False(result.IsNativeEvidence || result.CanClaimFps || result.CanKeepAutomatically);
                Assert.False(gate.IsHeld || coordinator.IsActive);
                receipt.Enter(ProofPhase.ApplyComparisonRestore, ProofCheck.ActualReadback);
                Assert.Equal(1, child.ApplyAttempts); Assert.Equal(1, child.RestoreAttempts);
                Assert.Equal(EcoQosPowerTuple.Original, child.ActualPolicy()); // independent terminal OS read, after lease disposal
                Assert.True(child.Readbacks >= 5, "Independent actual child policy reads must be confirmed.");
                receipt.Enter(ProofPhase.ApplyComparisonRestore, ProofCheck.EvidenceOrder);
                Assert.Equal(2, evidence.CandidateReads); Assert.Equal(1, evidence.HoldReads);
                Assert.Equal(new[] { "Intent", "apply", "Applied", "CandidateFirst", "CandidateSecond", "Retention", "RestoreIntent", "restore", "Retired" }, timeline);
                receipt.Enter(ProofPhase.TerminalWitness, ProofCheck.TerminalWitness);
                Assert.Equal(4, disk.ActualFileCount); Assert.Equal(4, disk.ActualWriteReadbacks);
                Assert.True(disk.VerifyActualBytes()); Assert.False(disk.NamespaceCrashDurabilityProved);
                if (stableChild)
                {
                    Assert.InRange(disk.StableCurrentByteChecks, 8, 4096);
                    Assert.True(disk.StableObservedMask is 0 or 0x1000);
                }
                receipt.Enter(ProofPhase.TerminalWitness, ProofCheck.TerminalJournal);
                var terminal = new EcoQosLeaseJournal(disk).Read();
                Assert.Equal(EcoQosJournalStatus.Available, terminal.Status);
                Assert.Equal(EcoQosJournalPhase.Retired, terminal.Latest!.Phase);
                Assert.Equal(EcoQosRetirement.Restored, terminal.Latest!.Retirement);
                receipt.Enter(ProofPhase.TerminalWitness, ProofCheck.OfferReuse);
                // No second native invocation; the newly reviewed one-use offer has been consumed.
                Assert.Equal(ClosedLoopTrialOutcome.NotStarted, (await coordinator.ApproveAsync(offer, true)).Outcome);
                Assert.Equal(1, child.ApplyAttempts); Assert.Equal(1, child.RestoreAttempts);
                Assert.False(coordinator.LastReceipt!.PendingJournal);
            });
        }
        finally
        {
            // The real lease/actor owns recovery, not a bypassing setter in the test. Even on a
            // failed assertion/uncertain state, retire only our same held child; the anonymous job
            // provides fail-stop cleanup on process exit. Never adopt or terminate a PID by lookup.
            // Preserve the first failure if either separate cleanup operation also fails.
            try
            {
                if (coordinator is not null)
                    await receipt.ShutdownAsync(async () =>
                    {
                        var closed = await coordinator.ShutdownAsync().WaitAsync(TestDeadline);
                        Assert.True(closed is null || !closed.PendingJournal, "The fixture recovery must not be reported as verified when pending.");
                    });
            }
            finally
            {
                try
                {
                    if (child is not null)
                        await receipt.RetireAsync(() =>
                        {
                            Assert.True(child.RetireOwnedChild() && child.CleanupConfirmed,
                                "Exact held own-child termination and exit were not confirmed. No retry.");
                            return Task.CompletedTask;
                        });
                }
                finally
                {
                    // Only counters from returned test-owned objects, not guesses about constructors
                    // that did not return. Disposal order is the original reverse acquisition order.
                    receipt.CaptureCounts(child?.ApplyAttempts, child?.RestoreAttempts, child?.Readbacks,
                        disk?.ActualFileCount, disk?.ActualWriteReadbacks);
                    receipt.CloseHandles(owner, evidence, lease, child, disk);
                }
            }
        }
        var outcome = receipt.Finish();
        string marker = stableChild ? "OPTI_BRAIN_STABLE_OWNED_CHILD_COORDINATOR_" : "OPTI_BRAIN_OWNED_CHILD_COORDINATOR_";
        output.WriteLine(marker + "RECEIPT_V1=" + receipt.ToJson(outcome));
        if (stableChild)
            output.WriteLine(marker + "HELD_WITNESS_V1=" + JsonSerializer.Serialize(new
            {
                checks = disk is { StableCurrentByteChecks: >= 0 and <= 4096 } ? (int?)disk.StableCurrentByteChecks : null,
                mask = disk is { StableCurrentByteChecks: > 0, StableObservedMask: 0 or 0x1000 } ? (uint?)disk.StableObservedMask : null,
                syntheticHeldLifetimeOnly = true, canPublishDurable = false, namespaceCrashDurability = false
            }));
        if (outcome == ProofOutcome.NotRun)
        {
            output.WriteLine(marker + "NOT_RUN");
            return;
        }
        if (outcome != ProofOutcome.Passed)
            throw new InvalidOperationException("Exact owned child fixture failed; see typed receipt. No positive proof or retry.");
        // Only actual successful tuple readbacks and physical file witness plus exact child cleanup
        // can reach this fixed marker. It is not game/quality evidence or a production capability.
        output.WriteLine(marker + "ECOQOS_RESTORE_POSITIVE");
    }

    private sealed class TestDisposal(Action action) : IDisposable { public void Dispose() => action(); }

    [Fact]
    public async Task OwnedProofReceiptKeepsPrimaryFailureWhenShutdownRetirementAndHandleCleanupFail()
    {
        var r = new OwnedProofReceipt { Gate = ProofGate.Passed };
        await r.RunBodyAsync(() =>
        {
            r.Enter(ProofPhase.Review, ProofCheck.Offer);
            throw new IOException("PRIVATE-SYNTHETIC-SENTINEL");
        });
        await r.ShutdownAsync(() => throw new OperationCanceledException("PRIVATE-SYNTHETIC-SENTINEL"));
        await r.RetireAsync(() => throw new InvalidOperationException("PRIVATE-SYNTHETIC-SENTINEL"));
        int laterClosed = 0;
        r.CloseHandles(new TestDisposal(() => throw new IOException("PRIVATE-SYNTHETIC-SENTINEL")), new TestDisposal(() => laterClosed++));
        Assert.Equal(1, laterClosed);
        Assert.Equal(ProofOutcome.Failed, r.Finish());
        string json = r.ToJson(r.Finish());
        Assert.DoesNotContain("PRIVATE-SYNTHETIC-SENTINEL", json);
        using var parsed = JsonDocument.Parse(json); var root = parsed.RootElement;
        Assert.Equal(20, root.EnumerateObject().Count());
        Assert.Equal("review", root.GetProperty("firstFailure").GetString());
        Assert.Equal("offer", root.GetProperty("firstCheck").GetString());
        Assert.Equal("close-fixture-handles", root.GetProperty("lastEntered").GetString());
        Assert.Equal("failed", root.GetProperty("shutdown").GetString());
        Assert.Equal("failed", root.GetProperty("retire").GetString());
        Assert.Equal("failed", root.GetProperty("cleanup").GetString());
    }

    [Fact]
    public async Task OwnedProofReceiptCancellationBeforeChildDoesNotInventCountsOrCleanup()
    {
        var r = new OwnedProofReceipt { Gate = ProofGate.Passed };
        await r.RunBodyAsync(() =>
        {
            r.Enter(ProofPhase.JournalPreflight, ProofCheck.CreateJournal);
            throw new OperationCanceledException();
        });
        r.CloseHandles(null, null);
        Assert.Equal(ProofOutcome.Failed, r.Finish());
        using var parsed = JsonDocument.Parse(r.ToJson(r.Finish())); var root = parsed.RootElement;
        Assert.Equal("journal-preflight", root.GetProperty("firstFailure").GetString());
        Assert.Equal("create-journal", root.GetProperty("firstCheck").GetString());
        Assert.Equal("notReached", root.GetProperty("shutdown").GetString());
        Assert.Equal("notReached", root.GetProperty("retire").GetString());
        Assert.Equal("notReached", root.GetProperty("cleanup").GetString());
        foreach (var field in new[] { "applyAttempts", "restoreAttempts", "policyReadbacks", "journalFiles", "journalReadbacks" })
            Assert.Equal(JsonValueKind.Null, root.GetProperty(field).ValueKind);
    }

    [Fact]
    public async Task OwnedProofReceiptDistinguishesGateRefusalFromNoRequest()
    {
        var refused = new OwnedProofReceipt();
        await refused.RunBodyAsync(() => { refused.Enter(ProofPhase.Gate, ProofCheck.Authorize); throw new InvalidOperationException(); });
        Assert.Equal(ProofOutcome.Failed, refused.Finish());
        Assert.Equal(ProofPhase.Gate, refused.FirstFailure); Assert.Equal(ProofCheck.Authorize, refused.FirstCheck);
        var dormant = new OwnedProofReceipt();
        await dormant.RunBodyAsync(() => { dormant.Enter(ProofPhase.Gate, ProofCheck.Request); dormant.Gate = ProofGate.NotRequested; return Task.CompletedTask; });
        Assert.Equal(ProofOutcome.NotRun, dormant.Finish());
        using var parsed = JsonDocument.Parse(dormant.ToJson(dormant.Finish())); var root = parsed.RootElement;
        Assert.Equal("notRequested", root.GetProperty("gate").GetString()); Assert.Equal("notRun", root.GetProperty("outcome").GetString());
        Assert.Equal("none", root.GetProperty("firstFailure").GetString()); Assert.Equal("none", root.GetProperty("firstCheck").GetString());
        Assert.Equal("gate", root.GetProperty("lastEntered").GetString());
    }

    [Fact]
    public async Task OwnedProofReceiptReportsCleanupFailureAfterOtherwiseCompletedBodyAndNeverPassesWithoutWitnesses()
    {
        var r = new OwnedProofReceipt { Gate = ProofGate.Passed };
        await r.RunBodyAsync(() => { r.Enter(ProofPhase.TerminalWitness, ProofCheck.OfferReuse); return Task.CompletedTask; });
        await r.ShutdownAsync(() => throw new IOException());
        await r.RetireAsync(() => Task.CompletedTask);
        r.CloseHandles(new TestDisposal(() => { }));
        Assert.Equal(ProofOutcome.Failed, r.Finish());
        Assert.Equal(ProofPhase.Shutdown, r.FirstFailure); Assert.Equal(ProofCheck.Shutdown, r.FirstCheck);
        Assert.Equal(ProofDisposition.Confirmed, r.Retire); Assert.Equal(ProofDisposition.Confirmed, r.Cleanup);
        var missing = new OwnedProofReceipt { Gate = ProofGate.Passed };
        missing.Enter(ProofPhase.CloseFixtureHandles, ProofCheck.CloseHandles);
        missing.CaptureCounts(2, -1, 257, 5, null);
        Assert.Equal(ProofOutcome.Failed, missing.Finish()); Assert.Equal(ProofCheck.ReceiptInvariants, missing.FirstCheck);
        Assert.Null(missing.ApplyAttempts); Assert.Null(missing.RestoreAttempts); Assert.Null(missing.PolicyReadbacks);
        Assert.Null(missing.JournalFiles); Assert.Null(missing.JournalReadbacks);
    }

    [Theory]
    [InlineData("shutdown")]
    [InlineData("retire")]
    [InlineData("cleanup")]
    [InlineData("apply")]
    [InlineData("restore")]
    [InlineData("readbacks")]
    [InlineData("files")]
    [InlineData("file-readbacks")]
    [InlineData("adapter-primary")]
    [InlineData("adapter-cleanup")]
    [InlineData("adapter-overflow")]
    [InlineData("adapter-ace-overflow")]
    [InlineData("none")]
    public async Task OwnedProofReceiptRequiresAllExactWitnessCountsAndCleanupBeforePassing(string missing)
    {
        // Pure receipt-builder contract only: no native call and no emitted engineering marker.
        var r = new OwnedProofReceipt { Gate = ProofGate.Passed };
        await r.RunBodyAsync(() => { r.Enter(ProofPhase.TerminalWitness, ProofCheck.OfferReuse); return Task.CompletedTask; });
        if (missing != "shutdown") await r.ShutdownAsync(() => Task.CompletedTask);
        if (missing != "retire") await r.RetireAsync(() => Task.CompletedTask);
        if (missing != "cleanup") r.CloseHandles(new TestDisposal(() => { }));
        r.CaptureCounts(missing == "apply" ? 0 : 1, missing == "restore" ? 0 : 1, missing == "readbacks" ? 4 : 5,
            missing == "files" ? 3 : 4, missing == "file-readbacks" ? 3 : 4);
        if (missing == "adapter-primary") r.Journal.Fail(OwnedEcoQosDiagStage.Journal, OwnedEcoQosDiagCheck.JournalWitness);
        if (missing == "adapter-cleanup")
        {
            using var cleanup = r.Child.CleanupScope();
            r.Child.Fail(OwnedEcoQosDiagStage.Cleanup, OwnedEcoQosDiagCheck.ExitCode);
        }
        if (missing == "adapter-overflow") r.Child.Count(OwnedEcoQosDiagCounter.NativeApply, 2);
        if (missing == "adapter-ace-overflow") r.Journal.AclAceCount(33);
        Assert.Equal(missing == "none" ? ProofOutcome.Passed : ProofOutcome.Failed, r.Finish());
        if (missing != "none") Assert.Equal(ProofCheck.ReceiptInvariants, r.FirstCheck);
    }

    [Fact]
    public async Task ActualCoordinatorOnOwnedLinuxJournalComparesOnlyAfterVerifiedApplyAndEndsWithDurableRestoration()
    {
        if (!EcoQosOwnedLinuxJournalFixture.Supported) { output.WriteLine("OPTI_BRAIN_OWNED_TRIAL_FILE_FIXTURE_NOT_APPLICABLE"); return; }
        using var disk = EcoQosOwnedLinuxJournalFixture.Create(); using var f = new Fixture(disk);
        var offer = f.Offer(); f.NoWrites(); Assert.Empty(disk.ReadAll()!);
        var result = await f.Coordinator.ApproveAsync(offer, true).WaitAsync(TestDeadline);
        f.Restored(result); Assert.Equal(ClosedLoopTrialOutcome.Completed, result.Outcome);
        Assert.Equal(ClosedLoopTrialEffect.RepeatedResourceRelief, result.Effect); Assert.Equal(2, result.ComparablePairs);
        Assert.True(result.RetainedWithinLease); Assert.Equal(4, disk.ReadAll()!.Count);
        Assert.Equal(new[] { "Intent", "apply", "Applied", "CandidateFirst", "CandidateSecond", "Retention", "RestoreIntent", "restore", "Retired" }, f.Timeline);
        Assert.Equal(EcoQosRetirement.Restored, new EcoQosLeaseJournal(disk).Read().Latest!.Retirement);
        Assert.Equal(ClosedLoopTrialOutcome.NotStarted, (await f.Coordinator.ApproveAsync(offer, true)).Outcome);
        Assert.Equal(1, f.Target.ApplyCalls); Assert.Equal(1, f.Target.RestoreCalls);
        output.WriteLine("OPTI_BRAIN_OWNED_TRIAL_FILE_AND_COORDINATOR_SYNTHETIC_LIFECYCLE_POSITIVE");
    }

    [Theory]
    [InlineData("declined")][InlineData("expired")][InlineData("owner-lost")][InlineData("gate-held")][InlineData("protected-overlap")]
    public async Task AdmissionAndSingleUseConsentCannotWriteOrPublishOnRefusal(string scenario)
    {
        using var f = new Fixture();
        if (scenario == "protected-overlap")
        {
            f.Evidence.Disjoint = false; Assert.Null(f.Coordinator.Prepare(f.Admission));
            Assert.Equal(0, f.Target.OpenCalls); f.NoWrites(); Assert.Empty(f.Memory.ReadAll()!); return;
        }
        var offer = f.Offer();
        if (scenario == "expired") f.Clock.Advance(TimeSpan.FromSeconds(15));
        if (scenario == "owner-lost") { f.OwnerCurrent = false; f.OwnerLifetime.Cancel(); }
        using var other = scenario == "gate-held" ? f.Gate.TryAcquire() : null;
        if (scenario == "gate-held") Assert.NotNull(other);
        Assert.Equal(ClosedLoopTrialOutcome.NotStarted, (await f.Coordinator.ApproveAsync(offer, scenario != "declined")).Outcome);
        Assert.Equal(ClosedLoopTrialOutcome.NotStarted, (await f.Coordinator.ApproveAsync(offer, true)).Outcome);
        f.NoWrites(); Assert.Empty(f.Memory.ReadAll()!); Assert.Equal(0, f.Target.OpenCalls);
    }

    [Theory]
    [InlineData(EvidenceMode.NoGain, ClosedLoopTrialEffect.Inconclusive)]
    [InlineData(EvidenceMode.ProtectedRegression, ClosedLoopTrialEffect.RegressionOrQualityUnconfirmed)]
    [InlineData(EvidenceMode.MissingTarget, ClosedLoopTrialEffect.RegressionOrQualityUnconfirmed)]
    public async Task UnprovedEffectAlwaysRestoresExactOwnedJournalWithoutMonitoredRetention(EvidenceMode mode, ClosedLoopTrialEffect effect)
    {
        using var f = new Fixture(); var offer = f.Offer(); f.Evidence.Mode = mode;
        var result = await f.Coordinator.ApproveAsync(offer, true).WaitAsync(TestDeadline);
        f.Restored(result); Assert.Equal(effect, result.Effect); Assert.False(result.RetainedWithinLease);
        Assert.Equal(0, f.Evidence.HoldReads); Assert.Equal(4, f.Memory.ReadAll()!.Count);
        Assert.Equal(mode == EvidenceMode.NoGain ? 2 : 1, f.Evidence.CandidateReads);
    }

    [Fact]
    public async Task CancellationDuringSetterCompletesTheActualOwnedCompensationBeforeAnyCandidateRead()
    {
        using var f = new Fixture(); var offer = f.Offer(); f.Target.AfterApply = f.OwnerLifetime.Cancel;
        var result = await f.Coordinator.ApproveAsync(offer, true).WaitAsync(TestDeadline);
        f.Restored(result); Assert.Equal(ClosedLoopTrialOutcome.Stopped, result.Outcome);
        Assert.Equal(ClosedLoopTrialEffect.NotMeasured, result.Effect); Assert.Equal(0, f.Evidence.CandidateReads);
        Assert.Equal(new[] { "Intent", "apply", "Applied", "RestoreIntent", "restore", "Retired" }, f.Timeline);
    }

    [Theory]
    [InlineData("owner")][InlineData("focus")][InlineData("stop")][InlineData("deadline")]
    public async Task DelayedIndependentReadCannotDelayRestorationOrPublishLateAfterTerminal(string trigger)
    {
        using var f = new Fixture(); var offer = f.Offer(); f.Evidence.Mode = EvidenceMode.Delayed;
        var run = f.Coordinator.ApproveAsync(offer, true);
        try
        {
            await f.Evidence.Entered.Task.WaitAsync(TestDeadline);
            Assert.True(f.Gate.IsHeld); Assert.Equal(EcoQosJournalPhase.Applied, f.Journal.Read().Latest!.Phase);
            if (trigger == "owner") f.OwnerLifetime.Cancel();
            else if (trigger == "focus") f.Evidence.ScopeLost.Cancel();
            else if (trigger == "deadline") { await f.Clock.TimerArmed.Task.WaitAsync(TestDeadline); f.Clock.Advance(TimeSpan.FromSeconds(13)); }
            else
            {
                var stop = f.Coordinator.StopAsync(); var secondStop = f.Coordinator.StopAsync(GameReserveRecoveryTrigger.Pause);
                await Task.WhenAll(stop, secondStop).WaitAsync(TestDeadline);
            }
            var result = await run.WaitAsync(TestDeadline);
            f.Restored(result); Assert.Equal(ClosedLoopTrialOutcome.Stopped, result.Outcome);
            Assert.True(f.Evidence.LastToken.IsCancellationRequested); Assert.False(result.RetainedWithinLease);
            Assert.Equal(1, f.Evidence.CandidateReads); Assert.Equal(0, f.Evidence.HoldReads);
            // The late source result belongs to a now-retired exact attempt, never a new trial.
            f.Evidence.FinishLate();
            if (trigger == "owner") Assert.Null(f.Coordinator.LastReceipt); // no historical result on a departed owner
            else Assert.Equal(result, f.Coordinator.LastReceipt);
            Assert.Equal(ClosedLoopTrialOutcome.NotStarted, (await f.Coordinator.ApproveAsync(offer, true)).Outcome);
            Assert.Equal(1, f.Target.ApplyCalls); Assert.Equal(1, f.Target.RestoreCalls);
        }
        finally { f.Evidence.FinishLate(); }
    }

    [Fact]
    public async Task FreshAcceptedBrainScopeCannotStartWhileOldComparisonReadStillRetires()
    {
        using var f = new Fixture(); var offer = f.Offer(); f.Evidence.Mode = EvidenceMode.Delayed;
        var run = f.Coordinator.ApproveAsync(offer, true);
        try
        {
            await f.Evidence.Entered.Task.WaitAsync(TestDeadline);
            await f.Coordinator.StopAsync().WaitAsync(TestDeadline);
            var result = await run.WaitAsync(TestDeadline); f.Restored(result);
            // A new accepted receipt/eligibility is NOT the old offered object. The first
            // comparison ignored cancellation deliberately; its exact read still retires.
            f.Clock.Advance(TimeSpan.FromMinutes(5)); // a genuinely later, nonoverlapping accepted window
            var fresh = f.NewAdmission(); Assert.NotSame(f.Admission.Final, fresh.Final);
            Assert.True(fresh.Final.StartedUtc >= f.Admission.Final.EndedUtc);
            Assert.Null(f.Coordinator.Prepare(fresh));
            Assert.Equal(1, f.EligibilityTakes); Assert.Equal(1, f.Evidence.BaselineReads);
            Assert.Equal(1, f.Target.ApplyCalls); Assert.Equal(1, f.Target.RestoreCalls);
            f.Evidence.FinishLate(); f.Evidence.Mode = EvidenceMode.Relief;
            // Once the actual read finishes, its result is discarded rather than re-used.
            // A distinct fresh review may proceed, but must be separately consented.
            Assert.IsType<ClosedLoopTrialOffer>(f.Coordinator.Prepare(fresh));
            Assert.Equal(2, f.EligibilityTakes); Assert.Equal(2, f.Evidence.BaselineReads);
            await f.Coordinator.StopAsync(); // discard this new offer, no second setter
            Assert.Equal(1, f.Target.ApplyCalls); Assert.Equal(1, f.Target.RestoreCalls);
        }
        finally { f.Evidence.FinishLate(); }
    }

    [Theory]
    [InlineData("external")][InlineData("lifetime-changed")][InlineData("restore-unconfirmed")]
    public async Task UnownedOrUnconfirmedRestorationRemainsDurablyPendingAndBlocksNewCoordinator(string issue)
    {
        using var f = new Fixture(); var offer = f.Offer(); f.Evidence.Mode = EvidenceMode.Delayed;
        var run = f.Coordinator.ApproveAsync(offer, true);
        try
        {
            await f.Evidence.Entered.Task.WaitAsync(TestDeadline);
            if (issue == "external") f.Target.External(EcoQosPowerTuple.Applied);
            else if (issue == "lifetime-changed") f.Target.Target = f.Target.Target with { CreatedFileTime = f.Target.Target.CreatedFileTime + 1 };
            else f.Target.RestoreResult = EcoQosFixtureWrite.UnconfirmedAfterWrite;
            await f.Coordinator.StopAsync().WaitAsync(TestDeadline);
            var result = await run.WaitAsync(TestDeadline);
            Assert.Equal(ClosedLoopTrialOutcome.RecoveryRequired, result.Outcome);
            Assert.Equal(ClosedLoopTrialRestoration.Unconfirmed, result.Restoration); Assert.True(result.PendingJournal);
            Assert.False(result.RetainedWithinLease || result.CanClaimFps);
            Assert.Equal(1, f.Target.ApplyCalls);
            int expected = issue == "restore-unconfirmed" ? 1 : 0;
            Assert.Equal(expected, f.Target.RestoreCalls);
            Assert.Equal(EcoQosJournalStatus.Pending, new EcoQosLeaseJournal(f.Memory).Read().Status);
            await f.Coordinator.ShutdownAsync(); Assert.Equal(expected, f.Target.RestoreCalls); Assert.False(f.Gate.IsHeld);
            using var next = new Fixture(f.Memory);
            Assert.Null(next.Coordinator.Prepare(next.Admission)); Assert.True(next.Coordinator.LastReceipt!.PendingJournal);
            Assert.Equal(0, next.EligibilityTakes); Assert.Equal(0, next.Target.OpenCalls); next.NoWrites();
            Assert.Equal(1, f.Target.ApplyCalls); Assert.Equal(expected, f.Target.RestoreCalls);
        }
        finally { f.Evidence.FinishLate(); }
    }

    [Fact]
    public async Task UnconfirmedDurableIntentAcknowledgementIsNotASetterAndRestartCannotConsumeEligibility()
    {
        using var f = new Fixture(); var offer = f.Offer();
        f.Memory.Publication = (_, phase) => phase == EcoQosJournalPhase.Intent ? EcoQosFixturePublication.CommitThenUnconfirmed : EcoQosFixturePublication.Accept;
        var result = await f.Coordinator.ApproveAsync(offer, true).WaitAsync(TestDeadline);
        f.NoWrites(); Assert.True(result.PendingJournal); Assert.Equal(ClosedLoopTrialOutcome.RecoveryRequired, result.Outcome);
        Assert.Equal(EcoQosJournalPhase.Intent, new EcoQosLeaseJournal(f.Memory).Read().Latest!.Phase);
        await f.Coordinator.ShutdownAsync();
        using var next = new Fixture(f.Memory);
        Assert.Null(next.Coordinator.Prepare(next.Admission)); Assert.True(next.Coordinator.LastReceipt!.PendingJournal);
        Assert.Equal(0, next.EligibilityTakes); Assert.Equal(0, next.Target.OpenCalls); next.NoWrites();
    }
}
