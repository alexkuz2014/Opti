namespace Opti.Core.Profile;

public enum HardwareSnapshotCoverage { Unknown, Available, Partial, Unavailable, Failed, LimitReached, BudgetElapsed, Busy }
public enum HardwareDiskHealth { Healthy, Warning, Unhealthy }
public enum HardwareDiskBus { Unknown, Sata, Sas, Nvme, Usb, Virtual }
public enum HardwareDiskOperation { Unknown, Ok, Degraded, PredictiveFailure, Error, NonRecoverableError, NoContact, LostCommunication, FailedMedia }

/// <summary>SMBIOS/WMI reported speed, not measured per-core frequency, maximum boost or throttling.</summary>
public sealed record HardwareCpuClock(int Ordinal, int? ReportedCurrentMhz, int? ReportedMaximumMhz);
/// <summary>Device-reported cumulative errors from one qualified relation only; not a counter delta or stable cross-snapshot identity.</summary>
public sealed record HardwareDiskUncorrectedErrors(HardwareSnapshotCoverage Coverage, ulong? Reads, ulong? Writes);
/// <summary>Device-reported request latency maxima, in milliseconds. These are resettable
/// provider history, not samples taken during the current window or an elapsed-time series.</summary>
public sealed record HardwareDiskLatencyMaxima(HardwareSnapshotCoverage Coverage, ulong? ReadMs, ulong? WriteMs, ulong? FlushMs)
{
    // Conservative data-quality bound, not a hardware limit or latency SLO.
    public const ulong MaximumAcceptedMilliseconds = 7UL * 24 * 60 * 60 * 1000;
    public const ulong AdvisoryThresholdMilliseconds = 10_000;
}
public sealed record HardwareDiskBehavior(int Ordinal, DiskMediaType MediaType, HardwareDiskBus Bus,
    HardwareDiskHealth? Health, IReadOnlyList<HardwareDiskOperation>? OperationalStatus,
    HardwareSnapshotCoverage ReliabilityCoverage, int? TemperatureC, int? ReportedTemperatureLimitC, int? WearPercent,
    HardwareDiskUncorrectedErrors? UncorrectedErrors = null, HardwareDiskLatencyMaxima? LatencyMaxima = null);
public sealed record HardwareMemoryBehavior(long? PhysicalTotalBytes, long? PhysicalAvailableBytes,
    long? CommitTotalBytes, long? CommitLimitBytes);
public sealed record HardwarePowerBehavior(bool? OnAcPower, bool? BatteryPresentReported, int? BatteryChargePercent);

/// <summary>Bounded local hardware facts, not simultaneous game samples. No raw device identifiers,
/// paths, names, model, serial, SMART dump or independent diagnosis of lag. Unknown is never zero.</summary>
public sealed record HardwareBehaviorSnapshot(DateTimeOffset StartedUtc, DateTimeOffset EndedUtc,
    HardwareSnapshotCoverage CpuCoverage, IReadOnlyList<HardwareCpuClock>? CpuClocks,
    HardwareSnapshotCoverage DiskCoverage, IReadOnlyList<HardwareDiskBehavior>? Disks,
    HardwareSnapshotCoverage MemoryCoverage, HardwareMemoryBehavior? Memory,
    HardwareSnapshotCoverage PowerCoverage, HardwarePowerBehavior? Power,
    HardwareSnapshotCoverage AcpiCoverage, double? WarmestAcpiZoneC)
{
    public HardwareSnapshotCoverage GpuTemperatureCoverage => HardwareSnapshotCoverage.Unavailable;
    public HardwareSnapshotCoverage GpuPowerCoverage => HardwareSnapshotCoverage.Unavailable;
    public HardwareSnapshotCoverage FanCoverage => HardwareSnapshotCoverage.Unavailable;
    public HardwareSnapshotCoverage CpuPackageTemperatureCoverage => HardwareSnapshotCoverage.Unavailable;
    public double? GpuTemperatureC => null;
    public double? GpuPowerWatts => null;
    public double? FanRpm => null;
    public double? CpuPackageTemperatureC => null;
    public bool CanEstablishThrottle => false;
    public bool CanClaimPerformanceEffect => false;
    public static HardwareBehaviorSnapshot Unavailable(DateTimeOffset start,DateTimeOffset end,HardwareSnapshotCoverage state) =>
        new(start,end,state,null,state,null,state,null,state,null,state,null);
}
