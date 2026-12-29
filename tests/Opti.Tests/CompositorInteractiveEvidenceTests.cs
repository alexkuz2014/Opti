using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class CompositorInteractiveEvidenceTests
{
    private sealed class Clock : TimeProvider
    {
        private long ticks;
        internal bool ThrowUtc, ThrowTimestamp;
        internal int FrequencyQueries, ThrowOnFrequencyQuery = int.MaxValue;
        public override long TimestampFrequency => ++FrequencyQueries == ThrowOnFrequencyQuery
            ? throw new InvalidOperationException("fixture frequency") : TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ThrowTimestamp ? throw new InvalidOperationException("fixture timestamp") : ticks;
        public override DateTimeOffset GetUtcNow() => ThrowUtc ? throw new InvalidOperationException("fixture UTC")
            : DateTimeOffset.UnixEpoch.AddYears(55).AddTicks(ticks);
        internal void Advance(TimeSpan by) => ticks += by.Ticks;
        internal void ResetTicks() => ticks = 0;
        internal Task Delay(TimeSpan by, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Advance(by); return Task.CompletedTask; }
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly Clock Clock = new();
        internal readonly object Owner = new(), Source = new(), OwnDispatcher = new();
        internal readonly MonitoringReadDomain Domain;
        internal readonly CompositorInteractiveScope Scope;
        internal readonly CompositorWindowClaim Claim;
        internal MonitoringResult Window = null!;
        internal CompositorReadReceipt First = null!, Last = null!;
        internal OwnDispatcherPulseReceipt Pulse = null!;

        private Fixture()
        {
            Domain = new(Clock);
            Scope = new(Owner, Domain, Source, OwnDispatcher);
            Claim = Scope.ClaimWindow(Owner)!;
        }

        internal Task<MonitoringResult> RunWindow(CompositorWindowClaim claim) =>
            new MonitoringRunner(Clock, Clock.Delay, readDomain: Domain, fixtureRunClaim: claim.RunClaim)
                .RunAsync(MonitoringDuration.Minutes5, () =>
                {
                    var sample = MonitoringSample.Unknown();
                    sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(40);
                    sample[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(50);
                    sample[MonitoringMetric.CommitUsedPercent] = MetricReading.Valid(50);
                    return Task.FromResult(sample);
                }, null, default);

        internal static async Task<Fixture> Build()
        {
            var f = new Fixture();
            f.Window = await f.RunWindow(f.Claim);
            var ledger = Assert.IsType<MonitoringTimingLedger>(MonitoringTimingLedger.ForExactResult(f.Window));
            long a = ledger.Slots[10].ScheduledTick, b = ledger.Slots[11].ScheduledTick;
            f.First = new(f.Scope, f.Claim, f.Source, f.Domain, 10, a, a + TimeSpan.FromMilliseconds(20).Ticks,
                f.Clock.TimestampFrequency, CompositorReadState.Succeeded, 100, 200, (ulong)a, 1);
            f.Last = new(f.Scope, f.Claim, f.Source, f.Domain, 11, b, b + TimeSpan.FromMilliseconds(20).Ticks,
                f.Clock.TimestampFrequency, CompositorReadState.Succeeded, 110, 220, (ulong)b, 2);
            f.Pulse = new(f.Scope, f.Claim, f.OwnDispatcher, f.Domain, 11, b + TimeSpan.FromMilliseconds(100).Ticks,
                b + TimeSpan.FromMilliseconds(175).Ticks, f.Clock.TimestampFrequency, true);
            return f;
        }

        internal CompositorInteractiveEvidence Review() =>
            CompositorInteractiveReview.Evaluate(Owner, Scope, Claim, Window, First, Last, Pulse);
        public void Dispose() => Scope.Dispose();
    }

    [Fact]
    public async Task ExactAcceptedWindowAndScopeProduceOnlyLegacyContextAndIndependentOwnCallbackDelay()
    {
        using var f = await Fixture.Build();
        var result = f.Review();
        Assert.Equal(CompositorPairState.LegacyAggregateObserved, result.Compositor);
        Assert.Equal(CompositorCounterProgress.ProgressObserved, result.FrameCounterProgress);
        Assert.Equal(CompositorCounterProgress.ProgressObserved, result.RefreshCounterProgress);
        Assert.Equal(1u, result.FirstReportedOutstanding);
        Assert.Equal(2u, result.LastReportedOutstanding);
        Assert.Equal(OwnDispatcherPulseState.OwnCallbackDelayObserved, result.OwnDispatcher);
        Assert.Equal(75d, result.OwnCallbackDelayMs);
        Assert.False(result.HasTargetFrameEvidence);
        Assert.False(result.HasPerDisplayEvidence);
        Assert.False(result.HasGlobalInteractiveQueueEvidence);
        Assert.False(result.HasMeasuredInputLatency);
        Assert.False(result.CanInferCause);
        Assert.False(result.CanAuthorizeAction);
        Assert.Equal("{}", System.Text.Json.JsonSerializer.Serialize(f.First));
        Assert.Equal("{}", System.Text.Json.JsonSerializer.Serialize(f.Pulse));
        var json = System.Text.Json.JsonSerializer.Serialize(result);
        foreach (var raw in new[] { "StartedTick", "ComposeQpc", "Frequency", "Source", "Scope" })
            Assert.DoesNotContain(raw, json);
    }

    [Fact]
    public async Task ZeroGaugeAndNoCounterProgressAreOnlyReportedSnapshotsNotCauseOrHeadroom()
    {
        using var f = await Fixture.Build();
        f.First = f.First with { OutstandingFrames = 0 };
        f.Last = f.Last with { OutstandingFrames = null, FrameCounter = f.First.FrameCounter,
            RefreshCounter = f.First.RefreshCounter, ComposeQpc = f.First.ComposeQpc };
        var result = f.Review();
        Assert.Equal(CompositorPairState.LegacyAggregateObserved, result.Compositor);
        Assert.Equal(CompositorCounterProgress.NoProgressObserved, result.FrameCounterProgress);
        Assert.Equal(CompositorCounterProgress.NoProgressObserved, result.RefreshCounterProgress);
        Assert.Equal(0u, result.FirstReportedOutstanding);
        Assert.Null(result.LastReportedOutstanding);
        Assert.False(result.CanInferCause);
    }

    [Theory]
    [InlineData("foreign-owner")]
    [InlineData("retired")]
    [InlineData("copied-window")]
    [InlineData("expired")]
    public async Task OwnerWindowAndFreshnessLossWithholdBothLanes(string issue)
    {
        using var f = await Fixture.Build();
        object owner = f.Owner;
        switch (issue)
        {
            case "foreign-owner": owner = new object(); break;
            case "retired": f.Scope.Dispose(); break;
            case "copied-window": f.Window = f.Window with { }; break;
            case "expired": f.Clock.Advance(TimeSpan.FromMinutes(3)); break;
        }
        var result = CompositorInteractiveReview.Evaluate(owner, f.Scope, f.Claim, f.Window, f.First, f.Last, f.Pulse);
        Assert.Equal(CompositorPairState.Unconfirmed, result.Compositor);
        Assert.Equal(OwnDispatcherPulseState.Unconfirmed, result.OwnDispatcher);
        Assert.Null(result.FirstReportedOutstanding);
        Assert.Null(result.OwnCallbackDelayMs);
    }

    [Fact]
    public async Task SameDomainSameTickDifferentRunCannotReuseOriginalReceiptsOrClaim()
    {
        using var f = await Fixture.Build();
        var original = Assert.IsType<MonitoringTimingLedger>(MonitoringTimingLedger.ForExactResult(f.Window));
        f.Clock.ResetTicks();
        var differentClaim = f.Scope.ClaimWindow(f.Owner)!;
        var different = await f.RunWindow(differentClaim);
        var other = Assert.IsType<MonitoringTimingLedger>(MonitoringTimingLedger.ForExactResult(different));
        Assert.Equal(original.StartTick, other.StartTick);
        Assert.Equal(original.EndTick, other.EndTick);
        Assert.True(other.MatchesClockOwner(f.Domain));
        Assert.True(other.MatchesFixtureRun(differentClaim.RunClaim));
        Assert.False(other.MatchesFixtureRun(f.Claim.RunClaim));
        foreach (var claim in new[] { f.Claim, differentClaim })
        {
            var result = CompositorInteractiveReview.Evaluate(f.Owner, f.Scope, claim, different, f.First, f.Last, f.Pulse);
            Assert.Equal(CompositorPairState.Unconfirmed, result.Compositor);
            Assert.Equal(OwnDispatcherPulseState.Unconfirmed, result.OwnDispatcher);
        }
        f.Clock.ResetTicks();
        var replay = await f.RunWindow(f.Claim);
        var replayLedger = Assert.IsType<MonitoringTimingLedger>(MonitoringTimingLedger.ForExactResult(replay));
        Assert.False(replayLedger.MatchesFixtureRun(f.Claim.RunClaim));
        var refused = CompositorInteractiveReview.Evaluate(f.Owner, f.Scope, f.Claim, replay, f.First, f.Last, f.Pulse);
        Assert.Equal(CompositorPairState.Unconfirmed, refused.Compositor);
        Assert.Equal(OwnDispatcherPulseState.Unconfirmed, refused.OwnDispatcher);
    }

    [Theory]
    [InlineData("utc")]
    [InlineData("timestamp")]
    [InlineData("frequency-in-fresh")]
    [InlineData("frequency-during-pair")]
    public async Task ClockExceptionIsTypedUnconfirmedNotAnEscapedFailure(string issue)
    {
        using var f = await Fixture.Build();
        f.Clock.FrequencyQueries = 0;
        switch (issue)
        {
            case "utc": f.Clock.ThrowUtc = true; break;
            case "timestamp": f.Clock.ThrowTimestamp = true; break;
            case "frequency-in-fresh": f.Clock.ThrowOnFrequencyQuery = 1; break;
            case "frequency-during-pair": f.Clock.ThrowOnFrequencyQuery = 3; break;
        }
        var result = f.Review();
        Assert.Equal(CompositorPairState.Unconfirmed, result.Compositor);
        Assert.Equal(OwnDispatcherPulseState.Unconfirmed, result.OwnDispatcher);
        Assert.Null(result.FirstReportedOutstanding);
        Assert.Null(result.OwnCallbackDelayMs);
    }

    [Theory]
    [InlineData("foreign-source")]
    [InlineData("foreign-domain")]
    [InlineData("foreign-scope")]
    [InlineData("counter-reset")]
    [InlineData("future-qpc")]
    [InlineData("stale-compose")]
    [InlineData("failed")]
    [InlineData("late")]
    [InlineData("slot-gap")]
    [InlineData("absurd-gauge")]
    [InlineData("frequency")]
    public async Task InvalidLegacyReadDoesNotBecomeQueueOrFrameEvidence(string issue)
    {
        using var f = await Fixture.Build();
        switch (issue)
        {
            case "foreign-source": f.Last = f.Last with { Source = new object() }; break;
            case "foreign-domain": f.Last = f.Last with { Domain = new MonitoringReadDomain(f.Clock) }; break;
            case "foreign-scope": f.Last = f.Last with { Scope = new(f.Owner, f.Domain, f.Source) }; break;
            case "counter-reset": f.Last = f.Last with { FrameCounter = 50 }; break;
            case "future-qpc": f.Last = f.Last with { ComposeQpc = (ulong)f.Last.CompletedTick + 1 }; break;
            case "stale-compose": f.Last = f.Last with { ComposeQpc = f.First.ComposeQpc }; break;
            case "failed": f.Last = f.Last with { State = CompositorReadState.Failed }; break;
            case "late": f.Last = f.Last with { CompletedTick = f.Last.StartedTick + TimeSpan.FromSeconds(1).Ticks }; break;
            case "slot-gap": f.Last = f.Last with { Slot = 12 }; break;
            case "absurd-gauge": f.Last = f.Last with { OutstandingFrames = uint.MaxValue }; break;
            case "frequency": f.Last = f.Last with { Frequency = 123 }; break;
        }
        var result = f.Review();
        Assert.Equal(CompositorPairState.Unconfirmed, result.Compositor);
        Assert.Null(result.FirstReportedOutstanding);
        Assert.Null(result.LastReportedOutstanding);
        Assert.Equal(OwnDispatcherPulseState.OwnCallbackDelayObserved, result.OwnDispatcher);
        Assert.False(result.HasTargetFrameEvidence);
    }

    [Theory]
    [InlineData("foreign-dispatcher")]
    [InlineData("cancelled")]
    [InlineData("negative")]
    [InlineData("late")]
    [InlineData("foreign-domain")]
    public async Task OwnCallbackRequiresActualAcknowledgmentAndExactDispatcherNoQueueFallback(string issue)
    {
        using var f = await Fixture.Build();
        switch (issue)
        {
            case "foreign-dispatcher": f.Pulse = f.Pulse with { Source = new object() }; break;
            case "cancelled": f.Pulse = f.Pulse with { Acknowledged = false }; break;
            case "negative": f.Pulse = f.Pulse with { AcknowledgedTick = f.Pulse.PostedTick - 1 }; break;
            case "late": f.Pulse = f.Pulse with { AcknowledgedTick = f.Pulse.PostedTick + TimeSpan.FromSeconds(3).Ticks }; break;
            case "foreign-domain": f.Pulse = f.Pulse with { Domain = new MonitoringReadDomain(f.Clock) }; break;
        }
        var result = f.Review();
        Assert.Equal(CompositorPairState.LegacyAggregateObserved, result.Compositor);
        Assert.Equal(OwnDispatcherPulseState.Unconfirmed, result.OwnDispatcher);
        Assert.Null(result.OwnCallbackDelayMs);
        Assert.False(result.HasMeasuredInputLatency);
    }
}
