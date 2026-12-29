using System.Threading.Channels;
using Opti.Native;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

/// <summary>Deterministic admission/cadence regression through the real scheduler callbacks.
/// Counts only simulated work invocations, foreground reads and deadlines; no measured CPU/FPS benefit.</summary>
public sealed class QuietOwnWorkLoadRegressionTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        private int _timers;
        private readonly Channel<OneShot> _armed = Channel.CreateUnbounded<OneShot>();
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public int TimersCreated => Volatile.Read(ref _timers);
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(QuietOwnWorkBudget.ForegroundPollInterval, dueTime);
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            var timer = new OneShot(callback, state);
            Interlocked.Increment(ref _timers);
            Assert.True(_armed.Writer.TryWrite(timer));
            return timer;
        }
        public async Task FireNextAsync(TimeSpan advance, Action? beforeFire = null)
        {
            var timer = await _armed.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4));
            Advance(advance);
            beforeFire?.Invoke();
            timer.Fire();
        }
        private sealed class OneShot(TimerCallback callback, object? state) : ITimer
        {
            private int _disposed, _fired;
            public bool Change(TimeSpan dueTime, TimeSpan period) => false; // no periodic or rescheduled fixture timer
            public void Fire()
            {
                Assert.Equal(0, Volatile.Read(ref _disposed));
                Assert.Equal(0, Interlocked.Exchange(ref _fired, 1));
                callback(state);
            }
            public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class Foreground(QuietForegroundState initial) : IQuietForegroundSource
    {
        private int _state = (int)initial, _reads;
        public int Reads => Volatile.Read(ref _reads);
        public void Set(QuietForegroundState state) => Volatile.Write(ref _state, (int)state);
        public Task<QuietForegroundState> ReadAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _reads);
            return Task.FromResult((QuietForegroundState)Volatile.Read(ref _state));
        }
    }

    [Theory]
    [InlineData(QuietForegroundState.RecognizedGame, QuietOwnWorkOutcome.DeferredForegroundGame)]
    [InlineData(QuietForegroundState.Unknown, QuietOwnWorkOutcome.DeferredUnknownForeground)]
    public async Task HourOfOptionalWindowRequestsSkipsEveryHeavyCallbackWithoutTimerOrQueue(
        QuietForegroundState current, QuietOwnWorkOutcome expected)
    {
        var clock = new Clock(); var source = new Foreground(current); var budget = new QuietOwnWorkBudget(clock);
        int work = 0, drains = 0;
        Task<string?> Heavy(CancellationToken _) { work++; return Task.FromResult<string?>("fixture"); }
        Task Drain() { drains++; return Task.CompletedTask; }
        // Twelve existing five-minute opportunities plus one startup metadata opportunity.
        var first = await budget.RunBackgroundAsync(QuietOwnWorkKind.UpdateMetadata, source, Heavy, Drain, CancellationToken.None);
        Assert.Equal(expected, first.Outcome); Assert.Null(first.Value);
        for (int i = 0; i < 12; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(5));
            var result = await budget.RunBackgroundAsync(QuietOwnWorkKind.DeepRead, source, Heavy, Drain, CancellationToken.None);
            Assert.Equal(expected, result.Outcome); Assert.Null(result.Value);
        }
        Assert.Equal(13, source.Reads); Assert.Equal(0, work); Assert.Equal(0, drains);
        Assert.Equal(0, clock.TimersCreated); Assert.True(budget.IsIdle);
        // Changing the foreground after deferrals cannot replay them. One explicit user check
        // remains available even when the game is still in the foreground.
        var explicitRead = await budget.RunExplicitAsync(QuietOwnWorkKind.UpdateMetadata, Heavy, Drain, CancellationToken.None);
        Assert.Equal(QuietOwnWorkOutcome.Completed, explicitRead.Outcome);
        Assert.Equal(1, work); Assert.Equal(1, drains); Assert.Equal(13, source.Reads);
        Assert.Equal(0, clock.TimersCreated);
    }

    [Fact]
    public async Task LatePollDoesNotCatchUpAndGameTransitionCancelsExactlyOneExistingWorker()
    {
        var clock = new Clock(); var source = new Foreground(QuietForegroundState.OtherObserved);
        var budget = new QuietOwnWorkBudget(clock); int work = 0, drains = 0;
        var worker = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken workerToken = default;
        var run = budget.RunBackgroundAsync(QuietOwnWorkKind.DeepRead, source, ct =>
        {
            work++; workerToken = ct; return worker.Task;
        }, () => { drains++; return Task.CompletedTask; }, CancellationToken.None);
        try
        {
            // An arbitrarily late first deadline still initiates exactly one fresh read, not
            // five catch-up polls. Its next deadline remains the fixed two-second interval.
            await clock.FireNextAsync(TimeSpan.FromSeconds(10));
            await clock.FireNextAsync(TimeSpan.FromSeconds(2), () => source.Set(QuietForegroundState.RecognizedGame));
            var outcome = await run.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(QuietOwnWorkOutcome.DeferredForegroundGame, outcome.Outcome);
            Assert.Null(outcome.Value); Assert.True(workerToken.IsCancellationRequested);
            Assert.Equal(4, source.Reads); Assert.Equal(2, clock.TimersCreated); Assert.Equal(1, work); Assert.Equal(0, drains);
            Assert.False(budget.IsIdle);
            // The late provider still owns its lease; explicit work must not overlap it.
            var busy = await budget.RunExplicitAsync<string>(QuietOwnWorkKind.UpdateMetadata,
                _ => throw new InvalidOperationException("must not overlap"), () => Task.CompletedTask, CancellationToken.None);
            Assert.Equal(QuietOwnWorkOutcome.Busy, busy.Outcome);
            clock.Advance(TimeSpan.FromMinutes(5));
            Assert.Equal(4, source.Reads); Assert.Equal(2, clock.TimersCreated); Assert.Equal(1, work);
        }
        finally { worker.TrySetResult("late fixture"); }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!budget.IsIdle) { limit.Token.ThrowIfCancellationRequested(); await Task.Yield(); }
        Assert.Equal(1, drains); Assert.Equal(1, work); Assert.Equal(4, source.Reads);
        Assert.Equal(2, clock.TimersCreated);
    }
}
