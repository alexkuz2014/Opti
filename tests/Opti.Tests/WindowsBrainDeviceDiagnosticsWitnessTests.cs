using System.Runtime.InteropServices;
using Opti.Analysis.Collectors;
using Opti.Core.Profile;
using Opti.Native;
using Opti.Workflow.Monitoring;
using Xunit.Abstractions;

namespace Opti.Tests;

/// <summary>Isolated hosted-only read-only witness of production providers. No probes to
/// external endpoints and no changes. Missing hardware/provider is not positive evidence.</summary>
public sealed class WindowsBrainDeviceDiagnosticsWitnessTests(ITestOutputHelper output)
{
    internal const string Gate = "OPTI_HOSTED_DEVICE_DIAGNOSTICS";

    [Fact]
    public async Task OptInReadOnlyDeviceDiagnostics()
    {
        if (Environment.GetEnvironmentVariable(Gate) != "1") return;
        Check(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) && RuntimeInformation.ProcessArchitecture == Architecture.X64, "host-platform");
        Check(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" &&
            Environment.GetEnvironmentVariable("RUNNER_OS") == "Windows" &&
            Environment.GetEnvironmentVariable("RUNNER_ARCH") == "X64" &&
            Environment.GetEnvironmentVariable("GITHUB_REPOSITORY_ID") == "1449877776", "host-identity");
        Check(Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().All(item =>
            item.Key is string key && (!key.StartsWith("OPTI_", StringComparison.OrdinalIgnoreCase) ||
            key.Equals(Gate, StringComparison.OrdinalIgnoreCase) || item.Value as string != "1")), "exclusive-gate");
        string phase = "wifi";
        try
        {
            // Actual ordinary collector includes exact GUID quality projection. It performs local
            // read-only inventory/settings queries only; do not invoke opt-in NetworkQualityCollector.
            var ordinary = new SystemProfile();
            await Task.Run(() => new NetworkCollector().Collect(ordinary)).WaitAsync(TimeSpan.FromSeconds(55));
            var wifi = ordinary.Network.Where(n => n.Kind == NetAdapterKind.WiFi && n.IsUp).ToArray();
            Check(wifi.Length <= 16, "wifi-bound");
            Check(ordinary.NetSettings.WifiNeighbors.Count == 0, "wifi-neighbor-scan");
            Check(ordinary.Network.Where(n => n.Kind == NetAdapterKind.WiFi).All(n =>
                n.WifiChannel is null && (n.WifiSignalPercent is null || n.IsUp && n.WifiSignalPercent is >= 0 and <= 100) &&
                (n.WifiBandGhz is null || n.WifiSignalPercent.HasValue && n.WifiBandGhz is 2.4 or 5 or 6) &&
                (n.WifiRadioType is null || n.WifiSignalPercent.HasValue && n.WifiRadioType is "802.11a" or "802.11b" or "802.11g" or "802.11n" or "802.11ac" or "802.11ax" or "802.11be")), "wifi-shape");
            var measured = wifi.Where(n => n.WifiSignalPercent.HasValue).ToArray();
            Check(measured.All(n => Guid.TryParse(n.InterfaceGuid, out Guid id) && id != Guid.Empty &&
                ordinary.Network.Count(r => Guid.TryParse(r.InterfaceGuid, out Guid other) && other == id) == 1), "wifi-custody");
            string wifiState = measured.Length > 0 ? "Available" : "Unavailable";

            phase = "ncsi";
            // Actual narrow collector used by explicit Brain review, with anonymous projected rows.
            var narrow = new SystemProfile();
            using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                await Task.Run(() => new WindowsConnectivityCollector().Collect(narrow, limit.Token)).WaitAsync(TimeSpan.FromSeconds(22));
            var ncsi = narrow.NetSettings.WindowsConnectivityStatus;
            Check(ncsi is WindowsConnectivitySnapshotStatus.Unavailable or WindowsConnectivitySnapshotStatus.InventoryCaptured, "ncsi-state");
            Check(narrow.CollectorErrors.Count == 0 && narrow.Network.Count <= 64 &&
                (ncsi == WindowsConnectivitySnapshotStatus.InventoryCaptured || narrow.Network.Count == 0), "ncsi-bound");
            Check(narrow.Network.All(n => n.IsUp && Enum.IsDefined(n.Kind) && string.IsNullOrEmpty(n.Name) &&
                n.InterfaceGuid is null && n.Description is null && n.DriverVersion is null && n.LinkSpeedMbps is null &&
                (n.WindowsIpv4Connectivity is null || Enum.IsDefined(n.WindowsIpv4Connectivity.Value)) &&
                (n.WindowsIpv6Connectivity is null || Enum.IsDefined(n.WindowsIpv6Connectivity.Value))), "ncsi-anonymous");
            int v4 = narrow.Network.Count(n => n.WindowsIpv4Connectivity.HasValue), v6 = narrow.Network.Count(n => n.WindowsIpv6Connectivity.HasValue);

            phase = "dns";
            // Actual bounded retained-log reader; no query or stimulation of DNS traffic.
            var end = DateTimeOffset.UtcNow;
            var start = end.AddMinutes(-5);
            ReliabilityResult logs;
            using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12)))
                logs = await new WindowsReliabilityEvidence().ReadAsync(start, end, limit.Token).WaitAsync(TimeSpan.FromSeconds(14));
            Check(logs.MonitoringStartedUtc == start && logs.MonitoringEndedUtc == end && logs.ReadThroughUtc == end &&
                logs.Sources.Count == 12 && logs.Sources.Select(r => r.Source).Distinct().Count() == 12, "dns-scope");
            var dns = logs.Sources.Single(r => r.Source == ReliabilitySource.DnsClient);
            Check(Enum.IsDefined(dns.State) && dns.Events.Count <= 1, "dns-bound");
            Check(dns.Events.All(e => e.EventId == 1014 && e.Count7d is >0 and <=128 &&
                e.Count24h >= e.CountDuring && e.CountDuring >= 0 && e.Count24h <= e.Count7d &&
                e.LatestUtc is DateTimeOffset latest && latest >= end.AddDays(-7) && latest <= end), "dns-shape");

            phase = "memory";
            // Actual single native performance sample, no reclaimable sum and no extra polling.
            var reading = MemoryNative.ReadPerformance();
            Check(reading.HasValue, "memory-source");
            var m = reading!.Value;
            Check(m.PhysicalTotalBytes is >0 && m.PhysicalAvailableBytes is >=0 && m.PhysicalAvailableBytes <= m.PhysicalTotalBytes &&
                m.CommitLimitBytes is >0 && m.CommitTotalBytes is >=0 && m.CommitTotalBytes <= m.CommitLimitBytes, "memory-base");
            Check((m.CommitPeakBytes is null || m.CommitPeakBytes >= m.CommitTotalBytes) &&
                (m.SystemCacheBytes is null || m.SystemCacheBytes is >=0 && m.SystemCacheBytes <= m.PhysicalTotalBytes) &&
                m.KernelPagedBytes is null or >=0 && (m.KernelNonpagedBytes is null || m.KernelNonpagedBytes is >=0 && m.KernelNonpagedBytes <= m.PhysicalTotalBytes), "memory-supplement");
            int optional = new long?[] { m.CommitPeakBytes, m.SystemCacheBytes, m.KernelPagedBytes, m.KernelNonpagedBytes }.Count(x => x.HasValue);
            output.WriteLine($"OPTI_HOSTED_DEVICE_DIAGNOSTICS_V1=PASS;wifi:{wifiState},{wifi.Length},{measured.Length};ncsi:{ncsi},{narrow.Network.Count},{v4},{v6};dns:{dns.State},{dns.Events.Count};memory:4,{optional};activeProbes:0;writes:0");
        }
        catch (Exception)
        {
            // Suppress raw collector exceptions, user/host IDs, domain names, and device values.
            throw new InvalidOperationException("Device diagnostics witness failed: " + phase);
        }
    }

    private static void Check(bool condition, string phase)
    {
        if (!condition) throw new InvalidOperationException("Device diagnostics witness check failed: " + phase);
    }
}
