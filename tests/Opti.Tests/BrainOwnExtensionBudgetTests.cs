using System.Diagnostics;
using System.Security.Cryptography;
using Opti.ViewModels;
using Opti.Workflow.Sessions;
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

    private sealed class OwnCounters(Clock clock, double rate, bool missing = false, int privateGrowthMiB = 0, bool terminalUnavailable = false, bool terminalIdentityDrift = false, int? ownReadMiB = null, int? ownWriteMiB = null, bool ioReset = false) : IOwnProcessCounterSource
    {
        private readonly object owner = new();
        internal int Calls;
        public OwnProcessCounterReading Read()
        {
            if (++Calls == 2 && missing || Calls == 3 && terminalUnavailable)
                throw new IOException("Synthetic unavailable counter");
            // Deliberate controlled fixture: not an independently measured native CPU rate.
            return new(Calls == 3 && terminalIdentityDrift ? new object() : owner, (long)(clock.GetTimestamp() * rate / 1000), (128L + (Calls > 1 ? privateGrowthMiB : 0)) * 1024 * 1024,
                ownReadMiB is int read ? (128L + (Calls > 1 ? read : 0)) * 1024 * 1024 : null,
                ownWriteMiB is int write ? (128L + (Calls > 1 ? ioReset ? -64 : write : 0)) * 1024 * 1024 : null);
        }
        public void Dispose() { }
    }

    private static MonitoringSample Sample(int slot, bool highTail, bool missingTail, int commitTail = 0, bool missingCommitTail = false, bool sparseCommit = false, bool diskRead = false, bool diskWrite = false, bool diskIdleTail = false, bool diskSparse = false, bool diskMissingTail = false)
    {
        var result = BrainPressureCaptureTests.Poll(false);
        result[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(new[]{57d,62,69,75,79}[(slot % 60) / 12]);
        if (highTail && slot % 60 >= 57)
            result[MonitoringMetric.CpuPercent] = missingTail && slot % 60 == 58 ? MetricReading.Unknown : MetricReading.Valid(95);
        if (sparseCommit && slot % 60 < 13)
            result[MonitoringMetric.CommitUsedPercent] = MetricReading.Unknown;
        if (commitTail > 0 && slot % 60 >= 57)
            result[MonitoringMetric.CommitUsedPercent] = missingCommitTail && slot % 60 == 58 ? MetricReading.Unknown : MetricReading.Valid(commitTail);
        void Disk(bool enabled, MonitoringMetric operations, MonitoringMetric latency)
        {
            if (!enabled) return;
            result[operations] = MetricReading.Valid(diskIdleTail && slot % 60 >= 57 ? 0 : 10);
            result[latency] = diskSparse && slot % 60 < 13 || diskMissingTail && slot % 60 == 58
                ? MetricReading.Unknown : MetricReading.Valid(slot % 60 >= 57 ? 30 : 5);
        }
        Disk(diskRead, MonitoringMetric.DiskReadOperationsPerSecond, MonitoringMetric.DiskAverageReadLatencyMilliseconds);
        Disk(diskWrite, MonitoringMetric.DiskWriteOperationsPerSecond, MonitoringMetric.DiskAverageWriteLatencyMilliseconds);
        return result;
    }

    private sealed class Probe(Clock clock, bool highTail, bool missingTail, bool workload, int commitTail, bool missingCommitTail, bool sparseCommit, bool diskRead = false, bool diskWrite = false, bool diskIdleTail = false, bool diskSparse = false, bool diskMissingTail = false) : IMonitoringProbe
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
            return Sample(Calls++, highTail, missingTail, commitTail, missingCommitTail, sparseCommit, diskRead, diskWrite, diskIdleTail, diskSparse, diskMissingTail);
        }
        public void Dispose() { }
    }

    private static async Task<(BrainObservationResult Result, int Calls, int OwnCalls, double ProbeMs)> Run(
        double rate, bool tail, bool missingTail = false, bool missingOwn = false, bool extension = true, bool exact = true, bool workload = false, int privateGrowthMiB = 0, int commitTail = 0, bool missingCommitTail = false, bool sparseCommit = false, bool terminalUnavailable = false, bool terminalIdentityDrift = false, Clock? exactClock = null, CancellationToken token = default, int? ownReadMiB = null, int? ownWriteMiB = null, bool diskRead = false, bool diskWrite = false, bool diskIdleTail = false, bool diskSparse = false, bool diskMissingTail = false, bool ioReset = false)
    {
        var clock = exactClock ?? new Clock(); var probe = new Probe(clock, tail, missingTail, workload, commitTail, missingCommitTail, sparseCommit, diskRead, diskWrite, diskIdleTail, diskSparse, diskMissingTail);
        var own = new OwnCounters(clock, rate, missingOwn, privateGrowthMiB, terminalUnavailable, terminalIdentityDrift, ownReadMiB, ownWriteMiB, ioReset);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new MonitoringWorker(probe, () => released.SetResult(), clock);
        try
        {
            // Actual service core used by Windows. All external counter values, clock and
            // process evidence are injected; the worker's actual task/read ledger is real.
            var run = await WindowsMonitoringService.RunBrainCoreAsync(clock, new(extension), worker.TryStart, null, token,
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
        Assert.Equal(stop, run.Result.OwnProcessOverhead?.ExtensionSkip is not null);
        if (stop)
        {
            Assert.False(run.Result.AllowsCurrentConfigurationReview);
            Assert.Equal(60, run.Result.LastWindow!.AttemptedSamples);
            Assert.False(run.Result.LastWindow.Cancelled);
            var report = BrainMonitoringReport.Capture(run.Result, null, run.Result.LastWindow, null, run.Result.LastWindow.EndedUtc);
            Assert.NotNull(report);
            Assert.Equal(BrainObservationReason.OwnResourceBudgetReached, report.Reason);
            Assert.Equal(BrainMonitoringReport.ReceiptQuality.CompletedWindowBounds, report.Quality);
            var skip = Assert.IsType<BrainOwnExtensionSkipReceipt>(report.OwnProcessOverhead?.ExtensionSkip);
            Assert.Same(run.Result.OwnProcessOverhead!.ExtensionSkip, skip);
            Assert.Equal(BrainOwnExtensionSkipReceipt.TriggerKind.CpuPressure, skip.Trigger);
            Assert.Equal(1, skip.NextWindowsSkipped);
            Assert.Equal(60, skip.NextScheduledSlotsNotRun);
            Assert.Equal(60, skip.CoveredSlots);
            Assert.Equal(3, skip.ConsecutiveTailSlots);
            Assert.Equal(95, skip.MinimumTailPercent);
            Assert.True(skip.OwnCpuMillisecondsPerSecond >= 100);
            Assert.Null(skip.OwnPrivateGrowthBytes);
            Assert.Contains("Настройки не изменены", run.Result.Summary);
            Assert.Contains("Причина фризов не доказана", run.Result.Summary);
            string html = MonitoringHtmlReport.Build(run.Result.LastWindow, brain: report);
            Assert.Contains("60 запланированных опросов не выполнено", html);
            Assert.Contains("Не измерены сэкономленное процессорное время", html);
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
        Assert.Equal(stop, run.Result.OwnProcessOverhead?.ExtensionSkip is not null);
        if (stop)
        {
            Assert.False(run.Result.AllowsCurrentConfigurationReview);
            Assert.Equal(60, run.Result.LastWindow!.AttemptedSamples);
            Assert.False(run.Result.LastWindow.Cancelled);
            var report = BrainMonitoringReport.Capture(run.Result, null, run.Result.LastWindow, null, run.Result.LastWindow.EndedUtc);
            Assert.NotNull(report);
            Assert.Equal(BrainObservationReason.OwnResourceBudgetReached, report.Reason);
            var skip = Assert.IsType<BrainOwnExtensionSkipReceipt>(report.OwnProcessOverhead?.ExtensionSkip);
            Assert.Equal(BrainOwnExtensionSkipReceipt.TriggerKind.CommitPressure, skip.Trigger);
            Assert.Equal(60, skip.CoveredSlots);
            Assert.Equal(commitTail, skip.MinimumTailPercent);
            Assert.Null(skip.OwnCpuMillisecondsPerSecond);
            Assert.Equal(64L * 1024 * 1024, skip.OwnPrivateGrowthBytes);
            Assert.DoesNotContain("нагрузка ЦП", run.Result.Summary);
            Assert.Contains("Причина фризов не доказана", run.Result.Summary);
            string html = MonitoringHtmlReport.Build(run.Result.LastWindow, brain: report);
            Assert.Contains("Рост частной памяти всего процесса Opti", html);
            Assert.Contains("одно", html, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData(64, 0, true, false, false, false, false, false, true, true, true)]
    [InlineData(0, 64, false, true, false, false, false, false, true, true, true)]
    [InlineData(63, 0, true, false, false, false, false, false, true, true, false)]
    [InlineData(64, 0, false, true, false, false, false, false, true, true, false)]
    [InlineData(64, 0, true, false, true, false, false, false, true, true, false)]
    [InlineData(64, 0, true, false, false, true, false, false, true, true, false)]
    [InlineData(64, 0, true, false, false, false, true, false, true, true, false)]
    [InlineData(64, 0, true, false, false, false, false, true, true, true, false)]
    [InlineData(64, null, true, false, false, false, false, false, true, true, false)]
    [InlineData(64, 0, true, false, false, false, false, false, true, false, false)]
    [InlineData(64, 0, true, false, false, false, false, false, false, true, false)]
    public async Task StorageBudgetRequiresExactSameDirectionOwnTransfersAndActiveCoveredDiskReads(int? read, int? write,
        bool diskRead, bool diskWrite, bool idleTail, bool sparse, bool missingTail, bool reset, bool extension, bool exact, bool stop)
    {
        var run = await Run(20, false, ownReadMiB:read, ownWriteMiB:write, diskRead:diskRead, diskWrite:diskWrite,
            diskIdleTail:idleTail, diskSparse:sparse, diskMissingTail:missingTail, ioReset:reset, extension:extension, exact:exact);
        Assert.Equal(stop, run.Result.Reason == BrainObservationReason.OwnResourceBudgetReached);
        Assert.Equal(stop || !extension ? 1 : 2, run.Result.CompletedWindows);
        Assert.Equal(60 * run.Result.CompletedWindows, run.Calls);
        Assert.Equal(run.Result.CompletedWindows + 2, run.OwnCalls);
        Assert.Equal(stop, run.Result.OwnProcessOverhead?.ExtensionSkip is not null);
        if (!stop) return;
        var skip = Assert.IsType<BrainOwnExtensionSkipReceipt>(run.Result.OwnProcessOverhead?.ExtensionSkip);
        Assert.Equal(diskRead ? BrainOwnExtensionSkipReceipt.TriggerKind.DiskReadPressure : BrainOwnExtensionSkipReceipt.TriggerKind.DiskWritePressure, skip.Trigger);
        Assert.Equal(60, skip.CoveredSlots);
        Assert.Equal(30, skip.MinimumTailLatencyMilliseconds);
        Assert.Equal(64L*1024*1024, skip.OwnTransferBytes);
        Assert.Null(skip.MinimumTailPercent);
        Assert.Null(skip.OwnCpuMillisecondsPerSecond);
        Assert.Null(skip.OwnPrivateGrowthBytes);
        Assert.False(run.Result.CanApplyAutomatically);
        Assert.False(run.Result.CanClaimNativeTargetFrames);
        var report = BrainMonitoringReport.Capture(run.Result, null, run.Result.LastWindow!, null, run.Result.LastWindow!.EndedUtc)!;
        var html = MonitoringHtmlReport.Build(run.Result.LastWindow!, brain:report);
        Assert.Contains("Счётчики всего процесса включают не только физический диск", html);
        Assert.Contains("Не установлены диск, причина задержки или сэкономленный объём ввода-вывода", html);
        Assert.Contains("30 мс", html);
        Assert.Contains("64 МиБ", html);
    }

    [Fact]
    public async Task EarlierCpuBudgetAndOwnerIdentityStillWinWhenStorageIsAlsoElevated()
    {
        var all = await Run(120, true, privateGrowthMiB:64, commitTail:92,
            ownReadMiB:64, ownWriteMiB:64, diskRead:true, diskWrite:true);
        var receipt = Assert.IsType<BrainOwnExtensionSkipReceipt>(all.Result.OwnProcessOverhead?.ExtensionSkip);
        Assert.Equal(BrainOwnExtensionSkipReceipt.TriggerKind.CpuPressure, receipt.Trigger);
        Assert.Null(receipt.OwnTransferBytes);
        var changed = await Run(20, false, ownReadMiB:64, ownWriteMiB:0, diskRead:true, terminalIdentityDrift:true);
        Assert.Equal(60, changed.Calls); // scheduler decision executed; stale receipt cannot remain authoritative.
        Assert.Null(changed.Result.OwnProcessOverhead?.ExtensionSkip);
    }

    [Fact]
    public async Task SameAcceptedStoragePressureAvoidsOnlyOptionalExtraOwnedWork()
    {
        var control = await Run(20, false, workload:true, ownReadMiB:63, ownWriteMiB:0, diskRead:true);
        var limited = await Run(20, false, workload:true, ownReadMiB:64, ownWriteMiB:0, diskRead:true);
        Assert.Equal(120, control.Calls);
        Assert.Equal(60, limited.Calls);
        Assert.Equal(60, limited.Result.LastWindow!.AttemptedSamples);
        Assert.False(limited.Result.LastWindow.Cancelled);
        Assert.Equal(BrainObservationReason.OwnResourceBudgetReached, limited.Result.Reason);
        output.WriteLine($"OWN_IO_EXTENSION_CONTROLLED controlCalls={control.Calls}; limitedCalls={limited.Calls}; controlProbeWallMs={control.ProbeMs:F3}; limitedProbeWallMs={limited.ProbeMs:F3}; syntheticEndpoints=true; noNativeOrFpsClaim=true");
    }

    [Fact]
    public void OwnIoCounterAbiAndUnknownAreBounded()
    {
        Assert.Equal(48, System.Runtime.InteropServices.Marshal.SizeOf<Opti.Native.ProcessMemoryNative.OwnIoCounters>());
        Assert.Equal(24, System.Runtime.InteropServices.Marshal.OffsetOf<Opti.Native.ProcessMemoryNative.OwnIoCounters>("ReadTransferCount").ToInt32());
        Assert.Equal(32, System.Runtime.InteropServices.Marshal.OffsetOf<Opti.Native.ProcessMemoryNative.OwnIoCounters>("WriteTransferCount").ToInt32());
        Assert.Equal((0L, 123L), Opti.Native.ProcessMemoryNative.DecodeOwnIoTransfers(0, 123)!.Value);
        Assert.Null(Opti.Native.ProcessMemoryNative.DecodeOwnIoTransfers(ulong.MaxValue, 0));
        Assert.Null(Opti.Native.ProcessMemoryNative.DecodeOwnIoTransfers(0, ulong.MaxValue));
        if (!OperatingSystem.IsWindows()) Assert.Null(Opti.Native.ProcessMemoryNative.ReadOwnProcessIoTransfers());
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

    [Fact]
    public async Task OnlyTheActuallyUsedBranchIsReportedAndWrongWindowOrOwnerRetirementCannotReuseIt()
    {
        var run = await Run(120, true, privateGrowthMiB:64, commitTail:92);
        var other = await Run(120, true, privateGrowthMiB:64, commitTail:92);
        var final = run.Result.LastWindow!;
        var own = run.Result.OwnProcessOverhead!;
        var skip = Assert.IsType<BrainOwnExtensionSkipReceipt>(own.ExtensionSkip);
        Assert.Equal(BrainOwnExtensionSkipReceipt.TriggerKind.CpuPressure, skip.Trigger);
        Assert.Null(skip.OwnPrivateGrowthBytes); // existing CPU-first decision, not a second claimed reason
        Assert.Equal(60, run.Calls);
        var report = BrainMonitoringReport.Capture(run.Result, null, final, null, final.EndedUtc)!;
        Assert.Same(skip, report.OwnProcessOverhead!.ExtensionSkip);
        Assert.Null(report.DiscardOwnProcessOverhead().OwnProcessOverhead);
        Assert.DoesNotContain("Защита от собственной дополнительной нагрузки Opti",
            MonitoringHtmlReport.Build(final, brain: report.DiscardOwnProcessOverhead()));
        Assert.Null(run.Result.DiscardOwnProcessOverhead().OwnProcessOverhead);
        Assert.DoesNotContain("60 запланированных опросов", run.Result.DiscardOwnProcessOverhead().Summary);
        // Same synthetic wall times are insufficient; reference must be the actually accepted final window.
        var mismatched = other.Result.WithOwnProcessOverhead(own);
        Assert.DoesNotContain("Opti не запустил следующее окно", mismatched.Summary);
        var wrong = BrainMonitoringReport.Capture(mismatched, null, other.Result.LastWindow!, null,
            other.Result.LastWindow!.EndedUtc)!;
        Assert.Null(wrong.OwnProcessOverhead?.ExtensionSkip);
        Assert.Null(BrainMonitoringReport.Capture(run.Result, null, final, null,
            final.EndedUtc.AddHours(1))!.OwnProcessOverhead?.ExtensionSkip);
    }

    [Fact]
    public async Task TerminalUnavailableDoesNotEraseActuallySkippedWindowButIdentityDriftRetiresReceipt()
    {
        var missing = await Run(120, true, terminalUnavailable:true);
        Assert.Equal(60, missing.Calls);
        Assert.Equal(BrainOwnProcessOverhead.ReceiptState.Unavailable, missing.Result.OwnProcessOverhead!.State);
        Assert.NotNull(missing.Result.OwnProcessOverhead.ExtensionSkip);
        var drift = await Run(120, true, terminalIdentityDrift:true);
        Assert.Equal(60, drift.Calls); // decision already executed; no new observation
        Assert.Equal(BrainOwnProcessOverhead.ReceiptState.Unavailable, drift.Result.OwnProcessOverhead!.State);
        Assert.Null(drift.Result.OwnProcessOverhead.ExtensionSkip);
    }

    private sealed class HomeBrain(Clock clock, bool storage = false) : IBrainMonitoringService
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;
        public Task<MonitoringResult> RunAsync(MonitoringDuration duration, IProgress<MonitoringProgress>? progress = null,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("Only accepted Brain route expected.");
        public async Task<BrainObservationResult> RunBrainAsync(BrainObservationBudget budget,
            IProgress<BrainObservationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            var outcome = storage
                ? await Run(20, false, extension:budget.ExtensionApproved, exactClock:clock, token:cancellationToken,
                    ownReadMiB:64, ownWriteMiB:0, diskRead:true)
                : await Run(120, true, extension: budget.ExtensionApproved, exactClock: clock, token: cancellationToken);
            Calls = outcome.Calls;
            return outcome.Result;
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ActualHomeButtonPublishesOnlyOwnedSkipAndExistingHtmlWithoutSystemWrites(bool ownerCurrent, bool storage)
    {
        var dir = Directory.CreateTempSubdirectory("opti-own-skip-home-").FullName;
        try
        {
            var clock = new Clock();
            var service = new HomeBrain(clock, storage);
            var host = new ViewModelTests.FakeServices(dir, "desktop-rtx", _ => 16)
                { SystemMonitoring = service, MonitoringClock = clock };
            var main = new MainViewModel(host);
            var primary = main.Home.PrimaryAction;
            Assert.NotNull(primary);
            Assert.True(main.Home.ExecutePrimaryCommand.CanExecute(primary));
            var task = main.Home.ExecutePrimaryCommand.ExecuteAsync(primary);
            await service.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (!ownerCurrent) { main.Session = new TuneSession(); main.Session = null; }
            service.Release.TrySetResult();
            await task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(main.QuickMonitor.HasResult);
            Assert.Equal(60, service.Calls);
            Assert.Equal(ownerCurrent, main.QuickMonitor.BrainObservation?.OwnProcessOverhead?.ExtensionSkip is not null);
            Assert.Equal(ownerCurrent, main.QuickMonitor.BrainObservationText?.Contains("Opti не запустил следующее окно", StringComparison.Ordinal));
            await main.QuickMonitor.OpenHtmlCommand.ExecuteAsync(null);
            var html = File.ReadAllText(Assert.Single(host.Opened));
            Assert.Equal(ownerCurrent, html.Contains("60 запланированных опросов не выполнено", StringComparison.Ordinal));
            Assert.Equal(ownerCurrent && storage, html.Contains("Счётчики всего процесса включают не только физический диск", StringComparison.Ordinal));
            Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values, backend => Assert.Empty(backend.Writes));
            main.QuickMonitor.Shutdown();
        }
        finally { Directory.Delete(dir, true); }
    }
}
