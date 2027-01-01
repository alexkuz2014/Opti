using System.Diagnostics;
using System.Runtime.Versioning;
using Xunit.Abstractions;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text;
using Opti.Native;

namespace Opti.Tests;

public sealed class WorkloadResourceEvidenceTests(ITestOutputHelper output)
{
    private sealed class Clock : TimeProvider
    {
        public readonly DateTimeOffset Epoch = new(2031, 4, 8, 10, 0, 0, TimeSpan.Zero);
        private long _ticks;
        public TimeSpan WallOffset;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => Epoch.AddTicks(_ticks).Add(WallOffset);
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
        public Task Delay(TimeSpan value, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Advance(value); return Task.CompletedTask; }
    }

    private sealed class Handle(Clock clock, WorkloadCandidate candidate, WorkloadCounters first, WorkloadCounters last)
        : IWorkloadResourceHandle
    {
        public int Reads, Disposals, ClassReads;
        public StringBuilder? HeldImagePath, HeldImagePathAfterFirst;
        public WorkloadPairOutcome? FailureAfterFirst;
        public bool NewAtFirst, ChangedAfterFirst, DifferentClassAfterFirst, SlowRead;
        public Action? OnFirstRead;
        public int FirstSkewMs, LastSkewMs;
        private long Born => clock.Epoch.AddDays(-1).ToFileTime();
        public WorkloadIdentity ReadIdentity()
        {
            if (Reads >= 1 && FailureAfterFirst is { } problem) return new(null, problem);
            return new(new(candidate.Pid, NewAtFirst || Reads >= 1 && ChangedAfterFirst
                ? clock.Epoch.AddSeconds(1).ToFileTime() : Born), WorkloadPairOutcome.Paired);
        }
        public WorkloadResourceClass? ReadClass()
        {
            ClassReads++;
            if (Reads >= 1 && DifferentClassAfterFirst) return null;
            var image = Reads >= 1 && HeldImagePathAfterFirst is not null ? HeldImagePathAfterFirst : HeldImagePath;
            return image is not null
                ? ProcessMemoryNative.ClassifyHeldWorkloadImagePath(image, (uint)image.Length) : candidate.Class;
        }
        public WorkloadCounters ReadCounters()
        {
            var n = Reads++;
            if (SlowRead) clock.Advance(TimeSpan.FromMilliseconds(110));
            clock.Advance(TimeSpan.FromMilliseconds(n == 0 ? FirstSkewMs : LastSkewMs));
            if (n == 0) OnFirstRead?.Invoke();
            return n == 0 ? first : last;
        }
        public void Dispose() => Disposals++;
    }

    private sealed class Source(Clock clock, params WorkloadCandidate[] candidates) : IWorkloadResourceSource
    {
        public readonly Dictionary<int, Handle> Handles = new();
        public readonly HashSet<int> Denied = new();
        public readonly List<int> Opened = new();
        public bool Complete = true, Limit;
        public int Enumerations, CpuReads;
        public int? FirstLogical = 8, LastLogical = 8;
        public WorkloadEnumeration Enumerate(long before, Func<bool> stop)
        {
            Enumerations++;
            Assert.False(stop());
            return new(true, Complete, Limit, before, Array.AsReadOnly(candidates));
        }
        public int? ReadLogicalProcessorCount() => CpuReads++ == 0 ? FirstLogical : LastLogical;
        public WorkloadOpened Open(int pid)
        {
            Opened.Add(pid);
            if (Denied.Contains(pid)) return new(null, WorkloadPairOutcome.AccessDenied);
            if (!Handles.TryGetValue(pid, out var h))
            {
                var c = candidates.Single(r => r.Pid == pid);
                h = new Handle(clock, c, DefaultFirst, DefaultLast);
                Handles.Add(pid, h);
            }
            return new(h, WorkloadPairOutcome.Paired);
        }
    }

    // One CPU-second kernel + one CPU-second user across two wall seconds and eight logical processors = 12.5%.
    private static WorkloadCounters DefaultFirst => new(new(1_000_000, 2_000_000), new(10, 20, 30), new(100, 200, 300));
    private static WorkloadCounters DefaultLast => new(new(11_000_000, 12_000_000), new(110, 220, 330), new(125, 260, 400));
    private static WorkloadCandidate Candidate(int pid, WorkloadResourceClass kind = WorkloadResourceClass.Chrome) => new(pid, kind);
    private static WorkloadResourceGroup Group(WorkloadResourceEvidence evidence, WorkloadResourceClass kind = WorkloadResourceClass.Chrome)
        => Assert.Single(evidence.Groups, g => g.Class == kind);
    private static int Count(WorkloadResourceGroup g, WorkloadPairOutcome status) =>
        Assert.Single(g.Outcomes, o => o.Outcome == status).Processes;
    private static Task<WorkloadResourceEvidence> Read(Source source, Clock clock, CancellationToken token = default)
        => WorkloadResourceCollector.ReadAsync(source, clock, clock.Delay, token);

    [Theory]
    [InlineData("Chrome.EXE", WorkloadResourceClass.Chrome)]
    [InlineData("RustDesk.exe", WorkloadResourceClass.RustDesk)]
    [InlineData("OBS64.exe", WorkloadResourceClass.Obs)]
    [InlineData("obs32.exe", WorkloadResourceClass.Obs)]
    [InlineData("steamwebhelper.exe", WorkloadResourceClass.Steam)]
    [InlineData("Steam.exe", WorkloadResourceClass.Steam)]
    [InlineData("Spotify.exe", WorkloadResourceClass.Spotify)]
    public void ClassificationOnlyMatchesFixedBasenames(string name, WorkloadResourceClass kind) =>
        Assert.Equal(kind, WorkloadResourceCollector.ClassifyBasename(name));

    [Theory]
    [InlineData("chrome")]
    [InlineData("chrome.exe.helper")]
    [InlineData("C:\\private\\chrome.exe")]
    [InlineData("/private/chrome.exe")]
    [InlineData("notsteam.exe")]
    [InlineData("chrome.exe ")]
    [InlineData(null)]
    public void UnknownOrRawPathIsNotAClass(string? name) =>
        Assert.Null(WorkloadResourceCollector.ClassifyBasename(name));

    [Theory]
    [InlineData(@"C:\Apps\Chrome.EXE", WorkloadResourceClass.Chrome)]
    [InlineData(@"C:\Apps\RustDesk.exe", WorkloadResourceClass.RustDesk)]
    [InlineData(@"C:\OBS\obs64.exe", WorkloadResourceClass.Obs)]
    [InlineData(@"D:\Tools\obs32.exe", WorkloadResourceClass.Obs)]
    [InlineData(@"\\server\share\steamwebhelper.exe", WorkloadResourceClass.Steam)]
    [InlineData(@"\\?\C:\Steam\steam.exe", WorkloadResourceClass.Steam)]
    [InlineData(@"C:\Music\Spotify.exe", WorkloadResourceClass.Spotify)]
    public void HeldImageClassOnlyUsesCompleteFixedLeaf(string path, WorkloadResourceClass expected)
        => Assert.Equal(expected, ProcessMemoryNative.ClassifyHeldWorkloadImagePath(new StringBuilder(path), (uint)path.Length));

    [Theory]
    [InlineData(@"chrome.exe")]
    [InlineData(@"C:chrome.exe")]
    [InlineData(@"C:/Apps/chrome.exe")]
    [InlineData(@"C:\Apps\chrome.exe.helper")]
    [InlineData(@"C:\Apps\chrome.exe ")]
    [InlineData(@"C:\Apps\chrome.exe:stream")]
    [InlineData(@"C:\Apps\chrome.exe\")]
    [InlineData(@"\\server\chrome.exe")]
    [InlineData(@"\\\share\chrome.exe")]
    [InlineData("C:\\Apps\\\0chrome.exe")]
    public void HeldImageClassFailsClosedForMalformedOrUnknownLeaf(string path)
        => Assert.Null(ProcessMemoryNative.ClassifyHeldWorkloadImagePath(new StringBuilder(path), (uint)path.Length));

    [Fact]
    public void HeldImageClassRejectsReportedLengthMismatchAndBound()
    {
        var image = new StringBuilder(@"C:\Apps\chrome.exe");
        Assert.Null(ProcessMemoryNative.ClassifyHeldWorkloadImagePath(image, (uint)image.Length - 1));
        Assert.Null(ProcessMemoryNative.ClassifyHeldWorkloadImagePath(image, (uint)image.Length + 1));
        Assert.Null(ProcessMemoryNative.ClassifyHeldWorkloadImagePath(null, 10));
        var large = new StringBuilder("C:\\" + new string('a', 4082) + "\\chrome.exe");
        Assert.True(large.Length >= ProcessMemoryNative.MaximumHeldImageNameChars);
        Assert.Null(ProcessMemoryNative.ClassifyHeldWorkloadImagePath(large, (uint)large.Length));
    }

    [Fact]
    public async Task HeldImageClassPreservesBothExactEndpointChecksAndRejectsChange()
    {
        var clock = new Clock(); var candidate = Candidate(938421); var source = new Source(clock, candidate);
        var handle = new Handle(clock, candidate, DefaultFirst, DefaultLast)
        { HeldImagePath = new StringBuilder(@"C:\Apps\chrome.exe") };
        source.Handles.Add(candidate.Pid, handle);
        var accepted = await Read(source, clock);
        Assert.Equal(WorkloadResourceState.CompleteInitialCohort, accepted.State);
        Assert.Equal(1, Count(Group(accepted), WorkloadPairOutcome.Paired));
        Assert.Equal(4, handle.ClassReads); // two exact boundary reads at each endpoint retained
        Assert.Equal(2, handle.Reads);
        Assert.Equal(1, handle.Disposals);
        Assert.Single(source.Opened); // one original handle, never added or reacquired by the collector

        clock = new Clock(); source = new Source(clock, candidate);
        handle = new Handle(clock, candidate, DefaultFirst, DefaultLast)
        { HeldImagePath = new StringBuilder(@"C:\Apps\chrome.exe"), HeldImagePathAfterFirst = new StringBuilder(@"C:\Apps\other.exe") };
        source.Handles.Add(candidate.Pid, handle);
        var rejected = await Read(source, clock);
        Assert.Equal(WorkloadResourceState.Partial, rejected.State);
        Assert.Equal(1, Count(Group(rejected), WorkloadPairOutcome.AmbiguousClass));
        Assert.Equal(2, handle.ClassReads);
        Assert.Equal(1, handle.Reads);
        Assert.Equal(1, handle.Disposals);
        Assert.Single(source.Opened);
    }

    [Fact]
    public void BoundedSyntheticImageClassificationDoesNotMaterializePathOrLeafStrings()
    {
        // Controlled comparison of the same already-present native-buffer-shaped data,
        // not an actual Windows API latency, ProcessName implementation or game FPS test.
        var input = new StringBuilder(@"C:\Synthetic\" + new string('a', 180) + @"\steamwebhelper.exe");
        const int repeats = 10000;
        WorkloadResourceClass? Materialize()
        {
            string full = input.ToString();
            return WorkloadResourceCollector.ClassifyBasename(full[(full.LastIndexOf('\\') + 1)..]);
        }
        WorkloadResourceClass? Direct() => ProcessMemoryNative.ClassifyHeldWorkloadImagePath(input, (uint)input.Length);
        Assert.Equal(WorkloadResourceClass.Steam, Materialize());
        Assert.Equal(WorkloadResourceClass.Steam, Direct());
        for (int i = 0; i < 100; i++) { _ = Materialize(); _ = Direct(); }
        long before = GC.GetAllocatedBytesForCurrentThread();
        int materialized = 0;
        for (int i = 0; i < repeats; i++) if (Materialize() == WorkloadResourceClass.Steam) materialized++;
        long oldBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        int direct = 0;
        for (int i = 0; i < repeats; i++) if (Direct() == WorkloadResourceClass.Steam) direct++;
        long newBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(repeats, materialized);
        Assert.Equal(materialized, direct);
        Assert.True(newBytes < oldBytes / 10, "Direct fixed-leaf helper should eliminate the per-call materialized strings.");
        output.WriteLine($"OPTI_HELD_WORKLOAD_BUFFER_SYNTHETIC calls={repeats} materializedBytes={oldBytes} directBytes={newBytes}");
    }

    [Fact]
    public async Task ActualPairedLifecycleNormalizesCpuAndKeepsIoAndPrivateMemoryDistinct()
    {
        var clock = new Clock();
        var c = Candidate(938421);
        var source = new Source(clock, c, Candidate(938422, WorkloadResourceClass.Obs));
        var result = await Read(source, clock);
        Assert.Equal(WorkloadResourceState.CompleteInitialCohort, result.State);
        Assert.Equal(clock.Epoch, result.StartedUtc);
        Assert.Equal(clock.Epoch.AddSeconds(2), result.EndedUtc);
        Assert.Equal(2000d, result.ElapsedMilliseconds);
        Assert.Equal(8, result.LogicalProcessorCount);
        Assert.Equal(1, source.Enumerations);
        Assert.Equal(2, source.CpuReads);
        Assert.Equal(2, source.Opened.Count);
        Assert.All(source.Handles.Values, h => { Assert.Equal(2, h.Reads); Assert.Equal(1, h.Disposals); });
        var g = Group(result);
        Assert.Equal(1, g.InitialCandidates);
        Assert.Equal(1, Count(g, WorkloadPairOutcome.Paired));
        Assert.Equal(2000d, g.MinimumPairedMilliseconds);
        Assert.Equal(2000d, g.MaximumPairedMilliseconds);
        Assert.Equal(12.5, g.Cpu.CapacityPercent);
        Assert.Equal(new WorkloadResourceDelta(1, 100), g.ReadIo);
        Assert.Equal(new WorkloadResourceDelta(1, 200), g.WriteIo);
        Assert.Equal(new WorkloadResourceDelta(1, 300), g.OtherIo);
        Assert.Equal(new WorkloadResourceMemory(1, 100, 125), g.PrivateResident);
        Assert.Equal(new WorkloadResourceMemory(1, 200, 260), g.PrivateCommit);
        var absent = Group(result, WorkloadResourceClass.Spotify);
        Assert.Equal(0, absent.InitialCandidates);
        Assert.Null(absent.Cpu.CapacityPercent);
        Assert.Null(absent.ReadIo.TransferBytes);
        Assert.Null(absent.PrivateResident.LastBytes);
        Assert.True(result.IsInitialCohortOnly);
        Assert.True(result.UsesStaggeredReadBrackets);
        Assert.True(g.Cpu.ApproximateCapacityShare);
        Assert.False(result.ProvesAppActivityOrIdentity);
        Assert.False(result.ProvesDiskOrNetworkAttribution);
        Assert.False(result.ProvesGameFrameEffectOrCause);
        Assert.False(result.CanAuthorizeProcessAction);
        string json = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("938421", json);
        Assert.DoesNotContain("938422", json);
        foreach (var forbidden in new[] { "CreatedFileTime", "Lifetime", "ProcessId", "Timestamp", "ProcessName", "WorkingSetBytes", "Kernel100Ns", "Raw", "CommandLine" })
            Assert.DoesNotContain(forbidden, json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CpuUsesMeasuredPairMidpointsNotAssumedTwoSecondDelay()
    {
        var clock = new Clock();
        var c = Candidate(5);
        var source = new Source(clock, c);
        source.Handles[5] = new Handle(clock, c, DefaultFirst, DefaultLast) { FirstSkewMs = 20, LastSkewMs = 40 };
        var evidence = await Read(source, clock);
        var g = Group(evidence);
        Assert.Equal(2060d, evidence.ElapsedMilliseconds);
        Assert.Equal(2030d, g.MinimumPairedMilliseconds);
        Assert.Equal(2030d, g.MaximumPairedMilliseconds);
        double expected = Math.Round(100d * 20_000_000 / (2030d * 10_000 * 8), 6);
        Assert.Equal(expected, g.Cpu.CapacityPercent);
        Assert.NotEqual(12.5, g.Cpu.CapacityPercent);
        Assert.True(g.Cpu.ApproximateCapacityShare);
    }

    [Fact]
    public async Task StableLogicalCountDoesNotHideRegressingCpuOrARealZeroIo()
    {
        var clock = new Clock();
        var c = Candidate(1);
        var source = new Source(clock, c);
        source.Handles[1] = new Handle(clock, c,
            new(new(1, 200), new(10, 10, 10), new(50, 200, 300)),
            new(new(1, 199), new(10, 10, 10), new(60, 200, 400)));
        var result = await Read(source, clock);
        var g = Group(result);
        Assert.Equal(8, result.LogicalProcessorCount);
        Assert.Equal(1, Count(g, WorkloadPairOutcome.Paired));
        Assert.Null(g.Cpu.CapacityPercent);
        Assert.Equal(new WorkloadResourceDelta(1, 0), g.ReadIo);
        Assert.Equal(new WorkloadResourceMemory(1, 50, 60), g.PrivateResident);
    }

    [Fact]
    public async Task OversizedSourceCandidateListIsRejectedBeforeOpeningAnyHandle()
    {
        var clock = new Clock();
        var source = new Source(clock, Enumerable.Range(1, WorkloadResourceCollector.MaximumSnapshotEntries + 1)
            .Select(i => Candidate(i)).ToArray());
        var result = await Read(source, clock);
        Assert.Equal(WorkloadResourceState.Unavailable, result.State);
        Assert.Empty(result.Groups);
        Assert.Empty(source.Opened);
    }

    [Fact]
    public async Task MultipleStableProcessesAggregateOnlyPairedMetricCoverageNotSharedWorkingSet()
    {
        var clock = new Clock();
        var a = Candidate(1); var b = Candidate(2);
        var source = new Source(clock, a, b);
        // Missing EX2 resident and regressed read counter on this second process; explicit zero write is evidence.
        source.Handles[2] = new Handle(clock, b,
            new(new(1, 2), new(500, 7, null), new(null, 300, 5000)),
            new(new(1, 2), new(499, 7, null), new(null, 350, 6000)));
        var result = await Read(source, clock);
        Assert.Equal(WorkloadResourceState.Partial, result.State);
        var g = Group(result);
        Assert.Equal(2, Count(g, WorkloadPairOutcome.Paired));
        Assert.Equal(new WorkloadResourceCpu(2, 12.5, false), g.Cpu);
        Assert.Equal(new WorkloadResourceDelta(1, 100), g.ReadIo);
        Assert.Equal(new WorkloadResourceDelta(2, 200), g.WriteIo);
        Assert.Equal(new WorkloadResourceDelta(1, 300), g.OtherIo);
        Assert.Equal(new WorkloadResourceMemory(1, 100, 125), g.PrivateResident);
        Assert.Equal(new WorkloadResourceMemory(2, 500, 610), g.PrivateCommit);
    }

    [Theory]
    [InlineData("exited", WorkloadPairOutcome.Exited)]
    [InlineData("new", WorkloadPairOutcome.LifetimeChangedOrNew)]
    [InlineData("changed", WorkloadPairOutcome.LifetimeChangedOrNew)]
    [InlineData("class-mismatch", WorkloadPairOutcome.AmbiguousClass)]
    [InlineData("denied", WorkloadPairOutcome.AccessDenied)]
    [InlineData("slow", WorkloadPairOutcome.TimingUncertain)]
    public async Task NoUnverifiedLifetimeOrClassContributesToAnyMetric(string scenario, WorkloadPairOutcome expected)
    {
        var clock = new Clock();
        var c = Candidate(2917);
        var source = new Source(clock, c);
        var h = new Handle(clock, c, DefaultFirst, DefaultLast);
        source.Handles[c.Pid] = h;
        // Arm exit / identity or name change only between the two independent observations.
        Task Delay(TimeSpan d, CancellationToken token)
        {
            if (scenario == "exited") h.FailureAfterFirst = WorkloadPairOutcome.Exited;
            if (scenario == "changed") h.ChangedAfterFirst = true;
            if (scenario == "class-mismatch") h.DifferentClassAfterFirst = true;
            return clock.Delay(d, token);
        }
        if (scenario == "new") h.NewAtFirst = true;
        if (scenario == "denied") source.Denied.Add(c.Pid);
        if (scenario == "slow") h.SlowRead = true;
        var result = await WorkloadResourceCollector.ReadAsync(source, clock, Delay, default);
        Assert.Equal(WorkloadResourceState.Partial, result.State);
        var g = Group(result);
        Assert.Equal(1, Count(g, expected));
        Assert.Equal(0, Count(g, WorkloadPairOutcome.Paired));
        Assert.Null(g.Cpu.CapacityPercent);
        Assert.Null(g.ReadIo.TransferBytes);
        Assert.Null(g.PrivateResident.LastBytes);
        Assert.Null(g.PrivateCommit.LastBytes);
        Assert.Equal(scenario == "denied" ? 0 : 1, h.Disposals);
        if (scenario is "new" or "denied") Assert.Equal(0, h.Reads);
        if (scenario is "exited" or "changed" or "class-mismatch") Assert.Equal(1, h.Reads);
    }

    [Fact]
    public async Task DuplicateIdentityDoesNotBecomeTwoAppMeasurements()
    {
        var clock = new Clock();
        var source = new Source(clock, Candidate(11), Candidate(11, WorkloadResourceClass.Obs), Candidate(11));
        var result = await Read(source, clock);
        Assert.Equal(WorkloadResourceState.Partial, result.State);
        Assert.False(result.EnumerationComplete);
        Assert.Empty(source.Opened);
        Assert.Equal(1, Count(Group(result), WorkloadPairOutcome.AmbiguousClass));
        Assert.Equal(1, Count(Group(result, WorkloadResourceClass.Obs), WorkloadPairOutcome.AmbiguousClass));
        Assert.Null(Group(result).Cpu.CapacityPercent);
    }

    [Fact]
    public async Task CandidateCapAndIncompleteEnumerationRemainExplicitAndDisposeEveryOpenedHandle()
    {
        var clock = new Clock();
        var source = new Source(clock, Enumerable.Range(1, WorkloadResourceCollector.MaximumHandles + 3).Select(i => Candidate(i)).ToArray())
        { Complete = false, Limit = true };
        var result = await Read(source, clock);
        Assert.Equal(WorkloadResourceState.Partial, result.State);
        Assert.True(result.LimitReached);
        Assert.False(result.EnumerationComplete);
        Assert.Equal(WorkloadResourceCollector.MaximumHandles, source.Opened.Count);
        Assert.All(source.Handles.Values, h => Assert.Equal(1, h.Disposals));
        var g = Group(result);
        Assert.Equal(131, g.InitialCandidates);
        Assert.Equal(128, Count(g, WorkloadPairOutcome.Paired));
        Assert.Equal(3, Count(g, WorkloadPairOutcome.LimitSkipped));
        // Individual measurements cannot jointly describe more than the available logical CPU capacity.
        Assert.True(g.Cpu.InconsistentAggregate);
        Assert.Null(g.Cpu.CapacityPercent);
        Assert.Equal(128, g.ReadIo.CoveredProcesses);
    }

    [Fact]
    public async Task IndependentCounterRegressionTopologyChangeAndResidentVsCommitNeverBecomeZero()
    {
        var clock = new Clock();
        var c = Candidate(2);
        var source = new Source(clock, c) { LastLogical = 4 };
        source.Handles[2] = new Handle(clock, c,
            new(new(200, 300), new(ulong.MaxValue, 100, 100), new(800, 900, 400)),
            new(new(199, 300), new(ulong.MaxValue, 99, ulong.MaxValue), new(100, 1000, 200)));
        var result = await Read(source, clock);
        Assert.Equal(WorkloadResourceState.Partial, result.State);
        Assert.Null(result.LogicalProcessorCount);
        var g = Group(result);
        Assert.Equal(1, Count(g, WorkloadPairOutcome.Paired));
        Assert.Null(g.Cpu.CapacityPercent);
        Assert.Null(g.ReadIo.TransferBytes);
        Assert.Null(g.WriteIo.TransferBytes);
        Assert.Null(g.OtherIo.TransferBytes);
        Assert.Null(g.PrivateResident.LastBytes); // invalid first private resident > shared-inclusive working set
        Assert.Equal(new WorkloadResourceMemory(1,900,1000), g.PrivateCommit);
    }

    [Fact]
    public async Task CancellingBetweenReadsReleasesAllHandlesAndNeverPublishesRawOrPartialMetrics()
    {
        var clock = new Clock();
        var source = new Source(clock, Candidate(1), Candidate(2));
        using var cts = new CancellationTokenSource();
        Task Delay(TimeSpan d, CancellationToken token)
        { cts.Cancel(); return clock.Delay(d, token); }
        var result = await WorkloadResourceCollector.ReadAsync(source, clock, Delay, cts.Token);
        Assert.Equal(WorkloadResourceState.Cancelled, result.State);
        Assert.Empty(result.Groups);
        Assert.Null(result.ElapsedMilliseconds);
        Assert.All(source.Handles.Values, h => { Assert.Equal(1, h.Reads); Assert.Equal(1, h.Disposals); });
        var preCancelled = new Source(clock, Candidate(3));
        Assert.Equal(WorkloadResourceState.Cancelled, (await Read(preCancelled, clock, cts.Token)).State);
        Assert.Equal(0, preCancelled.Enumerations);
    }

    [Fact]
    public async Task CancellationDuringFirstCounterReadStopsBeforeNextHandle()
    {
        var clock = new Clock();
        var c = Candidate(1);
        var source = new Source(clock, c, Candidate(2));
        using var cts = new CancellationTokenSource();
        source.Handles[1] = new Handle(clock, c, DefaultFirst, DefaultLast) { OnFirstRead = cts.Cancel };
        var result = await Read(source, clock, cts.Token);
        Assert.Equal(WorkloadResourceState.Cancelled, result.State);
        Assert.Empty(result.Groups);
        Assert.Single(source.Opened);
        Assert.Equal(1, source.Handles[1].Disposals);
    }

    [Theory]
    [InlineData("clock", WorkloadResourceState.ClockUncertain)]
    [InlineData("budget", WorkloadResourceState.BudgetExceeded)]
    public async Task UntrustworthyWholeIntervalNeverPublishesAggregates(string issue, WorkloadResourceState expected)
    {
        var clock = new Clock();
        var source = new Source(clock, Candidate(1));
        Task Delay(TimeSpan duration, CancellationToken token)
        {
            if (issue == "clock") clock.WallOffset = TimeSpan.FromMinutes(3);
            return clock.Delay(issue == "budget" ? TimeSpan.FromSeconds(9) : duration, token);
        }
        var evidence = await WorkloadResourceCollector.ReadAsync(source, clock, Delay, default);
        Assert.Equal(expected, evidence.State);
        Assert.Empty(evidence.Groups);
        Assert.Null(evidence.ElapsedMilliseconds);
        Assert.Equal(1, source.Handles[1].Disposals);
    }

    [Fact]
    public async Task MissingSecondElapsedTimeIsTimingUncertainNotAnInstantaneousCpuRate()
    {
        var clock = new Clock();
        var source = new Source(clock, Candidate(1));
        var evidence = await WorkloadResourceCollector.ReadAsync(source, clock, (_, _) => Task.CompletedTask, default);
        Assert.Equal(WorkloadResourceState.Partial, evidence.State);
        Assert.Equal(1, Count(Group(evidence), WorkloadPairOutcome.TimingUncertain));
        Assert.Null(Group(evidence).Cpu.CapacityPercent);
        Assert.Null(Group(evidence).ReadIo.TransferBytes);
    }

    [Fact]
    public async Task EmptyInitialCohortNoFiveMinuteWaitAndNoMeasuredZerosForAbsentClasses()
    {
        var clock = new Clock();
        var source = new Source(clock);
        var evidence = await Read(source, clock);
        Assert.Equal(WorkloadResourceState.CompleteInitialCohort, evidence.State);
        Assert.Equal(0d, evidence.ElapsedMilliseconds);
        Assert.Equal(5, evidence.Groups.Count);
        Assert.All(evidence.Groups, g => { Assert.Equal(0, g.InitialCandidates); Assert.Null(g.Cpu.CapacityPercent); Assert.Null(g.ReadIo.TransferBytes); });
    }

    [Fact]
    public async Task NativeAbiAndUnsupportedProviderGate()
    {
        Assert.Equal(48, Marshal.SizeOf<ProcessMemoryNative.NativeIoCounters>());
        Assert.Equal(24, Marshal.OffsetOf<ProcessMemoryNative.NativeIoCounters>(nameof(ProcessMemoryNative.NativeIoCounters.ReadTransferCount)).ToInt32());
        Assert.Equal(40, Marshal.OffsetOf<ProcessMemoryNative.NativeIoCounters>(nameof(ProcessMemoryNative.NativeIoCounters.OtherTransferCount)).ToInt32());
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Assert.Equal(WorkloadResourceState.Cancelled, (await WorkloadResourceNative.ReadWindowAsync(0, 0, cts.Token)).State);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(WorkloadResourceState.Unavailable, (await WorkloadResourceNative.ReadWindowAsync(0, 0)).State);
    }

    [Fact]
    public async Task WindowsOptInReadOnlySmoke()
    {
        // Explicit isolated VM opt-in only: normal Linux and Windows CI do not invoke native enumeration.
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("OPTI_WORKLOAD_RESOURCE_WINDOWS_SMOKE") != "1") return;
        int build = Environment.OSVersion.Version.Build;
        using (var selfTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            // The test runner is not a known application class. Prove the actual native
            // counter APIs on our own process, without classifying, renaming or spawning anything.
            bool privateResident = await VerifyActualOwnProcessAsync(build, selfTimeout.Token);
            output.WriteLine("OPTI_WORKLOAD_RESOURCE_NATIVE_SELF_READ_POSITIVE");
            output.WriteLine(privateResident ? "OPTI_WORKLOAD_RESOURCE_NATIVE_PRIVATE_RESIDENT_AVAILABLE" :
                "OPTI_WORKLOAD_RESOURCE_NATIVE_PRIVATE_RESIDENT_NOT_CONFIRMED");
        }
        // Independently exercise the actual production class cohort with a fresh budget.
        // On hosted Windows all five class counts can legitimately be zero; that is NOT
        // the positive native process counter proof above.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await WorkloadResourceNative.ReadWindowAsync(build, 0, cts.Token);
        Assert.True(result.State is WorkloadResourceState.CompleteInitialCohort or WorkloadResourceState.Partial,
            "The production cohort did not return a bounded observation.");
        Assert.True(result.StartedUtc is DateTimeOffset start && result.EndedUtc is DateTimeOffset end &&
            result.ElapsedMilliseconds is double elapsed && end >= start && double.IsFinite(elapsed) &&
            elapsed is >= 0 and <= 7000 && Math.Abs((end - start).TotalMilliseconds - elapsed) <= 1000,
            "The production cohort interval is unavailable or unconfirmed.");
        Assert.True(result.IsInitialCohortOnly && result.UsesStaggeredReadBrackets &&
            !result.ProvesAppActivityOrIdentity && !result.ProvesDiskOrNetworkAttribution &&
            !result.ProvesGameFrameEffectOrCause && !result.CanAuthorizeProcessAction,
            "The cohort cannot claim attribution or action authority.");
        Assert.True(result.Groups.Count == 5 && result.Groups.Select(g => g.Class).Distinct().Count() == 5 &&
            result.Groups.Sum(g => g.InitialCandidates) <= WorkloadResourceCollector.MaximumSnapshotEntries &&
            result.Groups.Sum(g => Count(g, WorkloadPairOutcome.Paired)) <= WorkloadResourceCollector.MaximumHandles,
            "Class cohort or candidate/handle limits were not respected.");
        foreach (var g in result.Groups)
        {
            int paired = Count(g, WorkloadPairOutcome.Paired);
            Assert.True(Enum.IsDefined(g.Class) && g.InitialCandidates >= 0 &&
                g.Outcomes.Count == Enum.GetValues<WorkloadPairOutcome>().Length &&
                g.Outcomes.Select(o => o.Outcome).Distinct().Count() == g.Outcomes.Count &&
                g.Outcomes.All(o => Enum.IsDefined(o.Outcome) && o.Processes >= 0) &&
                g.InitialCandidates == g.Outcomes.Sum(o => o.Processes) &&
                paired >= 0 && paired <= g.InitialCandidates,
                "Invalid class cohort accounting.");
            Assert.True(paired == 0 ? g.MinimumPairedMilliseconds is null && g.MaximumPairedMilliseconds is null :
                g.MinimumPairedMilliseconds is double lo && g.MaximumPairedMilliseconds is double hi &&
                double.IsFinite(lo) && double.IsFinite(hi) && lo >= 1500 && hi >= lo && hi <= 6000,
                "Invalid accepted pair time bounds.");
            bool Covered(int count) => count >= 0 && count <= paired;
            bool Bytes(long? b, int count) => count == 0 ? b is null :
                b is >= 0 && b <= count * ProcessMemoryNative.MaximumPerProcessBytes;
            bool Io(WorkloadResourceDelta m) => Covered(m.CoveredProcesses) && Bytes(m.TransferBytes, m.CoveredProcesses);
            bool Memory(WorkloadResourceMemory m) => Covered(m.CoveredProcesses) && Bytes(m.FirstBytes, m.CoveredProcesses) &&
                Bytes(m.LastBytes, m.CoveredProcesses);
            Assert.True(Covered(g.Cpu.CoveredProcesses) && g.Cpu.ApproximateCapacityShare &&
                (g.Cpu.CoveredProcesses == 0 ? g.Cpu.CapacityPercent is null :
                    g.Cpu.CapacityPercent is double p && double.IsFinite(p) && p is >= 0 and <= 100 &&
                    !g.Cpu.InconsistentAggregate && result.LogicalProcessorCount is > 0) &&
                Io(g.ReadIo) && Io(g.WriteIo) && Io(g.OtherIo) && Memory(g.PrivateResident) && Memory(g.PrivateCommit),
                "A class metric did not preserve independent covered-process accounting.");
            if (result.State == WorkloadResourceState.CompleteInitialCohort)
                Assert.True(result.EnumerationComplete && !result.LimitReached && paired == g.InitialCandidates &&
                    g.Cpu.CoveredProcesses == paired && !g.Cpu.InconsistentAggregate &&
                    g.ReadIo.CoveredProcesses == paired && g.WriteIo.CoveredProcesses == paired &&
                    g.OtherIo.CoveredProcesses == paired && g.PrivateResident.CoveredProcesses == paired &&
                    g.PrivateCommit.CoveredProcesses == paired, "Complete cohort claim was not supported by all initial candidates.");
        }
        output.WriteLine("OPTI_WORKLOAD_RESOURCE_NATIVE_COHORT_ACCEPTED");
    }

    [SupportedOSPlatform("windows")]
    private static async Task<bool> VerifyActualOwnProcessAsync(int osBuild, CancellationToken token)
    {
        // UBR=0 is intentionally conservative on older builds. EX2 private resident is
        // optional; shared-inclusive working set and private commit must still be positively read.
        // No process identity, absolute registry/path or counter values are printed.
        try
        {
            token.ThrowIfCancellationRequested();
            long wholeStart = Stopwatch.GetTimestamp();
            var utcStart = DateTimeOffset.UtcNow;
            var source = ProcessMemoryNative.CreateWorkloadSource(osBuild, 0);
            int self = Environment.ProcessId;
            var opened = source.Open(self);
            using var handle = opened.Handle;
            Assert.True(handle is not null && opened.Failure == WorkloadPairOutcome.Paired,
                "Cannot open the exact own test process through the read-only workload handle.");
            var initial = handle!.ReadIdentity();
            Assert.True(initial.Lifetime is { } own && own.Pid == self && own.CreatedFileTime > 0 &&
                own.CreatedFileTime <= utcStart.ToFileTime(), "The own process lifetime was not confirmed.");
            var exact = initial.Lifetime!.Value;
            void ConfirmLive()
            {
                var identity = handle.ReadIdentity();
                // Do not use Assert.Equal on these private raw identity values.
                Assert.True(identity.Lifetime is { } live && live == exact && live.Pid == self,
                    "The original own process handle/lifetime was not live at a counter boundary.");
            }
            int? logicalFirst = source.ReadLogicalProcessorCount();
            (WorkloadCounters Counters, long Midpoint) Read()
            {
                token.ThrowIfCancellationRequested();
                ConfirmLive();
                long before = Stopwatch.GetTimestamp();
                var counters = handle.ReadCounters();
                long after = Stopwatch.GetTimestamp();
                token.ThrowIfCancellationRequested();
                ConfirmLive();
                var bracket = Stopwatch.GetElapsedTime(before, after);
                Assert.True(after >= before && bracket >= TimeSpan.Zero && bracket <= TimeSpan.FromMilliseconds(100),
                    "The native counter-read bracket was outside the accepted monotonic bound.");
                return (counters, checked(before + checked(after - before) / 2));
            }
            var first = Read();
            await Task.Delay(TimeSpan.FromSeconds(2), token);
            var last = Read();
            int? logicalLast = source.ReadLogicalProcessorCount();
            ConfirmLive();
            token.ThrowIfCancellationRequested();
            var window = Stopwatch.GetElapsedTime(first.Midpoint, last.Midpoint);
            var total = Stopwatch.GetElapsedTime(wholeStart);
            var utcEnd = DateTimeOffset.UtcNow;
            Assert.True(window >= TimeSpan.FromMilliseconds(1500) && window <= TimeSpan.FromSeconds(6) &&
                total >= window && total <= TimeSpan.FromSeconds(7) &&
                utcEnd >= utcStart && (utcEnd - utcStart - total).Duration() <= TimeSpan.FromSeconds(1),
                "The actual own-process pairing did not meet the monotonic/UTC observation budget.");
            Assert.True(logicalFirst is > 0 and <= WorkloadResourceCollector.MaximumLogicalProcessors && logicalFirst == logicalLast,
                "The active logical processor capacity denominator was not verified at both boundaries.");

            // This proves successful native reads and positive accumulated CPU usage.
            // A quiet test runner may have a legitimate zero *delta* over this short passive interval.
            Assert.True(first.Counters.Cpu is { } a && last.Counters.Cpu is { } b &&
                a.Kernel100Ns >= 0 && a.User100Ns >= 0 && b.Kernel100Ns >= a.Kernel100Ns && b.User100Ns >= a.User100Ns &&
                b.Kernel100Ns != long.MaxValue && b.User100Ns != long.MaxValue &&
                (b.Kernel100Ns > 0 || b.User100Ns > 0), "Native own-process CPU times were absent or invalid.");
            var cpuFirst = first.Counters.Cpu!.Value; var cpuLast = last.Counters.Cpu!.Value;
            var share = 100d * ((double)(cpuLast.Kernel100Ns - cpuFirst.Kernel100Ns) + (cpuLast.User100Ns - cpuFirst.User100Ns)) /
                (window.TotalMilliseconds * 10_000d * logicalFirst!.Value);
            Assert.True(double.IsFinite(share) && share is >= 0 and <= 100,
                "Actual own-process CPU delta did not fit the measured logical-capacity span.");

            static bool Transfer(ulong? a, ulong? b) => a is ulong x && b is ulong y &&
                x != ulong.MaxValue && y != ulong.MaxValue && y >= x && y - x <= (ulong)ProcessMemoryNative.MaximumPerProcessBytes;
            Assert.True(first.Counters.Io is { } ioFirst && last.Counters.Io is { } ioLast &&
                Transfer(ioFirst.Read, ioLast.Read) && Transfer(ioFirst.Write, ioLast.Write) && Transfer(ioFirst.Other, ioLast.Other),
                "Native own-process read/write/other I/O accounting coverage was absent or invalid.");

            static bool Memory(ProcessMemoryCounters? c) => c is { } m &&
                m.WorkingSetBytes is > 0 and <= ProcessMemoryNative.MaximumPerProcessBytes &&
                m.PrivateCommitBytes is > 0 and <= ProcessMemoryNative.MaximumPerProcessBytes &&
                (m.PrivateResidentBytes is null || m.PrivateResidentBytes is >= 0 && m.PrivateResidentBytes <= m.WorkingSetBytes);
            Assert.True(Memory(first.Counters.Memory) && Memory(last.Counters.Memory),
                "Native own-process private commit/shared-inclusive working set were absent or invalid.");
            return first.Counters.Memory!.Value.PrivateResidentBytes is not null &&
                last.Counters.Memory!.Value.PrivateResidentBytes is not null;
        }
        catch (Exception ex) when (WorkloadResourceCollector.SourceError(ex))
        {
            // Fixed failure message only: don't surface a native exception with any potential raw context.
            Assert.Fail("Native own-process read-only counters could not be verified.");
            return false;
        }
    }
}
