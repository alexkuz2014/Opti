using Opti.Native;

namespace Opti.Workflow.Monitoring;

/// <summary>Optional local follow-up capability. No service is invoked by default; only the consented
/// Brain route can request one separately timed passive class observation.</summary>
public interface IWorkloadResourceObservationService
{
    Task<WorkloadResourceEvidence?> ReadAsync(int osBuild, int osRevision, CancellationToken token);
}

public sealed class WindowsWorkloadResourceObservationService : IWorkloadResourceObservationService
{
    public async Task<WorkloadResourceEvidence?> ReadAsync(int osBuild, int osRevision, CancellationToken token) =>
        await WorkloadResourceNative.ReadWindowAsync(osBuild, osRevision, token).ConfigureAwait(false);
}
