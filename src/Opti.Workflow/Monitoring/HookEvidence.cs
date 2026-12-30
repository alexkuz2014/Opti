using System;
using System.Collections.Generic;
using System.Linq;

namespace Opti.Workflow.Monitoring;

// Evidence-only, independently implemented. A future ordinary-rights read-only
// provider owns the held process and establishes every input; no PID reacquisition.
internal enum ModuleCoverage { Unavailable, Partial, Complete }
internal enum OverlayVendor { Steam, Discord, Nvidia, Amd, Rtss, Other }
internal enum ModuleIdentity { Unknown, KnownBasenameCandidate, VerifiedVendorModule }
internal readonly record struct HeldTarget(object Lease, long CreationTime, bool Live, bool SameHeldHandle);
internal readonly record struct ModuleFact(OverlayVendor Category, ModuleIdentity Identity);
internal readonly record struct ModuleSnapshot(HeldTarget Before, HeldTarget After, ModuleCoverage Coverage,
    long Started, long Ended, long Frequency, ModuleFact[] Modules);
internal readonly record struct OverlayObservation(ModuleCoverage Coverage, bool HelperNameObserved,
    bool BasenameCandidateObserved, bool VerifiedModuleObserved)
{
    internal bool InvocationProven => false;
    internal bool FrametimeImpactProven => false;
}
internal static class HookEvidence
{
    internal const int MaximumModules = 2048;
    internal static OverlayObservation Evaluate(bool helperNameObserved, OverlayVendor vendor, ModuleSnapshot? snapshot)
    {
        OverlayObservation Unknown() => new(ModuleCoverage.Unavailable, helperNameObserved, false, false);
        if (!Enum.IsDefined(vendor) || snapshot is not { } s || !Enum.IsDefined(s.Coverage)
            || s.Coverage == ModuleCoverage.Unavailable || s.Modules is null || s.Modules.Length > MaximumModules
            || s.Frequency <= 0 || s.Started < 0 || s.Ended < s.Started
            || ((decimal)s.Ended - s.Started) / s.Frequency > 1m || s.Before.Lease is null
            || !ReferenceEquals(s.Before.Lease,s.After.Lease) || !s.Before.Live || !s.After.Live
            || !s.Before.SameHeldHandle || !s.After.SameHeldHandle || s.Before.CreationTime <= 0
            || s.Before.CreationTime != s.After.CreationTime
            || s.Modules.Any(m=>!Enum.IsDefined(m.Category)||!Enum.IsDefined(m.Identity))) return Unknown();
        // Positive observations can survive a partial listing; absence cannot. The
        // provider must mark each positive row as read from this exact held process.
        var candidates = s.Modules.Where(m=>m.Category==vendor).ToArray();
        return new(s.Coverage,helperNameObserved,
            candidates.Any(m=>m.Identity==ModuleIdentity.KnownBasenameCandidate),
            candidates.Any(m=>m.Identity==ModuleIdentity.VerifiedVendorModule));
    }
}
