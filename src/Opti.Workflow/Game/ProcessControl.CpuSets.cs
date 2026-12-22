using Opti.Native;
using Opti.Workflow.Resources;

namespace Opti.Workflow.Game;

public partial interface IProcessControl
{
    IReadOnlyList<BackgroundFocusProcess>? ListCpuSetCandidates() => null;
    CpuSetDistribution? CreateCpuSetPlacement(BackgroundFocusProcess selected, TimeProvider? clock = null) => null;
}

public sealed partial class SystemProcessControl
{
    // One explicit, read-only survey. Listing never takes a write capable handle.
    public IReadOnlyList<BackgroundFocusProcess>? ListCpuSetCandidates()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || !Environment.Is64BitProcess) return null;
        try
        {
            if (CpuSetTopologyNative.Read() is not { } topology || topology.Groups.Length != 1 ||
                topology.Groups[0].Classes.Length < 2) return null;
            if (ProcessPowerNative.ReviewBackground() is not { } rows) return null;
            if (rows.Count > 64) return null;
            return rows.Where(row => row.IsValid).GroupBy(row => row.ProcessId).Where(g => g.Count() == 1)
                .Select(g => g.Single()).Where(HasCpuSetChoices).ToArray();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or UnauthorizedAccessException or
            InvalidOperationException or NotSupportedException or EntryPointNotFoundException or DllNotFoundException
            or System.Security.SecurityException or IOException)
        {
            return null;
        }
    }

    private static bool HasCpuSetChoices(BackgroundFocusProcess row)
    {
        var platform = new WindowsCpuSetPlatform(row);
        using var candidate = new CpuSetDistribution(platform, platform.Identity);
        return candidate.Review().Status == CpuSetStatus.Ready;
    }

    // Constructing a session does not enumerate, read or write processes. Review and apply are separate.
    public CpuSetDistribution? CreateCpuSetPlacement(BackgroundFocusProcess selected, TimeProvider? clock = null)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || !Environment.Is64BitProcess ||
            !selected.IsValid) return null;
        var platform = new WindowsCpuSetPlatform(selected);
        return new(platform, platform.Identity, clock, _resourceActions.TryAcquire);
    }
}
