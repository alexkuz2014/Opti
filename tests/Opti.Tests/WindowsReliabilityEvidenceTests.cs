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
