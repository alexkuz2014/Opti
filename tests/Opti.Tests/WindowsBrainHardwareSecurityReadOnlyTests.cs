using System.Runtime.InteropServices;
using Opti.Core.Profile;
using Opti.Native;
using Opti.Workflow.Monitoring;
using Xunit.Abstractions;

namespace Opti.Tests;

/// <summary>Separate qualification on an isolated hosted Windows x64 test worker.
/// No configuration changes, scan, child process launch, or user-PC execution.
/// An ordinary test invocation emits no qualification receipt.</summary>
public sealed class WindowsBrainHardwareSecurityReadOnlyTests(ITestOutputHelper output)
{
    internal const string Gate = "OPTI_BRAIN_HOSTED_READONLY_QUALIFICATION";

    private bool Enabled()
    {
        if (Environment.GetEnvironmentVariable(Gate) != "1") return false;
        Assert.True(OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64,
            "Explicit read-only qualification requires Windows x64.");
        Assert.Equal("true", Environment.GetEnvironmentVariable("GITHUB_ACTIONS"));
        Assert.Equal("github-hosted", Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT"));
        Assert.NotEqual("1", Environment.GetEnvironmentVariable("OPTI_BRAIN_WINDOWS_FULL"));
        Assert.NotEqual("1", Environment.GetEnvironmentVariable("OPTI_MONITORING_WINDOWS_FULL"));
        return true;
    }

    [Fact]
    public async Task OptInHardwareSnapshotActualMemoryAndTypedOptionalCoverage()
    {
        if (!Enabled()) return;
        var start = DateTimeOffset.UtcNow;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var r = await new HardwareBehaviorSnapshotService().ReadAsync(limit.Token).WaitAsync(TimeSpan.FromSeconds(22));
        var end = DateTimeOffset.UtcNow;
        Assert.True(start <= r.StartedUtc && r.StartedUtc <= r.EndedUtc && r.EndedUtc <= end);
        Assert.Equal(HardwareSnapshotCoverage.Available, r.MemoryCoverage);
        var m = Assert.IsType<HardwareMemoryBehavior>(r.Memory);
        // Actual K32GetPerformanceInfo fields must all be valid. A zero available/commit count
        // is not a missing value; physical total and commit limit must be positive.
        Assert.True(m.PhysicalTotalBytes is >0 && m.PhysicalAvailableBytes is >=0 &&
            m.PhysicalAvailableBytes <= m.PhysicalTotalBytes && m.CommitLimitBytes is >0 &&
            m.CommitTotalBytes is >=0 && m.CommitTotalBytes <= m.CommitLimitBytes);
        Assert.True(Enum.IsDefined(r.CpuCoverage) && Enum.IsDefined(r.DiskCoverage) &&
            Enum.IsDefined(r.PowerCoverage) && Enum.IsDefined(r.AcpiCoverage));
        Assert.False(r.CanEstablishThrottle || r.CanClaimPerformanceEffect);
        Assert.True(r.GpuTemperatureCoverage == HardwareSnapshotCoverage.Unavailable && r.GpuTemperatureC is null &&
            r.GpuPowerCoverage == HardwareSnapshotCoverage.Unavailable && r.GpuPowerWatts is null &&
            r.FanCoverage == HardwareSnapshotCoverage.Unavailable && r.FanRpm is null &&
            r.CpuPackageTemperatureCoverage == HardwareSnapshotCoverage.Unavailable && r.CpuPackageTemperatureC is null);
        var cpuFields = r.CpuClocks?.Sum(c => (c.ReportedCurrentMhz.HasValue ? 1 : 0) +
            (c.ReportedMaximumMhz.HasValue ? 1 : 0)) ?? 0;
        var diskFields = r.Disks?.Sum(d => (d.MediaType != DiskMediaType.Unknown ? 1 : 0) +
            (d.Bus != HardwareDiskBus.Unknown ? 1 : 0) + (d.Health.HasValue ? 1 : 0) +
            (d.OperationalStatus?.Any(s => s != HardwareDiskOperation.Unknown) == true ? 1 : 0) +
            (d.TemperatureC.HasValue ? 1 : 0) + (d.ReportedTemperatureLimitC.HasValue ? 1 : 0) +
            (d.WearPercent.HasValue ? 1 : 0)) ?? 0;
        Assert.InRange(r.CpuClocks?.Count ?? 0, 0, 8);
        Assert.InRange(r.Disks?.Count ?? 0, 0, 16);
        Assert.InRange(cpuFields, 0, 16);
        Assert.InRange(diskFields, 0, 112);
        Assert.Equal(r.CpuCoverage is HardwareSnapshotCoverage.Available or HardwareSnapshotCoverage.Partial, cpuFields > 0);
        // The V1 hardware marker retains its original seven inventory fields per disk.
        // New cumulative counters provide independent optional coverage, not cross-snapshot identity.
        var counterRows=r.Disks?.Select(d=>Assert.IsType<HardwareDiskUncorrectedErrors>(d.UncorrectedErrors)).ToArray()??[];
        int counterFields=0,zeros=0;
        foreach(var e in counterRows)
        {
            Assert.True(Enum.IsDefined(e.Coverage));
            Assert.NotEqual(ulong.MaxValue,e.Reads);Assert.NotEqual(ulong.MaxValue,e.Writes);
            int fields=(e.Reads.HasValue?1:0)+(e.Writes.HasValue?1:0);
            if(fields>0)Assert.Equal(fields==2?HardwareSnapshotCoverage.Available:HardwareSnapshotCoverage.Partial,e.Coverage);
            else Assert.False(e.Coverage is HardwareSnapshotCoverage.Available or HardwareSnapshotCoverage.Partial);
            counterFields+=fields;zeros+=(e.Reads==0?1:0)+(e.Writes==0?1:0);
        }
        Assert.InRange(counterRows.Length,0,16);Assert.InRange(counterFields,0,32);Assert.InRange(zeros,0,counterFields);
        Assert.Equal(r.DiskCoverage is HardwareSnapshotCoverage.Available or HardwareSnapshotCoverage.Partial, diskFields+counterFields > 0);
        var legacyDiskCoverage=diskFields==0&&counterFields>0?HardwareSnapshotCoverage.Unavailable:r.DiskCoverage;
        Assert.Equal(legacyDiskCoverage is HardwareSnapshotCoverage.Available or HardwareSnapshotCoverage.Partial,diskFields>0);
        int available=counterRows.Count(e=>e.Coverage==HardwareSnapshotCoverage.Available),partial=counterRows.Count(e=>e.Coverage==HardwareSnapshotCoverage.Partial),
            unavailable=counterRows.Count(e=>e.Coverage==HardwareSnapshotCoverage.Unavailable),failed=counterRows.Count(e=>e.Coverage==HardwareSnapshotCoverage.Failed);
        int other=counterRows.Length-available-partial-unavailable-failed;
        Assert.InRange(other,0,counterRows.Length); Assert.Equal(2*available+partial,counterFields);
        var powerFields = (r.Power?.OnAcPower.HasValue == true ? 1 : 0) +
            (r.Power?.BatteryPresentReported.HasValue == true ? 1 : 0) +
            (r.Power?.BatteryChargePercent.HasValue == true ? 1 : 0);
        Assert.Equal(r.PowerCoverage is HardwareSnapshotCoverage.Available or HardwareSnapshotCoverage.Partial, powerFields > 0);
        Assert.True(r.Power?.BatteryChargePercent is null or (>=0 and <=100));
        Assert.True(r.WarmestAcpiZoneC is null or (>0 and <120));
        Assert.Equal(r.AcpiCoverage is HardwareSnapshotCoverage.Available or HardwareSnapshotCoverage.Partial, r.WarmestAcpiZoneC.HasValue);
        // Marker uses only enums and bounded counts, no machine values.
        output.WriteLine($"OPTI_HOSTED_RO_HARDWARE_V1=memory:4;cpu:{r.CpuCoverage},{cpuFields};disk:{legacyDiskCoverage},{diskFields};power:{r.PowerCoverage},{powerFields};acpi:{r.AcpiCoverage},{(r.WarmestAcpiZoneC.HasValue ? 1 : 0)};unsupported:4");
        // Only counts/coverage. No raw device identities, absolute error counts, or sensor readings.
        output.WriteLine($"OPTI_HOSTED_RO_STORAGE_COUNTER_V1=disks:{counterRows.Length};available:{available};partial:{partial};unavailable:{unavailable};failed:{failed};other:{other};fields:{counterFields};zero:{zeros};crossSnapshot:0");
    }

    [Fact]
    public async Task OptInSecurityStatusAndRetainedEventsTypedCoverage()
    {
        if (!Enabled()) return;
        var start = DateTimeOffset.UtcNow;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var r = await new WindowsSecurityEvidence().ReadAsync(limit.Token).WaitAsync(TimeSpan.FromSeconds(17));
        Assert.True(start <= r.ReadThroughUtc && r.ReadThroughUtc <= DateTimeOffset.UtcNow);
        var center = r.SecurityCenter;
        var defender = r.Defender;
        var events = r.DefenderEvents24h;
        Assert.True(Enum.IsDefined(center.Coverage) && Enum.IsDefined(defender.Coverage) && Enum.IsDefined(events.Coverage));
        Assert.True(center.Coverage is SecurityEvidenceCoverage.Complete or SecurityEvidenceCoverage.Unavailable or
            SecurityEvidenceCoverage.AccessDenied or SecurityEvidenceCoverage.Failed or SecurityEvidenceCoverage.BudgetExceeded or SecurityEvidenceCoverage.Cancelled);
        Assert.Equal(center.Coverage == SecurityEvidenceCoverage.Complete, center.Health.HasValue);
        Assert.True(center.Health is null || Enum.IsDefined(center.Health.Value));
        int fields = (defender.Antivirus.HasValue ? 1 : 0) + (defender.RealTime.HasValue ? 1 : 0) + (defender.ActiveTypes.HasValue ? 1 : 0);
        Assert.True(defender.Coverage is SecurityEvidenceCoverage.Complete or SecurityEvidenceCoverage.Partial or SecurityEvidenceCoverage.Unavailable or SecurityEvidenceCoverage.Cancelled);
        Assert.Equal(defender.Coverage == SecurityEvidenceCoverage.Complete, fields == 3);
        Assert.Equal(defender.Coverage == SecurityEvidenceCoverage.Partial, fields is >0 and <3);
        Assert.True(defender.ActiveTypes is null or (>=0 and <=256));
        Assert.NotEqual(SecurityEvidenceCoverage.Complete, events.Coverage);
        var counts = new[] { events.DetectionRecords, events.ActionRecords, events.ActionFailureRecords };
        Assert.All(counts, n => Assert.True(n is null or (>=0 and <=128)));
        Assert.InRange(counts.Sum(n => n ?? 0), 0, 128);
        if (events.Coverage == SecurityEvidenceCoverage.CompleteRetained)
            Assert.All(counts, n => Assert.True(n.HasValue));
        else
            Assert.All(counts, n => Assert.True(n is null or >0));
        // No health/product name, detection/action counts or raw record payload. A receipt can
        // legitimately qualify unavailable sources; availability is separately visible, never inferred.
        output.WriteLine($"OPTI_HOSTED_RO_SECURITY_V1=center:{center.Coverage},{(center.Health.HasValue ? 1 : 0)};defender:{defender.Coverage},{fields};events:{events.Coverage},{counts.Count(n => n.HasValue)}");
    }

    [Fact]
    public async Task OptInActualOwnedTestHostSameHeldPair()
    {
        if (!Enabled()) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        // Exact existing test worker only. Do not start a child or manufacture a positive CPU delta.
        // Revision zero intentionally does not assume EX2 on older OS builds.
        var native = ProcessMemoryNative.CreateIdleProcessSource(Environment.OSVersion.Version.Build, 0);
        var owned = new OwnedTestHostSource(native, Environment.ProcessId);
        var lease = ProcessResourceObservationLease.Shared.TryAcquire();
        Assert.True(lease is not null, "Own read-only qualification requires exclusive observation admission.");
        var token = limit.Token;
        Task<IdleProcessAttributionEvidence> worker;
        try
        {
            // Keep the shared observation lease until actual cleanup even if a native read
            // outlives the managed deadline. Workflow also has an independent job timeout.
            worker = Task.Run(async () =>
            {
                try
                {
                    return await IdleProcessAttributionCollector.ReadAsync(owned, TimeProvider.System,
                        (duration, ct) => Task.Delay(duration, ct), token);
                }
                finally { lease!.Dispose(); }
            });
        }
        catch { lease!.Dispose(); throw; }
        var r = await worker.WaitAsync(TimeSpan.FromSeconds(9));
        Assert.True(r.State is WorkloadResourceState.CompleteInitialCohort or WorkloadResourceState.Partial);
        var c = Assert.IsType<IdleProcessCoverage>(r.Coverage);
        Assert.True(owned.OwnEnumerated && owned.OpenCalls == 1 && c.InitialCandidates == 1 &&
            c.AttemptedHandles == 1 && c.PairedProcesses == 1 && c.CpuCovered == 1 && c.PrivateCommitCovered == 1);
        Assert.Single(r.Rows);
        var row = r.Rows[0];
        Assert.InRange(row.PairedMilliseconds, 1500, 6000);
        Assert.True(row.CpuCapacityPercent is >=0 and <=100);
        Assert.True(row.PrivateCommit is { FirstBytes: >0, LastBytes: >0 });
        Assert.False(r.CanAuthorizeProcessAction || r.ProvesIdleOrBackgroundActivity || r.ProvesGameFrameEffectOrCause ||
            r.ProvesPhysicalDiskOrNetworkAttribution || r.ProvesInstalledIdentityOrSigner);
        output.WriteLine("OPTI_HOSTED_RO_OWN_PAIR_V1=enumerated:1;opened:1;paired:1;cpu:1;commit:1;action:0");
    }

    // Test-only filter keeps the actual native enumeration/cutoff and actual held read handle,
    // but admits only the current test worker. No PID/path/name is emitted or persisted.
    private sealed class OwnedTestHostSource(IIdleProcessSource source, int ownPid) : IIdleProcessSource
    {
        internal bool OwnEnumerated { get; private set; }
        internal int OpenCalls { get; private set; }
        public IdleProcessEnumeration Enumerate(long beforeEnumerationFileTime, Func<bool> stop)
        {
            var full = source.Enumerate(beforeEnumerationFileTime, stop);
            var own = full.Candidates.Where(x => x.Pid == ownPid).ToArray();
            OwnEnumerated = full.Succeeded && full.Complete && !full.LimitReached &&
                own.Length == 1 && !own[0].Ambiguous;
            return full with { Succeeded = OwnEnumerated, Candidates = OwnEnumerated ? own : [] };
        }
        public int? ReadLogicalProcessorCount() => source.ReadLogicalProcessorCount();
        public IdleProcessOpened Open(int pid)
        {
            if (pid != ownPid || !OwnEnumerated || OpenCalls != 0)
                return new(null, WorkloadPairOutcome.Unavailable);
            OpenCalls++;
            return source.Open(pid);
        }
    }
}
