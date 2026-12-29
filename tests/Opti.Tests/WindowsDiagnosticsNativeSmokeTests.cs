using System.Runtime.InteropServices;
using Opti.Workflow.Monitoring;
using Xunit.Abstractions;

namespace Opti.Tests;

/// <summary>Actual read-only service on an isolated CI Windows runner, never implicitly on a developer PC.</summary>
public sealed class WindowsDiagnosticsNativeSmokeTests(ITestOutputHelper output)
{
    [Fact]
    public async Task OptInRealFiveMinuteMonitorAndLocalReliabilityRead()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            Environment.GetEnvironmentVariable("OPTI_MONITORING_WINDOWS_FULL") != "1")
        {
            output.WriteLine("Native five-minute service not run (requires explicit isolated Windows x64 opt-in).");
            return;
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var result = await new WindowsMonitoringService().RunAsync(MonitoringDuration.Minutes5, null, limit.Token)
            .WaitAsync(TimeSpan.FromMinutes(7));
        Assert.False(result.Cancelled);
        Assert.Equal(MonitoringDuration.Minutes5, result.Duration);
        Assert.InRange(result.Elapsed, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(6));
        Assert.Equal(result.ExpectedSamples, result.AttemptedSamples + result.SkippedSamples);
        Assert.Equal(60, result.ExpectedSamples);
        Assert.True(result.Metrics.Single(m => m.Metric == MonitoringMetric.CpuPercent).ValidSamples > 0);
        Assert.True(result.Metrics.Single(m => m.Metric == MonitoringMetric.MemoryUsedPercent).ValidSamples > 0);
        Assert.Equal(MonitoringAvailability.Unavailable, result.Metrics.Single(m => m.Metric == MonitoringMetric.GpuUtilizationPercent).Availability);
        // Print coverage and availability only, never raw samples or identifying machine data.
        output.WriteLine($"Actual passive Windows x64 observation: attempted {result.AttemptedSamples}/{result.ExpectedSamples}, skipped {result.SkippedSamples}.");
        foreach (var m in result.Metrics) output.WriteLine($"{m.Metric}: {m.Availability}; valid {m.ValidSamples}/{result.ExpectedSamples}");
        var reliability = await new WindowsReliabilityEvidence().ReadAsync(result.StartedUtc, result.EndedUtc, limit.Token);
        Assert.Equal(result.EndedUtc.ToUniversalTime(), reliability.ReadThroughUtc);
        Assert.Equal(WindowsReliabilityEvidence.KnownSources.Count, reliability.Sources.Count);
        Assert.All(reliability.Sources, group =>
        {
            Assert.All(group.Events, row => Assert.True(WindowsReliabilityEvidence.IsAllowed(group.Source, row.EventId)));
            output.WriteLine($"Local retained event metadata query {group.Source}: {group.State}.");
        });
        // Distinguish a valid OS query with zero retained matches from a denied/unavailable native capability.
        // An entirely failed set (e.g. invalid XPath ABI) is not accepted as a positive smoke.
        Assert.Contains(reliability.Sources, source => source.State == ReliabilityQueryState.CompleteRetained);
        // An actual native process-counter snapshot on the isolated runner. No need to launch a browser or record identities.
        int build = Environment.OSVersion.Version.Build;
        int revision = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "UBR", 0) is int ubr ? ubr : 0;
        var memory = Opti.Native.ProcessMemoryNative.ReadSnapshot(build, revision);
        Assert.NotNull(memory);
        var projected = Opti.Analysis.Collectors.ProcessMemoryCollector.Project(memory!);
        Assert.NotNull(projected);
        Assert.True(projected!.IsValid);
        Assert.True(projected.StableProcesses > 0);
        Assert.True(projected.PrivateCommitCovered > 0 && projected.WorkingSetCovered > 0);
        output.WriteLine($"Actual local process counters: {projected.StableProcesses}/{projected.EnumeratedProcesses} stable; private resident {projected.PrivateResidentCovered}, commit {projected.PrivateCommitCovered}, shared-inclusive working set {projected.WorkingSetCovered}; browser groups {projected.Browsers.Count}.");
        output.WriteLine("No frame capture, optimizer action, raw event content, or export was performed.");
    }
}
