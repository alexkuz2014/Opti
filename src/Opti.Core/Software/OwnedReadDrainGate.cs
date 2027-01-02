namespace Opti.Core.Software;

/// <summary>One actual read worker at a time. Observing an idle gate does not grant acquisition.
/// Waiters use the exact worker's completion, not a periodic timer or a new provider read.</summary>
public sealed class OwnedReadDrainGate
{
    private readonly object _sync = new();
    private Lease? _active;

    public bool IsIdle { get { lock (_sync) return _active is null; } }

    public Lease? TryAcquire()
    {
        lock (_sync)
        {
            if (_active is not null) return null;
            return _active = new Lease(this);
        }
    }

    public async Task WaitUntilIdleAsync()
    {
        while (true)
        {
            Task? finished;
            lock (_sync) finished = _active?.Finished.Task;
            if (finished is null) return;
            await finished.ConfigureAwait(false);
            // A later read may already have acquired. Observe that exact lease too.
        }
    }

    private void Release(Lease lease)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(_active, lease)) return; // stale/double release cannot release a newer worker
            _active = null;
            lease.Finished.TrySetResult(); // asynchronous continuations never execute waiter code here
        }
    }

    public sealed class Lease
    {
        private readonly OwnedReadDrainGate _owner;
        internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Lease(OwnedReadDrainGate owner) => _owner = owner;
        public void Release() => _owner.Release(this);
    }
}
