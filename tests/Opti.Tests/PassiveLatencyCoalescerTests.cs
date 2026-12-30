using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class PassiveLatencyCoalescerTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    [Fact]
    public async Task RepeatedRequestsUseExistingWakeOnlyAndNeverBurst()
    {
        var clock = new Clock();
        var coalescer = new PassiveLatencyCoalescer(clock, default);
        var actual = new List<PassiveLatencyIntent>();
        Task Work(PassiveLatencyIntent kind, CancellationToken _) { actual.Add(kind); return Task.CompletedTask; }
        for (int n = 0; n < 1000; n++) coalescer.Request(PassiveLatencyIntent.RefreshDerivedSummary);
        Assert.Equal(PassiveLatencyRequest.Queued, coalescer.Request(PassiveLatencyIntent.MaintainOptionalReportCache));
        Assert.Equal(PassiveLatencyRequest.Queued, coalescer.Request(PassiveLatencyIntent.CheckUpdateMetadata));
        Assert.Equal(3, coalescer.Snapshot().Pending);
        Assert.Equal(999, coalescer.Snapshot().Merged);
        Assert.Empty(actual); // admission does not start a timer or execute pending work
        Assert.Equal(PassiveLatencyWake.Completed, await coalescer.DispatchAtExistingWakeAsync(1, Work));
        Assert.Equal(PassiveLatencyWake.DuplicateWake, await coalescer.DispatchAtExistingWakeAsync(1, Work));
        Assert.Equal(PassiveLatencyWake.Spacing, await coalescer.DispatchAtExistingWakeAsync(2, Work));
        clock.Advance(PassiveLatencyCoalescer.MinimumSpacing);
        Assert.Equal(PassiveLatencyWake.DuplicateWake, await coalescer.DispatchAtExistingWakeAsync(2, Work));
        Assert.Equal(PassiveLatencyWake.Completed, await coalescer.DispatchAtExistingWakeAsync(3, Work));
        clock.Advance(PassiveLatencyCoalescer.MinimumSpacing);
        Assert.Equal(PassiveLatencyWake.Completed, await coalescer.DispatchAtExistingWakeAsync(9, Work));
        Assert.Equal(new[]{PassiveLatencyIntent.RefreshDerivedSummary, PassiveLatencyIntent.MaintainOptionalReportCache, PassiveLatencyIntent.CheckUpdateMetadata}, actual);
        var receipt = coalescer.Snapshot();
        Assert.Equal(1002, receipt.Requests); Assert.Equal(3, receipt.Started); Assert.Equal(3, receipt.Completed);
        Assert.Equal(4, receipt.AcceptedWakes); Assert.False(receipt.Active); Assert.Equal(0, receipt.Pending);
    }

    [Fact]
    public async Task DuplicateCannotExtendAgeAndOverdueWorkNeverCatchesUp()
    {
        var clock = new Clock(); var coalescer = new PassiveLatencyCoalescer(clock, default);
        coalescer.Request(PassiveLatencyIntent.RefreshDerivedSummary);
        clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(PassiveLatencyRequest.Merged, coalescer.Request(PassiveLatencyIntent.RefreshDerivedSummary));
        coalescer.Request(PassiveLatencyIntent.CheckUpdateMetadata);
        clock.Advance(TimeSpan.FromMinutes(1));
        var actual = new List<PassiveLatencyIntent>();
        Assert.Equal(PassiveLatencyWake.Completed, await coalescer.DispatchAtExistingWakeAsync(1,(kind,_)=>{actual.Add(kind);return Task.CompletedTask;}));
        Assert.Equal(PassiveLatencyIntent.CheckUpdateMetadata, Assert.Single(actual));
        Assert.Equal(1, coalescer.Snapshot().Expired);
        clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(PassiveLatencyWake.NoPending, await coalescer.DispatchAtExistingWakeAsync(100,(_,_)=>throw new InvalidOperationException()));
        Assert.Equal(1, coalescer.Snapshot().Started);
    }

    [Fact]
    public async Task ActualWorkerLifetimeRetainsLeaseAcrossBusyWakeAndOwnerCancellation()
    {
        using var owner = new CancellationTokenSource(); var clock = new Clock();
        var coalescer = new PassiveLatencyCoalescer(clock, owner.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        coalescer.Request(PassiveLatencyIntent.RefreshDerivedSummary);
        var running = coalescer.DispatchAtExistingWakeAsync(1, async (_, token) =>
        { Assert.Equal(owner.Token, token); Interlocked.Increment(ref calls); entered.SetResult(); await release.Task; });
        await entered.Task;
        Assert.Equal(PassiveLatencyRequest.Merged, coalescer.Request(PassiveLatencyIntent.RefreshDerivedSummary));
        coalescer.Request(PassiveLatencyIntent.MaintainOptionalReportCache);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(PassiveLatencyWake.Busy, await coalescer.DispatchAtExistingWakeAsync(2,(_,_)=>{calls++;return Task.CompletedTask;}));
        owner.Cancel();
        Assert.Equal(PassiveLatencyWake.Closed, await coalescer.DispatchAtExistingWakeAsync(3,(_,_)=>{calls++;return Task.CompletedTask;}));
        var during = coalescer.Snapshot(); Assert.True(during.Active); Assert.True(during.Closed); Assert.Equal(1, during.DroppedOnClose);
        release.SetResult(); Assert.Equal(PassiveLatencyWake.Cancelled, await running);
        Assert.False(coalescer.Snapshot().Active); Assert.Equal(1, coalescer.Snapshot().Cancelled); Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ClockRegressionDuringBlockedWorkWithholdsCompletionAndKeepsLeaseUntilDrain()
    {
        var clock = new Clock(); var coalescer = new PassiveLatencyCoalescer(clock, default);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coalescer.Request(PassiveLatencyIntent.RefreshDerivedSummary);
        var running = coalescer.DispatchAtExistingWakeAsync(1, async (_,_) => { entered.SetResult(); await release.Task; });
        await entered.Task;
        coalescer.Request(PassiveLatencyIntent.MaintainOptionalReportCache);
        clock.Advance(TimeSpan.FromTicks(-1));
        var during = coalescer.Snapshot(); Assert.True(during.Closed); Assert.True(during.Active);
        Assert.Equal(PassiveLatencyWake.Closed, await coalescer.DispatchAtExistingWakeAsync(2,(_,_)=>throw new InvalidOperationException()));
        release.SetResult(); Assert.Equal(PassiveLatencyWake.Cancelled, await running);
        var final = coalescer.Snapshot(); Assert.False(final.Active); Assert.True(final.Closed);
        Assert.Equal(0, final.Completed); Assert.Equal(1, final.Cancelled); Assert.Equal(1, final.Started);
    }

    [Fact]
    public async Task FailureIsNotRetriedAndRegressedClockClosesWithoutForeignOrExtraWork()
    {
        var clock = new Clock(); var coalescer = new PassiveLatencyCoalescer(clock, default);
        Assert.Equal(PassiveLatencyRequest.Unsupported, coalescer.Request((PassiveLatencyIntent)999));
        coalescer.Request(PassiveLatencyIntent.RefreshDerivedSummary);
        Assert.Equal(PassiveLatencyWake.InvalidWake, await coalescer.DispatchAtExistingWakeAsync(0,(_,_)=>Task.CompletedTask));
        Assert.Equal(PassiveLatencyWake.Failed, await coalescer.DispatchAtExistingWakeAsync(1,(_,_)=>throw new IOException()));
        clock.Advance(PassiveLatencyCoalescer.MinimumSpacing);
        Assert.Equal(PassiveLatencyWake.NoPending, await coalescer.DispatchAtExistingWakeAsync(2,(_,_)=>throw new InvalidOperationException()));
        coalescer.Request(PassiveLatencyIntent.CheckUpdateMetadata);
        clock.Advance(TimeSpan.FromTicks(-1));
        Assert.Equal(PassiveLatencyWake.Closed, await coalescer.DispatchAtExistingWakeAsync(3,(_,_)=>throw new InvalidOperationException()));
        Assert.Equal(PassiveLatencyRequest.Closed, coalescer.Request(PassiveLatencyIntent.RefreshDerivedSummary));
        var receipt = coalescer.Snapshot(); Assert.Equal(1, receipt.Failed); Assert.Equal(1, receipt.Started);
        Assert.Equal(1, receipt.DroppedOnClose); Assert.Equal(0, receipt.Pending); Assert.True(receipt.Closed);
    }
}
