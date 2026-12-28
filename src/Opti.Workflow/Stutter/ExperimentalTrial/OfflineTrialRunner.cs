using Opti.Workflow.Game;

namespace Opti.Workflow.Stutter.ExperimentalTrial;

/// <summary>One reversible trial of an invented value, never a native action executor.</summary>
internal sealed class OfflineTrialRunner : IDisposable
{
    internal static readonly TimeSpan ReviewLifetime = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan ConsentLifetime = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan TrialLifetime = TimeSpan.FromSeconds(30);
    private readonly FakeTrialBackend _backend;
    private readonly FakeTrialJournal _journal;
    private readonly BackgroundActionGate _gate;
    private readonly FakeTrialClock _clock;
    private readonly object _sync = new();
    private bool _disposed;
    private OfflineTrialPlan? _review;
    private OfflineTrialConsent? _consent;
    private Active? _active;

    private sealed class Active(OfflineTrialPlan plan, TrialIntent intent, IDisposable lease, long startedAt)
    {
        internal OfflineTrialPlan Plan { get; } = plan;
        internal TrialIntent Intent { get; } = intent;
        internal IDisposable Lease { get; } = lease;
        internal long StartedAt { get; } = startedAt;
        internal bool ApplyReadback { get; set; }
    }

    internal OfflineTrialRunner(FakeTrialBackend backend, FakeTrialJournal journal, BackgroundActionGate gate, FakeTrialClock clock)
        => (_backend, _journal, _gate, _clock) = (backend, journal, gate, clock);

    // Test/fixed-fixture use only. Never published by the facade or accepted from a report.
    internal Guid? ActiveId { get { lock (_sync) return _active?.Intent.Id; } }

    internal TrialReview Review(TrialBaseline baseline, double minimumRelativeImprovement)
    {
        lock (_sync)
        {
            _review = null;
            _consent = null;
            if (_disposed || _active is not null || _gate.IsHeld) return new(null, TrialDemoReason.Busy);
            var context = _backend.Context;
            var reason = ContextReason(context);
            if (reason != TrialDemoReason.None) return new(null, reason);
            if (!baseline.Complete || !baseline.Independent || baseline.ObservedAt <= 0 || Expired(baseline.ObservedAt, ReviewLifetime))
                return new(null, TrialDemoReason.IncompleteEvidence);
            if (baseline.SampleId <= 0 || !MetricValid(baseline.Milliseconds) ||
                !double.IsFinite(minimumRelativeImprovement) || minimumRelativeImprovement is <= 0 or >= 1)
                return new(null, TrialDemoReason.InvalidFixture);
            if (!_journal.Read().CanStart) return new(null, TrialDemoReason.JournalUnconfirmed);
            if (_backend.Read() is not { } before || before.Target != baseline.Target || !before.Target.IsValid ||
                before.Revision is < 0 or > long.MaxValue - 2 || before.Value != TrialValue.Original || before.Owner is not null)
                return new(null, TrialDemoReason.OwnershipUnconfirmed);
            return new(_review = new(before, context, baseline, minimumRelativeImprovement, _clock.Now), TrialDemoReason.None);
        }
    }

    internal OfflineTrialConsent? Confirm(OfflineTrialPlan plan, bool explicitlyApproved)
    {
        lock (_sync)
        {
            if (_disposed || !ReferenceEquals(_review, plan)) return null;
            _review = null; // Decline or an expired review is never reusable.
            _consent = null;
            if (!explicitlyApproved || Expired(plan.ReviewedAt, ReviewLifetime)
                || FreshReason(plan, cancellationToken: default) != TrialDemoReason.None || !_journal.Read().CanStart)
                return null;
            return _consent = new(plan, _clock.Now);
        }
    }

    internal TrialStart Begin(OfflineTrialConsent? consent, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            if (_disposed || _active is not null || consent is null || !ReferenceEquals(_consent, consent))
                return Stopped(Reject(TrialDemoReason.ConsentNotCurrent));
            _consent = null; // Consume once, even when a later gate refuses the attempt.
            if (Expired(consent.ApprovedAt, ConsentLifetime) || Expired(consent.Plan.ReviewedAt, ReviewLifetime))
                return Stopped(Reject(TrialDemoReason.ConsentExpired));
            if (cancellationToken.IsCancellationRequested) return Stopped(Reject(TrialDemoReason.Cancelled));
            IDisposable? lease = _gate.TryAcquire();
            if (lease is null) return Stopped(Reject(TrialDemoReason.Busy));
            try
            {
                var reason = FreshReason(consent.Plan, cancellationToken);
                if (reason != TrialDemoReason.None) return Stopped(Reject(reason));
                if (!_journal.Read().CanStart) return Stopped(Reject(TrialDemoReason.JournalUnconfirmed, TrialDemoOutcome.RecoveryReviewRequired));

                var intent = new TrialIntent(Guid.NewGuid(), consent.Plan.Before);
                if (!_journal.Append(intent) || !OpenIntent(intent, requireApplied: false))
                    return Stopped(Reject(TrialDemoReason.JournalUnconfirmed, TrialDemoOutcome.RecoveryReviewRequired));
                var active = _active = new(consent.Plan, intent, lease, _clock.Now);
                lease = null;
                reason = FreshReason(consent.Plan, cancellationToken);
                if (reason != TrialDemoReason.None) return Stopped(CloseWithoutWrite(active, reason));
                if (!OpenIntent(intent, requireApplied: false))
                    return Stopped(Unresolved(active, TrialDemoReason.JournalUnconfirmed));
                if (cancellationToken.IsCancellationRequested)
                    return Stopped(CloseWithoutWrite(active, TrialDemoReason.Cancelled));

                var write = _backend.Apply(intent);
                if (write == FakeWriteResult.Refused) return Stopped(CloseWithoutWrite(active, TrialDemoReason.ApplyRefused));
                active.ApplyReadback = _backend.Read() == intent.Applied;
                // An actual exact independent read, not the desired value or the write acknowledgement.
                if (write != FakeWriteResult.Accepted || !active.ApplyReadback)
                    return Stopped(active.ApplyReadback
                        ? Restore(active, TrialDemoReason.ApplyUnconfirmed, TrialDemoComparison.NotRun)
                        : Unresolved(active, TrialDemoReason.ApplyUnconfirmed));
                if (!_journal.MarkApplied(intent) || !OpenIntent(intent, requireApplied: true))
                    return Stopped(Restore(active, TrialDemoReason.JournalUnconfirmed, TrialDemoComparison.NotRun));
                if (cancellationToken.IsCancellationRequested)
                    return Stopped(Restore(active, TrialDemoReason.Cancelled, TrialDemoComparison.NotRun));
                return new(true, null);
            }
            finally { lease?.Dispose(); }
        }
    }

    internal TrialDemoReceipt Complete(TrialAfter after, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            if (_active is not { } active) return Reject(TrialDemoReason.TrialNotActive);
            if (cancellationToken.IsCancellationRequested)
                return Restore(active, TrialDemoReason.Cancelled, TrialDemoComparison.NotRun);
            if (Expired(active.StartedAt, TrialLifetime))
                return Restore(active, TrialDemoReason.TimedOut, TrialDemoComparison.NotRun);
            if (!OpenIntent(active.Intent, requireApplied: true)) return Unresolved(active, TrialDemoReason.JournalUnconfirmed);
            if (_backend.Read() is not { } current) return Unresolved(active, TrialDemoReason.OwnershipUnconfirmed);
            if (current != active.Intent.Applied) return Unresolved(active, TrialDemoReason.ExternalValueChanged);
            if (_backend.Context != active.Plan.Context)
                return Restore(active, TrialDemoReason.SnapshotChanged, TrialDemoComparison.Insufficient);
            var baseline = active.Plan.Baseline;
            if (after.TrialId != active.Intent.Id || after.Target != baseline.Target || after.SampleId <= 0 ||
                after.SampleId == baseline.SampleId || after.ObservedAt <= active.StartedAt || after.ObservedAt > _clock.Now ||
                !after.Independent || !after.Complete || !after.SameScenario || !MetricValid(after.Milliseconds))
                return Restore(active, TrialDemoReason.ComparisonInsufficient, TrialDemoComparison.Insufficient);

            bool improved = after.NoRegression && after.Milliseconds < baseline.Milliseconds &&
                (baseline.Milliseconds - after.Milliseconds) / baseline.Milliseconds >= active.Plan.MinimumRelativeImprovement;
            // Even the positive synthetic comparison is rolled back; never retain an applied value.
            return Restore(active, improved ? TrialDemoReason.SyntheticImprovement : TrialDemoReason.NoVerifiedImprovement,
                improved ? TrialDemoComparison.HypotheticalImprovement : TrialDemoComparison.NoVerifiedImprovement);
        }
    }

    internal TrialDemoReceipt Stop()
    {
        lock (_sync)
        {
            _review = null;
            _consent = null;
            return _active is { } active ? Restore(active, TrialDemoReason.Cancelled, TrialDemoComparison.NotRun)
                : Reject(TrialDemoReason.Cancelled);
        }
    }

    private TrialDemoReceipt CloseWithoutWrite(Active active, TrialDemoReason reason)
    {
        if (!OpenIntent(active.Intent, requireApplied: false) || !_journal.Retire(active.Intent, restored: false) ||
            !Retired(active.Intent, restored: false)) return Unresolved(active, TrialDemoReason.JournalUnconfirmed);
        return End(active, new(TrialDemoOutcome.NoAction, reason, true, false, TrialDemoComparison.NotRun, false, true));
    }

    private TrialDemoReceipt Restore(Active active, TrialDemoReason reason, TrialDemoComparison comparison)
    {
        // An unrecorded application receipt still permits a single owned restore only if the exact intent remains readable.
        if (!OpenIntent(active.Intent, requireApplied: null)) return Unresolved(active, TrialDemoReason.JournalUnconfirmed, comparison);
        if (_backend.Read() is not { } current) return Unresolved(active, TrialDemoReason.OwnershipUnconfirmed, comparison);
        if (current != active.Intent.Applied) return Unresolved(active, TrialDemoReason.ExternalValueChanged, comparison);
        var write = _backend.Restore(active.Intent); // The fake backend rechecks its exact owned snapshot atomically.
        var readback = _backend.Read();
        bool verified = write == FakeWriteResult.Accepted && readback == active.Intent.Restored;
        if (!verified) return Unresolved(active, TrialDemoReason.RestoreUnconfirmed, comparison);
        if (!_journal.Retire(active.Intent, restored: true) || !Retired(active.Intent, restored: true))
            return End(active, new(TrialDemoOutcome.RecoveryReviewRequired, TrialDemoReason.JournalUnconfirmed,
                true, active.ApplyReadback, comparison, true, false));
        var outcome = comparison == TrialDemoComparison.HypotheticalImprovement
            ? TrialDemoOutcome.TrialEffectObservedAndReverted : TrialDemoOutcome.TrialReverted;
        return End(active, new(outcome, reason, true, active.ApplyReadback, comparison, true, true));
    }

    private TrialDemoReceipt Unresolved(Active active, TrialDemoReason reason, TrialDemoComparison comparison = TrialDemoComparison.NotRun)
        => End(active, new(TrialDemoOutcome.RecoveryReviewRequired, reason, true, active.ApplyReadback, comparison, false, false));

    private TrialDemoReceipt End(Active active, TrialDemoReceipt receipt)
    {
        _active = null;
        active.Lease.Dispose();
        // An unresolved fake journal row stays active; a new review cannot mistake it for no previous trial.
        return receipt;
    }

    private bool OpenIntent(TrialIntent intent, bool? requireApplied)
        => _journal.Read() is { Available: true, Row: { Retired: false } row } && row.Intent == intent &&
            (requireApplied is null || row.ApplyReadback == requireApplied);

    private bool Retired(TrialIntent intent, bool restored)
        => _journal.Read() is { Available: true, Row: { Retired: true } row } && row.Intent == intent && row.RestoreReadback == restored;

    private bool Expired(long at, TimeSpan lifetime) => _clock.Now < at || _clock.Now - at >= lifetime.Ticks;

    private TrialDemoReason FreshReason(OfflineTrialPlan plan, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return TrialDemoReason.Cancelled;
        if (Expired(plan.Baseline.ObservedAt, ReviewLifetime)) return TrialDemoReason.IncompleteEvidence;
        var reason = ContextReason(_backend.Context);
        if (reason != TrialDemoReason.None) return reason;
        if (_backend.Context != plan.Context) return TrialDemoReason.SnapshotChanged;
        if (_backend.Read() is not { } current) return TrialDemoReason.OwnershipUnconfirmed;
        return current != plan.Before ? TrialDemoReason.SnapshotChanged : TrialDemoReason.None;
    }

    private static TrialDemoReason ContextReason(TrialContext context)
        => context.Source != TrialSource.SyntheticTargeted ? TrialDemoReason.UnsupportedSource
            : !context.Complete ? TrialDemoReason.IncompleteEvidence
            : !context.Eligible ? TrialDemoReason.ProtectedContext
            : !context.OwnerVerified ? TrialDemoReason.OwnershipUnconfirmed : TrialDemoReason.None;

    private static bool MetricValid(double value) => double.IsFinite(value) && value is >= 0.001 and <= 60_000;

    internal static TrialDemoReceipt Reject(TrialDemoReason reason, TrialDemoOutcome outcome = TrialDemoOutcome.NoAction)
        => new(outcome, reason, false, false, TrialDemoComparison.NotRun, false, false);
    private static TrialStart Stopped(TrialDemoReceipt receipt) => new(false, receipt);

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _ = Stop(); // Explicit one-time cleanup; never repeat an unresolved restoration.
        }
    }
}
