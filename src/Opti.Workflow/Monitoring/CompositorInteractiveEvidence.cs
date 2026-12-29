using System.Text.Json.Serialization;

namespace Opti.Workflow.Monitoring;

// Source-only review model. No production source issues these tokens; actual future
// custody must identify the local interactive session, retire on lock/switch/detach
// or owner loss, and bind one fixed provider to native QPC and exact monitor window.
// Numeric session/display/window/process IDs must never be published.
internal sealed class CompositorInteractiveScope(object owner, MonitoringReadDomain domain, object compositorSource,
    object? ownDispatcherSource = null) : IDisposable
{
    private int _retired;
    private readonly object _owner = owner ?? throw new ArgumentNullException(nameof(owner));
    internal MonitoringReadDomain Domain { get; } = domain ?? throw new ArgumentNullException(nameof(domain));
    internal object CompositorSource { get; } = compositorSource ?? throw new ArgumentNullException(nameof(compositorSource));
    internal object? OwnDispatcherSource { get; } = ownDispatcherSource;
    internal bool Owns(object exactOwner) => Volatile.Read(ref _retired) == 0 && ReferenceEquals(_owner, exactOwner);
    internal CompositorWindowClaim? ClaimWindow(object exactOwner) => Owns(exactOwner) ? new(this, exactOwner) : null;
    public void Dispose() => Interlocked.Exchange(ref _retired, 1);
    public override string ToString() => "Local interactive review scope";
}

// Exact private run claim, established before the fixture runner starts. Its existing
// one-use lease is sealed by that runner's timing ledger only. Equal ticks, domain or
// slot numbers in another run cannot substitute that result. No production minting route.
internal sealed class CompositorWindowClaim(CompositorInteractiveScope scope, object owner)
{
    internal MonitoringTimingRunClaim RunClaim { get; } = new(scope.Domain);
    internal bool Matches(object exactOwner, CompositorInteractiveScope exactScope, MonitoringTimingLedger ledger) =>
        ReferenceEquals(scope, exactScope) && ReferenceEquals(owner, exactOwner) &&
        scope.Owns(exactOwner) && ledger.MatchesFixtureRun(RunClaim);
    public override string ToString() => "Private compositor window claim";
}

internal enum CompositorReadState { Unknown, Succeeded, Failed }
internal enum CompositorPairState { Unconfirmed, LegacyAggregateObserved }
internal enum CompositorCounterProgress { Unconfirmed, NoProgressObserved, ProgressObserved }
internal enum OwnDispatcherPulseState { Unconfirmed, OwnCallbackDelayObserved }

/// <summary>One provider read only. Legacy DWM timing query must pass NULL HWND
/// on supported modern Windows. These fields are aggregate/reporting context,
/// not display-specific or game frame observations. No native implementation here.</summary>
internal sealed record CompositorReadReceipt([property: JsonIgnore] CompositorInteractiveScope Scope,
    [property: JsonIgnore] CompositorWindowClaim Claim, [property: JsonIgnore] object Source, [property: JsonIgnore] MonitoringReadDomain Domain,
    [property: JsonIgnore] int Slot, [property: JsonIgnore] long StartedTick, [property: JsonIgnore] long CompletedTick,
    [property: JsonIgnore] long Frequency, [property: JsonIgnore] CompositorReadState State,
    [property: JsonIgnore] ulong? FrameCounter, [property: JsonIgnore] ulong? RefreshCounter,
    [property: JsonIgnore] ulong? ComposeQpc, [property: JsonIgnore] uint? OutstandingFrames)
{
    public override string ToString() => "Local compositor read";
}

/// <summary>Optional future callback on Opti's own exact UI dispatcher only.
/// No GetQueueStatus/GetGUIThreadInfo, no other app/thread message access or injected input.
/// A callback delay is not an OS input delivery or game-input latency measurement.</summary>
internal sealed record OwnDispatcherPulseReceipt([property: JsonIgnore] CompositorInteractiveScope Scope,
    [property: JsonIgnore] CompositorWindowClaim Claim, [property: JsonIgnore] object Source, [property: JsonIgnore] MonitoringReadDomain Domain,
    [property: JsonIgnore] int Slot, [property: JsonIgnore] long PostedTick, [property: JsonIgnore] long AcknowledgedTick,
    [property: JsonIgnore] long Frequency, [property: JsonIgnore] bool Acknowledged)
{
    public override string ToString() => "Own dispatcher callback receipt";
}

/// <summary>Detached bounded local context. No raw clock ticks, process/session/window/display IDs,
/// actual FPS, queue length, render latency, inferred cause or mutation authority.</summary>
internal sealed record CompositorInteractiveEvidence(CompositorPairState Compositor,
    CompositorCounterProgress FrameCounterProgress, CompositorCounterProgress RefreshCounterProgress,
    uint? FirstReportedOutstanding, uint? LastReportedOutstanding, OwnDispatcherPulseState OwnDispatcher,
    double? OwnCallbackDelayMs)
{
    internal bool HasTargetFrameEvidence => false;
    internal bool HasPerDisplayEvidence => false;
    internal bool HasGlobalInteractiveQueueEvidence => false;
    internal bool HasMeasuredInputLatency => false;
    internal bool CanInferCause => false;
    internal bool CanAuthorizeAction => false;
}

internal static class CompositorInteractiveReview
{
    private static readonly TimeSpan Freshness = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ReadBudget = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan PairMinimum = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PairMaximum = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PulseBudget = TimeSpan.FromSeconds(2);

    /// <summary>Pure review of a completed exact passive window. Source tickets must bind a
    /// held local scope AND exact clock domain, adjacent accepted slots and actual read brackets.
    /// No default native call, DWM restart, scheduler/priority change, GUI callback or activation.
    /// Microsoft discourages legacy queued-present timing; per-window use was removed.
    /// https://learn.microsoft.com/en-us/windows/win32/w8cookbook/queued-present-model-is-being-deprecated
    /// https://learn.microsoft.com/en-us/windows/win32/api/dwmapi/ns-dwmapi-dwm_timing_info
    /// https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getqueuestatus
    /// </summary>
    internal static CompositorInteractiveEvidence Evaluate(object owner, CompositorInteractiveScope scope,
        CompositorWindowClaim claim, MonitoringResult window, CompositorReadReceipt? first, CompositorReadReceipt? last,
        OwnDispatcherPulseReceipt? pulse = null)
    {
        // This is optional diagnostic evidence. A failed clock, overflow, malformed
        // context or source exception must not escape to the primary observation/UI.
        try { return EvaluateCore(owner, scope, claim, window, first, last, pulse); }
        catch (Exception) { return Empty(); }
    }

    private static CompositorInteractiveEvidence Empty() => new(CompositorPairState.Unconfirmed, CompositorCounterProgress.Unconfirmed,
        CompositorCounterProgress.Unconfirmed, null, null, OwnDispatcherPulseState.Unconfirmed, null);

    private static CompositorInteractiveEvidence EvaluateCore(object owner, CompositorInteractiveScope scope,
        CompositorWindowClaim claim, MonitoringResult window, CompositorReadReceipt? first, CompositorReadReceipt? last,
        OwnDispatcherPulseReceipt? pulse)
    {
        if (scope is null || claim is null || window is null || !scope.Owns(owner) || window.Cancelled || window.Duration != MonitoringDuration.Minutes5 ||
            window.ExpectedSamples != 60 || window.AttemptedSamples < 0 || window.SkippedSamples < 0 ||
            (long)window.AttemptedSamples + window.SkippedSamples != 60 ||
            MonitoringTimingLedger.ForExactResult(window) is not { Frequency: > 0 } ledger ||
            ledger.Slots.Count != 60 || !ledger.MatchesClockOwner(scope.Domain) || !claim.Matches(owner, scope, ledger))
            return Empty();
        var clock = scope.Domain.Clock;
        bool Fresh()
        {
            if (!scope.Owns(owner) || clock.TimestampFrequency != ledger.Frequency) return false;
            var age = clock.GetElapsedTime(ledger.EndTick, clock.GetTimestamp());
            var utcAge = clock.GetUtcNow() - window.EndedUtc;
            return age >= TimeSpan.Zero && age <= Freshness && utcAge >= TimeSpan.Zero && utcAge <= Freshness &&
                (age - utcAge).Duration() <= TimeSpan.FromSeconds(5);
        }
        if (!Fresh()) return Empty();
        var validated = DiagnosticDecisionEngine.ValidatedDetails(window, null, clock.GetUtcNow());
        if (!validated.LedgerValid || !validated.ClockAligned ||
            window.Elapsed < TimeSpan.FromMinutes(5) || window.Elapsed > TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(5)))
            return Empty();

        bool SlotBracket(int slot, long start, long end, long frequency, TimeSpan budget)
        {
            if (frequency != ledger.Frequency || clock.TimestampFrequency != frequency ||
                slot < 0 || slot >= ledger.Slots.Count || ledger.Slots[slot] is not { State: MonitoringSlotState.Completed } accepted ||
                accepted.Slot != slot || start < accepted.ScheduledTick || end < start || end >= ledger.EndTick)
                return false;
            long next;
            try { next = checked(accepted.ScheduledTick + checked(frequency * 5)); }
            catch (OverflowException) { return false; }
            // Half-open slot; do not carry a native operation into the next slot.
            return end < next && clock.GetElapsedTime(start, end) is var elapsed &&
                elapsed >= TimeSpan.Zero && elapsed <= budget;
        }
        bool DwmValid(CompositorReadReceipt read) =>
            ReferenceEquals(read.Scope, scope) && ReferenceEquals(read.Claim, claim) &&
            ReferenceEquals(read.Source, scope.CompositorSource) &&
            ReferenceEquals(read.Domain, scope.Domain) && read.State == CompositorReadState.Succeeded &&
            SlotBracket(read.Slot, read.StartedTick, read.CompletedTick, read.Frequency, ReadBudget) &&
            read.FrameCounter is > 0 && read.RefreshCounter is > 0 &&
            read.ComposeQpc is > 0 and <= long.MaxValue && read.CompletedTick >= 0 &&
            read.ComposeQpc.Value <= (ulong)read.CompletedTick && read.OutstandingFrames is null or <= 4096;

        var result = Empty();
        if (first is not null && last is not null && DwmValid(first) && DwmValid(last) &&
            last.Slot == first.Slot + 1 && last.StartedTick >= first.CompletedTick &&
            clock.GetElapsedTime(first.CompletedTick, last.StartedTick) is var separation &&
            separation >= PairMinimum && separation <= PairMaximum &&
            last.FrameCounter >= first.FrameCounter && last.RefreshCounter >= first.RefreshCounter &&
            last.ComposeQpc >= first.ComposeQpc &&
            (last.FrameCounter == first.FrameCounter || last.ComposeQpc > first.ComposeQpc))
        {
            // No rate calculation or extrapolation from sparse counter observations.
            // Gauge values are two reported snapshots, not sustained queued work,
            // and equal counters do not imply that DWM is idle, hung or healthy.
            result = result with
            {
                Compositor = CompositorPairState.LegacyAggregateObserved,
                FrameCounterProgress = Progress(first.FrameCounter!.Value, last.FrameCounter!.Value),
                RefreshCounterProgress = Progress(first.RefreshCounter!.Value, last.RefreshCounter!.Value),
                FirstReportedOutstanding = first.OutstandingFrames,
                LastReportedOutstanding = last.OutstandingFrames,
            };
        }

        // Independent, optional own-dispatcher evidence. Not inferred from DWM or a
        // worker thread; no global queue/API message flags, no number of input events.
        if (pulse is { Acknowledged: true } && scope.OwnDispatcherSource is { } ownSource &&
            ReferenceEquals(pulse.Scope, scope) && ReferenceEquals(pulse.Claim, claim) && ReferenceEquals(pulse.Source, ownSource) &&
            ReferenceEquals(pulse.Domain, scope.Domain) &&
            SlotBracket(pulse.Slot, pulse.PostedTick, pulse.AcknowledgedTick, pulse.Frequency, PulseBudget))
        {
            var elapsed = clock.GetElapsedTime(pulse.PostedTick, pulse.AcknowledgedTick);
            result = result with { OwnDispatcher = OwnDispatcherPulseState.OwnCallbackDelayObserved,
                OwnCallbackDelayMs = elapsed.TotalMilliseconds };
        }
        return Fresh() ? result : Empty();
    }

    private static CompositorCounterProgress Progress(ulong first, ulong last) =>
        last > first ? CompositorCounterProgress.ProgressObserved : CompositorCounterProgress.NoProgressObserved;
}
