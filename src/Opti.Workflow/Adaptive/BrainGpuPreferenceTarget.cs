using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;

namespace Opti.Workflow.Adaptive;

/// <summary>Local candidate only, not process identity or authority to mutate. The
/// launcher scan is heuristic; require one discovered game and one exact path.
/// A fresh registry read is required before approval and again before dispatch.</summary>
internal static class BrainGpuPreferenceTarget
{
    internal static string? ReviewPath(SystemProfile p, UserGoal goal, bool requireUnassigned = true)
    {
        if (goal is not (UserGoal.MaxFps or UserGoal.Smoothness) || p.Os is not { Build: >= 17134 } ||
            p.Device is not { FormFactorUnverified: false, IsVirtualMachine: false } ||
            p.Power?.OnAcPower != true || p.Games is not [var game] || game is null ||
            game.Launcher is not (GameLauncher.Steam or GameLauncher.Epic or GameLauncher.Gog or GameLauncher.Xbox) ||
            game.Executables is not [var exe] || string.IsNullOrWhiteSpace(exe) || exe.Length > 512 ||
            game.ExeGpuPreferences is null || game.ExeGpuPreferences.Count > 1 ||
            string.IsNullOrWhiteSpace(game.Name) || string.IsNullOrWhiteSpace(game.InstallDir))
            return null;
        // Never use the discovered game label to establish a live process identity.
        var leaf = exe.Split('\\').Last().ToLowerInvariant();
        string[] protectedNames = ["chrome", "rustdesk", "obs", "steam", "spotify", "msedge", "firefox", "discord", "launcher", "helper", "updater", "anticheat", "battleye"];
        if (protectedNames.Any(leaf.Contains)) return null;
        if (requireUnassigned)
        {
            if (game.ExeGpuPreferences.Count != 0 ||
                GpuPreferenceDgpuFix.Unassigned(p).Take(2).ToArray() is not [var candidate] ||
                !string.Equals(candidate, exe, StringComparison.Ordinal)) return null;
        }
        else
        {
            // Validate the same target against the canonical hybrid/path gates without
            // changing the original profile or assigning settings to another file.
            if (game.ExeGpuPreferences.Keys.Any(k => !string.Equals(k, exe, StringComparison.OrdinalIgnoreCase))) return null;
            if (!GpuPreferenceDgpuFix.HasKnownSingleBrainPath(p, exe)) return null;
        }
        return exe;
    }
}
