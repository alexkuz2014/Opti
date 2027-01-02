using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class MonitoringDispatchBudgetTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddYears(55).AddTicks(_ticks);
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
        public Task Delay(TimeSpan by, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Advance(by); return Task.CompletedTask; }
    }

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);
    private static MonitoringSample Sample(int cpu)
    {
        var sample = MonitoringSample.Unknown();
        sample[MonitoringMetric.CpuPercent] = MetricReading.Valid(cpu);
        return sample;
    }

    [Theory]
    [InlineData(0, 0, true, 4)]
    [InlineData(2, 1, true, 2)]
    [InlineData(2, 2, true, 2)] // exactly four seconds, still inside the half-open five-second slot
    [InlineData(2, 2.5, false, 2)] // a late observer cannot credit the stale sample
    [InlineData(4.5, 0, false, -1)] // no fresh wait after exhausted dispatch
    public async Task ActualRunnerChargesDispatchAndWaitToOneBudgetWithoutChangingSlotCount(
        double dispatchSeconds, double waitSeconds, bool accepted, double expectedWait)
    {
        var clock = new Clock();
        int reads = 0;
        var firstWaits = new List<TimeSpan>();
        var runner = new MonitoringRunner(clock, clock.Delay, (task, timeout, token) =>
        {
            if (reads == 1) { firstWaits.Add(timeout); clock.Advance(S(waitSeconds)); }
            return task;
        });
        var result = await runner.RunAsync(MonitoringDuration.Minutes5, () =>
        {
            if (++reads == 1) clock.Advance(S(dispatchSeconds));
            return Task.FromResult(Sample(reads == 1 ? 99 : 20));
        }, null, default);
        if (expectedWait < 0) Assert.Empty(firstWaits);
        else Assert.Equal(S(expectedWait), Assert.Single(firstWaits));
        Assert.False(result.Cancelled);
        Assert.Equal(60, reads);
        Assert.Equal(60, result.AttemptedSamples);
        Assert.Equal(0, result.SkippedSamples);
        Assert.Equal(S(300), result.Elapsed);
        var cpu = Assert.Single(result.Metrics, m=>m.Metric==MonitoringMetric.CpuPercent);
        Assert.Equal(accepted ? 60 : 59, cpu.ValidSamples);
        Assert.Equal(accepted ? 0 : 1, cpu.FailedSamples);
        Assert.Equal(accepted ? 99d : 20d, cpu.Maximum);
        var ledger = Assert.IsType<MonitoringTimingLedger>(MonitoringTimingLedger.ForExactResult(result));
        Assert.Equal(accepted ? MonitoringSlotState.Completed : MonitoringSlotState.Failed, ledger.Slots[0].State);
        Assert.All(ledger.Slots.Skip(1), slot=>Assert.Equal(MonitoringSlotState.Completed,slot.State));
        if (!accepted) Assert.All(ledger.Slots[0].Metrics, metric=>Assert.Null(metric.Value));
    }

    [Fact]
    public async Task ExhaustedDispatchDoesNotWaitOnUnfinishedReadOrStartAnotherWhileWorkerBusy()
    {
        var clock = new Clock();
        var pending = new TaskCompletionSource<MonitoringSample>(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests=0, providerStarts=0, waits=0;
        var runner=new MonitoringRunner(clock,clock.Delay,(task,timeout,ct)=>{waits++;return task;});
        var result=await runner.RunAsync(MonitoringDuration.Minutes5,()=>
        {
            requests++;
            if(requests==1){providerStarts++;clock.Advance(S(4));return pending.Task;}
            if(requests==2)return null; // actual worker still busy; no repeated native dispatch
            if(requests==3)pending.SetResult(Sample(99)); // late original task finishes, never credited
            providerStarts++;return Task.FromResult(Sample(20));
        },null,default);
        Assert.Equal(60,requests);Assert.Equal(59,providerStarts);Assert.Equal(58,waits);
        Assert.Equal(59,result.AttemptedSamples);Assert.Equal(1,result.SkippedSamples);
        var cpu=Assert.Single(result.Metrics,m=>m.Metric==MonitoringMetric.CpuPercent);
        Assert.Equal(1,cpu.FailedSamples);Assert.Equal(58,cpu.ValidSamples);Assert.Equal(20d,cpu.Maximum);
        var ledger=Assert.IsType<MonitoringTimingLedger>(MonitoringTimingLedger.ForExactResult(result));
        Assert.Equal(MonitoringSlotState.Failed,ledger.Slots[0].State);
        Assert.Equal(MonitoringSlotState.Skipped,ledger.Slots[1].State);
    }

    [Fact]
    public async Task CancellationDuringSlowDispatchRemainsUnknownWithoutWaitingOrSchedulingFutureSlots()
    {
        using var cts=new CancellationTokenSource();
        var clock=new Clock();int reads=0,waits=0;
        var result=await new MonitoringRunner(clock,clock.Delay,(task,timeout,ct)=>{waits++;return task;})
            .RunAsync(MonitoringDuration.Minutes5,()=>
            {
                reads++;clock.Advance(S(4.5));cts.Cancel();return Task.FromResult(Sample(99));
            },null,cts.Token);
        Assert.True(result.Cancelled);Assert.Equal(1,reads);Assert.Equal(0,waits);
        Assert.Equal(1,result.AttemptedSamples);Assert.Equal(0,result.SkippedSamples);
        var cpu=Assert.Single(result.Metrics,m=>m.Metric==MonitoringMetric.CpuPercent);
        Assert.Equal(1,cpu.UnknownSamples);Assert.Equal(0,cpu.ValidSamples);
        var ledger=Assert.IsType<MonitoringTimingLedger>(MonitoringTimingLedger.ForExactResult(result));
        Assert.Equal(MonitoringSlotState.Unknown,ledger.Slots[0].State);
        Assert.All(ledger.Slots.Skip(1),s=>Assert.Equal(MonitoringSlotState.NotScheduled,s.State));
    }
}
