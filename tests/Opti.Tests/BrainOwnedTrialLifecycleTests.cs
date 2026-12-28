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
/// Only invented target/counter values are supplied; no Windows/native process is opened.
/// The owned-file case exercises the existing Linux-only held fixture, not production custody.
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

    public enum EvidenceMode { Relief, NoGain, ProtectedRegression, MissingTarget, Delayed }
    private sealed class EvidenceSource(TrialClock clock, EcoQosSyntheticTargetSource target,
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
            Assert.Equal(target.Target, scope.Target);
            Assert.Equal(EcoQosPowerTuple.Applied, target.Policy);
            Assert.Equal(persisted.Intent.Lease, target.OwnedLease);
            Assert.Equal(EcoQosDurableTarget.From(scope.Target), persisted.Intent.Target);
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
            Evidence = new(Clock, Target, Journal, Timeline);
            Coordinator = new(Lease, Evidence, Clock);
            Target.BeforeApply = () => { Assert.Equal(EcoQosJournalPhase.Intent, Journal.Read().Latest!.Phase); Timeline.Add("apply"); };
            Target.BeforeRestore = () => { Assert.Equal(EcoQosJournalPhase.RestoreIntent, Journal.Read().Latest!.Phase); Timeline.Add("restore"); };
            Admission = NewAdmission();
        }
        internal ClosedLoopTrialAdmission NewAdmission()
        {
            var end = Clock.GetUtcNow(); var start = end.AddMinutes(-5);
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
            var game = new ForegroundGame("SyntheticGame", Target.Game.Pid, Target.Game.CreationToken, Target.Owner.InteractiveSession, (nint)88);
            bool taken = false;
            bool Take(out ForegroundGame selectedGame, out BackgroundFocusProcess selectedTarget)
            {
                selectedGame = game; selectedTarget = Target.Target; EligibilityTakes++;
                if (taken) return false;
                taken = true; return true;
            }
            return new(new object(), brain, final, reliability, report, decision, () => OwnerCurrent, OwnerLifetime.Token, Take);
        }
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
