using System.Diagnostics;
using Opti.Analysis.Collectors;
using Opti.Core.Software;
using Opti.Workflow.Monitoring;
using Xunit.Abstractions;

namespace Opti.Tests;

[Collection("Owned security reader lifetime")]
public sealed class OwnedSecurityReaderDrainTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ExactLeaseSignalsOnlyActualReleaseAndIgnoresStaleOwner()
    {
        var gate = new OwnedReadDrainGate();
        Assert.True(gate.IsIdle);
        var first = Assert.IsType<OwnedReadDrainGate.Lease>(gate.TryAcquire());
        var a = gate.WaitUntilIdleAsync();
        var b = gate.WaitUntilIdleAsync();
        Assert.False(a.IsCompleted);
        Assert.False(b.IsCompleted);
        Assert.Null(gate.TryAcquire());
        first.Release();
        await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(5));
        var next = Assert.IsType<OwnedReadDrainGate.Lease>(gate.TryAcquire());
        var wait = gate.WaitUntilIdleAsync();
        first.Release();
        Assert.False(wait.IsCompleted);
        Assert.Null(gate.TryAcquire());
        next.Release();
        await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(gate.IsIdle);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ActualQuietDrainWaitsForBothLateReadersWithoutRestart(bool localFirst)
    {
        var source = new WindowsSecurityEvidence();
        await source.WaitForQuietDrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        using var cancel = new CancellationTokenSource();
        using var localRelease = new ManualResetEventSlim();
        using var defenderRelease = new ManualResetEventSlim();
        var localEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var defenderEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int localCalls = 0, defenderCalls = 0, oldPolls = 0;
        var local = WindowsSecurityEvidence.ReadBoundedAsync(_ =>
        {
            Interlocked.Increment(ref localCalls); localEntered.TrySetResult();
            if (!localRelease.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return new(new(SecurityEvidenceCoverage.Complete, SecurityCenterAntivirusHealth.Good),
                new(SecurityEvidenceCoverage.CompleteRetained, 0, 0, 0));
        }, cancel.Token);
        var defender = DefenderEvidence.ReadBoundedAsync(_ =>
        {
            Interlocked.Increment(ref defenderCalls); defenderEntered.TrySetResult();
            if (!defenderRelease.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return new(new DateOnly(2026, 12, 29), true, true, 0, null);
        }, cancel.Token);
        async Task LegacyDrain()
        {
            while (!source.IsQuietReadIdle)
            {
                Interlocked.Increment(ref oldPolls);
                await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
        }
        try
        {
            await Task.WhenAll(localEntered.Task, defenderEntered.Task).WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            Assert.Equal(SecurityEvidenceCoverage.Cancelled, (await local).Center.Coverage);
            Assert.Null(await defender);
            Assert.False(source.IsQuietReadIdle);
            var actual = source.WaitForQuietDrainAsync();
            var concurrentObserver = source.WaitForQuietDrainAsync();
            var legacy = LegacyDrain(); // old 1-s timer loop: same held readers, no extra native reads
            Assert.False(actual.IsCompleted);
            Assert.False(concurrentObserver.IsCompleted);
            Assert.Equal(1, oldPolls);
            Assert.Equal(SecurityEvidenceCoverage.BudgetExceeded,
                (await WindowsSecurityEvidence.ReadBoundedAsync(_ => { Interlocked.Increment(ref localCalls); throw new Exception(); }, default)).Center.Coverage);
            Assert.Null(await DefenderEvidence.ReadBoundedAsync(_ => { Interlocked.Increment(ref defenderCalls); return null; }, default));
            if (localFirst)
            {
                localRelease.Set();
                // Defender still held; actual quiet-drain may not complete.
                Assert.True(DefenderEvidence.CurrentReadInFlight);
            }
            else defenderRelease.Set();
            await Task.Delay(150);
            Assert.False(actual.IsCompleted);
            Assert.False(concurrentObserver.IsCompleted);
            var finalRelease = Stopwatch.GetTimestamp();
            localRelease.Set(); defenderRelease.Set();
            await Task.WhenAll(actual, concurrentObserver).WaitAsync(TimeSpan.FromSeconds(5));
            var signalledMs = Stopwatch.GetElapsedTime(finalRelease).TotalMilliseconds;
            await legacy.WaitAsync(TimeSpan.FromSeconds(5));
            var legacyMs = Stopwatch.GetElapsedTime(finalRelease).TotalMilliseconds;
            Assert.True(source.IsQuietReadIdle);
            Assert.Equal(1, localCalls);
            Assert.Equal(1, defenderCalls);
            // Timing is observation, not a hard speed threshold, and says nothing about game FPS.
            output.WriteLine($"OWNED_SECURITY_DRAIN localFirst={localFirst}; signalAfterReleaseMs={signalledMs:F2}; legacyAfterReleaseMs={legacyMs:F2}; legacyTimers={oldPolls}; newPeriodicTimers=0; readers={localCalls + defenderCalls}");
        }
        finally
        {
            localRelease.Set(); defenderRelease.Set();
            await source.WaitForQuietDrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
