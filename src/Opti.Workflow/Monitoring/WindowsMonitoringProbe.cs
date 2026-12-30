using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Opti.Native;

namespace Opti.Workflow.Monitoring;

/// <summary>Local passive counters only; no process inspection, event sessions, IO test or network probes.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsMonitoringProbe : IMonitoringProbe
{
    private PdhSystemCounters? _pdh;
    private bool _initializationAttempted;
    private MetricReading _pdhInitializationFailure = MetricReading.Unknown;
    private readonly NetworkRateTracker _network = new();
    private readonly WindowsIdleInputProbe _idleInput = new();
    internal static readonly TimeSpan MaximumRateGap = MonitoringRunner.Interval * 2;

    public MonitoringSample Read(CancellationToken cancellationToken)
    {
        var result = MonitoringSample.Unknown();
        cancellationToken.ThrowIfCancellationRequested();
        // One existing GetSystemPowerStatus read within this budgeted poll. No extra timers,
        // power-control calls, charge/remaining-life retention or background provider.
        result.PowerSource = ReadPowerSource(static () =>
        {
            var status = PowerNative.GetStatus(out bool noBatteryConfirmed, out bool batteryConfirmed);
            return (status.OnAc, batteryConfirmed, noBatteryConfirmed);
        });
        cancellationToken.ThrowIfCancellationRequested();
        try { FillMemory(result, MemoryNative.ReadPerformance()); }
        catch (Exception ex) { FillMemoryError(result, ClassifyException(ex)); }
        cancellationToken.ThrowIfCancellationRequested();
        ReadNetwork(result, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (!_initializationAttempted)
            {
                _initializationAttempted = true;
                (_pdh, _pdhInitializationFailure) = PdhSystemCounters.Open();
            }
            if (_pdh is not null) _pdh.Read(result, cancellationToken);
            else PdhSystemCounters.FillError(result, _pdhInitializationFailure);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var status = ClassifyException(ex);
            _pdhInitializationFailure = status;
            PdhSystemCounters.FillError(result, status);
        }
        cancellationToken.ThrowIfCancellationRequested();
        // One categorical observation within the same accepted system polling budget.
        // No last-input tick, session ID or raw activity timestamp enters the sample.
        result.InputActivity = _idleInput.Read();
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    internal static PowerSourceReading ReadPowerSource(Func<(bool? OnAc, bool BatteryConfirmed, bool NoBatteryConfirmed)> read)
    {
        try
        {
            var status = read();
            // ACLineStatus 1 is online; 0 is offline, not necessarily a battery.
            // PowerNative separately qualifies only documented battery flags.
            return status.OnAc switch
            {
                true => PowerSourceReading.Ac,
                false when status.BatteryConfirmed && !status.NoBatteryConfirmed => PowerSourceReading.Battery,
                false => PowerSourceReading.AcOfflineBatteryUnconfirmed,
                _ => PowerSourceReading.Unknown,
            };
        }
        catch (Exception) { return PowerSourceReading.Unknown; } // no native error text or false battery/AC reading
    }

    internal static MetricReading ClassifyException(Exception ex) => ex is PlatformNotSupportedException or
        DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or NotSupportedException
        ? MetricReading.Unavailable : MetricReading.Failed;

    internal static void FillMemory(MonitoringSample target, MemoryPerformanceReading? memory)
    {
        if (memory is not { } entry) { FillMemoryError(target, MetricReading.Failed); return; }
        if (entry.PhysicalTotalBytes is > 0 && entry.PhysicalAvailableBytes is >= 0 &&
            entry.PhysicalAvailableBytes <= entry.PhysicalTotalBytes)
        {
            target[MonitoringMetric.MemoryUsedPercent] = MetricReading.Valid(
                100.0 * (entry.PhysicalTotalBytes.Value - entry.PhysicalAvailableBytes.Value) / entry.PhysicalTotalBytes.Value);
            target[MonitoringMetric.MemoryAvailableMiB] = MetricReading.Valid(entry.PhysicalAvailableBytes.Value / 1048576.0);
        }
        if (entry.CommitLimitBytes is > 0 && entry.CommitTotalBytes is >= 0 && entry.CommitTotalBytes <= entry.CommitLimitBytes)
            target[MonitoringMetric.CommitUsedPercent] = MetricReading.Valid(100.0 * entry.CommitTotalBytes.Value / entry.CommitLimitBytes.Value);
    }

    private static void FillMemoryError(MonitoringSample target, MetricReading status)
    {
        target[MonitoringMetric.MemoryUsedPercent] = target[MonitoringMetric.MemoryAvailableMiB] =
            target[MonitoringMetric.CommitUsedPercent] = status;
    }

    private void ReadNetwork(MonitoringSample target, CancellationToken cancellationToken)
    {
        MetricReading received, sent;
        target.LinkCounters = LinkCounterSample.Unknown;
        try
        {
            var snapshot = new Dictionary<string, InterfaceBytes>(StringComparer.OrdinalIgnoreCase);
            var linkRows = new Dictionary<string, LinkCounters>(StringComparer.OrdinalIgnoreCase);
            LinkCounterState linkState = LinkCounterState.Captured;
            var start = Stopwatch.GetTimestamp();
            var interfaces = NetworkInterface.GetAllNetworkInterfaces();
            if (interfaces.Length > NetworkRateTracker.MaxInterfaces)
            { _network.Reset(); received = sent = MetricReading.Unknown; }
            else
            {
                bool valid = true;
                foreach (var adapter in interfaces)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        continue;
                    // The ID is only an ephemeral, in-memory continuity key. No names/address/ID enter any sample, result,
                    // log or error; never call the adapter's network, address or configuration methods.
                    var key = adapter.Id;
                    var counters = adapter.GetIPStatistics();
                    if (string.IsNullOrEmpty(key) || key.Length > 512 ||
                        !snapshot.TryAdd(key, new(counters.BytesReceived, counters.BytesSent))) { valid = false; break; }
                    // Read the same managed statistics object; no additional adapter/provider call.
                    // An unavailable or malformed optional field does not invalidate legacy byte counters.
                    var linkRead = LinkCounterSample.Read(counters);
                    if (linkRead.State != LinkCounterState.Captured)
                    {
                        if (linkRead.State == LinkCounterState.Failed || linkState == LinkCounterState.Captured ||
                            (linkRead.State == LinkCounterState.Unknown && linkState == LinkCounterState.Unavailable))
                            linkState = linkRead.State;
                    }
                    else linkRows.Add(key, linkRead.Counters);
                }
                var end = Stopwatch.GetTimestamp();
                // Reject a long enumeration: per-interface times would not represent a coherent observation window.
                if (!valid || Stopwatch.GetElapsedTime(start, end) > TimeSpan.FromSeconds(1))
                { _network.Reset(); received = sent = MetricReading.Unknown; }
                else
                {
                    (received, sent) = _network.Observe(snapshot, end, Stopwatch.Frequency, MaximumRateGap);
                    target.LinkCounters = linkState switch
                    {
                        LinkCounterState.Captured => LinkCounterSample.Capture(linkRows, start, end, Stopwatch.Frequency),
                        LinkCounterState.Failed => LinkCounterSample.Failed,
                        LinkCounterState.Unavailable => LinkCounterSample.Unavailable,
                        _ => LinkCounterSample.Unknown
                    };
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _network.Reset(); received = sent = ClassifyException(ex);
            target.LinkCounters = received.Availability == MonitoringAvailability.Unavailable
                ? LinkCounterSample.Unavailable : LinkCounterSample.Failed;
        }
        target[MonitoringMetric.NetworkReceivedBytesPerSecond] = received;
        target[MonitoringMetric.NetworkSentBytesPerSecond] = sent;
    }

    public void Dispose() { _network.Reset(); _pdh?.Dispose(); _pdh = null; }
}

/// <summary>Only fixed local PDH paths; two fresh collections are required for every rate.</summary>
[SupportedOSPlatform("windows")]
internal sealed class PdhSystemCounters : IDisposable
{
    internal static readonly (MonitoringMetric Metric, string Path)[] Paths =
    {
        (MonitoringMetric.CpuPercent, @"\Processor Information(_Total)\% Processor Time"),
        (MonitoringMetric.DpcPercent, @"\Processor Information(_Total)\% DPC Time"),
        (MonitoringMetric.InterruptPercent, @"\Processor Information(_Total)\% Interrupt Time"),
        (MonitoringMetric.DiskReadBytesPerSecond, @"\PhysicalDisk(_Total)\Disk Read Bytes/sec"),
        (MonitoringMetric.DiskWriteBytesPerSecond, @"\PhysicalDisk(_Total)\Disk Write Bytes/sec"),
        (MonitoringMetric.DiskQueueLength, @"\PhysicalDisk(_Total)\Avg. Disk Queue Length"),
        (MonitoringMetric.MemoryPagesInputPerSecond, @"\Memory\Pages Input/sec"),
        (MonitoringMetric.DiskReadOperationsPerSecond, @"\PhysicalDisk(_Total)\Disk Reads/sec"),
        (MonitoringMetric.DiskWriteOperationsPerSecond, @"\PhysicalDisk(_Total)\Disk Writes/sec"),
        (MonitoringMetric.DiskAverageReadLatencyMilliseconds, @"\PhysicalDisk(_Total)\Avg. Disk sec/Read"),
        (MonitoringMetric.DiskAverageWriteLatencyMilliseconds, @"\PhysicalDisk(_Total)\Avg. Disk sec/Write"),
        (MonitoringMetric.CpuUtilityPercentOfNominalCapacity, @"\Processor Information(_Total)\% Processor Utility")
    };
    private readonly SafeQuery _query;
    private readonly (MonitoringMetric Metric, nint Counter, MetricReading Missing)[] _counters;
    private long? _previousCollection, _lastCollectAttempt;

    private PdhSystemCounters(SafeQuery query)
    {
        _query = query;
        var counters = new List<(MonitoringMetric, nint, MetricReading)>();
        foreach (var (metric, path) in Paths)
        {
            uint status = PdhAddEnglishCounterW(_query, path, 0, out nint counter);
            counters.Add(status == 0 && counter != 0 ? (metric, counter, MetricReading.Unknown) :
                (metric, 0, status == 0 ? MetricReading.Failed : ClassifyStatus(status)));
        }
        _counters = counters.ToArray();
    }

    internal static (PdhSystemCounters? Counters, MetricReading Failure) Open()
    {
        uint status = PdhOpenQueryW(null, 0, out var query);
        if (status != 0 || query is null || query.IsInvalid)
        { query?.Dispose(); return (null, status == 0 ? MetricReading.Failed : ClassifyStatus(status)); }
        try { return (new PdhSystemCounters(query), MetricReading.Unknown); }
        catch { query.Dispose(); throw; }
    }

    internal static void FillError(MonitoringSample target, MetricReading status)
    { foreach (var (metric, _) in Paths) target[metric] = status; }

    internal void Read(MonitoringSample target, CancellationToken cancellationToken)
    {
        if (!_counters.Any(c => c.Counter != 0))
        { foreach (var c in _counters) target[c.Metric] = c.Missing; return; }
        cancellationToken.ThrowIfCancellationRequested();
        var start = Stopwatch.GetTimestamp();
        // Microsoft counters are not designed for >1 collection/second. Adjacent nominal slots can be close after a scheduling delay.
        if (_lastCollectAttempt is long prior && Stopwatch.GetElapsedTime(prior, start) < TimeSpan.FromSeconds(1))
        {
            foreach (var c in _counters) target[c.Metric] = c.Counter == 0 ? c.Missing : MetricReading.Unknown;
            return;
        }
        _lastCollectAttempt = start;
        uint collectStatus = PdhCollectQueryData(_query);
        long now = Stopwatch.GetTimestamp();
        bool fresh = collectStatus == 0 && _previousCollection is long last && last < now &&
            Stopwatch.GetElapsedTime(last, now) <= WindowsMonitoringProbe.MaximumRateGap &&
            Stopwatch.GetElapsedTime(start, now) <= TimeSpan.FromSeconds(1);
        _previousCollection = collectStatus == 0 && Stopwatch.GetElapsedTime(start, now) <= TimeSpan.FromSeconds(1) ? now : null;
        foreach (var c in _counters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (c.Counter == 0) { target[c.Metric] = c.Missing; continue; }
            if (collectStatus != 0) { target[c.Metric] = ClassifyStatus(collectStatus); continue; }
            // All selected counters are rate, timer or averaged queue counters; never report their first raw read.
            if (!fresh) { target[c.Metric] = MetricReading.Unknown; continue; }
            uint status = PdhGetFormattedCounterValue(c.Counter, PdhFmtDoubleNoScaleNoCap, out _, out var value);
            var reading = DecodeFormatted(status, value.Status, value.DoubleValue);
            target[c.Metric] = reading.Value is double number && !MetricAccumulator.IsValidValue(c.Metric, number)
                ? MetricReading.Unknown : reading;
        }
        // These PDH average timer counters are seconds. Default graph scaling is disabled above. A valid zero reads/sec
        // means there was no measured operation, not measured 0 ms latency. Do not retain seconds as milliseconds.
        target[MonitoringMetric.DiskAverageReadLatencyMilliseconds] = ConvertObservedLatency(
            target[MonitoringMetric.DiskAverageReadLatencyMilliseconds], target[MonitoringMetric.DiskReadOperationsPerSecond]);
        target[MonitoringMetric.DiskAverageWriteLatencyMilliseconds] = ConvertObservedLatency(
            target[MonitoringMetric.DiskAverageWriteLatencyMilliseconds], target[MonitoringMetric.DiskWriteOperationsPerSecond]);
    }

    internal static MetricReading ConvertObservedLatency(MetricReading seconds, MetricReading operationsPerSecond)
    {
        if (seconds.Availability != MonitoringAvailability.Available) return seconds;
        if (seconds.Value is not double latency || !double.IsFinite(latency) || latency < 0 ||
            operationsPerSecond.Availability != MonitoringAvailability.Available || operationsPerSecond.Value is not double operations ||
            !double.IsFinite(operations) || operations <= 0) return MetricReading.Unknown;
        var milliseconds = latency * 1000;
        return double.IsFinite(milliseconds) ? MetricReading.Valid(milliseconds) : MetricReading.Unknown;
    }

    internal static MetricReading DecodeFormatted(uint status, uint dataStatus, double value)
    {
        if (status != 0) return status == 0xC0000BC6 && dataStatus == 0x800007D1
            ? MetricReading.Unavailable : ClassifyStatus(status);
        if (dataStatus != 0 && dataStatus != 1) return ClassifyStatus(dataStatus);
        return double.IsFinite(value) && value >= 0 ? MetricReading.Valid(value) : MetricReading.Unknown;
    }

    internal static MetricReading ClassifyStatus(uint status) => status switch
    {
        0x800007D1 or 0xC0000BB8 or 0xC0000BB9 or 0xC0000BBE or 0xC0000BD3 => MetricReading.Unavailable,
        0x800007D3 or 0x800007D4 or 0x800007D5 or 0x800007D6 or 0x800007D7 or 0x800007D8 or
        0xC0000BBA or 0xC0000BC6 => MetricReading.Unknown,
        _ => MetricReading.Failed
    };

    public void Dispose() => _query.Dispose();

    // PDH_FMT_COUNTERVALUE on the supported x64 ABI: DWORD status, 4 bytes padding, double union member.
    [StructLayout(LayoutKind.Explicit, Size = 16)]
    internal struct FormattedCounterValue
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public double DoubleValue;
    }
    // Windows SDK pdh.h: DOUBLE | NOSCALE | NOCAP100. Do not apply a default graph scale or 100% cap.
    internal const uint PdhFmtDoubleNoScaleNoCap = 0x00000200 | 0x00001000 | 0x00008000;
    private sealed class SafeQuery : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeQuery() : base(true) { }
        protected override bool ReleaseHandle() => PdhCloseQuery(handle) == 0;
    }
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhOpenQueryW(string? dataSource, nuint userData, out SafeQuery query);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddEnglishCounterW(SafeQuery query, string counterPath, nuint userData, out nint counter);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhCollectQueryData(SafeQuery query);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhGetFormattedCounterValue(nint counter, uint format, out uint counterType, out FormattedCounterValue value);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhCloseQuery(nint query);
}
