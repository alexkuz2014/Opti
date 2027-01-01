using System.Diagnostics;
using System.Security.Cryptography;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;
using Xunit.Abstractions;

namespace Opti.Tests;

public sealed class BrainOwnExtensionBudgetTests(ITestOutputHelper output)
{
    private sealed class Clock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddYears(55).AddTicks(GetTimestamp());
        internal void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
        internal Task Delay(TimeSpan by, CancellationToken token) { token.ThrowIfCancellationRequested(); Advance(by); return Task.CompletedTask; }
    }

    private sealed class OwnCounters(Clock clock, double rate, bool missing = false, int privateGrowthMiB = 0) : IOwnProcessCounterSource
    {
        private readonly object owner = new();
        internal int Calls;
        public OwnProcessCounterReading Read()
        {
            if (++Calls == 2 && missing) throw new IOException("Synthetic unavailable counter");
            // Deliberate controlled fixture: not an independently measured native CPU rate.
            return new(owner, (long)(clock.GetTimestamp() * rate / 1000), (128L + (Calls > 1 ? privateGrowthMiB : 0)) * 1024 * 1024);
        }
        public void Dispose() { }
    }

    private static MonitoringSample Sample(int slot, bool highTail, bool missingTail, int commitTail = 0, bool missingCommitTail = false, bool sparseCommit = false)
    {
        var result = BrainPressureCaptureTests.Poll(false);
        result[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(new[]{57d,62,69,75,79}[(slot % 60) / 12]);
        if (highTail && slot % 60 >= 57)
            result[MonitoringMetric.CpuPercent] = missingTail && slot % 60 == 58 ? MetricReading.Unknown : MetricReading.Valid(95);
        if (sparseCommit && slot % 60 < 13)
            result[MonitoringMetric.CommitUsedPercent] = MetricReading.Unknown;
        if (commitTail > 0 && slot % 60 >= 57)
            result[MonitoringMetric.CommitUsedPercent] = missingCommitTail && slot % 60 == 58 ? MetricReading.Unknown : MetricReading.Valid(commitTail);
        return result;
    }

    private sealed class Probe(Clock clock, bool highTail, bool missingTail, bool workload, int commitTail, bool missingCommitTail, bool sparseCommit) : IMonitoringProbe
    {
        private readonly byte[] payload = new byte[32 * 1024];
        internal int Calls;
        internal long OwnProbeElapsedTicks;
        public MonitoringSample Read(CancellationToken token)
        {
            var started = Stopwatch.GetTimestamp();
            if (workload)
            {
                // Actual owned deterministic work, independent of fake 5-minute time.
                // Same amount per sample in both arms; never touches user data/system state.
                Span<byte> digest = stackalloc byte[32];
                for (int i = 0; i < 80; i++) SHA256.HashData(payload, digest);
            }
            Interlocked.Add(ref OwnProbeElapsedTicks, Stopwatch.GetTimestamp() - started);
            clock.Advance(TimeSpan.FromMilliseconds(20));
            return Sample(Calls++, highTail, missingTail, commitTail, missingCommitTail, sparseCommit);
        }
        public void Dispose() { }
    }

    private static async Task<(BrainObservationResult Result, int Calls, int OwnCalls, double ProbeMs)> Run(
        double rate, bool tail, bool missingTail = false, bool missingOwn = false, bool extension = true, bool exact = true, bool workload = false, int privateGrowthMiB = 0, int commitTail = 0, bool missingCommitTail = false, bool sparseCommit = false)
    {
        var clock = new Clock(); var probe = new Probe(clock, tail, missingTail, workload, commitTail, missingCommitTail, sparseCommit);
        var own = new OwnCounters(clock, rate, missingOwn, privateGrowthMiB);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new MonitoringWorker(probe, () => released.SetResult(), clock);
        try
        {
            // Actual service core used by Windows. All external counter values, clock and
            // process evidence are injected; the worker's actual task/read ledger is real.
            var run = await WindowsMonitoringService.RunBrainCoreAsync(clock, new(extension), worker.TryStart, null, default,
                delay: clock.Delay, ownProcessSource: () => own, readDomain: exact ? worker.ReadDomain : null);
            return (run, probe.Calls, own.Calls, probe.OwnProbeElapsedTicks * 1000d / Stopwatch.Frequency);
        }
        finally { worker.Finish(); await released.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Theory]
    [InlineData(120, true, false, false, true, true, true)]
    [InlineData(20, true, false, false, true, true, false)]
    [InlineData(120, false, false, false, true, true, false)]
    [InlineData(120, true, true, false, true, true, false)]
    [InlineData(120, true, false, true, true, true, false)]
    [InlineData(120, true, false, false, true, false, false)]
    [InlineData(120, true, false, false, false, true, false)]
    public async Task ActualWholeWindowOnlyStopsOptionalExtensionWithBothExactPositiveSignals(double rate, bool tail,
        bool missingTail, bool missingOwn, bool extension, bool exact, bool stop)
    {
        var run = await Run(rate, tail, missingTail, missingOwn, extension, exact);
        Assert.Equal(stop, run.Result.Reason == BrainObservationReason.OwnResourceBudgetReached);
        Assert.Equal(stop || !extension ? 1 : 2, run.Result.CompletedWindows);
        Assert.Equal(60 * run.Result.CompletedWindows, run.Calls);
        Assert.Equal(run.Result.CompletedWindows + 2, run.OwnCalls); // no extra own measurement
        Assert.False(run.Result.CanApplyAutomatically);
        Assert.False(run.Result.CanClaimNativeTargetFrames);
        if (stop)
        {
            Assert.False(run.Result.AllowsCurrentConfigurationReview);
            Assert.Equal(60, run.Result.LastWindow!.AttemptedSamples);
            Assert.False(run.Result.LastWindow.Cancelled);
            var report = BrainMonitoringReport.Capture(run.Result, null, run.Result.LastWindow, null, run.Result.LastWindow.EndedUtc);
            Assert.NotNull(report);
            Assert.Equal(BrainObservationReason.OwnResourceBudgetReached, report.Reason);
            Assert.Equal(BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds, report.Quality);
            Assert.Contains("Причина фризов не доказана", run.Result.Summary);
        }
    }

    [Theory]
    [InlineData(64, 90, false, false, false, true, true, true)]
    [InlineData(63, 90, false, false, false, true, true, false)]
    [InlineData(64, 89, false, false, false, true, true, false)]
    [InlineData(-64, 92, false, false, false, true, true, false)]
    [InlineData(64, 92, true, false, false, true, true, false)]
    [InlineData(64, 92, false, true, false, true, true, false)]
    [InlineData(64, 92, false, false, true, true, true, false)]
    [InlineData(64, 92, false, false, false, false, true, false)]
    [InlineData(64, 92, false, false, false, true, false, false)]
    public async Task MemoryBudgetNeedsBothQualifiedOwnGrowthAndNearCommitLimit(int growth, int commitTail,
        bool missingCommitTail, bool sparseCommit, bool missingOwn, bool extension, bool exact, bool stop)
    {
        var run = await Run(20, false, missingOwn:missingOwn, extension:extension, exact:exact,
            privateGrowthMiB:growth, commitTail:commitTail, missingCommitTail:missingCommitTail, sparseCommit:sparseCommit);
        Assert.Equal(stop, run.Result.Reason == BrainObservationReason.OwnResourceBudgetReached);
        Assert.Equal(stop || !extension ? 1 : 2, run.Result.CompletedWindows);
        Assert.Equal(60 * run.Result.CompletedWindows, run.Calls);
        Assert.Equal(run.Result.CompletedWindows + 2, run.OwnCalls);
        Assert.False(run.Result.CanApplyAutomatically);
        Assert.False(run.Result.CanClaimNativeTargetFrames);
        if (stop)
        {
            Assert.False(run.Result.AllowsCurrentConfigurationReview);
            Assert.Equal(60, run.Result.LastWindow!.AttemptedSamples);
            Assert.False(run.Result.LastWindow.Cancelled);
            var report = BrainMonitoringReport.Capture(run.Result, null, run.Result.LastWindow, null, run.Result.LastWindow.EndedUtc);
            Assert.NotNull(report);
            Assert.Equal(BrainObservationReason.OwnResourceBudgetReached, report.Reason);
            Assert.DoesNotContain("нагрузка ЦП", run.Result.Summary);
            Assert.Contains("Причина фризов не доказана", run.Result.Summary);
        }
    }

    [Fact]
    public async Task ControlledMemoryBudgetAvoidsEntireOptionalWindowWithSameActualProbeWork()
    {
        var control = await Run(20, false, workload:true, privateGrowthMiB:63, commitTail:92);
        var limited = await Run(20, false, workload:true, privateGrowthMiB:64, commitTail:92);
        Assert.Equal(120, control.Calls);
        Assert.Equal(60, limited.Calls);
        Assert.Equal(BrainObservationReason.OwnResourceBudgetReached, limited.Result.Reason);
        Assert.True(control.ProbeMs > 0);
        Assert.True(limited.ProbeMs > 0);
        output.WriteLine($"OWN_COMMIT_EXTENSION_CONTROLLED controlCalls={control.Calls}; limitedCalls={limited.Calls}; controlProbeWallMs={control.ProbeMs:F3}; limitedProbeWallMs={limited.ProbeMs:F3}; syntheticPrivateCommitEndpoints=true; noNativeOrFpsClaim=true");
    }

    [Fact]
    public async Task ControlledOwnProbeWorkAvoidsEntireOptionalWindowWithoutReducingInitialCoverage()
    {
        // Both arms have identical accepted pressure and same real synthetic probe work.
        // Only the controlled own endpoint rate changes. Timings are observed, not a
        // universal speed assertion or measurement of production/game performance.
        var control = await Run(20, true, workload:true);
        var limited = await Run(120, true, workload:true);
        Assert.Equal(120, control.Calls);
        Assert.Equal(60, limited.Calls);
        Assert.Equal(BrainObservationReason.OwnResourceBudgetReached, limited.Result.Reason);
        Assert.True(control.ProbeMs > 0);
        Assert.True(limited.ProbeMs > 0);
        output.WriteLine($"OWN_EXTENSION_CONTROLLED controlCalls={control.Calls}; limitedCalls={limited.Calls}; controlProbeWallMs={control.ProbeMs:F3}; limitedProbeWallMs={limited.ProbeMs:F3}; syntheticEndpointRate=true; noNativeOrFpsClaim=true");
    }
}
