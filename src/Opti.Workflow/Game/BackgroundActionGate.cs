namespace Opti.Workflow.Game;

/// <summary>Только для отдельных действий Opti. Не блокирует Windows и сторонние программы.</summary>
public sealed class BackgroundActionGate
{
    private Lease? _active;
    public bool IsHeld => Volatile.Read(ref _active) is not null;

    public IDisposable? TryAcquire()
    {
        var lease = new Lease(this);
        return Interlocked.CompareExchange(ref _active, lease, null) is null ? lease : null;
    }

    private sealed class Lease(BackgroundActionGate owner) : IDisposable
    {
        public void Dispose() => Interlocked.CompareExchange(ref owner._active, null, this);
    }
}
