using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;

namespace Opti.Workflow.Adaptive;

/// <summary>Local candidate only, not process identity or authority to mutate. The
/// launcher scan is heuristic. Permit one eligible unassigned path only; other
/// discovered games must have explicit stored choices for all their files.
/// A fresh registry read is required before approval and again before dispatch.
/// The local path must not be put into a shared report.</summary>
public static class BrainGpuPreferenceTarget
{
    internal static string? ReviewPath(SystemProfile p, UserGoal goal, string? approvedPath)
    {
        if (goal is not (UserGoal.MaxFps or UserGoal.Smoothness) ||
            p.Games is not { Count: > 0 and <= 256 } games) return null;
        // The post-write collector must find the exact earlier path, not choose a
        // new unassigned game after the original one receives a preference.
        string? exe = approvedPath;
        if (exe is null)
        {
            var pending = games.Where(g => g is not null && g.Executables is [var file] &&
                !string.IsNullOrWhiteSpace(file) && g.ExeGpuPreferences is { Count: 0 }).Take(2).ToArray();
            if (pending is not [var selected]) return null;
            exe = selected.Executables[0];
        }
        // Shared canonical structural gate is repeated at the executor boundary.
        // It rejects ambiguity and preserves every other discovered game's choices.
        if (!GpuPreferenceDgpuFix.HasKnownSingleBrainPath(p, exe)) return null;
        if (approvedPath is null &&
            (GpuPreferenceDgpuFix.Unassigned(p).Take(2).ToArray() is not [var only] ||
             !string.Equals(only, exe, StringComparison.Ordinal))) return null;
        return exe;
    }

    /// <summary>Exact local review path for the explicit consent dialog, or null.
    /// No permission, mutation or proof of the running game is returned.</summary>
    public static string? ReviewPath(SystemProfile p, UserGoal goal) => ReviewPath(p, goal, null);
}
