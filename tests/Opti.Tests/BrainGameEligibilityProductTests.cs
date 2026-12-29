using System.Text.Json;
using Opti.Workflow.Dev;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;

namespace Opti.Tests;

// The real optional read lane has a process-wide single-flight gate. Two fixtures
// with independent synthetic clocks must not compete for it; the production gate stays unchanged.
[CollectionDefinition("BrainGameEligibilityLane", DisableParallelization = true)]
public sealed class BrainGameEligibilityLaneCollection { }

[Collection("BrainGameEligibilityLane")]
public sealed class BrainGameEligibilityProductTests
{
    private static async Task<(BrainObservationResult Run, GameCpuFixture Source, DateTimeOffset Terminal)> Run(bool candidate)
    {
        var clock = new BrainPressureCaptureTests.PressureClock();
        var source = new GameCpuFixture { Foreground = false };
        using var observer = new BrainGameEligibilityObserver(clock, source, default, default);
        int slots = 0;
        async Task Delay(TimeSpan by, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            // Deterministic fixture only. Production never awaits the optional native read.
            if (observer.PendingRead is { } pending) await pending.WaitAsync(TimeSpan.FromSeconds(10), token);
            clock.Advance(by);
        }
        var run = await WindowsMonitoringService.RunBrainWithCoordinatorAsync(clock, new(false),
            () => { source.Foreground = candidate && slots >= 56; slots++; return Task.FromResult(BrainPressureCaptureTests.Poll(true)); },
            null, default, capture: null, delay: Delay, eligibility: observer);
        return (run, source, clock.GetUtcNow());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ActualPassiveRunnerAttachesOnlyHistoricalEligibilityAndPreservesSystemCounters(bool candidate)
    {
        var (run, source, terminal) = await Run(candidate);
        var final = Assert.IsType<MonitoringResult>(run.LastWindow);
        Assert.Equal(60, final.AttemptedSamples);
        Assert.Equal(0, final.SkippedSamples);
        Assert.Equal(60, final.Metrics.Single(r => r.Metric == MonitoringMetric.CpuPercent).ValidSamples);
        Assert.Equal(1, run.CompletedWindows);
        var receipt = Assert.IsType<BrainGameEligibilityReceipt>(run.GameEligibility);
        Assert.Equal(candidate ? BrainGameEligibilityState.CandidateObserved : BrainGameEligibilityState.Unavailable, receipt.State);
        Assert.Equal(60, receipt.AttemptedNativeReads);
        Assert.Equal(candidate ? 4 : 0, receipt.ValidNativeSnapshots);
        Assert.Equal(candidate ? 56 : 60, receipt.UnavailableNativeReads);
        Assert.Equal(0, receipt.DiscardedNativeReads);
        Assert.Empty(source.Writes);
        Assert.Equal(0, source.Opens);
        Assert.False(run.CanClaimNativeTargetFrames);
        Assert.False(run.CanApplyAutomatically);
        Assert.False(receipt.CanAuthorizeAction);
        Assert.False(receipt.CanMeasurePerformanceEffect);
        Assert.False(receipt.ProtectedWorkloadQualityKnown);
        Assert.Same(receipt, run.DiscardPressureCapture().GameEligibility);
        Assert.Null(run.DiscardGameEligibility().GameEligibility);
        var report = BrainMonitoringReport.Capture(run, null, final, null, terminal)!;
        Assert.Same(receipt, report.GameEligibility);
        Assert.Null(report.DiscardGameEligibility().GameEligibility);
        Assert.Null(BrainMonitoringReport.Capture(run, null, final with { }, null, terminal));
        Assert.Null(BrainMonitoringReport.Capture(run, null, final, null, terminal, includeGameEligibility:false)!.GameEligibility);
        var html = MonitoringHtmlReport.Build(final, brain:report);
        Assert.Contains("Игровой контекст", html);
        Assert.Contains("Кадры, FPS", html);
        Assert.DoesNotContain("cs2", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("2000000001", html);
        var share = DevShareReport.Build(null, DevShareBuildIdentity.Unknown, terminal.AddSeconds(1),
            sections: DevShareSections.Monitoring | DevShareSections.WorkloadResources, stage: DevShareStage.MonitoringCompleted,
            monitoring:final, brain:report).ToJson();
        using var json = JsonDocument.Parse(share);
        var safe = json.RootElement.GetProperty("brainObservation").GetProperty("gameEligibility");
        Assert.Equal(60, safe.GetProperty("attemptedNativeReads").GetInt32());
        Assert.Equal(candidate ? "candidateObserved" : "unavailable", safe.GetProperty("state").GetString());
        Assert.False(safe.GetProperty("actionAuthorized").GetBoolean());
        Assert.False(safe.GetProperty("performanceEffectEstablished").GetBoolean());
        Assert.False(safe.GetProperty("protectedWorkloadQualityKnown").GetBoolean());
        Assert.DoesNotContain("cs2", share, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ProcessId", safe.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("2000000001", share);
        var without = DevShareReport.Build(null, DevShareBuildIdentity.Unknown, terminal.AddSeconds(1),
            sections: DevShareSections.Monitoring, stage: DevShareStage.MonitoringCompleted, monitoring:final, brain:report).ToJson();
        Assert.DoesNotContain("gameEligibility", without);
    }

    [Fact]
    public async Task DiscardedAndInvalidAggregateCannotBecomeMeasuredZeroOrAuthority()
    {
        var (run, _, terminal) = await Run(true);
        var final = run.LastWindow!;
        var actual = run.GameEligibility!;
        foreach (var invalid in new[] { actual with { ValidNativeSnapshots = 61 }, actual with { CandidateRole = (BrainGameEligibilityRole)50 },
                    actual with { MinimumTotalCpuPercent = double.NaN }, actual with { ObservedPassiveSlots = 59 } })
            Assert.Null(BrainMonitoringReport.Capture(run.WithGameEligibility(invalid), null, final, null, terminal)!.GameEligibility);
        var status = new BrainGameEligibilityReceipt(BrainGameEligibilityState.UnconfirmedWindow, 60, 0, 0, 0, 0, 0, 0, 0);
        var report = BrainMonitoringReport.Capture(run.WithGameEligibility(status), null, final, null, terminal)!;
        Assert.NotNull(report.GameEligibility);
        var html = MonitoringHtmlReport.Build(final, brain:report);
        Assert.Contains("показатели не сохранены", html);
        Assert.DoesNotContain("0 валидных дополнительных снимков", html);
        var share = DevShareReport.Build(null, DevShareBuildIdentity.Unknown, terminal.AddSeconds(1),
            sections: DevShareSections.Monitoring | DevShareSections.WorkloadResources, stage: DevShareStage.MonitoringCompleted,
            monitoring:final, brain:report).ToJson();
        using var d = JsonDocument.Parse(share);
        var dto = d.RootElement.GetProperty("brainObservation").GetProperty("gameEligibility");
        Assert.Equal(JsonValueKind.Null, dto.GetProperty("attemptedNativeReads").ValueKind);
    }

    [Fact]
    public async Task OptionalFactoryFailureLeavesRealPassiveCoreIndependent()
    {
        var clock = new BrainPressureCaptureTests.PressureClock();
        var result = await WindowsMonitoringService.RunBrainCoreAsync(clock, new(false),
            () => Task.FromResult(BrainPressureCaptureTests.Poll(true)), null, default,
            delay:(by, token) => { token.ThrowIfCancellationRequested(); clock.Advance(by); return Task.CompletedTask; },
            gameEligibilitySource: () => throw new InvalidOperationException("PRIVATE_ERROR_NOT_REPORTED"));
        Assert.Equal(60, result.LastWindow!.AttemptedSamples);
        Assert.Null(result.GameEligibility);
    }

    [Fact]
    public async Task TerminalObserverRejectsLatePassiveChildAndDoesNotLatchGlobalLane()
    {
        var clock = new BrainPressureCaptureTests.PressureClock();
        var source = new GameCpuFixture();
        using var retired = new BrainGameEligibilityObserver(clock, source, default, default);
        var old = retired.BeginWindow(clock.GetTimestamp());
        var terminal = new BrainObservationResult(BrainObservationReason.TimedOut, 0, TimeSpan.Zero, null, [], false);
        Assert.Equal(BrainGameEligibilityState.UnconfirmedWindow, retired.Complete(terminal).Receipt.State);
        retired.ObserveAcceptedSlot(old, 0, BrainPressureCaptureTests.Poll(true), clock.GetTimestamp());
        Assert.Null(retired.PendingRead);
        retired.Dispose();
        retired.ObserveAcceptedSlot(old, 1, BrainPressureCaptureTests.Poll(true), clock.GetTimestamp());
        Assert.Equal(0, source.Samples);
        using var next = new BrainGameEligibilityObserver(clock, source, default, default);
        var fresh = next.BeginWindow(clock.GetTimestamp());
        next.ObserveAcceptedSlot(fresh, 0, BrainPressureCaptureTests.Poll(true), clock.GetTimestamp());
        await Assert.IsAssignableFrom<Task>(next.PendingRead).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, source.Samples);
    }

    [Fact]
    public async Task ActualRunnerCancellationWithLatePassiveCompletionLeavesOptionalLaneRetired()
    {
        var clock = new BrainPressureCaptureTests.PressureClock();
        var source = new GameCpuFixture();
        using var cancel = new CancellationTokenSource();
        using var optional = new BrainGameEligibilityObserver(clock, source, cancel.Token, cancel.Token);
        var passiveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var passive = new TaskCompletionSource<MonitoringSample>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = WindowsMonitoringService.RunBrainWithCoordinatorAsync(clock, new(false),
            () => { passiveStarted.TrySetResult(); return passive.Task; }, null, cancel.Token, capture:null,
            delay:(by, token) => { token.ThrowIfCancellationRequested(); clock.Advance(by); return Task.CompletedTask; }, eligibility:optional);
        try
        {
            await passiveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            var result = await run.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BrainGameEligibilityState.Cancelled, result.GameEligibility!.State);
            Assert.Equal(0, source.Samples);
            optional.Dispose();
        }
        finally { cancel.Cancel(); passive.TrySetResult(BrainPressureCaptureTests.Poll(true)); }
        // The canceled passive operation did not start or keep the optional lane occupied.
        using var next = new BrainGameEligibilityObserver(clock, source, default, default);
        var fresh = next.BeginWindow(clock.GetTimestamp());
        next.ObserveAcceptedSlot(fresh, 0, BrainPressureCaptureTests.Poll(true), clock.GetTimestamp());
        await Assert.IsAssignableFrom<Task>(next.PendingRead).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, source.Samples);
    }

}
