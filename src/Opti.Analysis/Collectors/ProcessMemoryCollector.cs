using Opti.Core.Profile;
using Opti.Native;

namespace Opti.Analysis.Collectors;

/// <summary>Privacy-preserving projection of the native adapter. No process identity or arbitrary name survives.</summary>
internal static class ProcessMemoryCollector
{
    internal static ProcessMemorySnapshot Collect(Func<ProcessMemoryProbeBatch?> read, TimeProvider clock)
    {
        try
        {
            if (read() is { } batch && Project(batch) is { IsValid: true } projected) return projected;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or
            DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or
            System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            // Fixed missing-data state only; native exception messages may contain identifying information.
        }
        return ProcessMemorySnapshot.Unavailable(clock.GetUtcNow());
    }

    internal static ProcessMemorySnapshot? Project(ProcessMemoryProbeBatch batch)
    {
        if (batch.Rows is null || batch.Rows.Count > ProcessMemorySnapshot.MaximumProcesses ||
            batch.Rows.Any(r => r is null || !Enum.IsDefined(r.Browser) || !r.Attempted && r.Counters.HasValue))
            return null;

        var rows = batch.Rows.Select(row => new ProcessMemoryProbeRow(row.Browser, row.Attempted,
            row.Attempted && !batch.ClockUncertain ? Normalize(row.Counters) : null)).ToArray();
        int Count(Func<ProcessMemoryCounters, long?> metric) =>
            rows.Count(row => row.Counters is { } counters && metric(counters).HasValue);
        long[] Largest(Func<ProcessMemoryCounters, long?> metric) =>
            rows.Select(row => row.Counters is { } counters ? metric(counters) : null).OfType<long>()
                .OrderDescending().Take(ProcessMemorySnapshot.MaximumLargestProcesses).ToArray();

        static ProcessMemoryMetric Metric(IEnumerable<ProcessMemoryProbeRow> group, Func<ProcessMemoryCounters, long?> metric)
        {
            var values = group.Select(row => row.Counters is { } c ? metric(c) : null).OfType<long>().ToArray();
            return new(values.Length, values.Length == 0 ? null : values.Sum());
        }

        var groups = rows.Where(row => row.Browser != BrowserProcessImage.Other).GroupBy(row => row.Browser)
            .Select(g => new BrowserMemoryGroup(ToKind(g.Key), g.Count(), g.Count(row => row.Attempted),
                g.Count(row => row.Counters.HasValue), Metric(g, c => c.PrivateResidentBytes),
                Metric(g, c => c.PrivateCommitBytes), Metric(g, c => c.WorkingSetBytes)))
            .OrderBy(g => g.Kind).ToArray();
        var result = new ProcessMemorySnapshot(batch.CapturedAt.ToUniversalTime(), batch.ElapsedMilliseconds,
            batch.EnumerationSucceeded, batch.EnumerationComplete, batch.BudgetReached, batch.ClockUncertain,
            rows.Length, rows.Count(r => r.Attempted), rows.Count(r => r.Counters.HasValue),
            Count(c => c.PrivateResidentBytes), Count(c => c.PrivateCommitBytes), Count(c => c.WorkingSetBytes),
            Array.AsReadOnly(groups), Array.AsReadOnly(Largest(c => c.PrivateResidentBytes)),
            Array.AsReadOnly(Largest(c => c.PrivateCommitBytes)));
        return result.IsValid ? result : null;
    }

    private static ProcessMemoryCounters? Normalize(ProcessMemoryCounters? value)
    {
        if (value is not { } raw) return null;
        static long? Valid(long? bytes) => bytes is >= 0 and <= ProcessMemorySnapshot.MaximumPerProcessBytes ? bytes : null;
        long? working = Valid(raw.WorkingSetBytes), privateCommit = Valid(raw.PrivateCommitBytes);
        long? resident = working.HasValue && Valid(raw.PrivateResidentBytes) is long pr && pr <= working.Value ? pr : null;
        return working.HasValue || privateCommit.HasValue || resident.HasValue
            ? new(resident, privateCommit, working) : null;
    }

    private static BrowserMemoryKind ToKind(BrowserProcessImage image) => image switch
    {
        BrowserProcessImage.Chrome => BrowserMemoryKind.Chrome, BrowserProcessImage.Edge => BrowserMemoryKind.Edge,
        BrowserProcessImage.Firefox => BrowserMemoryKind.Firefox, BrowserProcessImage.Brave => BrowserMemoryKind.Brave,
        BrowserProcessImage.Opera => BrowserMemoryKind.Opera, BrowserProcessImage.Vivaldi => BrowserMemoryKind.Vivaldi,
        BrowserProcessImage.Chromium => BrowserMemoryKind.Chromium, _ => BrowserMemoryKind.Unknown,
    };
}
