using System.Text.Json.Serialization;

namespace Opti.Core.Profile;

/// <summary>Fixed executable basenames only, not verified publishers, product identities or browser process roles.</summary>
public enum BrowserMemoryKind { Unknown, Chrome, Edge, Firefox, Brave, Opera, Vivaldi, Chromium }

public static class BrowserMemoryLabels
{
    public static string? ImageName(BrowserMemoryKind kind) => kind switch
    {
        BrowserMemoryKind.Chrome => "chrome.exe", BrowserMemoryKind.Edge => "msedge.exe",
        BrowserMemoryKind.Firefox => "firefox.exe", BrowserMemoryKind.Brave => "brave.exe",
        BrowserMemoryKind.Opera => "opera.exe", BrowserMemoryKind.Vivaldi => "vivaldi.exe",
        BrowserMemoryKind.Chromium => "chromium.exe", _ => null,
    };
}

/// <summary>Sum for the subset with this exact counter, not a simultaneous total. Zero is observed; null is unavailable.</summary>
public sealed record ProcessMemoryMetric(int CoveredProcesses, long? SumBytes)
{
    internal bool IsValid(int stable) => CoveredProcesses >= 0 && CoveredProcesses <= stable &&
        (CoveredProcesses == 0 ? SumBytes is null :
            SumBytes is >= 0 && SumBytes <= ProcessMemorySnapshot.MaximumPerProcessBytes * CoveredProcesses);
}

public sealed record BrowserMemoryGroup(BrowserMemoryKind Kind, int EnumeratedProcesses, int AttemptedProcesses,
    int StableProcesses, ProcessMemoryMetric PrivateResident, ProcessMemoryMetric PrivateCommit,
    ProcessMemoryMetric SharedInclusiveWorkingSet)
{
    [JsonIgnore] public int FailedProcesses => AttemptedProcesses - StableProcesses;
    internal bool IsValid => BrowserMemoryLabels.ImageName(Kind) is not null &&
        EnumeratedProcesses is > 0 and <= ProcessMemorySnapshot.MaximumProcesses &&
        AttemptedProcesses >= 0 && AttemptedProcesses <= EnumeratedProcesses &&
        StableProcesses >= 0 && StableProcesses <= AttemptedProcesses &&
        PrivateResident is not null && PrivateCommit is not null && SharedInclusiveWorkingSet is not null &&
        PrivateResident.IsValid(StableProcesses) && PrivateCommit.IsValid(StableProcesses) && SharedInclusiveWorkingSet.IsValid(StableProcesses) &&
        PrivateResident.CoveredProcesses <= SharedInclusiveWorkingSet.CoveredProcesses &&
        StableProcesses <= PrivateResident.CoveredProcesses + PrivateCommit.CoveredProcesses + SharedInclusiveWorkingSet.CoveredProcesses &&
        (PrivateResident.SumBytes is null || SharedInclusiveWorkingSet.SumBytes is not null &&
            PrivateResident.SumBytes <= SharedInclusiveWorkingSet.SumBytes);
}

/// <summary>Bounded sequential process-counter snapshot. No identities, paths, command lines or browser contents are stored.
/// A sum of shared-inclusive working sets may count the same page more than once. Private commit is not resident RAM.
/// All measured subsets are explicit; even complete enumeration is not a continuous or simultaneous measurement.</summary>
public sealed record ProcessMemorySnapshot(DateTimeOffset CapturedAt, int ElapsedMilliseconds,
    bool EnumerationSucceeded, bool EnumerationComplete, bool BudgetReached, bool ClockUncertain,
    int EnumeratedProcesses, int AttemptedProcesses, int StableProcesses, int PrivateResidentCovered,
    int PrivateCommitCovered, int WorkingSetCovered, IReadOnlyList<BrowserMemoryGroup> Browsers,
    IReadOnlyList<long> LargestPrivateResidentBytes, IReadOnlyList<long> LargestPrivateCommitBytes)
{
    public const int MaximumProcesses = 4096;
    public const int MaximumLargestProcesses = 5;
    public const long MaximumPerProcessBytes = 16L * 1024 * 1024 * 1024 * 1024;

    [JsonIgnore] public int FailedProcesses => AttemptedProcesses - StableProcesses;

    /// <summary>Do not display or act on inconsistent or malformed deserialized evidence.</summary>
    [JsonIgnore] public bool IsValid
    {
        get
        {
            if (CapturedAt == default || CapturedAt.Offset != TimeSpan.Zero || CapturedAt.Year is < 2000 or > 2100 ||
                ElapsedMilliseconds is < 0 or > 60_000 || EnumeratedProcesses is < 0 or > MaximumProcesses ||
                AttemptedProcesses < 0 || AttemptedProcesses > EnumeratedProcesses ||
                StableProcesses < 0 || StableProcesses > AttemptedProcesses ||
                PrivateResidentCovered < 0 || PrivateCommitCovered < 0 || WorkingSetCovered < 0 ||
                PrivateResidentCovered > WorkingSetCovered || PrivateCommitCovered > StableProcesses ||
                WorkingSetCovered > StableProcesses || StableProcesses > PrivateResidentCovered + PrivateCommitCovered + WorkingSetCovered ||
                Browsers is null || Browsers.Count > 7 || Browsers.Any(g => g is null || !g.IsValid) ||
                Browsers.Select(g => g.Kind).Distinct().Count() != Browsers.Count ||
                !ValidLargest(LargestPrivateResidentBytes, PrivateResidentCovered) ||
                !ValidLargest(LargestPrivateCommitBytes, PrivateCommitCovered))
                return false;
            if (!EnumerationSucceeded && (EnumerationComplete || EnumeratedProcesses != 0 || Browsers.Count != 0) ||
                ClockUncertain && StableProcesses != 0 || AttemptedProcesses < EnumeratedProcesses && !BudgetReached)
                return false;
            return Browsers.Sum(g => g.EnumeratedProcesses) <= EnumeratedProcesses &&
                Browsers.Sum(g => g.AttemptedProcesses) <= AttemptedProcesses &&
                Browsers.Sum(g => g.StableProcesses) <= StableProcesses &&
                Browsers.Sum(g => g.FailedProcesses) <= FailedProcesses &&
                Browsers.Sum(g => g.EnumeratedProcesses - g.AttemptedProcesses) <= EnumeratedProcesses - AttemptedProcesses &&
                Browsers.Sum(g => g.PrivateResident.CoveredProcesses) <= PrivateResidentCovered &&
                Browsers.Sum(g => g.PrivateCommit.CoveredProcesses) <= PrivateCommitCovered &&
                Browsers.Sum(g => g.SharedInclusiveWorkingSet.CoveredProcesses) <= WorkingSetCovered;
        }
    }

    // Independent top measured values. Their positions do not establish correspondence to the same process.
    private static bool ValidLargest(IReadOnlyList<long>? values, int covered) => values is not null &&
        values.Count == Math.Min(covered, MaximumLargestProcesses) &&
        values.All(v => v is >= 0 and <= MaximumPerProcessBytes) &&
        values.Zip(values.Skip(1)).All(pair => pair.First >= pair.Second);

    public static ProcessMemorySnapshot Unavailable(DateTimeOffset capturedAt) =>
        new(capturedAt.ToUniversalTime(), 0, false, false, false, false, 0, 0, 0, 0, 0, 0, [], [], []);
}
