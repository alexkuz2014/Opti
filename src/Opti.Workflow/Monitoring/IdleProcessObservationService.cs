using Opti.Native;

namespace Opti.Workflow.Monitoring;

/// <summary>Explicit idle follow-up capability only. The caller owns visible operation state, cancellation,
/// bounded wait and non-overlap with other process cohorts. No default startup or active capture invocation.</summary>
public interface IIdleProcessObservationService:IMonitoringLeaseObserver
{
    Task<IdleProcessAttributionEvidence?> ReadAsync(int osBuild,int osRevision,CancellationToken token);
}
public sealed class WindowsIdleProcessObservationService:IIdleProcessObservationService
{
    public Task WaitUntilIdleAsync(CancellationToken cancellationToken)=>IdleProcessAttributionNative.WaitUntilIdleAsync(cancellationToken);
    public async Task<IdleProcessAttributionEvidence?> ReadAsync(int osBuild,int osRevision,CancellationToken token)=>
        await IdleProcessAttributionNative.ReadWindowAsync(osBuild,osRevision,token).ConfigureAwait(false);
}
