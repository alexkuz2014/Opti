namespace Opti.Core.Profile;

// A match to a fixed executable-name class, not an app identity, activity, ownership or user approval.
[Flags]
public enum ObservedWorkloadClass
{
    None = 0, Chrome = 1, RustDesk = 2, Obs = 4, Steam = 8, Spotify = 16,
}

public enum WorkloadObservationCoverage { Unavailable, Partial, Complete }
public enum WorkloadClassPresence { Unknown, Observed, NotObservedInSnapshot }

/// <summary>One later, bounded process-name enumeration. Complete refers to its inspected entries,
/// not a guarantee of lifetime/full-machine presence or absence. Not persisted on SystemProfile.</summary>
public sealed record ObservedWorkloadSnapshot(DateTimeOffset ObservedAtUtc,
    WorkloadObservationCoverage Coverage, ObservedWorkloadClass ObservedClasses)
{
    private const ObservedWorkloadClass Known = ObservedWorkloadClass.Chrome | ObservedWorkloadClass.RustDesk |
        ObservedWorkloadClass.Obs | ObservedWorkloadClass.Steam | ObservedWorkloadClass.Spotify;

    public bool IsValid => ObservedAtUtc.Offset == TimeSpan.Zero && ObservedAtUtc.Year is >= 2000 and <= 2100 &&
        Enum.IsDefined(Coverage) && (ObservedClasses & ~Known) == 0 &&
        (Coverage != WorkloadObservationCoverage.Unavailable || ObservedClasses == ObservedWorkloadClass.None);

    public WorkloadClassPresence Presence(ObservedWorkloadClass app)
    {
        if (!IsValid || app == ObservedWorkloadClass.None || !Enum.IsDefined(app)) return WorkloadClassPresence.Unknown;
        if ((ObservedClasses & app) != 0) return WorkloadClassPresence.Observed;
        return Coverage == WorkloadObservationCoverage.Complete ? WorkloadClassPresence.NotObservedInSnapshot : WorkloadClassPresence.Unknown;
    }
}
