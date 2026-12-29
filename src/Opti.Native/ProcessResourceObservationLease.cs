namespace Opti.Native;

/// <summary>One actual read-only process cohort worker across both providers. Caller cancellation
/// does not release the lease; only the real worker's finally does so.</summary>
internal sealed class ProcessResourceObservationLease
{
    internal static readonly ProcessResourceObservationLease Shared = new();
    private int _busy;
    internal IDisposable? TryAcquire() => Interlocked.CompareExchange(ref _busy,1,0)==0 ? new Lease(this) : null;
    private sealed class Lease(ProcessResourceObservationLease owner):IDisposable
    {
        private int _released;
        public void Dispose(){if(Interlocked.Exchange(ref _released,1)==0)Volatile.Write(ref owner._busy,0);}
    }
}
