using Opti.Native;

namespace Opti.Workflow.Monitoring;

/// <summary>Optional explicit read-only follow-up service. Caller owns the current Brain session and consent.
/// This does not change the existing system-wide monitoring counter or run on navigation/startup.</summary>
public interface IGpuResourceObservationService
{
    Task<GpuAdapterMemoryObservation> ReadAsync(CancellationToken cancellationToken = default);
}

public sealed class WindowsGpuResourceObservationService : IGpuResourceObservationService
{
    private static int _active;
    private readonly Func<CancellationToken, GpuAdapterMemoryObservation> _read;
    private readonly TimeSpan _timeout;
    public WindowsGpuResourceObservationService() : this(WindowsGpuAdapterMemoryNative.Read, TimeSpan.FromSeconds(4)) { }
    internal WindowsGpuResourceObservationService(Func<CancellationToken, GpuAdapterMemoryObservation> read, TimeSpan timeout)
        => (_read, _timeout) = (read, timeout);

    public async Task<GpuAdapterMemoryObservation> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0)
            return GpuAdapterMemoryObservation.Unavailable(GpuResourceReason.Busy);
        var lifetime = new CancellationTokenSource();
        Task<GpuAdapterMemoryObservation> worker;
        try
        {
            worker = Task.Run(() =>
            {
                try { return _read(lifetime.Token); }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                { return GpuAdapterMemoryObservation.Unknown(GpuResourceReason.BudgetElapsed); }
                catch (Exception) { return GpuAdapterMemoryObservation.Failed(); }
            });
        }
        catch { lifetime.Dispose(); Volatile.Write(ref _active, 0); throw; }
        try
        {
            var result = await worker.WaitAsync(_timeout, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (TimeoutException) { return GpuAdapterMemoryObservation.Unknown(GpuResourceReason.BudgetElapsed); }
        finally
        {
            try { lifetime.Cancel(); }
            catch (AggregateException) { /* a faulty cancellation callback cannot release native ownership prematurely */ }
            finally
            {
                // If COM/driver call is still blocked, discard late values and hold the single-flight lease
                // until the actual acquisition worker has released its own COM objects. Never queue another read.
                if (worker.IsCompleted) Release();
                else _ = worker.ContinueWith(_ => Release(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        void Release() { lifetime.Dispose(); Volatile.Write(ref _active, 0); }
    }
}
