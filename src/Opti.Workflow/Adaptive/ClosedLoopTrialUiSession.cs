using Opti.Workflow.Monitoring;

namespace Opti.Workflow.Adaptive;

/// <summary>
/// Narrow host-facing presentation and lifecycle boundary for an already-owned coordinator.
/// No public constructor, preparation, provider, target selection or process identity API.
/// Ordinary Windows registration is deliberately absent.
/// </summary>
public sealed class ClosedLoopTrialUiSession
{
    private readonly ClosedLoopTrialCoordinator _actor;
    internal ClosedLoopTrialUiSession(ClosedLoopTrialCoordinator actor) => _actor = actor;

    // The host must show only the exact accepted observation/owner. This read-only
    // reference test does not grant authorization; ApproveAsync revalidates the
    // same one-use offer, owner, identity, freshness and evidence in the actor.
    public ClosedLoopTrialOffer? OfferForAcceptedObservation(object owner, BrainObservationResult brain,
        MonitoringResult final, ReliabilityResult reliability)
    {
        if (_actor.CurrentOffer is not { } offer) return null;
        var admission = offer.Scope.Admission;
        return ReferenceEquals(admission.Owner, owner) && ReferenceEquals(admission.Brain, brain) &&
            ReferenceEquals(admission.Final, final) && ReferenceEquals(admission.Reliability, reliability) ? offer : null;
    }

    public ClosedLoopTrialReceipt? LastReceipt => _actor.LastReceipt;
    public ClosedLoopTrialPhase Phase => _actor.Phase;
    public bool IsActive => _actor.IsActive;
    public bool IsStopping => _actor.IsStopping;

    public Task<ClosedLoopTrialReceipt> ApproveAsync(ClosedLoopTrialOffer offer, CancellationToken cancellationToken = default)
        => _actor.ApproveAsync(offer, explicitlyApproved: true, cancellationToken);
    public Task<ClosedLoopTrialReceipt?> StopAsync() => _actor.StopAsync();
    public Task<ClosedLoopTrialReceipt?> ShutdownAsync() => _actor.ShutdownAsync();
}
