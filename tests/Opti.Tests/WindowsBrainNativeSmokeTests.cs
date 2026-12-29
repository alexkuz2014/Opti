using Opti.Workflow.Reports;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Opti.Analysis.Collectors;
using Opti.Core.Profile;
using Opti.Native;
using Opti.Workflow.Monitoring;
using Xunit.Abstractions;

namespace Opti.Tests;

/// <summary>Actual passive Brain gate on a disposable Windows x64 CI runner only.
/// Ordinary test runs neither start a native monitor nor inspect the local machine.</summary>
public sealed class WindowsBrainNativeSmokeTests(ITestOutputHelper output)
{
    private sealed class InlineProgress(Action<BrainObservationProgress> report) : IProgress<BrainObservationProgress>
    {
        public void Report(BrainObservationProgress value) => report(value);
    }

    [Fact]
    public async Task OptInRealBrainFirstWindowReceiptAndCancellation()
    {
        if (Environment.GetEnvironmentVariable("OPTI_BRAIN_WINDOWS_FULL") != "1")
        {
            output.WriteLine("Native Brain smoke NOT RUN (requires explicit isolated Windows x64 opt-in).");
            return;
        }
        Assert.True(OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64,
            "The explicitly enabled native Brain smoke requires Windows x64.");
        Assert.NotEqual("1", Environment.GetEnvironmentVariable("OPTI_MONITORING_WINDOWS_FULL"));

        var service = new WindowsMonitoringService();
        var budget = new BrainObservationBudget(false);
        var firstPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int invalidProgress = 0;
        var progress = new InlineProgress(p =>
        {
            // Callbacks must not contain assertions: providers deliberately isolate observer exceptions.
            if (p.WindowIndex != 1 || p.MaximumWindows != 1 || p.MaximumDuration != budget.MaximumDuration ||
                p.Elapsed < TimeSpan.Zero || p.WindowProgress is { Duration: not MonitoringDuration.Minutes5 })
                Interlocked.Exchange(ref invalidProgress, 1);
            if (p.WindowProgress is { AttemptedSamples: > 0 }) firstPoll.TrySetResult();
        });
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var run = service.RunBrainAsync(budget, progress, limit.Token);
        BrainObservationResult result;
        try
        {
            await firstPoll.Task.WaitAsync(TimeSpan.FromSeconds(20));
            // Exercise the real process-wide lease through a DIFFERENT service instance. Pre-cancel
            // the contender so even a regression in the admission guard cannot begin native polling.
            using var refused = new CancellationTokenSource();
            refused.Cancel();
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await new WindowsMonitoringService().RunBrainAsync(budget, cancellationToken: refused.Token)
                    .WaitAsync(TimeSpan.FromSeconds(5)));
            result = await run.WaitAsync(TimeSpan.FromMinutes(7));
        }
        finally
        {
            if (!run.IsCompleted)
            {
                limit.Cancel();
                await run.WaitAsync(TimeSpan.FromSeconds(15));
            }
        }

        Assert.Equal(0, Volatile.Read(ref invalidProgress));
        Assert.False(result.ExtensionApproved);
        Assert.Equal(1, result.CompletedWindows);
        Assert.Empty(result.PriorWindows);
        Assert.False(result.CanClaimNativeTargetFrames);
        Assert.False(result.CanApplyAutomatically);
        Assert.Contains(result.Reason, new[] { BrainObservationReason.NeedSelectedTarget,
            BrainObservationReason.QualifiedSystemEvidence, BrainObservationReason.ExtensionNotApproved });
        Assert.InRange(Assert.IsType<TimeSpan>(result.Elapsed), TimeSpan.FromMinutes(5), budget.MaximumDuration);
        var window = Assert.IsType<MonitoringResult>(result.LastWindow);
        if (service.CanObserveForegroundEligibility)
        {
            var eligibility = Assert.IsType<BrainGameEligibilityReceipt>(result.GameEligibility);
            Assert.False(eligibility.CanAuthorizeAction);
            Assert.False(eligibility.CanMeasurePerformanceEffect);
            Assert.False(eligibility.ProtectedWorkloadQualityKnown);
            Assert.NotNull(BrainGameEligibilityEvidence.Assess(eligibility, window, true));
            if (BrainGameEligibilityEvidence.HasMeasuredCounts(eligibility))
                output.WriteLine($"PASS: optional foreground CPU lane receipt: state={eligibility.State}, attempted={eligibility.AttemptedNativeReads}, valid={eligibility.ValidNativeSnapshots}; {(eligibility.AttemptedNativeReads > 0 ? "native read attempts observed" : "native read unavailable")}; no frame or action evidence.");
            else output.WriteLine($"Optional foreground CPU lane {eligibility.State}; discarded coverage, no measured counts.");
        }
        else
        {
            Assert.Null(result.GameEligibility);
            output.WriteLine("Optional native foreground CPU lane unavailable on this Windows capability; no reads claimed.");
        }
        Assert.False(window.Cancelled);
        Assert.Equal(MonitoringDuration.Minutes5, window.Duration);
        Assert.Equal(window.StartedUtc, result.OverallStartedUtc);
        Assert.Equal(window.EndedUtc, result.OverallEndedUtc);
        Assert.InRange(window.Elapsed, TimeSpan.FromMinutes(5), budget.MaximumDuration);

        // This is the actual production receipt returned by the accepted public Brain call.
        // No separate native counter query, process lookup, or extra session is performed.
        // The source uses its own process pseudo handle for the fixed aggregate CPU/private
        // bytes APIs; a measured pair requires that same source and monotonic endpoints.
        var own = Assert.IsType<BrainOwnProcessOverhead>(result.OwnProcessOverhead);
        Assert.Equal(BrainOwnProcessOverhead.ReceiptState.MeasuredEndpoints, own.State);
        Assert.False(own.ObservationInterrupted);
        Assert.Equal(3, own.AttemptedCheckpoints); // start, one accepted window, terminal
        Assert.InRange(own.AttemptedCheckpoints, 2, 14);
        Assert.InRange(own.ValidCheckpoints, 2, own.AttemptedCheckpoints);
        AssertMeasuredOwnProcess(own, result.Elapsed!.Value.TotalSeconds - .001, budget.MaximumDuration.TotalSeconds + 5);
        WriteOwnProcessReceipt("Actual Brain own-process receipt", own);

        Assert.Equal(TimeSpan.FromSeconds(5), window.SamplingInterval);
        Assert.Equal(60, window.ExpectedSamples);
        Assert.Equal(window.ExpectedSamples, window.AttemptedSamples + window.SkippedSamples);
        var details = DiagnosticDecisionEngine.ValidatedDetails(window, null, DateTimeOffset.UtcNow);
        Assert.True(details.LedgerValid && details.ClockAligned);
        Assert.Equal(Enum.GetValues<MonitoringMetric>().Length, details.Metrics.Count);
        foreach (var m in new[] { MonitoringMetric.CpuPercent, MonitoringMetric.MemoryUsedPercent, MonitoringMetric.CommitUsedPercent })
            Assert.True(details.Metrics.Single(row => row.Metric == m).ValidSamples > 0, $"No actual valid {m} polls.");
        var gpu = details.Metrics.Single(row => row.Metric == MonitoringMetric.GpuUtilizationPercent);
        Assert.Equal(MonitoringAvailability.Unavailable, gpu.Availability);
        Assert.Equal(0, gpu.ValidSamples);
        Assert.Null(gpu.Average);

        // Validate the real worker's synchronized minute ledger, not inferred or fabricated means.
        var radar = CongestionRadar.Evaluate(window, DateTimeOffset.UtcNow);
        Assert.Contains(radar.Coverage, new[] { CongestionCoverage.Covered, CongestionCoverage.Partial });
        Assert.Equal(window.ExpectedSamples, radar.PlannedSlots);
        var minutes = Assert.IsAssignableFrom<IReadOnlyList<CongestionMinute>>(radar.Minutes);
        Assert.Equal(5, minutes.Count);
        Assert.Equal(Enumerable.Range(0, 5), minutes.Select(m => m.MinuteIndex));
        Assert.Equal(window.AttemptedSamples, minutes.Sum(m => m.AttemptedSlots));
        Assert.Equal(minutes.Sum(m => m.JointCoveredSlots), radar.JointCoveredSlots);
        Assert.InRange(Assert.IsType<int>(radar.JointCoveredSlots), 1, window.AttemptedSamples);
        Assert.False(radar.HasNativeTargetEvidence);
        Assert.False(radar.CanPredictFreeze);
        Assert.False(radar.CanClaimCause);
        Assert.False(radar.CanActAutomatically);
        output.WriteLine($"Actual Brain first window: complete={result.CompletedWindows}, reason={result.Reason}, elapsedSeconds={(int)result.Elapsed!.Value.TotalSeconds}, attempted={window.AttemptedSamples}/{window.ExpectedSamples}, skipped={window.SkippedSamples}; separate overlapping lease refused.");
        foreach (var m in details.Metrics)
            output.WriteLine($"Brain {m.Metric}: {m.Availability}; valid={m.ValidSamples}/{window.ExpectedSamples}.");
        output.WriteLine($"Congestion Radar: {radar.Coverage}, minutes={minutes.Count}, joint={radar.JointCoveredSlots}/{radar.PlannedSlots}, signals={radar.Signals.Count}. No frame/causal claim.");

        // Exactly the same single-window scope as the ordinary Brain follow-up. Neither payloads
        // nor event timestamps/record contents are printed or exported; no synthetic event is written.
        using (var readLimit = new CancellationTokenSource(TimeSpan.FromSeconds(12)))
        {
            var reliability = await new WindowsReliabilityEvidence().ReadAsync(window.StartedUtc, window.EndedUtc, readLimit.Token)
                .WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(window.StartedUtc.ToUniversalTime(), reliability.MonitoringStartedUtc);
            Assert.Equal(window.EndedUtc.ToUniversalTime(), reliability.MonitoringEndedUtc);
            Assert.Equal(window.EndedUtc.ToUniversalTime(), reliability.ReadThroughUtc);
            Assert.Equal(WindowsReliabilityEvidence.KnownSources.Order(), reliability.Sources.Select(s => s.Source).Order());
            var validated = DiagnosticDecisionEngine.ValidatedDetails(window, reliability, DateTimeOffset.UtcNow);
            Assert.Equal(reliability.Sources.Count, validated.Sources.Count);
            Assert.True(validated.Sources.Any(group => group.State == ReliabilityQueryState.CompleteRetained),
                "No successful bounded retained-event source.");
            foreach (var group in validated.Sources)
                output.WriteLine($"Brain exact-window local reliability {group.Source}: {group.State}.");
        }

        // Real bounded counter adapter, then the production fixed-name workload projection. Omit
        // unrelated startup-registry inputs with the internal monitoring-only factory's empty
        // readValues seam; the OS process source remains real. The transient profile is never
        // serialized, and only enum/coverage/count summaries reach CI output.
        var projected = await ReadProcessAndWorkloadProjection().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(projected.Memory.IsValid);
        Assert.True(projected.Memory.EnumerationSucceeded);
        Assert.True(projected.Memory.StableProcesses > 0);
        Assert.True(projected.Memory.PrivateCommitCovered > 0 && projected.Memory.WorkingSetCovered > 0);
        Assert.True(projected.Workload.IsValid);
        Assert.True(projected.Memory.CapturedAt >= window.EndedUtc && projected.Memory.CapturedAt <= DateTimeOffset.UtcNow);
        Assert.True(projected.Workload.ObservedAtUtc >= window.EndedUtc && projected.Workload.ObservedAtUtc <= DateTimeOffset.UtcNow);
        Assert.NotEqual(WorkloadObservationCoverage.Unavailable, projected.Workload.Coverage);
        var classes = new[] { ObservedWorkloadClass.Chrome, ObservedWorkloadClass.RustDesk,
            ObservedWorkloadClass.Obs, ObservedWorkloadClass.Steam, ObservedWorkloadClass.Spotify };
        foreach (var app in classes)
        {
            var expected = (projected.Workload.ObservedClasses & app) != 0 ? WorkloadClassPresence.Observed :
                projected.Workload.Coverage == WorkloadObservationCoverage.Complete
                    ? WorkloadClassPresence.NotObservedInSnapshot : WorkloadClassPresence.Unknown;
            Assert.Equal(expected, projected.Workload.Presence(app));
        }
        output.WriteLine($"Brain process counters: stable={projected.Memory.StableProcesses}/{projected.Memory.EnumeratedProcesses}, privateResidentCovered={projected.Memory.PrivateResidentCovered}, commitCovered={projected.Memory.PrivateCommitCovered}, workingSetCovered={projected.Memory.WorkingSetCovered}.");
        output.WriteLine($"Brain fixed workload projection: {projected.Workload.Coverage}, observedClasses={classes.Count(c => projected.Workload.Presence(c) == WorkloadClassPresence.Observed)}/{classes.Length}; snapshots do not establish active work or app identity.");

        // A second, short live session confirms normal lease retirement and prompt cancellation.
        // Do not create a second five-minute measurement or claim forced-native-timeout coverage.
        var cancelPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var cancelRun = new WindowsMonitoringService().RunBrainAsync(budget, new InlineProgress(p =>
        {
            if (p.WindowProgress is { AttemptedSamples: > 0 }) cancelPoll.TrySetResult();
        }), stop.Token);
        BrainObservationResult cancelled;
        try
        {
            await cancelPoll.Task.WaitAsync(TimeSpan.FromSeconds(10));
            stop.Cancel();
            cancelled = await cancelRun.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            if (!cancelRun.IsCompleted)
            {
                stop.Cancel();
                await cancelRun.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        Assert.Equal(BrainObservationReason.Cancelled, cancelled.Reason);
        Assert.Equal(0, cancelled.CompletedWindows);
        Assert.Empty(cancelled.PriorWindows);
        Assert.Null(cancelled.OverallStartedUtc);
        Assert.Null(cancelled.OverallEndedUtc);
        Assert.False(cancelled.AllowsCurrentConfigurationReview);
        Assert.False(cancelled.CanClaimNativeTargetFrames);
        Assert.False(cancelled.CanApplyAutomatically);
        if (cancelled.LastWindow is { } partial) Assert.True(partial.Cancelled);

        // No forced delay to manufacture a measurable short run. A sub-millisecond or
        // unavailable pair must stay unavailable; a valid pair must be explicitly partial.
        var cancelledOwn = Assert.IsType<BrainOwnProcessOverhead>(cancelled.OwnProcessOverhead);
        Assert.True(cancelledOwn.ObservationInterrupted);
        Assert.Equal(2, cancelledOwn.AttemptedCheckpoints); // no accepted complete window
        if (cancelledOwn.State == BrainOwnProcessOverhead.ReceiptState.PartialObservation)
        {
            Assert.Equal(2, cancelledOwn.ValidCheckpoints);
            AssertMeasuredOwnProcess(cancelledOwn, Math.Max(.001, (cancelled.Elapsed?.TotalSeconds ?? 0) - .001),
                budget.MaximumDuration.TotalSeconds + 5);
        }
        else
        {
            Assert.Equal(BrainOwnProcessOverhead.ReceiptState.Unavailable, cancelledOwn.State);
            Assert.InRange(cancelledOwn.ValidCheckpoints, 0, 2);
            Assert.Null(cancelledOwn.ElapsedSeconds);
            Assert.Null(cancelledOwn.CpuMilliseconds);
            Assert.Null(cancelledOwn.CpuMillisecondsPerSecond);
            Assert.Null(cancelledOwn.FirstPrivateBytes);
            Assert.Null(cancelledOwn.LastPrivateBytes);
            Assert.Null(cancelledOwn.MaximumObservedPrivateBytes);
        }
        WriteOwnProcessReceipt("Actual short-cancel own-process receipt", cancelledOwn);
        output.WriteLine("PASS: actual Brain own-process endpoints from the accepted passive call; bounded checkpoints and short-cancel partial/unknown semantics verified. Process aggregate only, not incremental cost or FPS.");
        output.WriteLine("PASS: actual Brain first-window native receipt, held lease refusal, exact local reliability and process/workload projections, and short accepted-poll cancellation. No optimizer action, native frame capture, raw export, or forced provider stall.");
    }

    private static void AssertMeasuredOwnProcess(BrainOwnProcessOverhead own, double minimumSeconds, double maximumSeconds)
    {
        double seconds = Assert.IsType<double>(own.ElapsedSeconds);
        double cpuMs = Assert.IsType<double>(own.CpuMilliseconds);
        double rate = Assert.IsType<double>(own.CpuMillisecondsPerSecond);
        Assert.True(double.IsFinite(seconds) && double.IsFinite(cpuMs) && double.IsFinite(rate));
        Assert.InRange(seconds, Math.Max(.001, minimumSeconds), maximumSeconds);
        Assert.True(cpuMs >= 0 && rate >= 0); // a genuine zero CPU delta is valid
        // Three-decimal projection has independently rounded duration, CPU and rate.
        // Check consistency within the possible rounding interval, not a CPU-performance threshold.
        const double halfUnit = .0005, epsilon = 1e-8;
        double lower = Math.Max(0, (cpuMs - halfUnit) / (seconds + halfUnit) - halfUnit - epsilon);
        double upper = (cpuMs + halfUnit) / (seconds - halfUnit) + halfUnit + epsilon;
        Assert.InRange(rate, lower, upper);
        long first = Assert.IsType<long>(own.FirstPrivateBytes);
        long last = Assert.IsType<long>(own.LastPrivateBytes);
        long observedMax = Assert.IsType<long>(own.MaximumObservedPrivateBytes);
        Assert.InRange(first, 1, ProcessMemoryNative.MaximumPerProcessBytes);
        Assert.InRange(last, 1, ProcessMemoryNative.MaximumPerProcessBytes);
        Assert.InRange(observedMax, Math.Max(first, last), ProcessMemoryNative.MaximumPerProcessBytes);
    }

    private void WriteOwnProcessReceipt(string scope, BrainOwnProcessOverhead own)
    {
        // Only fixed stage label, enum, coverage and bounded aggregate values; no
        // PID, duration of a thread, process creation/start time, address, or raw native values.
        output.WriteLine(FormattableString.Invariant(
            $"{scope}: state={own.State}, interrupted={own.ObservationInterrupted}, valid={own.ValidCheckpoints}/{own.AttemptedCheckpoints}; whole Opti process between reads."));
        if (own.State == BrainOwnProcessOverhead.ReceiptState.Unavailable)
        {
            output.WriteLine("Own-process numeric summary unavailable (not zero).");
            return;
        }
        output.WriteLine(FormattableString.Invariant(
            $"elapsedSeconds={own.ElapsedSeconds:F3}, cpuMs={own.CpuMilliseconds:F3}, cpuMsPerSecond={own.CpuMillisecondsPerSecond:F3}, firstPrivateBytes={own.FirstPrivateBytes}, lastPrivateBytes={own.LastPrivateBytes}, maximumObservedPrivateBytes={own.MaximumObservedPrivateBytes}. Not a lifetime peak, incremental cost, whole-PC utilization, or FPS."));
    }

    private static Task<(ProcessMemorySnapshot Memory, ObservedWorkloadSnapshot Workload)> ReadProcessAndWorkloadProjection() =>
        Task.Run(() =>
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The native projection requires Windows.");
            try
            {
                int build = Environment.OSVersion.Version.Build;
                int revision = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "UBR", 0) is int ubr ? ubr : 0;
                var memory = ProcessMemoryNative.ReadSnapshot(build, revision);
                var projected = memory is null ? null : ProcessMemoryCollector.Project(memory);
                var profile = new SystemProfile();
                BackgroundCollector.CreateMonitoringOnly(_ => [], Process.GetProcesses).Collect(profile);
                if (projected is not null && profile.Background.ObservedWorkload is { } workload)
                    return (projected, workload);
            }
            catch (Exception)
            {
                // Do not print native exceptions (may include process identity/paths).
            }
            throw new InvalidOperationException("The isolated process/workload native projection did not return a receipt.");
        });
}
