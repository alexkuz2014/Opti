using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Opti.Native;
using Opti.Workflow.Monitoring;
using Xunit.Abstractions;

namespace Opti.Tests;

/// <summary>Separate engineering evidence. No optimizer action, game, load generation,
/// native trace, production admission change, or claim about the user's hardware.</summary>
public sealed class WindowsBrainOverheadEngineeringTests(ITestOutputHelper output)
{
    private sealed record OwnPoint(long Tick, TimeSpan Cpu, long PrivateBytes);
    private sealed record PollReceipt(long Start, long End, bool Returned);
    private sealed record ProgressReceipt(long At, TimeSpan Elapsed, int Attempted, int Skipped, int Cpu, int Ram, int Commit);
    private sealed record CohortReceipt(long Started, long Ended, WorkloadResourceEvidence? Evidence);
    private sealed class InlineProgress(Action<BrainObservationProgress> handler) : IProgress<BrainObservationProgress>
    {
        public void Report(BrainObservationProgress value) => handler(value);
    }

    private sealed class TimedProbe(IMonitoringProbe native) : IMonitoringProbe
    {
        internal readonly ConcurrentQueue<PollReceipt> Reads = new();
        private int _active, _overlap, _returned, _disposed, _count;
        internal bool Overlap => Volatile.Read(ref _overlap) != 0;
        internal int Count => Volatile.Read(ref _count);
        internal int Returned => Volatile.Read(ref _returned);
        internal bool Disposed => Volatile.Read(ref _disposed) != 0;

        public MonitoringSample Read(CancellationToken token)
        {
            long start = Stopwatch.GetTimestamp();
            if (Interlocked.Increment(ref _active) != 1) Interlocked.Exchange(ref _overlap, 1);
            bool returned = false;
            try
            {
                var sample = native.Read(token);
                returned = true;
                Interlocked.Increment(ref _returned);
                return sample;
            }
            finally
            {
                long end = Stopwatch.GetTimestamp();
                if (Interlocked.Increment(ref _count) <= 60) Reads.Enqueue(new(start, end, returned));
                Interlocked.Decrement(ref _active);
            }
        }

        public void Dispose()
        {
            native.Dispose();
            Volatile.Write(ref _disposed, 1);
        }
    }

    [Fact]
    public async Task OptInActualInstrumentedBrainCoreWithSinglePassiveCohortOverlap()
    {
        if (Environment.GetEnvironmentVariable("OPTI_BRAIN_OVERHEAD_WINDOWS") != "1")
        {
            output.WriteLine("Native Brain overhead NOT RUN (requires isolated Windows x64 opt-in).");
            return;
        }
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("The explicitly enabled overhead fixture requires isolated Windows x64.");
        Assert.NotEqual("1", Environment.GetEnvironmentVariable("OPTI_BRAIN_WINDOWS_FULL"));
        Assert.NotEqual("1", Environment.GetEnvironmentVariable("OPTI_MONITORING_WINDOWS_FULL"));

        // Same test host, no workload generator. Endpoint CPU is total process CPU time across
        // threads, not machine utilization; private memory is a snapshot, not GPU/other app RAM.
        // Observer/test framework/GC costs are included. Shorter baseline is descriptive, not A/B.
        using var process = Process.GetCurrentProcess();
        OwnPoint Own()
        {
            process.Refresh();
            return new(Stopwatch.GetTimestamp(), process.TotalProcessorTime, process.PrivateMemorySize64);
        }

        var baselineStart = Own();
        await Task.Delay(TimeSpan.FromSeconds(10));
        var baselineEnd = Own();

        var probe = new TimedProbe(new WindowsMonitoringProbe());
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Instrument the exact production core + worker + real passive probe. We deliberately
        // do NOT invoke the public lease-admission wrapper or change its guard, nor run another
        // monitor. The separate public WindowsBrainNativeSmoke verifies that exclusive gate.
        var worker = new MonitoringWorker(probe, () => released.TrySetResult());
        var progress = new List<ProgressReceipt>(60);
        var sync = new object();
        int invalidProgress = 0;
        var observer = new InlineProgress(p =>
        {
            var w = p.WindowProgress;
            if (w is null) return;
            if (p.WindowIndex != 1 || p.MaximumWindows != 1 || w.Duration != MonitoringDuration.Minutes5 ||
                w.ExpectedSamples != 60 || w.AttemptedSamples < 0 || w.SkippedSamples < 0 ||
                w.AttemptedSamples + w.SkippedSamples > 60)
            {
                Interlocked.Exchange(ref invalidProgress, 1);
                return;
            }
            int Count(MonitoringMetric metric) => w.Metrics.FirstOrDefault(m => m.Metric == metric)?.ValidSamples ?? -1;
            var point = new ProgressReceipt(Stopwatch.GetTimestamp(), w.Elapsed, w.AttemptedSamples, w.SkippedSamples,
                Count(MonitoringMetric.CpuPercent), Count(MonitoringMetric.MemoryUsedPercent), Count(MonitoringMetric.CommitUsedPercent));
            lock (sync)
            {
                if (progress.Count != 0 && (point.Attempted < progress[^1].Attempted || point.Skipped < progress[^1].Skipped))
                    Interlocked.Exchange(ref invalidProgress, 1);
                if (progress.Count == 0 || point.Attempted != progress[^1].Attempted || point.Skipped != progress[^1].Skipped)
                {
                    if (progress.Count >= 60) Interlocked.Exchange(ref invalidProgress, 1);
                    else progress.Add(point);
                }
            }
        });

        using var monitorStop = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        using var cohortStop = new CancellationTokenSource();
        var activeStart = Own();
        var run = WindowsMonitoringService.RunBrainCoreAsync(TimeProvider.System, new BrainObservationBudget(false),
            worker.TryStart, observer, monitorStop.Token);
        Task<CohortReceipt>? cohort = null;
        OwnPoint beforeCohort = activeStart, during = activeStart, beforeCancel = activeStart, activeEnd = activeStart;
        BrainObservationResult result;
        CohortReceipt actualCohort;
        TimeSpan cancelReturn;
        try
        {
            async Task Until(int seconds)
            {
                while (TimeSpan.FromSeconds(seconds) - Stopwatch.GetElapsedTime(activeStart.Tick) is var remaining && remaining > TimeSpan.Zero)
                    await Task.Delay(remaining, monitorStop.Token);
                Assert.False(run.IsCompleted, "Real monitoring ended before the planned cancellation checkpoint.");
            }

            // Explicit engineering-only single passive cohort read during the monitor. This is
            // NOT a Brain pressure trigger or evidence that the runner was pressured. No source
            // invoked by production pressure routing; no game/browser process launched by test.
            await Until(20);
            beforeCohort = Own();
            cohort = ReadCohort(cohortStop.Token);
            await Until(40);
            during = Own();
            await Until(60);
            beforeCancel = Own();
            long cancelledAt = Stopwatch.GetTimestamp();
            monitorStop.Cancel();
            result = await run.WaitAsync(TimeSpan.FromSeconds(10));
            cancelReturn = Stopwatch.GetElapsedTime(cancelledAt);
            worker.Finish();
            await released.Task.WaitAsync(TimeSpan.FromSeconds(12));
            actualCohort = await cohort.WaitAsync(TimeSpan.FromSeconds(10));
            activeEnd = Own();
        }
        finally
        {
            // Cancel and drain only our actual read workers. No process kill, retry or force stop.
            monitorStop.Cancel();
            cohortStop.Cancel();
            worker.Finish();
            await released.Task.WaitAsync(TimeSpan.FromSeconds(12));
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            if (cohort is not null) await cohort.WaitAsync(TimeSpan.FromSeconds(12));
        }

        await Task.Delay(TimeSpan.FromSeconds(10));
        var quietEnd = Own();
        ProgressReceipt[] observed;
        lock (sync) observed = progress.ToArray();
        var reads = probe.Reads.OrderBy(r => r.Start).ToArray();
        Assert.Equal(0, Volatile.Read(ref invalidProgress));
        Assert.False(probe.Overlap);
        Assert.True(probe.Disposed, "The owned native probe disposal did not return successfully.");
        Assert.Equal(probe.Count, reads.Length);
        Assert.InRange(reads.Length, 3, 60);
        Assert.True(reads.All(r => r.End >= r.Start));
        Assert.True(reads.Zip(reads.Skip(1)).All(pair => pair.First.End <= pair.Second.Start));
        Assert.NotEmpty(observed);
        var last = observed[^1];
        Assert.InRange(last.Attempted, 3, reads.Length);
        // An observer may cancel while a final native read is retiring; do not count
        // such a late return as a completed observation or infer zero missing samples.
        Assert.InRange(reads.Length - last.Attempted, 0, 1);
        Assert.True(last.Cpu > 0 && last.Ram > 0 && last.Commit > 0);
        int nominalUpper = Math.Min(60, (int)Math.Ceiling(Stopwatch.GetElapsedTime(activeStart.Tick, beforeCancel.Tick).TotalSeconds / 5) + 1);
        Assert.InRange(last.Attempted + last.Skipped, last.Attempted, nominalUpper);
        Assert.Equal(BrainObservationReason.Cancelled, result.Reason);
        Assert.Equal(0, result.CompletedWindows);
        Assert.False(result.CanApplyAutomatically);
        Assert.False(result.CanClaimNativeTargetFrames);
        Assert.False(result.AllowsCurrentConfigurationReview);
        Assert.Null(result.PressureCapture); // separate engineering read never becomes pressure evidence
        if (result.LastWindow is { } unfinished) Assert.True(unfinished.Cancelled);

        static string Number(double n) => n.ToString("F3", CultureInfo.InvariantCulture);
        static double Elapsed(long start, long end) => Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
        static double MiB(long bytes) => bytes / 1048576d;
        string OwnLine(string label, OwnPoint a, OwnPoint b)
        {
            var elapsed = Stopwatch.GetElapsedTime(a.Tick, b.Tick);
            Assert.True(elapsed > TimeSpan.Zero && b.Cpu >= a.Cpu && a.PrivateBytes > 0 && b.PrivateBytes > 0);
            var cpuMs = (b.Cpu - a.Cpu).TotalMilliseconds;
            return $"{label}: seconds={Number(elapsed.TotalSeconds)}, ownCpuMs={Number(cpuMs)}, ownCpuMsPerSecond={Number(cpuMs / elapsed.TotalSeconds)}, privateBeforeMiB={Number(MiB(a.PrivateBytes))}, privateAfterMiB={Number(MiB(b.PrivateBytes))}.";
        }
        output.WriteLine(OwnLine("Quiet baseline", baselineStart, baselineEnd));
        output.WriteLine(OwnLine("Brain core + instrumentation + single passive cohort", activeStart, activeEnd));
        output.WriteLine(OwnLine("Quiet post-cleanup", activeEnd, quietEnd));
        output.WriteLine($"Own observed private checkpoint maxMiB={Number(MiB(new[] { activeStart.PrivateBytes, beforeCohort.PrivateBytes, during.PrivateBytes, beforeCancel.PrivateBytes, activeEnd.PrivateBytes }.Max()))}; not a process lifetime peak or leak proof.");
        var latencies = reads.Select(r => Elapsed(r.Start, r.End)).Order().ToArray();
        var gaps = reads.Zip(reads.Skip(1)).Select(pair => Elapsed(pair.First.Start, pair.Second.Start)).ToArray();
        int overBudget = latencies.Count(n => n > MonitoringRunner.SampleBudget.TotalMilliseconds);
        output.WriteLine($"Actual passive native reads: started={reads.Length}, returned={probe.Returned}, totalWallMs={Number(latencies.Sum())}, minMs={Number(latencies[0])}, medianMs={Number((latencies[(latencies.Length - 1) / 2] + latencies[latencies.Length / 2]) / 2)}, maxMs={Number(latencies[^1])}, over4sBudget={overBudget}; expectedCadenceMs={MonitoringRunner.Interval.TotalMilliseconds:F0}, minStartGapMs={Number(gaps.Min())}, maxStartGapMs={Number(gaps.Max())}.");
        output.WriteLine($"Actual partial Brain poll ledger: attempted={last.Attempted}, skipped={last.Skipped}, CPU valid={last.Cpu}, RAM valid={last.Ram}, commit valid={last.Commit}, complete5minWindows={result.CompletedWindows}, cancelReturnMs={Number(cancelReturn.TotalMilliseconds)}; owned probe drained.");
        Assert.True(actualCohort.Ended >= actualCohort.Started && actualCohort.Started >= beforeCohort.Tick);
        int overlappingPolls = reads.Count(r => r.Start < actualCohort.Ended && actualCohort.Started < r.End);
        var evidence = actualCohort.Evidence;
        output.WriteLine($"Separate test-only passive cohort: requested=1, startOffsetMs={Number(Elapsed(activeStart.Tick, actualCohort.Started))}, elapsedMs={Number(Elapsed(actualCohort.Started, actualCohort.Ended))}, intersectingNativePolls={overlappingPolls}, state={evidence?.State.ToString() ?? "Unavailable"}; zero intersection is not proof of simultaneous acquisition.");
        if (evidence is { State: WorkloadResourceState.CompleteInitialCohort or WorkloadResourceState.Partial })
        {
            Assert.True(evidence.IsInitialCohortOnly && evidence.UsesStaggeredReadBrackets);
            Assert.False(evidence.ProvesAppActivityOrIdentity || evidence.ProvesGameFrameEffectOrCause || evidence.CanAuthorizeProcessAction || evidence.ProvesDiskOrNetworkAttribution);
            Assert.Equal(Enum.GetValues<WorkloadResourceClass>().Order(), evidence.Groups.Select(g => g.Class).Order());
            foreach (var group in evidence.Groups)
            {
                Assert.InRange(group.InitialCandidates, 0, 4096);
                Assert.Equal(group.InitialCandidates, group.Outcomes.Sum(o => o.Processes));
                Assert.InRange(group.Cpu.CoveredProcesses, 0, group.InitialCandidates);
                Assert.InRange(group.PrivateResident.CoveredProcesses, 0, group.InitialCandidates);
                Assert.InRange(group.PrivateCommit.CoveredProcesses, 0, group.InitialCandidates);
            }
            int candidates = evidence.Groups.Sum(g => g.InitialCandidates);
            int pairs = evidence.Groups.Sum(g => g.Outcomes.Where(o => o.Outcome == WorkloadPairOutcome.Paired).Sum(o => o.Processes));
            output.WriteLine($"Fixed-class initial cohort coverage: candidates={candidates}, paired={pairs}, CPU covered={evidence.Groups.Sum(g => g.Cpu.CoveredProcesses)}, privateResident covered={evidence.Groups.Sum(g => g.PrivateResident.CoveredProcesses)}, privateCommit covered={evidence.Groups.Sum(g => g.PrivateCommit.CoveredProcesses)}; {(candidates == 0 ? "empty cohort N/A" : "not proof of active app roles")}.");
        }
        else output.WriteLine("Optional cohort measurements N/A; completed read disposition is not evidence of absence or good performance.");

        output.WriteLine("PASS: actual instrumented passive Brain core/worker cancellation and bounded single engineering cohort read; own aggregate overhead reported. No game, natural pressure, causal QoS, frame or optimizer claim.");
    }

    private static Task<CohortReceipt> ReadCohort(CancellationToken owner) => Task.Run(async () =>
    {
        long start = Stopwatch.GetTimestamp();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(owner);
        budget.CancelAfter(TimeSpan.FromSeconds(9));
        WorkloadResourceEvidence? evidence = null;
        try
        {
            // Same actual passive source used by Brain; revision deliberately unknown.
            evidence = await new WindowsWorkloadResourceObservationService().ReadAsync(
                Environment.OSVersion.Version.Build, 0, budget.Token).ConfigureAwait(false);
        }
        catch (Exception) { /* fixed unavailable only; never publish native error text */ }
        return new CohortReceipt(start, Stopwatch.GetTimestamp(), evidence);
    });

    [Fact]
    public async Task SyntheticSynchronousPressureCallbackCannotHoldActualCorePollPath()
    {
        // Distinct from a provider returning a pending Task: here it blocks *before* returning
        // that Task. Only injected numerical observations/fake clock and one blocked worker;
        // no actual CPU/RAM load, OS monitor, process inspection or native cohort.
        var clock = new BrainPressureCaptureTests.PressureClock();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new BrainPressureCaptureTests.PressureSource(_ =>
        {
            entered.TrySetResult();
            try { release.Task.WaitAsync(TimeSpan.FromSeconds(12)).GetAwaiter().GetResult(); }
            finally { returned.TrySetResult(); }
            return Task.FromResult<WorkloadResourceEvidence?>(null);
        });
        try
        {
            var result = await BrainPressureCaptureTests.RunCore(clock, new(false),
                new(source, 26100, default), _ => BrainPressureCaptureTests.Poll(true), default, source,
                completeProbeInFakeTime: false, whenTriggered: () => entered.Task.WaitAsync(TimeSpan.FromSeconds(5)))
                .WaitAsync(TimeSpan.FromSeconds(8));
            Assert.True(entered.Task.IsCompleted && !returned.Task.IsCompleted);
            Assert.Equal(1, source.Calls);
            Assert.Equal(1, result.CompletedWindows);
            Assert.Equal(60, result.LastWindow!.AttemptedSamples);
            Assert.Equal(0, result.LastWindow.SkippedSamples);
            Assert.Equal(BrainPressureCaptureState.LateDiscarded, result.PressureCapture!.State);
            Assert.Null(result.PressureCapture.Evidence);
            Assert.False(result.CanClaimNativeTargetFrames);
            Assert.False(result.CanApplyAutomatically);
        }
        finally
        {
            release.TrySetResult();
            if (entered.Task.IsCompleted) await returned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
