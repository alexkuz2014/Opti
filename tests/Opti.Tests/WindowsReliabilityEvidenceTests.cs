using Opti.Workflow.Monitoring;

namespace Opti.Tests;

public sealed class WindowsReliabilityEvidenceTests
{
    [Fact]
    public void FixedAllowlist_ExactWindow_AggregatesCodesNotPayloads()
    {
        var now = DateTimeOffset.UtcNow;
        var a = new ReliabilityCounts(ReliabilitySource.ResourceExhaustion, now.AddMinutes(-20), now);
        Assert.False(a.Accept(9999, now));
        Assert.False(a.Accept(2004, now.AddDays(-7).AddTicks(-1)));
        Assert.False(a.Accept(2004, now.AddTicks(1)));
        Assert.True(a.Accept(2004, now.AddDays(-7)));
        Assert.True(a.Accept(2004, now.AddDays(-1)));
        Assert.True(a.Accept(2004, now.AddMinutes(-20)));
        Assert.True(a.Accept(2004, now));
        var row = Assert.Single(a.Finish());
        Assert.Equal(4, row.Count7d);
        Assert.Equal(3, row.Count24h);
        Assert.Equal(2, row.CountDuring);
        Assert.Equal(now.ToUniversalTime(), row.LatestUtc);
        Assert.All(WindowsReliabilityEvidence.Queries, q => Assert.Contains("TimeCreated[timediff(@SystemTime) <= 691200000]", q));
        Assert.False(WindowsReliabilityEvidence.IsAllowed(ReliabilitySource.AppCrash, 2004));
    }
    [Fact]
    public void DnsClientAppendedLast_OnlyExactProviderCodeAndBoundedMetadata()
    {
        Assert.Equal(WindowsReliabilityEvidence.MaximumSourceRows,WindowsReliabilityEvidence.KnownSources.Count);
        Assert.Equal(WindowsReliabilityEvidence.KnownSources.Count,Enum.GetValues<ReliabilitySource>().Length);
        Assert.Equal(ReliabilitySource.DnsClient,WindowsReliabilityEvidence.KnownSources[^1]);
        var query=WindowsReliabilityEvidence.Queries[^1];
        Assert.Contains("Provider[@Name='Microsoft-Windows-DNS-Client']",query);
        Assert.Contains("EventID=1014",query);
        Assert.DoesNotContain("EventData",query);
        Assert.DoesNotContain("1014",string.Join("\n",WindowsReliabilityEvidence.Queries.Take(WindowsReliabilityEvidence.Queries.Count-1)));
        Assert.True(WindowsReliabilityEvidence.IsAllowed(ReliabilitySource.DnsClient,1014));
        Assert.False(WindowsReliabilityEvidence.IsAllowed(ReliabilitySource.AppCrash,1014));
        Assert.False(WindowsReliabilityEvidence.IsAllowed(ReliabilitySource.DnsClient,1000));
        var end=DateTimeOffset.UtcNow;var a=new ReliabilityCounts(ReliabilitySource.DnsClient,end.AddMinutes(-5),end);
        Assert.False(a.Accept(1000,end));
        Assert.False(a.Accept(1014,end.AddTicks(1)));
        Assert.True(a.Accept(1014,end.AddDays(-2)));
        for(int i=1;i<WindowsReliabilityEvidence.MaximumRecordsPerSource;i++)Assert.True(a.Accept(1014,end));
        Assert.False(a.Accept(1014,end));
        var row=Assert.Single(a.Finish());
        Assert.Equal(128,row.Count7d);Assert.Equal(127,row.CountDuring);
    }

    private static ReliabilitySourceSummary[] LegacyRows(DateTimeOffset through, ReliabilityEventCount[] hardware)=>
        WindowsReliabilityEvidence.KnownSources.Take(WindowsReliabilityEvidence.MaximumSourceRows-1).Select(source=>
            new ReliabilitySourceSummary(source,ReliabilityQueryState.CompleteRetained,source==ReliabilitySource.Hardware?hardware:[])).ToArray();

    [Fact]
    public void FrozenLegacyPairRequiresAllPriorRulesAndCannotAcquireLateMutation()
    {
        var end=DateTimeOffset.UtcNow;var start=end.AddMinutes(-5);var whole=start.AddMinutes(-5);
        var events=new[]{new ReliabilityEventCount(17,2,2,1,end)};
        var final=LegacyRows(end,events);var overall=LegacyRows(end,[new(17,2,2,2,end)]);
        Assert.Null(WindowsReliabilityEvidence.CaptureLegacyBeforeDns(start,end,whole,final[..^1],overall));
        Assert.Null(WindowsReliabilityEvidence.CaptureLegacyBeforeDns(start,end,whole,final,null));
        Assert.Null(WindowsReliabilityEvidence.CaptureLegacyBeforeDns(start,end,whole,final.Reverse().ToArray(),overall));
        var accepted=Assert.IsType<BrainReliabilityResult>(WindowsReliabilityEvidence.CaptureLegacyBeforeDns(start,end,whole,final,overall));
        events[0]=new(17,99,99,99,end);final[0]=new(ReliabilitySource.Hardware,ReliabilityQueryState.Failed,[]);
        overall[0]=new(ReliabilitySource.Hardware,ReliabilityQueryState.Failed,[]);
        Assert.Equal(start,accepted.LastWindow.MonitoringStartedUtc);Assert.Equal(whole,accepted.Overall!.MonitoringStartedUtc);
        Assert.Equal(1,Assert.Single(accepted.LastWindow.Sources[0].Events).CountDuring);
        Assert.Equal(2,Assert.Single(accepted.Overall.Sources[0].Events).CountDuring);
        foreach(var result in new[]{accepted.LastWindow,accepted.Overall})
        {
            Assert.Equal(WindowsReliabilityEvidence.MaximumSourceRows,result!.Sources.Count);
            var dns=result.Sources[^1];Assert.Equal(ReliabilitySource.DnsClient,dns.Source);
            Assert.Equal(ReliabilityQueryState.BudgetExceeded,dns.State);Assert.Empty(dns.Events);
        }
    }

    [Theory]
    [InlineData("dns-timeout")]
    [InlineData("pre-dns-timeout")]
    [InlineData("caller-cancelled")]
    [InlineData("fault")]
    [InlineData("success")]
    public async Task OptionalTimeoutReturnsOnlyAlreadyFrozenLegacyAndNeverLateDns(string scenario)
    {
        var end=DateTimeOffset.UtcNow;var start=end.AddMinutes(-5);
        var legacy=WindowsReliabilityEvidence.CaptureLegacyBeforeDns(start,end,null,LegacyRows(end,[new(17,1,1,1,end)]),null)!;
        BrainReliabilityResult NoData(ReliabilityQueryState state)=>new(new(end,start,end,
            WindowsReliabilityEvidence.KnownSources.Select(s=>new ReliabilitySourceSummary(s,state,[])).ToArray()),null);
        var worker=new TaskCompletionSource<BrainReliabilityResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fallback=new TaskCompletionSource<BrainReliabilityResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var caller=new CancellationTokenSource();
        using var workerCts=CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
        if(scenario!="pre-dns-timeout")fallback.SetResult(legacy);
        if(scenario=="caller-cancelled")caller.Cancel();
        var completed=new BrainReliabilityResult(legacy.LastWindow with {Sources=legacy.LastWindow.Sources.Take(WindowsReliabilityEvidence.MaximumSourceRows-1)
            .Append(new(ReliabilitySource.DnsClient,ReliabilityQueryState.CompleteRetained,[new(1014,2,2,2,end)])).ToArray()},null);
        if(scenario=="success")worker.SetResult(completed);
        if(scenario=="fault")worker.SetException(new InvalidOperationException("synthetic read failure"));
        var result=await WindowsReliabilityEvidence.AwaitReadAsync(worker.Task,fallback.Task,TimeSpan.Zero,workerCts,caller.Token,NoData);
        if(scenario=="success")
        {
            Assert.Same(completed,result);Assert.False(workerCts.IsCancellationRequested);return;
        }
        Assert.True(workerCts.IsCancellationRequested);
        if(scenario=="dns-timeout")
        {
            Assert.Same(legacy,result);Assert.NotEmpty(result.LastWindow.Sources[0].Events);
        }
        else
        {
            Assert.All(result.LastWindow.Sources,row=>Assert.Empty(row.Events));
            var state=scenario switch {"caller-cancelled"=>ReliabilityQueryState.Cancelled,"fault"=>ReliabilityQueryState.Failed,_=>ReliabilityQueryState.BudgetExceeded};
            Assert.All(result.LastWindow.Sources,row=>Assert.Equal(state,row.State));
        }
        // The helper returns without waiting for a blocked worker, while the actual caller
        // retains the process-wide lease through the worker continuation.
        if(scenario!="fault")Assert.False(worker.Task.IsCompleted);
        if(!fallback.Task.IsCompleted)fallback.SetResult(legacy);
        worker.TrySetResult(completed);
        Assert.Empty(result.LastWindow.Sources[^1].Events);
    }

    [Fact]
    public void FixedBound_MatchingEventsAreLowerBound()
    {
        var now = DateTimeOffset.UtcNow;
        var a = new ReliabilityCounts(ReliabilitySource.Hardware, now.AddMinutes(-5), now);
        for (int i = 0; i < WindowsReliabilityEvidence.MaximumRecordsPerSource; ++i) Assert.True(a.Accept(18, now));
        Assert.False(a.Accept(18, now));
        Assert.Equal(128, Assert.Single(a.Finish()).Count7d);
    }
    [Fact]
    public async Task InvalidWindowOrCancelled_ExplicitNoClaims()
    {
        var service = new WindowsReliabilityEvidence();
        var now = DateTimeOffset.UtcNow;
        var invalid = await service.ReadAsync(now.AddDays(-6), now);
        Assert.All(invalid.Sources, s => { Assert.Empty(s.Events); Assert.Equal(ReliabilityQueryState.Unavailable, s.State); });
        var stopped = await service.ReadAsync(now.AddMinutes(-5), now, new CancellationToken(true));
        Assert.All(stopped.Sources, s => Assert.Equal(ReliabilityQueryState.Cancelled, s.State));
    }
    [Fact]
    public void TwoExactScopesCountSameRetainedMetadataWithoutAttributionToLaterWindow()
    {
        var now = DateTimeOffset.UtcNow;
        var overallStart = now.AddMinutes(-10);
        var lastStart = now.AddMinutes(-5);
        var full = new ReliabilityCounts(ReliabilitySource.Hardware, overallStart, now);
        var last = new ReliabilityCounts(ReliabilitySource.Hardware, lastStart, now);
        foreach (var time in new[] { now.AddDays(-2), now.AddMinutes(-8), lastStart, now })
        { Assert.True(full.Accept(17, time)); Assert.True(last.Accept(17, time)); }
        var a = Assert.Single(full.Finish()); var b = Assert.Single(last.Finish());
        Assert.Equal(a.Count7d, b.Count7d);
        Assert.Equal(a.Count24h, b.Count24h);
        Assert.Equal(a.LatestUtc, b.LatestUtc);
        Assert.Equal(3, a.CountDuring);
        Assert.Equal(2, b.CountDuring);
        Assert.Equal(1, a.CountDuring - b.CountDuring);
    }

    [Fact]
    public async Task InvalidOrCancelledBrainScopesReturnBothExactUnavailableReceipts()
    {
        var service = new WindowsReliabilityEvidence();
        var now = DateTimeOffset.UtcNow;
        var invalid = await service.ReadBrainAsync(now.AddMinutes(-61), now.AddMinutes(-5), now);
        Assert.NotNull(invalid.Overall);
        Assert.Equal(now.AddMinutes(-61), invalid.Overall.MonitoringStartedUtc);
        Assert.Equal(now.AddMinutes(-5), invalid.LastWindow.MonitoringStartedUtc);
        Assert.All(invalid.Overall.Sources.Concat(invalid.LastWindow.Sources), row =>
        { Assert.Equal(ReliabilityQueryState.Unavailable, row.State); Assert.Empty(row.Events); });
        // Early cancellation, no real log read even on Windows.
        var cancelled = await service.ReadBrainAsync(now.AddMinutes(-10), now.AddMinutes(-5), now, new CancellationToken(true));
        Assert.All(cancelled.Overall!.Sources.Concat(cancelled.LastWindow.Sources), row =>
        { Assert.Equal(ReliabilityQueryState.Cancelled, row.State); Assert.Empty(row.Events); });
    }

    [Fact]
    public async Task NativeLocalLogRead_ReportsOnlyBoundedKnownIds()
    {
        // Native host access only on explicitly authorized disposable Windows CI/VM.
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("OPTI_MONITORING_WINDOWS_SMOKE") != "1") return;
        var now = DateTimeOffset.UtcNow;
        var result = await new WindowsReliabilityEvidence().ReadAsync(now.AddMinutes(-5), now).WaitAsync(TimeSpan.FromSeconds(12));
        Assert.Equal(WindowsReliabilityEvidence.KnownSources.Count, result.Sources.Count);
        Assert.Equal(result.Sources.Count, result.Sources.Select(s => s.Source).Distinct().Count());
        foreach (var source in result.Sources)
        {
            Assert.All(source.Events, r =>
            {
                Assert.True(WindowsReliabilityEvidence.IsAllowed(source.Source, r.EventId));
                Assert.InRange(r.CountDuring, 0, r.Count24h);
                Assert.InRange(r.Count24h, 0, r.Count7d);
                Assert.InRange(r.Count7d, 0, 128);
                Assert.InRange(r.LatestUtc!.Value, now.AddDays(-7), now);
            });
            if (!OperatingSystem.IsWindows()) Assert.Equal(ReliabilityQueryState.Unavailable, source.State);
        }
        // A Windows runner may deny access. That is not successful positive evidence and is reported as such.
    }
}
