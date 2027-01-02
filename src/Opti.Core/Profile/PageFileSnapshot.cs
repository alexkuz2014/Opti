using System.Text.Json.Serialization;

namespace Opti.Core.Profile;

/// <summary>One read-only analysis bracket, never a game/session measurement. No names or paths.
/// WMI numeric fields have units documented as megabytes; no page I/O rate or per-process attribution.
/// Runtime and configuration are independent observations, not joined files.</summary>
public sealed record PageFileSnapshot(DateTimeOffset StartedUtc, DateTimeOffset EndedUtc,
    bool AutomaticManaged, PageFileRuntimeSnapshot? Runtime, PageFileSettingsSnapshot? Settings)
{
    public const int MaximumRows = 32;
    public const long MaximumReportedMb = 64L * 1024 * 1024;
    [JsonIgnore] public bool IsValid => StartedUtc != default && EndedUtc >= StartedUtc &&
        EndedUtc - StartedUtc <= TimeSpan.FromMinutes(2) &&
        (Runtime is null || Runtime.IsValid) && (Settings is null || Settings.IsValid);
}

/// <summary>Each aggregate requires complete typed rows for that field. PeakSumMb is the sum
/// of individual reported maxima, NOT a concurrent peak or a peak observed in this analysis.</summary>
public sealed record PageFileRuntimeSnapshot(int RowCount, long? AllocatedMb, long? CurrentMb,
    long? PeakSumMb, int? TemporaryCount)
{
    [JsonIgnore] public bool IsValid => RowCount is >= 0 and <= PageFileSnapshot.MaximumRows &&
        (RowCount != 0 || (AllocatedMb is null && CurrentMb is null && PeakSumMb is null && TemporaryCount is null)) &&
        Bounded(AllocatedMb) && Bounded(CurrentMb) && Bounded(PeakSumMb) &&
        (CurrentMb is null || AllocatedMb is null || CurrentMb <= AllocatedMb) &&
        (PeakSumMb is null || CurrentMb is null || PeakSumMb >= CurrentMb) &&
        (TemporaryCount is null || (TemporaryCount >= 0 && TemporaryCount <= RowCount));
    private static bool Bounded(long? n) => n is null or (>= 0 and <= PageFileSnapshot.MaximumReportedMb);
}

/// <summary>Startup settings, not live allocation. Zero/unqualified bounds must not become a size.
/// Numeric totals are shown only for all strictly positive, ordered, valid per-file pairs.</summary>
public sealed record PageFileSettingsSnapshot(int RowCount, long? InitialSumMb, long? MaximumSumMb, int? ZeroPairCount)
{
    [JsonIgnore] public bool IsValid => RowCount is >= 0 and <= PageFileSnapshot.MaximumRows &&
        (RowCount != 0 || (InitialSumMb is null && MaximumSumMb is null && ZeroPairCount is null)) &&
        (InitialSumMb.HasValue == MaximumSumMb.HasValue) &&
        (InitialSumMb is null || (ZeroPairCount == 0 && InitialSumMb >= RowCount && MaximumSumMb >= InitialSumMb &&
            MaximumSumMb <= PageFileSnapshot.MaximumReportedMb)) &&
        (ZeroPairCount is null || (ZeroPairCount >= 0 && ZeroPairCount <= RowCount));
}
