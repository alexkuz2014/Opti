using System.Runtime.Versioning;
using System.Text.Json;
using Opti.Core.Profile;
using Opti.Native;

namespace Opti.Analysis.Collectors;

/// <summary>One bounded local Windows connection-status inventory for explicit Brain follow-up.
/// No broad adapter settings, scans or external tests. Profile rows are anonymous.</summary>
public sealed class WindowsConnectivityCollector : ICollector
{
    public string Name => "Состояние сети Windows";
    private readonly Func<string, TimeSpan?, CancellationToken, ProcessResult> _run;
    internal static readonly string Script = WindowsConnectivitySnapshot.ConnectionProfileProjection +
        "$adapters=@(Get-NetAdapter -Physical -IncludeHidden -ErrorAction Stop | Select-Object -First 65 | ForEach-Object {" +
        " [pscustomobject]@{ Guid=[string]$_.InterfaceGuid; Index=$_.InterfaceIndex; Oper=$_.InterfaceOperationalStatus; Status=[string]$_.Status; Media=[string]$_.PhysicalMediaType } });" +
        "[pscustomobject]@{ Adapters=$adapters; NcsiBefore=$ncsiBefore; NcsiProfiles=$ncsiProfiles } | ConvertTo-Json -Compress -Depth 4";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(15);

    [SupportedOSPlatform("windows")]
    public WindowsConnectivityCollector() : this(ProcessRunner.Instance.RunPowerShell) { }

    internal WindowsConnectivityCollector(Func<string, TimeSpan?, CancellationToken, ProcessResult> run) => _run = run;

    public void Collect(SystemProfile profile) => Collect(profile, CancellationToken.None);

    public void Collect(SystemProfile profile, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        profile.NetSettings.WindowsConnectivityStatus = WindowsConnectivitySnapshotStatus.Unavailable;
        try
        {
            var r = _run(Script, Budget, ct);
            ct.ThrowIfCancellationRequested();
            if (!r.Ok || r.StdOut.Length is 0 or > 131_072) return;
            using var doc = JsonDocument.Parse(r.StdOut);
            if (WindowsConnectivitySnapshot.ReadAnonymousPhysicalInventory(doc.RootElement) is not { } rows) return;
            // No partial append into a different inventory source. The actual monitoring route starts a fresh profile.
            if (profile.Network.Count != 0) return;
            profile.Network.AddRange(rows);
            profile.NetSettings.WindowsConnectivityStatus = WindowsConnectivitySnapshotStatus.InventoryCaptured;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is TimeoutException or JsonException or InvalidOperationException or
            System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Optional unavailable source is typed above; do not turn it into a hard failure of unrelated evidence.
            // Do not expose raw process output or mark a Windows connection state as observed.
        }
    }
}
