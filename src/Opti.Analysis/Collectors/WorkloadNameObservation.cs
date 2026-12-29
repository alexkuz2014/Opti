using Opti.Core.Profile;

namespace Opti.Analysis.Collectors;

/// <summary>Reduce the existing ProcessName reads to fixed class flags. Never retain the names, identities or counts in the snapshot.</summary>
internal sealed class WorkloadNameObservation(int enumeratedCount, DateTimeOffset observedAtUtc)
{
    internal const int MaximumNames = 1024;
    private int _attempted, _readable;
    private ObservedWorkloadClass _observed;

    // Called even for inaccessible/disappeared entries, in the same enumeration order. The new inference has a fixed cap.
    internal void Observe(string? name)
    {
        if (_attempted >= MaximumNames || _attempted >= enumeratedCount) return;
        _attempted++;
        if (name is null || name.Length > 260 || string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) ||
            name.Contains('/') || name.Contains('\\')) return;
        _readable++;
        // System.Diagnostics.ProcessName excludes path and .exe. No substrings, prefixes or arbitrary aliases.
        bool Is(string expected) => string.Equals(name, expected, StringComparison.OrdinalIgnoreCase);
        if (Is("chrome")) _observed |= ObservedWorkloadClass.Chrome;
        else if (Is("rustdesk")) _observed |= ObservedWorkloadClass.RustDesk;
        else if (Is("obs64") || Is("obs32")) _observed |= ObservedWorkloadClass.Obs;
        else if (Is("steam") || Is("steamwebhelper")) _observed |= ObservedWorkloadClass.Steam;
        else if (Is("spotify")) _observed |= ObservedWorkloadClass.Spotify;
    }

    internal ObservedWorkloadSnapshot Snapshot() => new(observedAtUtc,
        _readable == 0 ? WorkloadObservationCoverage.Unavailable :
        _readable == enumeratedCount && _attempted == enumeratedCount ? WorkloadObservationCoverage.Complete : WorkloadObservationCoverage.Partial,
        _observed);
}
