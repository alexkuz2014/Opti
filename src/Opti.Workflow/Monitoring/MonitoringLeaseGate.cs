namespace Opti.Workflow.Monitoring;

/// <summary>One process-wide monitoring lease. Waiters observe completion without
/// timers; they never acquire or release a worker's ownership themselves.</summary>
internal sealed class MonitoringLeaseGate
{
    private readonly object _sync = new();
    private sealed record Held(Lease Token, TaskCompletionSource Released);
    private Held? _active;

    internal Lease? TryAcquire()
    {
        lock (_sync)
        {
            if (_active is not null) return null;
            var token = new Lease(this);
            _active = new Held(token, new(TaskCreationOptions.RunContinuationsAsynchronously));
            return token;
        }
    }

    internal async Task WaitUntilIdleAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task? released;
            lock (_sync) released = _active?.Released.Task;
            if (released is null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return; // observation only; the next caller must still TryAcquire
            }
            // Cancel only this wait, never the active lease or another observer.
            await released.WaitAsync(cancellationToken).ConfigureAwait(false);
            // Another worker may have acquired after this exact release; recheck.
        }
    }

    private void Release(Lease lease)
    {
        lock (_sync)
        {
            if (_active is not { } held || !ReferenceEquals(held.Token, lease)) return;
            // Stale/double release cannot release a newer worker. Asynchronous
            // continuations cannot execute arbitrary waiter code under the lock.
            _active = null;
            held.Released.TrySetResult();
        }
    }

    internal sealed class Lease(MonitoringLeaseGate owner)
    {
        internal void Release() => owner.Release(this);
    }
}
