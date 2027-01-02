using System.Collections.Immutable;
using Opti.Native;

namespace Opti.Workflow.Resources;

/// <summary>Adapter bound to exactly one candidate from the explicit background review.</summary>
public sealed class WindowsCpuSetPlatform(BackgroundFocusProcess selected) : ICpuSetPlatform
{
    // Review tokens, not authority to write. Native scope checks the actual SID, session,
    // lifetime, package identity, and window on the exact reviewed/held process object.
    public CpuSetProcessIdentity Identity { get; } = new(selected.ProcessId, selected.CreatedFileTime,
        selected.SessionId <= int.MaxValue ? (int)selected.SessionId : 0, "same-interactive-owner", selected.App.ToString());

    public CpuSetTopology? ReadTopology() => CpuSetTopologyNative.Read();

    public ICpuSetProcessScope? Open(CpuSetProcessIdentity expected, bool forWrite)
    {
        if (expected != Identity || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ||
            ProcessPowerNative.OpenBackgroundCpuSets(selected, forWrite) is not { } handle) return null;
        return new Scope(handle, Identity);
    }

    private sealed class Scope(ICheckedProcessCpuSetTarget target, CpuSetProcessIdentity identity) : ICpuSetProcessScope
    {
        public CpuSetProcessObservation Observe()
        {
            var reading = target.Read();
            var state = reading.State switch
            {
                CheckedProcessCpuSetState.Eligible => CpuSetTargetState.Eligible,
                CheckedProcessCpuSetState.Ineligible => CpuSetTargetState.Ineligible,
                CheckedProcessCpuSetState.Exited => CpuSetTargetState.Exited,
                _ => CpuSetTargetState.Unavailable
            };
            var policy = reading.Efficiency switch
            {
                BackgroundEfficiency.SystemManaged => CpuSetOtherPolicy.WindowsDefault,
                BackgroundEfficiency.EcoQoS or BackgroundEfficiency.Other => CpuSetOtherPolicy.Explicit,
                _ => CpuSetOtherPolicy.Unknown
            };
            // Only a single-group topology is actionable. Its sole group is always zero.
            CpuSetAffinity? affinity = reading.ProcessMask is { } mask && reading.SystemMask is { } active
                ? new(0, mask, active) : null;
            return new(state, state == CpuSetTargetState.Eligible ? identity : null, policy, affinity,
                reading.Defaults, reading.IsBackground);
        }

        public bool TrySetDefaults(ImmutableArray<uint> ids, CpuSetTopology? reviewedTopology = null)
            => target.TrySetDefaults(ids, reviewedTopology);
        public void Dispose() => target.Dispose();
    }
}
