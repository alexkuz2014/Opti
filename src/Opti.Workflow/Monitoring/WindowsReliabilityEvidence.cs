using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.Versioning;

namespace Opti.Workflow.Monitoring;

public enum ReliabilitySource { Hardware, Disk, StorageController, FileSystem, Display, KernelPower, UnexpectedShutdown, AppCrash, AppHang, WindowsErrorReporting, ResourceExhaustion, DnsClient }
public enum ReliabilityQueryState { CompleteRetained, PartialLimit, AccessDenied, Unavailable, Failed, Cancelled, BudgetExceeded }
public sealed record ReliabilityEventCount(int EventId, int Count7d, int Count24h, int CountDuring, DateTimeOffset? LatestUtc);
public sealed record ReliabilitySourceSummary(ReliabilitySource Source, ReliabilityQueryState State, IReadOnlyList<ReliabilityEventCount> Events);
/// <summary>Counts of matching retained records, not unique incidents or proof of a fault's cause.</summary>
public sealed record ReliabilityResult(DateTimeOffset ReadThroughUtc, DateTimeOffset MonitoringStartedUtc, DateTimeOffset MonitoringEndedUtc, IReadOnlyList<ReliabilitySourceSummary> Sources);
public interface IReliabilityEvidenceService
{
    Task<ReliabilityResult> ReadAsync(DateTimeOffset startedUtc, DateTimeOffset endedUtc, CancellationToken cancellationToken = default);
}

/// <summary>Two overlapping exact-time scopes built from the same bounded retained-record read.
/// Only LastWindow participates in the existing DEC. Overall is separate context, not a second query.</summary>
public sealed record BrainReliabilityResult(ReliabilityResult LastWindow, ReliabilityResult? Overall);

public interface IBrainReliabilityEvidenceService : IReliabilityEvidenceService
{
    Task<BrainReliabilityResult> ReadBrainAsync(DateTimeOffset overallStartedUtc, DateTimeOffset lastWindowStartedUtc,
        DateTimeOffset endedUtc, CancellationToken cancellationToken = default);
}


/// <summary>Only fixed local System/Application provider + ID selectors. No payload, message, app name, remote query or writes.</summary>
public sealed class WindowsReliabilityEvidence : IBrainReliabilityEvidenceService
{
    internal const int MaximumRecordsPerSource = 128;
    internal const int MaximumSourceRows = 12; // prior 11 fixed sources plus DNS metadata
    internal const int MaximumOverallEventRows = 56; // prior 55 bound plus exactly one new ID
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(7);
    private static int _busy;
    private sealed record Rule(ReliabilitySource Source, string Channel, string[] Providers, int[] Ids)
    {
        // Microsoft Windows Event Log supports simple XPath and timediff(). The extra day
        // covers the small query-start drift; the exact [through-7d, through] bound is enforced in managed code.
        public string Query => "*[System[(" + string.Join(" or ", Providers.Select(p => $"Provider[@Name='{p}']")) + ") and ("
            + string.Join(" or ", Ids.Select(i => $"EventID={i}")) + ") and TimeCreated[timediff(@SystemTime) <= 691200000]]]";
    }
    private static readonly Rule[] Rules =
    [
        new(ReliabilitySource.Hardware, "System", ["Microsoft-Windows-WHEA-Logger"], [1,17,18,19,20]),
        new(ReliabilitySource.Disk, "System", ["disk"], [7,11,51,153,157]),
        new(ReliabilitySource.StorageController, "System", ["storahci","stornvme","Microsoft-Windows-StorPort","iaStorAC"], [129]),
        new(ReliabilitySource.FileSystem, "System", ["Ntfs","Microsoft-Windows-Ntfs"], [55,98]),
        new(ReliabilitySource.Display, "System", ["Display"], [4101]),
        new(ReliabilitySource.KernelPower, "System", ["Microsoft-Windows-Kernel-Power"], [41]),
        new(ReliabilitySource.UnexpectedShutdown, "System", ["EventLog"], [6008]),
        new(ReliabilitySource.ResourceExhaustion, "System", ["Microsoft-Windows-Resource-Exhaustion-Detector"], [2004]),
        new(ReliabilitySource.AppCrash, "Application", ["Application Error"], [1000]),
        new(ReliabilitySource.AppHang, "Application", ["Application Hang"], [1002]),
        new(ReliabilitySource.WindowsErrorReporting, "Application", ["Windows Error Reporting"], [1001]),
        // Last only: the existing consented read budget, order and per-source limit are unchanged.
        // Exact System provider and code, no EventData (which may contain private domain names).
        new(ReliabilitySource.DnsClient, "System", ["Microsoft-Windows-DNS-Client"], [1014]),
    ];
    public static bool IsAllowed(ReliabilitySource source, int eventId) => Rules.Any(r => r.Source == source && r.Ids.Contains(eventId));
    internal static IReadOnlyList<string> Queries => Rules.Select(r => r.Query).ToArray();
    internal static IReadOnlyList<ReliabilitySource> KnownSources => Rules.Select(r => r.Source).ToArray();

    public async Task<ReliabilityResult> ReadAsync(DateTimeOffset startedUtc, DateTimeOffset endedUtc, CancellationToken cancellationToken = default) =>
        (await ReadScopesAsync(startedUtc, endedUtc, null, cancellationToken).ConfigureAwait(false)).LastWindow;

    public Task<BrainReliabilityResult> ReadBrainAsync(DateTimeOffset overallStartedUtc, DateTimeOffset lastWindowStartedUtc,
        DateTimeOffset endedUtc, CancellationToken cancellationToken = default) =>
        ReadScopesAsync(lastWindowStartedUtc, endedUtc, overallStartedUtc, cancellationToken);

    private async Task<BrainReliabilityResult> ReadScopesAsync(DateTimeOffset startedUtc, DateTimeOffset endedUtc,
        DateTimeOffset? overallStartedUtc, CancellationToken cancellationToken)
    {
        var through = endedUtc.ToUniversalTime();
        var start = startedUtc.ToUniversalTime();
        var overall = overallStartedUtc?.ToUniversalTime();
        BrainReliabilityResult NoData(ReliabilityQueryState state) => new(Unavailable(start, through, state),
            overall is { } first ? Unavailable(first, through, state) : null);

        // Time windows come from the already completed observation. Do not query arbitrary historic dates.
        var now = DateTimeOffset.UtcNow;
        if (start > through || through - start > TimeSpan.FromHours(2) || through > now.AddSeconds(1) ||
            now - through > TimeSpan.FromMinutes(2) ||
            overall is { } first && (first >= start || through - first > TimeSpan.FromMinutes(60).Add(TimeSpan.FromSeconds(5)) ||
                through - start < TimeSpan.FromMinutes(5).Subtract(TimeSpan.FromSeconds(5)) ||
                through - start > TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(10))))
            return NoData(ReliabilityQueryState.Unavailable);
        if (cancellationToken.IsCancellationRequested) return NoData(ReliabilityQueryState.Cancelled);
        if (!OperatingSystem.IsWindows()) return NoData(ReliabilityQueryState.Unavailable);
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return NoData(ReliabilityQueryState.BudgetExceeded);

        // Same fixed bound and process-wide lease, including native cleanup. The optional wider
        // counter is in managed memory only and observes exactly the same accepted metadata rows.
        var workerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var legacyBeforeDns = new TaskCompletionSource<BrainReliabilityResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = Task.Run(() => OperatingSystem.IsWindows()
            ? ReadWindows(start, through, overall, workerCts.Token, snapshot => legacyBeforeDns.TrySetResult(snapshot))
            : NoData(ReliabilityQueryState.Unavailable));
        try
        {
            return await AwaitReadAsync(worker, legacyBeforeDns.Task, ReadBudget + TimeSpan.FromSeconds(2),
                workerCts, cancellationToken, NoData).ConfigureAwait(false);
        }
        finally
        {
            _ = worker.ContinueWith(task =>
            {
                _ = task.Exception;
                workerCts.Dispose();
                Interlocked.Exchange(ref _busy, 0);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    // Only the optional last DNS query may fall back to already completed legacy rows.
    // The fallback is not a second query or an extension of the budget. The caller retains
    // the native worker lease until actual cleanup; a late DNS result cannot replace this return.
    internal static async Task<BrainReliabilityResult> AwaitReadAsync(Task<BrainReliabilityResult> worker,
        Task<BrainReliabilityResult> legacyBeforeDns, TimeSpan budget, CancellationTokenSource workerCts,
        CancellationToken caller, Func<ReliabilityQueryState, BrainReliabilityResult> noData)
    {
        try { return await worker.WaitAsync(budget, caller).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            // Capture before cancellation; a newly published late snapshot cannot become a fallback.
            var completed = legacyBeforeDns.IsCompletedSuccessfully ? legacyBeforeDns.Result : null;
            workerCts.Cancel();
            return caller.IsCancellationRequested ? noData(ReliabilityQueryState.Cancelled)
                : completed ?? noData(ReliabilityQueryState.BudgetExceeded);
        }
        catch (OperationCanceledException) { workerCts.Cancel(); return noData(ReliabilityQueryState.Cancelled); }
        catch (Exception) { workerCts.Cancel(); return noData(ReliabilityQueryState.Failed); }
    }

    // One immutable pair of exact scopes, only when ALL prior fixed rules have finished.
    // In particular a timeout during any prior rule never manufactures a positive fallback.
    internal static BrainReliabilityResult? CaptureLegacyBeforeDns(DateTimeOffset start, DateTimeOffset through,
        DateTimeOffset? overall, IReadOnlyList<ReliabilitySourceSummary> rows, IReadOnlyList<ReliabilitySourceSummary>? overallRows)
    {
        IReadOnlyList<ReliabilitySourceSummary>? Freeze(IReadOnlyList<ReliabilitySourceSummary> source)
        {
            if (source.Count != Rules.Length - 1 || Rules[^1].Source != ReliabilitySource.DnsClient) return null;
            var frozen = new ReliabilitySourceSummary[Rules.Length];
            for (int i = 0; i < source.Count; i++)
            {
                var row = source[i];
                if (row.Source != Rules[i].Source || row.Events.Count > Rules[i].Ids.Length) return null;
                frozen[i] = row with { Events = Array.AsReadOnly(row.Events.ToArray()) };
            }
            frozen[^1] = new(ReliabilitySource.DnsClient, ReliabilityQueryState.BudgetExceeded, []);
            return Array.AsReadOnly(frozen);
        }
        var final = Freeze(rows);
        if (final is null || overall.HasValue != (overallRows is not null)) return null;
        IReadOnlyList<ReliabilitySourceSummary>? whole = overallRows is null ? null : Freeze(overallRows);
        if (overall.HasValue && whole is null) return null;
        return new(new(through, start, through, final), overall is { } first
            ? new(through, first, through, whole!) : null);
    }

    private static ReliabilityResult Unavailable(DateTimeOffset start, DateTimeOffset through, ReliabilityQueryState state) =>
        new(through, start, through, Rules.Select(r => new ReliabilitySourceSummary(r.Source, state, [])).ToArray());

    [SupportedOSPlatform("windows")]
    private static BrainReliabilityResult ReadWindows(DateTimeOffset start, DateTimeOffset through, DateTimeOffset? overall, CancellationToken ct,
        Action<BrainReliabilityResult> publishLegacyBeforeDns)
    {
        var stopwatch = Stopwatch.StartNew();
        var rows = new List<ReliabilitySourceSummary>(Rules.Length);
        List<ReliabilitySourceSummary>? overallRows = overall.HasValue ? new(Rules.Length) : null;
        foreach (var rule in Rules)
        {
            if (ct.IsCancellationRequested || stopwatch.Elapsed >= ReadBudget)
            {
                var unavailable = new ReliabilitySourceSummary(rule.Source,
                    ct.IsCancellationRequested ? ReliabilityQueryState.Cancelled : ReliabilityQueryState.BudgetExceeded, []);
                rows.Add(unavailable);
                overallRows?.Add(unavailable);
                continue;
            }
            // The optional native reader may block. Freeze the completed prior rows before
            // entering that last query, within the unchanged budget/cancellation boundary.
            if (rule.Source == ReliabilitySource.DnsClient &&
                CaptureLegacyBeforeDns(start, through, overall, rows, overallRows) is { } legacy &&
                !ct.IsCancellationRequested && stopwatch.Elapsed < ReadBudget)
                publishLegacyBeforeDns(legacy);
            if (rule.Source == ReliabilitySource.DnsClient && (ct.IsCancellationRequested || stopwatch.Elapsed >= ReadBudget))
            {
                var unavailable = new ReliabilitySourceSummary(rule.Source,
                    ct.IsCancellationRequested ? ReliabilityQueryState.Cancelled : ReliabilityQueryState.BudgetExceeded, []);
                rows.Add(unavailable);
                overallRows?.Add(unavailable);
                continue;
            }
            var accumulator = new ReliabilityCounts(rule.Source, start, through);
            var overallAccumulator = overall is { } first ? new ReliabilityCounts(rule.Source, first, through) : null;
            var state = ReliabilityQueryState.CompleteRetained;
            int read = 0;
            try
            {
                var query = new EventLogQuery(rule.Channel, PathType.LogName, rule.Query)
                {
                    ReverseDirection = true, TolerateQueryErrors = false,
                };
                using var reader = new EventLogReader(query) { BatchSize = 8 };
                while (true)
                {
                    if (ct.IsCancellationRequested) { state = ReliabilityQueryState.Cancelled; break; }
                    if (stopwatch.Elapsed >= ReadBudget) { state = ReliabilityQueryState.BudgetExceeded; break; }
                    if (read >= MaximumRecordsPerSource) { state = ReliabilityQueryState.PartialLimit; break; }
                    using var record = reader.ReadEvent(TimeSpan.FromMilliseconds(250));
                    if (record is null) break;
                    read++;
                    // No EventData, Properties, FormatDescription, ToXml, machine/user names or exception text.
                    if (!rule.Providers.Contains(record.ProviderName, StringComparer.OrdinalIgnoreCase) || record.TimeCreated is not DateTime at)
                    {
                        state = ReliabilityQueryState.PartialLimit;
                        continue;
                    }
                    var timestamp = new DateTimeOffset(at.ToUniversalTime());
                    accumulator.Accept(record.Id, timestamp);
                    overallAccumulator?.Accept(record.Id, timestamp);
                }
                if (state == ReliabilityQueryState.CompleteRetained && reader.LogStatus.Any(status => status.StatusCode != 0))
                    state = ReliabilityQueryState.Failed;
            }
            catch (UnauthorizedAccessException) { state = ReliabilityQueryState.AccessDenied; }
            catch (EventLogNotFoundException) { state = ReliabilityQueryState.Unavailable; }
            catch (EventLogException ex) { state = ex.HResult == unchecked((int)0x80070005) ? ReliabilityQueryState.AccessDenied : ReliabilityQueryState.Failed; }
            catch (Exception) { state = ReliabilityQueryState.Failed; }
            rows.Add(new(rule.Source, state, accumulator.Finish()));
            if (overallAccumulator is not null) overallRows!.Add(new(rule.Source, state, overallAccumulator.Finish()));
        }
        return new(new(through, start, through, Array.AsReadOnly(rows.ToArray())),
            overall is { } firstStart && overallRows is not null
                ? new(through, firstStart, through, Array.AsReadOnly(overallRows.ToArray())) : null);
    }
}

/// <summary>Fixed small aggregation of timestamps/IDs only. Full historical log retention is never asserted.</summary>
internal sealed class ReliabilityCounts(ReliabilitySource source, DateTimeOffset start, DateTimeOffset through)
{
    private readonly Dictionary<int, ReliabilityEventCount> _counts = new();
    private int _accepted;
    public bool Accept(int id, DateTimeOffset at)
    {
        at = at.ToUniversalTime();
        if (_accepted >= WindowsReliabilityEvidence.MaximumRecordsPerSource || !WindowsReliabilityEvidence.IsAllowed(source, id)
            || at < through.AddDays(-7) || at > through) return false;
        _accepted++;
        var row = _counts.GetValueOrDefault(id) ?? new ReliabilityEventCount(id, 0, 0, 0, null);
        _counts[id] = row with
        {
            Count7d = row.Count7d + 1,
            Count24h = row.Count24h + (at >= through.AddDays(-1) ? 1 : 0),
            CountDuring = row.CountDuring + (at >= start ? 1 : 0),
            LatestUtc = row.LatestUtc is not { } latest || at > latest ? at : latest,
        };
        return true;
    }
    public IReadOnlyList<ReliabilityEventCount> Finish() => _counts.Values.OrderBy(r => r.EventId).ToArray();
}
