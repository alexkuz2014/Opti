namespace Opti.Core.Profile;

/// <summary>Fixed process-name match labels used by the background collector, not verified
/// executable identity, loaded modules, invocation, or measured performance impact.</summary>
public static class OverlayHelperEvidence
{
    private static readonly string[] KnownLabels =
    [
        "Discord (оверлей, если включён)", "Steam (оверлей)", "RivaTuner Statistics Server",
        "Overwolf", "NVIDIA App / GeForce Experience (оверлей)", "AMD Software (оверлей)",
        "Xbox Game Bar", "Medal.tv", "Outplayed", "MSI Afterburner (через RTSS)",
    ];

    /// <summary>Return only fixed, deduplicated matched labels, never arbitrary imported text.
    /// Oversized or missing input is unknown and supplies no evidence.</summary>
    public static string[] MatchKnownLabels(IReadOnlyCollection<string>? observed) =>
        observed is { Count: > 0 and <= 512 }
            ? KnownLabels.Where(label => observed.Contains(label, StringComparer.OrdinalIgnoreCase)).ToArray()
            : [];
}
