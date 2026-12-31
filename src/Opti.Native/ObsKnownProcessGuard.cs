using System.Diagnostics;

namespace Opti.Native;

/// <summary>Conservative known-name edit veto, not exhaustive OBS executable or session identification.
/// A renamed process, another instance starting after the check, or an active output cannot be excluded.</summary>
public static class ObsKnownProcessGuard
{
    internal enum Presence { Unknown, KnownNameObserved, NoKnownNameObserved }

    public static bool BlocksSceneEdit() => !OperatingSystem.IsWindows() ||
        Probe(name => Process.GetProcessesByName(name)) != Presence.NoKnownNameObserved;

    internal static Presence Probe(Func<string, IDisposable[]> enumerate)
    {
        foreach (var name in new[] { "obs64", "obs32" })
        {
            IDisposable[]? processes;
            try { processes = enumerate(name); }
            catch (Exception) { return Presence.Unknown; }
            if (processes is null) return Presence.Unknown;
            bool disposalComplete = true;
            foreach (var process in processes)
            {
                if (process is null) { disposalComplete = false; continue; }
                try { process.Dispose(); }
                catch (Exception) { disposalComplete = false; }
            }
            if (!disposalComplete) return Presence.Unknown;
            if (processes.Length != 0) return Presence.KnownNameObserved;
        }
        return Presence.NoKnownNameObserved;
    }
}
