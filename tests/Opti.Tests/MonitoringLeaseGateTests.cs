using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class MonitoringLeaseGateTests
{
    [Fact]
    public async Task CancellationOfOneObserverDoesNotReleaseWorkerOrOtherObserver()
    {
        var gate = new MonitoringLeaseGate();
        var first = Assert.IsType<MonitoringLeaseGate.Lease>(gate.TryAcquire());
        using var cancel = new CancellationTokenSource();
        var stopped = gate.WaitUntilIdleAsync(cancel.Token);
        var other = gate.WaitUntilIdleAsync(default);
        Assert.False(stopped.IsCompleted);
        Assert.False(other.IsCompleted);
        Assert.Null(gate.TryAcquire());
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped);
        Assert.False(other.IsCompleted);
        Assert.Null(gate.TryAcquire());
        first.Release();
        await other.WaitAsync(TimeSpan.FromSeconds(5));
        var second = Assert.IsType<MonitoringLeaseGate.Lease>(gate.TryAcquire());
        var next = gate.WaitUntilIdleAsync(default);
        first.Release(); // a late callback cannot complete the new owner
        Assert.False(next.IsCompleted);
        Assert.Null(gate.TryAcquire());
        second.Release();
        await next.WaitAsync(TimeSpan.FromSeconds(5));
        await gate.WaitUntilIdleAsync(default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gate.WaitUntilIdleAsync(cancel.Token));
    }

    [Fact]
    public async Task WakingObserversMustStillAcquireAndCannotOverlapDuringReacquisition()
    {
        var gate = new MonitoringLeaseGate();
        var initial = Assert.IsType<MonitoringLeaseGate.Lease>(gate.TryAcquire());
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int inside = 0, overlap = 0, finished = 0;
        async Task Compete()
        {
            while (true)
            {
                await gate.WaitUntilIdleAsync(limit.Token).ConfigureAwait(false);
                var lease = gate.TryAcquire();
                if (lease is null) continue; // a different awakened observer won; observe the next lease
                try
                {
                    if (Interlocked.Increment(ref inside) != 1) Interlocked.Increment(ref overlap);
                    await Task.Yield();
                    Interlocked.Decrement(ref inside);
                    Interlocked.Increment(ref finished);
                    return;
                }
                finally { lease.Release(); }
            }
        }
        var waiters = Enumerable.Range(0, 16).Select(_ => Compete()).ToArray();
        Assert.All(waiters, waiter => Assert.False(waiter.IsCompleted));
        initial.Release();
        await Task.WhenAll(waiters).WaitAsync(limit.Token);
        Assert.Equal(0, overlap);
        Assert.Equal(16, finished);
        Assert.Equal(0, inside);
    }

    private sealed class SlowProbe : IMonitoringProbe
    {
        internal readonly TaskCompletionSource ReadEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource CloseEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim AllowRead = new(false), AllowClose = new(false);
        internal int DisposeCalls;
        public MonitoringSample Read(CancellationToken cancellationToken)
        {
            ReadEntered.TrySetResult();
            // Models a native call that has not responded to cancellation yet.
            if (!AllowRead.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return MonitoringSample.Unknown();
        }
        public void Dispose()
        {
            Interlocked.Increment(ref DisposeCalls);
            CloseEntered.TrySetResult();
            if (!AllowClose.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        }
    }

    [Fact]
    public async Task ActualMonitoringWorkerKeepsLeaseThroughLateReadAndDisposalEvenAfterWaitCancels()
    {
        var gate = new MonitoringLeaseGate();
        var owner = Assert.IsType<MonitoringLeaseGate.Lease>(gate.TryAcquire());
        var probe = new SlowProbe();
        var worker = new MonitoringWorker(probe, owner.Release);
        using var cancel = new CancellationTokenSource();
        try
        {
            var read = Assert.IsAssignableFrom<Task<MonitoringSample>>(worker.TryStart());
            await probe.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var cancelledWait = gate.WaitUntilIdleAsync(cancel.Token);
            var survivingWait = gate.WaitUntilIdleAsync(default);
            worker.Finish(); // returns while native read is still draining
            Assert.Null(worker.TryStart());
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWait);
            Assert.False(survivingWait.IsCompleted);
            Assert.Null(gate.TryAcquire());
            probe.AllowRead.Set();
            // The real ExecuteSynchronously close continuation may run ahead of
            // our read-await continuation. Observe the actual Dispose entry instead.
            await probe.CloseEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(survivingWait.IsCompleted);
            Assert.Null(gate.TryAcquire()); // Close() has entered Dispose() but has not finished
            probe.AllowClose.Set();
            await read.WaitAsync(TimeSpan.FromSeconds(5));
            await survivingWait.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, probe.DisposeCalls);
            var next = Assert.IsType<MonitoringLeaseGate.Lease>(gate.TryAcquire());
            owner.Release();
            Assert.Null(gate.TryAcquire());
            next.Release();
        }
        finally
        {
            probe.AllowRead.Set(); probe.AllowClose.Set(); worker.Finish();
            await gate.WaitUntilIdleAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
            probe.AllowRead.Dispose(); probe.AllowClose.Dispose();
        }
    }
}
