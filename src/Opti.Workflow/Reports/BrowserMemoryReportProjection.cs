using Opti.Core.Profile;

namespace Opti.Workflow.Reports;

/// <summary>One already supplied, sequential local process-memory aggregate. No process enumeration, names, IDs,
/// paths, command lines, tabs or extension details. One fixed projection is used by DEV JSON and explicit HTML.</summary>
internal static class BrowserMemoryReportProjection
{
    internal enum Source { WindowsProcessMemorySnapshot }
    internal enum Classification { ExactBasenameAllowlist }
    internal enum Kind { Chrome, Edge, Firefox, Brave, Opera, Vivaldi, Chromium }
    private const int MaximumGroups = 7;

    internal sealed record Metric(int CoveredProcesses, int UncoveredEnumeratedProcesses, long? SumBytes);
    internal sealed record Group(Kind Kind, int EnumeratedProcesses, int AttemptedProcesses, int StableProcesses,
        int FailedProcesses, int UnattemptedProcesses, Metric PrivateResident, Metric PrivateCommit, Metric SharedInclusiveWorkingSet);
    internal sealed record Summary(Source Source, Classification Classification, bool InputValid, DateTimeOffset? CapturedAtUtc,
        int? ElapsedMilliseconds, bool? EnumerationSucceeded, bool? EnumerationComplete, bool? BudgetReached, bool? ClockUncertain,
        int? EnumeratedProcesses, int? AttemptedProcesses, int? StableProcesses, int? FailedProcesses, int? UnattemptedProcesses,
        int? PrivateResidentCovered, int? PrivateCommitCovered, int? WorkingSetCovered, IReadOnlyList<Group>? Browsers,
        IReadOnlyList<long>? LargestPrivateResidentBytes, IReadOnlyList<long>? LargestPrivateCommitBytes,
        bool LargestListsAreIndependent, bool SharedInclusiveWorkingSetMayDoubleCount, bool CauseEstablished);

    internal static Summary Project(ProcessMemorySnapshot snapshot, DateTimeOffset? reportCreatedAt = null)
    {
        // Bound before validation/iteration. Do not copy the source object or auto-expose later enum members.
        // A read-only interface need not imply immutable backing storage. Snapshot bounded references before validation.
        var browsers = Freeze(snapshot.Browsers, MaximumGroups);
        var resident = Freeze(snapshot.LargestPrivateResidentBytes, ProcessMemorySnapshot.MaximumLargestProcesses);
        var commit = Freeze(snapshot.LargestPrivateCommitBytes, ProcessMemorySnapshot.MaximumLargestProcesses);
        if (browsers is null || resident is null || commit is null) return Invalid();
        snapshot = snapshot with { Browsers = browsers, LargestPrivateResidentBytes = resident, LargestPrivateCommitBytes = commit };
        if (!snapshot.IsValid) return Invalid();
        var groups = new List<Group>(snapshot.Browsers.Count);
        var seen = new HashSet<Kind>();
        foreach (var group in snapshot.Browsers)
        {
            if (group is null || KnownKind(group.Kind) is not { } kind || !seen.Add(kind)) return Invalid();
            // IsValid establishes all metric counts, nullable byte sums and process ledgers; no guessed zeros or totals.
            groups.Add(new(kind, group.EnumeratedProcesses, group.AttemptedProcesses, group.StableProcesses,
                group.AttemptedProcesses - group.StableProcesses, group.EnumeratedProcesses - group.AttemptedProcesses,
                ProjectMetric(group.PrivateResident, group.EnumeratedProcesses), ProjectMetric(group.PrivateCommit, group.EnumeratedProcesses),
                ProjectMetric(group.SharedInclusiveWorkingSet, group.EnumeratedProcesses)));
        }
        var captured = snapshot.CapturedAt.ToUniversalTime();
        DateTimeOffset? knownCapture = !snapshot.ClockUncertain && captured.Year is >= 2000 and <= 2100 &&
            (reportCreatedAt is null || captured <= reportCreatedAt) ? captured : null;
        return new(Source.WindowsProcessMemorySnapshot, Classification.ExactBasenameAllowlist, true, knownCapture,
            snapshot.ElapsedMilliseconds, snapshot.EnumerationSucceeded, snapshot.EnumerationComplete, snapshot.BudgetReached,
            snapshot.ClockUncertain, snapshot.EnumeratedProcesses, snapshot.AttemptedProcesses, snapshot.StableProcesses,
            snapshot.AttemptedProcesses - snapshot.StableProcesses, snapshot.EnumeratedProcesses - snapshot.AttemptedProcesses,
            snapshot.PrivateResidentCovered, snapshot.PrivateCommitCovered, snapshot.WorkingSetCovered,
            groups.OrderBy(g => g.Kind).ToArray(), snapshot.LargestPrivateResidentBytes,
            snapshot.LargestPrivateCommitBytes, true, true, false);
    }

    private static IReadOnlyList<T>? Freeze<T>(IReadOnlyList<T>? source, int limit)
    {
        if (source is null) return null;
        int count = source.Count;
        if (count < 0 || count > limit) return null;
        try
        {
            var frozen = new T[count];
            for (int i = 0; i < count; i++) frozen[i] = source[i];
            return Array.AsReadOnly(frozen);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException or InvalidOperationException)
        {
            // A changed/malformed list is not a valid immutable receipt.
            return null;
        }
    }

    private static Metric ProjectMetric(ProcessMemoryMetric metric, int enumerated) =>
        new(metric.CoveredProcesses, enumerated - metric.CoveredProcesses, metric.SumBytes);
    private static Summary Invalid() => new(Source: Source.WindowsProcessMemorySnapshot, Classification: Classification.ExactBasenameAllowlist,
        InputValid: false, CapturedAtUtc: null, ElapsedMilliseconds: null, EnumerationSucceeded: null, EnumerationComplete: null,
        BudgetReached: null, ClockUncertain: null, EnumeratedProcesses: null, AttemptedProcesses: null, StableProcesses: null,
        FailedProcesses: null, UnattemptedProcesses: null, PrivateResidentCovered: null, PrivateCommitCovered: null,
        WorkingSetCovered: null, Browsers: null, LargestPrivateResidentBytes: null, LargestPrivateCommitBytes: null,
        LargestListsAreIndependent: true, SharedInclusiveWorkingSetMayDoubleCount: true, CauseEstablished: false);

    private static Kind? KnownKind(BrowserMemoryKind kind) => kind switch
    {
        BrowserMemoryKind.Chrome => Kind.Chrome, BrowserMemoryKind.Edge => Kind.Edge,
        BrowserMemoryKind.Firefox => Kind.Firefox, BrowserMemoryKind.Brave => Kind.Brave, BrowserMemoryKind.Opera => Kind.Opera,
        BrowserMemoryKind.Vivaldi => Kind.Vivaldi, BrowserMemoryKind.Chromium => Kind.Chromium, _ => null,
    };
}
