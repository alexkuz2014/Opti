using System.ComponentModel;

namespace Opti.Native;

/// <summary>Pure clock/source orchestration and bounded projection. Production holds only read handles;
/// synthetic fixtures exercise this exact lifecycle without Windows or inspecting real processes.</summary>
internal static class WorkloadResourceCollector
{
    internal const int MaximumSnapshotEntries = 4096;
    internal const int MaximumHandles = 128;
    internal const int MaximumLogicalProcessors = 4096;
    private static readonly TimeSpan PhaseBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Separation = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan OverallBudget = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan MaximumReadSkew = TimeSpan.FromMilliseconds(100);
    private const long MaximumTransferBytes = ProcessMemoryNative.MaximumPerProcessBytes;

    private sealed record Sample(WorkloadLifetime Lifetime, long Timestamp, WorkloadCounters Counters);
    private sealed class Pair(WorkloadCandidate candidate)
    {
        public WorkloadCandidate Candidate { get; } = candidate;
        public WorkloadPairOutcome Outcome { get; set; } = WorkloadPairOutcome.Unavailable;
        public IWorkloadResourceHandle? Handle { get; set; }
        public Sample? First { get; set; }
        public Sample? Last { get; set; }
        public double? PairedMs { get; set; }
        public void Release()
        {
            var handle = Handle;
            Handle = null;
            handle?.Dispose();
        }
    }

    internal static WorkloadResourceClass? ClassifyBasename(string? name) => ClassifyBasename(name.AsSpan());

    internal static WorkloadResourceClass? ClassifyBasename(ReadOnlySpan<char> name) =>
        name.Equals("chrome.exe", StringComparison.OrdinalIgnoreCase) ? WorkloadResourceClass.Chrome :
        name.Equals("rustdesk.exe", StringComparison.OrdinalIgnoreCase) ? WorkloadResourceClass.RustDesk :
        name.Equals("obs64.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("obs32.exe", StringComparison.OrdinalIgnoreCase) ? WorkloadResourceClass.Obs :
        name.Equals("steam.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("steamwebhelper.exe", StringComparison.OrdinalIgnoreCase) ? WorkloadResourceClass.Steam :
        name.Equals("spotify.exe", StringComparison.OrdinalIgnoreCase) ? WorkloadResourceClass.Spotify : null;

    internal static bool SourceError(Exception ex) => ex is Win32Exception or InvalidOperationException or ArgumentException or
        UnauthorizedAccessException or NotSupportedException or IOException or System.Security.SecurityException or
        DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or OverflowException;

    internal static async Task<WorkloadResourceEvidence> ReadAsync(IWorkloadResourceSource source, TimeProvider clock,
        Func<TimeSpan, CancellationToken, Task> delay, CancellationToken token)
    {
        var pairs = new List<Pair>();
        try
        {
            token.ThrowIfCancellationRequested();
            var startUtc = clock.GetUtcNow();
            var start = clock.GetTimestamp();
            bool Expired(long at, TimeSpan budget)
            {
                var since = clock.GetElapsedTime(at);
                return since < TimeSpan.Zero || since >= budget;
            }
            bool Stop(long phase) => token.IsCancellationRequested || Expired(phase, PhaseBudget) || Expired(start, OverallBudget);
            if (startUtc.Year is < 2000 or > 2100 || clock.TimestampFrequency <= 0)
                return WorkloadResourceEvidence.Empty(WorkloadResourceState.ClockUncertain);
            var enumeration = source.Enumerate(startUtc.ToFileTime(), () => Stop(start));
            token.ThrowIfCancellationRequested();
            if (!enumeration.Succeeded) return WorkloadResourceEvidence.Empty(enumeration.LimitReached
                ? WorkloadResourceState.BudgetExceeded : WorkloadResourceState.Unavailable);
            if (Expired(start, OverallBudget)) return WorkloadResourceEvidence.Empty(WorkloadResourceState.BudgetExceeded);
            if (enumeration.BeforeEnumerationFileTime != startUtc.ToFileTime() ||
                enumeration.Candidates is not { Count: <= MaximumSnapshotEntries } candidates ||
                candidates.Any(c => c is null || c.Pid <= 0 || !Enum.IsDefined(c.Class)))
                return WorkloadResourceEvidence.Empty(WorkloadResourceState.Unavailable);
            // Any duplicate identity is ambiguous, not two additive samples. Native enumeration also flags it.
            var duplicate = candidates.GroupBy(c => c.Pid).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
            foreach (var candidate in candidates.GroupBy(c => (c.Pid, c.Class)).Select(g => g.First()))
                pairs.Add(new Pair(candidate with { Ambiguous = candidate.Ambiguous || duplicate.Contains(candidate.Pid) }));
            bool enumerationComplete = enumeration.Complete && !enumeration.LimitReached &&
                duplicate.Count == 0 && !pairs.Any(p => p.Candidate.Ambiguous);
            bool limit = enumeration.LimitReached;
            int? cpuStart = LogicalCount(source);

            int attempts = 0;
            foreach (var pair in pairs)
            {
                token.ThrowIfCancellationRequested();
                if (pair.Candidate.Ambiguous) { pair.Outcome = WorkloadPairOutcome.AmbiguousClass; continue; }
                if (Stop(start) || attempts >= MaximumHandles)
                { pair.Outcome = WorkloadPairOutcome.LimitSkipped; limit = true; continue; }
                attempts++;
                try
                {
                    var opened = source.Open(pair.Candidate.Pid);
                    pair.Handle = opened.Handle;
                    if (pair.Handle is null) { pair.Outcome = Failure(opened.Failure); continue; }
                    (pair.First, pair.Outcome) = Capture(pair, clock, enumeration.BeforeEnumerationFileTime, token);
                    if (pair.First is null) pair.Release();
                }
                catch (Exception ex) when (SourceError(ex))
                { pair.Release(); pair.Outcome = ex is UnauthorizedAccessException ? WorkloadPairOutcome.AccessDenied : WorkloadPairOutcome.Unavailable; }
            }

            // Do not wait merely because no candidate can produce a lifetime pair.
            if (pairs.Any(p => p.First is not null))
            {
                token.ThrowIfCancellationRequested();
                if (Expired(start, OverallBudget)) return WorkloadResourceEvidence.Empty(WorkloadResourceState.BudgetExceeded);
                await delay(Separation, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var phase = clock.GetTimestamp();
                foreach (var pair in pairs.Where(p => p.First is not null))
                {
                    token.ThrowIfCancellationRequested();
                    if (Stop(phase)) { pair.Outcome = WorkloadPairOutcome.LimitSkipped; limit = true; pair.Release(); continue; }
                    try
                    {
                        (pair.Last, pair.Outcome) = Capture(pair, clock, enumeration.BeforeEnumerationFileTime, token);
                        if (pair.Last is { } last && pair.First is { } first)
                        {
                            var span = clock.GetElapsedTime(first.Timestamp, last.Timestamp);
                            if (span < TimeSpan.FromMilliseconds(1500) || span > TimeSpan.FromSeconds(6))
                            { pair.Last = null; pair.Outcome = WorkloadPairOutcome.TimingUncertain; }
                            else { pair.PairedMs = span.TotalMilliseconds; pair.Outcome = WorkloadPairOutcome.Paired; }
                        }
                    }
                    catch (Exception ex) when (SourceError(ex))
                    { pair.Outcome = ex is UnauthorizedAccessException ? WorkloadPairOutcome.AccessDenied : WorkloadPairOutcome.Unavailable; pair.Last = null; }
                    finally { pair.Release(); }
                }
            }

            token.ThrowIfCancellationRequested();
            if (Expired(start, OverallBudget)) return WorkloadResourceEvidence.Empty(WorkloadResourceState.BudgetExceeded);
            int? cpuEnd = LogicalCount(source);
            token.ThrowIfCancellationRequested();
            int? cpuCount = cpuStart is not null && cpuStart == cpuEnd ? cpuStart : null;
            var elapsed = clock.GetElapsedTime(start);
            var endUtc = clock.GetUtcNow();
            if (elapsed < TimeSpan.Zero || endUtc < startUtc || endUtc.Year is < 2000 or > 2100 ||
                (endUtc - startUtc - elapsed).Duration() > TimeSpan.FromSeconds(1))
                return WorkloadResourceEvidence.Empty(WorkloadResourceState.ClockUncertain);
            if (elapsed > OverallBudget) return WorkloadResourceEvidence.Empty(WorkloadResourceState.BudgetExceeded);

            var groups = Enum.GetValues<WorkloadResourceClass>().Select(kind =>
                Aggregate(kind, pairs.Where(p => p.Candidate.Class == kind).ToArray(), cpuCount)).ToArray();
            bool all = enumerationComplete && !limit && groups.All(g =>
                g.Outcomes.Single(o => o.Outcome == WorkloadPairOutcome.Paired).Processes == g.InitialCandidates &&
                g.Cpu.CoveredProcesses == g.InitialCandidates && !g.Cpu.InconsistentAggregate &&
                g.ReadIo.CoveredProcesses == g.InitialCandidates && g.WriteIo.CoveredProcesses == g.InitialCandidates &&
                g.OtherIo.CoveredProcesses == g.InitialCandidates && g.PrivateResident.CoveredProcesses == g.InitialCandidates &&
                g.PrivateCommit.CoveredProcesses == g.InitialCandidates);
            token.ThrowIfCancellationRequested();
            return new(all ? WorkloadResourceState.CompleteInitialCohort : WorkloadResourceState.Partial,
                startUtc.ToUniversalTime(), endUtc.ToUniversalTime(), Math.Round(elapsed.TotalMilliseconds, 3),
                enumerationComplete, limit, cpuCount, Array.AsReadOnly(groups));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return WorkloadResourceEvidence.Empty(WorkloadResourceState.Cancelled); }
        catch (Exception ex) when (SourceError(ex))
        { return WorkloadResourceEvidence.Empty(WorkloadResourceState.Unavailable); }
        finally
        {
            foreach (var pair in pairs)
                try { pair.Release(); } catch (Exception ex) when (SourceError(ex)) { }
        }
    }

    private static int? LogicalCount(IWorkloadResourceSource source)
    {
        try { return source.ReadLogicalProcessorCount() is int n && n is > 0 and <= MaximumLogicalProcessors ? n : null; }
        catch (Exception ex) when (SourceError(ex)) { return null; }
    }

    private static WorkloadPairOutcome Failure(WorkloadPairOutcome state) => state switch
    {
        WorkloadPairOutcome.AccessDenied or WorkloadPairOutcome.Exited or WorkloadPairOutcome.LifetimeChangedOrNew or
        WorkloadPairOutcome.AmbiguousClass or WorkloadPairOutcome.TimingUncertain => state,
        _ => WorkloadPairOutcome.Unavailable,
    };

    private static (Sample?, WorkloadPairOutcome) Capture(Pair pair, TimeProvider clock, long beforeEnumeration, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var h = pair.Handle!;
        var identity = h.ReadIdentity();
        if (identity.Lifetime is not { } life) return (null, Failure(identity.Failure));
        if (life.Pid != pair.Candidate.Pid || life.CreatedFileTime <= 0 || life.CreatedFileTime > beforeEnumeration ||
            pair.First is { } first && first.Lifetime != life)
            return (null, WorkloadPairOutcome.LifetimeChangedOrNew);
        if (h.ReadClass() != pair.Candidate.Class) return (null, WorkloadPairOutcome.AmbiguousClass);
        token.ThrowIfCancellationRequested();
        var at = clock.GetTimestamp();
        var values = h.ReadCounters();
        token.ThrowIfCancellationRequested();
        var after = clock.GetTimestamp();
        var verified = h.ReadIdentity();
        if (verified.Lifetime is not { } final) return (null, Failure(verified.Failure));
        if (final != life) return (null, WorkloadPairOutcome.LifetimeChangedOrNew);
        if (h.ReadClass() != pair.Candidate.Class) return (null, WorkloadPairOutcome.AmbiguousClass);
        // Classification returns only a bounded basename class. Verify liveness once more after that read.
        var lastCheck = h.ReadIdentity();
        if (lastCheck.Lifetime is not { } last) return (null, Failure(lastCheck.Failure));
        if (last != life) return (null, WorkloadPairOutcome.LifetimeChangedOrNew);
        var skew = clock.GetElapsedTime(at, after);
        if (after < at || skew < TimeSpan.Zero || skew > MaximumReadSkew) return (null, WorkloadPairOutcome.TimingUncertain);
        long midpoint = checked(at + checked(after - at) / 2);
        return (new Sample(life, midpoint, values), WorkloadPairOutcome.Paired);
    }

    private static WorkloadResourceGroup Aggregate(WorkloadResourceClass kind, Pair[] pairs, int? logical)
    {
        var accepted = pairs.Where(p => p.Outcome == WorkloadPairOutcome.Paired && p.First is not null && p.Last is not null && p.PairedMs is > 0).ToArray();
        var outcomes = Enum.GetValues<WorkloadPairOutcome>().Select(o =>
            new WorkloadResourcePairCount(o, pairs.Count(p => p.Outcome == o))).ToArray();
        var cpu = accepted.Select(p => Cpu(p, logical)).OfType<double>().ToArray();
        var cpuSum = cpu.Sum();
        bool inconsistent = cpuSum > 100;
        var cpuMetric = new WorkloadResourceCpu(inconsistent ? 0 : cpu.Length,
            inconsistent || cpu.Length == 0 ? null : Math.Round(cpuSum, 6), inconsistent);
        WorkloadResourceDelta Io(Func<WorkloadIo, ulong?> metric)
        {
            var deltas = accepted.Select(p =>
            {
                var a = p.First!.Counters.Io;
                var b = p.Last!.Counters.Io;
                if (!a.HasValue || !b.HasValue) return null;
                var first = metric(a.Value); var last = metric(b.Value);
                return first is ulong f && last is ulong l && f != ulong.MaxValue && l != ulong.MaxValue && l >= f && l - f <= (ulong)MaximumTransferBytes
                    ? (long?)(l - f) : null;
            }).OfType<long>().ToArray();
            return new(deltas.Length, deltas.Length == 0 ? null : deltas.Sum());
        }
        WorkloadResourceMemory Memory(Func<ProcessMemoryCounters, long?> metric)
        {
            var matched = new List<(long First, long Last)>();
            foreach (var p in accepted)
            {
                if (p.First!.Counters.Memory is not { } a || p.Last!.Counters.Memory is not { } b ||
                    ProcessMemoryNative.Validate(a) is not { } first || ProcessMemoryNative.Validate(b) is not { } last ||
                    metric(first) is not long f || metric(last) is not long l) continue;
                matched.Add((f, l));
            }
            return new(matched.Count, matched.Count == 0 ? null : matched.Sum(v => v.First), matched.Count == 0 ? null : matched.Sum(v => v.Last));
        }
        return new(kind, pairs.Length, Array.AsReadOnly(outcomes),
            accepted.Length == 0 ? null : accepted.Min(p => p.PairedMs),
            accepted.Length == 0 ? null : accepted.Max(p => p.PairedMs),
            cpuMetric, Io(i => i.Read), Io(i => i.Write), Io(i => i.Other),
            Memory(m => m.PrivateResidentBytes), Memory(m => m.PrivateCommitBytes));
    }

    private static double? Cpu(Pair pair, int? logical)
    {
        if (logical is not int count || pair.PairedMs is not double ms ||
            pair.First!.Counters.Cpu is not { } a || pair.Last!.Counters.Cpu is not { } b ||
            a.Kernel100Ns < 0 || a.User100Ns < 0 || b.Kernel100Ns < a.Kernel100Ns || b.User100Ns < a.User100Ns ||
            b.Kernel100Ns == long.MaxValue || b.User100Ns == long.MaxValue)
            return null;
        // Individual counters use 100 ns units; subtract separately before floating-point addition.
        double elapsedCapacity = ms * 10_000d * count;
        double percent = 100d * ((double)(b.Kernel100Ns - a.Kernel100Ns) + (b.User100Ns - a.User100Ns)) / elapsedCapacity;
        return double.IsFinite(percent) && percent is >= 0 and <= 100 ? percent : null;
    }
}
