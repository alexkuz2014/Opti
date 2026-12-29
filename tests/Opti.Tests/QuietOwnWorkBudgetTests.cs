using Opti.Native;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class QuietOwnWorkBudgetTests
{
    private sealed class Clock : TimeProvider
    {
        public long Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
        internal void Advance(TimeSpan span) => Ticks += span.Ticks;
    }
    private sealed class Source(QuietForegroundState state):IQuietForegroundSource
    {
        public Task<QuietForegroundState> ReadAsync(CancellationToken token) => Task.FromResult(state);
    }

    [Theory]
    [InlineData(QuietOwnWorkKind.DeepRead)]
    [InlineData(QuietOwnWorkKind.ReportPublication)]
    [InlineData(QuietOwnWorkKind.Download)]
    [InlineData(QuietOwnWorkKind.UpdateMetadata)]
    public void ExpensiveBackgroundNeedsFreshForegroundAndNoCooldown(QuietOwnWorkKind kind)
    {
        var clock = new Clock(); var budget = new QuietOwnWorkBudget(clock);
        Assert.Equal(QuietOwnWorkOutcome.DeferredUnknownForeground,budget.TryBegin(kind,false).Outcome);
        budget.Observe(QuietForegroundState.RecognizedGame);
        Assert.Equal(QuietOwnWorkOutcome.DeferredForegroundGame,budget.TryBegin(kind,false).Outcome);
        budget.Observe(QuietForegroundState.OtherObserved);
        Assert.Equal(QuietOwnWorkOutcome.DeferredCooldown,budget.TryBegin(kind,false).Outcome);
        clock.Advance(QuietOwnWorkBudget.GameCooldown);
        Assert.Equal(QuietOwnWorkOutcome.DeferredUnknownForeground,budget.TryBegin(kind,false).Outcome);
        budget.Observe(QuietForegroundState.OtherObserved);
        var admitted=budget.TryBegin(kind,false);
        Assert.Equal(QuietOwnWorkOutcome.Completed,admitted.Outcome);
        Assert.NotNull(admitted.Lease);
        admitted.Lease!.Complete();
        var next=budget.TryBegin(kind,false);
        Assert.Equal(QuietOwnWorkOutcome.Completed,next.Outcome);
        next.Lease!.Complete();
    }

    [Fact]
    public void OneLeaseAndExplicitOrPassiveAllowedDuringForegroundGame()
    {
        var budget=new QuietOwnWorkBudget(new Clock());
        budget.Observe(QuietForegroundState.RecognizedGame);
        var pass=budget.TryBegin(QuietOwnWorkKind.PassiveCounters,false).Lease!;
        Assert.NotNull(pass);
        Assert.Equal(QuietOwnWorkOutcome.Busy,budget.TryBegin(QuietOwnWorkKind.DeepRead,true).Outcome);
        budget.Observe(QuietForegroundState.Unknown);
        Assert.False(pass.Token.IsCancellationRequested);
        pass.Complete();
        var explicitRead=budget.TryBegin(QuietOwnWorkKind.DeepRead,true).Lease!;
        budget.Observe(QuietForegroundState.RecognizedGame);
        Assert.False(explicitRead.Token.IsCancellationRequested);
        explicitRead.Complete();
    }

    [Fact]
    public void ObservedGameCancelsBackgroundWithoutReleasingUntilActualWorkerCompletion()
    {
        var budget=new QuietOwnWorkBudget(new Clock());
        budget.Observe(QuietForegroundState.OtherObserved);
        var own=budget.TryBegin(QuietOwnWorkKind.DeepRead,false).Lease!;
        budget.Observe(QuietForegroundState.RecognizedGame);
        Assert.True(own.Token.IsCancellationRequested);
        Assert.Equal(QuietOwnWorkOutcome.DeferredForegroundGame,own.Outcome);
        budget.Observe(QuietForegroundState.Unknown);
        Assert.Equal(QuietOwnWorkOutcome.DeferredForegroundGame,own.Outcome);
        Assert.Equal(QuietOwnWorkOutcome.Busy,budget.TryBegin(QuietOwnWorkKind.PassiveCounters,false).Outcome);
        own.Complete();
        var next=budget.TryBegin(QuietOwnWorkKind.PassiveCounters,false).Lease!;
        Assert.NotNull(next);next.Complete();
    }

    [Fact]
    public void ClockRegressionAndStaleObservationNeverAdmitExpensiveBackground()
    {
        var clock=new Clock();var budget=new QuietOwnWorkBudget(clock);
        clock.Advance(TimeSpan.FromSeconds(10));
        budget.Observe(QuietForegroundState.OtherObserved);
        clock.Advance(TimeSpan.FromSeconds(-1));
        budget.Observe(QuietForegroundState.OtherObserved);
        Assert.Equal(QuietOwnWorkOutcome.DeferredUnknownForeground,budget.TryBegin(QuietOwnWorkKind.DeepRead,false).Outcome);
        budget.Observe(QuietForegroundState.OtherObserved);
        Assert.Equal(QuietOwnWorkOutcome.DeferredUnknownForeground,budget.TryBegin(QuietOwnWorkKind.DeepRead,false).Outcome);
        clock.Advance(TimeSpan.FromSeconds(1));
        budget.Observe(QuietForegroundState.OtherObserved);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(QuietOwnWorkOutcome.DeferredUnknownForeground,budget.TryBegin(QuietOwnWorkKind.DeepRead,false).Outcome);
    }

    [Theory]
    [InlineData(QuietForegroundState.RecognizedGame,QuietOwnWorkOutcome.DeferredForegroundGame)]
    [InlineData(QuietForegroundState.Unknown,QuietOwnWorkOutcome.DeferredUnknownForeground)]
    public async Task DeferredAttemptNeverCallsWorkOrDrain(QuietForegroundState state,QuietOwnWorkOutcome wanted)
    {
        var budget=new QuietOwnWorkBudget(TimeProvider.System);
        var r=await budget.RunBackgroundAsync<string>(QuietOwnWorkKind.DeepRead,new Source(state),
            _=>throw new InvalidOperationException("must not start"),()=>throw new InvalidOperationException("nothing to drain"),CancellationToken.None);
        Assert.Equal(wanted,r.Outcome);Assert.Null(r.Value);
    }

    [Fact]
    public async Task ActualOwnWorkerLateResultDiscardedAndLeaseRetainedUntilDrain()
    {
        var originalClock=TimeProvider.System;
        var budget=new QuietOwnWorkBudget(originalClock);
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workRelease=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drainEntered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drainRelease=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run=budget.RunBackgroundAsync<string>(QuietOwnWorkKind.DeepRead,new Source(QuietForegroundState.OtherObserved),
            async ct=>{entered.TrySetResult();await workRelease.Task;return "late";},
            async ()=>{drainEntered.TrySetResult();await drainRelease.Task;},CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            budget.Observe(QuietForegroundState.RecognizedGame);
            var outcome=await run.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(QuietOwnWorkOutcome.DeferredForegroundGame,outcome.Outcome);
            Assert.Null(outcome.Value);
            Assert.Equal(QuietOwnWorkOutcome.Busy,budget.TryBegin(QuietOwnWorkKind.PassiveCounters,false).Outcome);
            Assert.False(budget.IsIdle);
            Assert.True(budget.UsesClock(originalClock));
            Assert.False(budget.UsesClock(new Clock()));
            workRelease.TrySetResult();
            await drainEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(QuietOwnWorkOutcome.Busy,budget.TryBegin(QuietOwnWorkKind.PassiveCounters,false).Outcome);
        }
        finally { workRelease.TrySetResult();drainRelease.TrySetResult(); }
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while(!budget.IsIdle) { limit.Token.ThrowIfCancellationRequested();await Task.Yield(); }
        Assert.True(budget.IsIdle);
    }
}
