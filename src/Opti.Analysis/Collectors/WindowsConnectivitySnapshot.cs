using System.Text.Json;
using Opti.Core.Profile;

namespace Opti.Analysis.Collectors;

/// <summary>Pure projection and exact adapter identity bracket for Windows' reported connectivity.
/// No ping, DNS lookup, HTTP, setting change or explicit NCSI probe is performed.</summary>
internal static class WindowsConnectivitySnapshot
{
    // Same local PowerShell invocation as the existing inventory. Limit additional fields and rows.
    // The following existing physical adapter inventory constitutes the second identity observation.
    internal const string ConnectionProfileProjection =
        "$ncsiBefore=$null; $ncsiProfiles=$null; try {" +
        " $ncsiBefore=@(Get-NetAdapter -Physical -IncludeHidden -ErrorAction Stop | Select-Object -First 65 | ForEach-Object { [pscustomobject]@{ Guid=[string]$_.InterfaceGuid; Index=$_.InterfaceIndex; Oper=$_.InterfaceOperationalStatus; Status=[string]$_.Status } });" +
        " $ncsiProfiles=@(Get-NetConnectionProfile -ErrorAction Stop | Select-Object -First 65 | ForEach-Object { [pscustomobject]@{ Index=$_.InterfaceIndex; V4=[string]$_.IPv4Connectivity; V6=[string]$_.IPv6Connectivity } });" +
        " } catch { $ncsiBefore=$null; $ncsiProfiles=$null };";

    internal readonly record struct Levels(WindowsConnectivityLevel? Ipv4, WindowsConnectivityLevel? Ipv6);
    private readonly record struct Identity(Guid Guid, uint Index, bool Up);
    private const int MaxRows = 64;

    internal static IReadOnlyDictionary<Guid, Levels> Read(JsonElement root)
    {
        var result = new Dictionary<Guid, Levels>();
        if (root.ValueKind != JsonValueKind.Object || !Rows(root, "Adapters", out var afterRows) ||
            !Rows(root, "NcsiBefore", out var beforeRows) || !Rows(root, "NcsiProfiles", out var profiles) ||
            !Identities(beforeRows, out var before) || !Identities(afterRows, out var after)) return result;
        // If a physical Up row appeared/disappeared or was omitted between inventory observations,
        // never turn an incomplete snapshot into a claim that every visible adapter has no Internet state.
        if (!before.Where(a => a.Up).ToHashSet().SetEquals(after.Where(a => a.Up))) return result;
        // Profile may report more than one network connection per adapter. Do not select one arbitrarily.
        var statuses = new List<(uint Index, Levels Levels)>();
        foreach (var row in profiles.EnumerateArray())
        {
            if (!TryIndex(row, out uint index)) return result;
            statuses.Add((index, new(ParseLevel(Field(row, "V4")), ParseLevel(Field(row, "V6")))));
        }
        foreach (var adapter in after)
        {
            if (!adapter.Up || !Unique(after, adapter) || !Unique(before, adapter) || !before.Contains(adapter)) continue;
            var matching = statuses.Where(s => s.Index == adapter.Index).Take(2).ToArray();
            if (matching.Length != 1 || matching[0].Levels is { Ipv4: null, Ipv6: null }) continue;
            result.Add(adapter.Guid, matching[0].Levels);
        }
        return result;
    }

    // Monitoring follow-up deliberately publishes anonymous physical inventory, not raw adapter identifiers.
    // Missing profiles remain null on their corresponding Up rows and count toward incomplete coverage.
    internal static IReadOnlyList<NetAdapterInfo>? ReadAnonymousPhysicalInventory(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !Rows(root, "Adapters", out var rows) ||
            !Identities(rows, out var identities)) return null;
        var levels = Read(root);
        var result = new List<NetAdapterInfo>();
        int rowIndex = 0;
        foreach (var row in rows.EnumerateArray())
        {
            var identity = identities[rowIndex++];
            if (!identity.Up) continue;
            string media = Field(row, "Media") ?? "";
            var adapter = new NetAdapterInfo
            {
                Kind = media.Contains("802.11", StringComparison.Ordinal) ? NetAdapterKind.WiFi :
                    media.Contains("802.3", StringComparison.Ordinal) ? NetAdapterKind.Ethernet : NetAdapterKind.Other,
                IsUp = true,
            };
            if (Unique(identities, identity) && levels.TryGetValue(identity.Guid, out var status))
            {
                adapter.WindowsIpv4Connectivity = status.Ipv4;
                adapter.WindowsIpv6Connectivity = status.Ipv6;
            }
            result.Add(adapter);
        }
        return result;
    }

    private static bool Unique(List<Identity> rows, Identity target) =>
        rows.Count(a => a.Guid == target.Guid) == 1 && rows.Count(a => a.Index == target.Index) == 1;

    private static bool Rows(JsonElement root, string name, out JsonElement rows) =>
        root.TryGetProperty(name, out rows) && rows.ValueKind == JsonValueKind.Array && rows.GetArrayLength() <= MaxRows;

    private static bool Identities(JsonElement source, out List<Identity> rows)
    {
        rows = [];
        foreach (var row in source.EnumerateArray())
        {
            if (!TryIndex(row, out uint index) || !Guid.TryParse(Field(row, "Guid"), out Guid guid) || guid == Guid.Empty ||
                Field(row, "Status") is not { Length: > 0 } status ||
                !TryOperationalUp(row, out bool up) || up != string.Equals(status, "Up", StringComparison.OrdinalIgnoreCase)) return false;
            rows.Add(new(guid, index, up));
        }
        return true;
    }

    private static bool TryOperationalUp(JsonElement row, out bool up)
    {
        up = false;
        if (!row.TryGetProperty("Oper", out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetUInt32(out uint status)) return false;
        up = status == 1;
        // MSFT_NetAdapter.InterfaceOperationalStatus: 3 (testing), 4 (unknown),
        // and unsupported values cannot silently disappear from the active-coverage denominator.
        return status is 1 or 2 or 5 or 6 or 7;
    }

    private static bool TryIndex(JsonElement row, out uint index)
    {
        index = 0;
        return row.ValueKind == JsonValueKind.Object && row.TryGetProperty("Index", out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetUInt32(out index) && index != 0;
    }

    private static string? Field(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static WindowsConnectivityLevel? ParseLevel(string? value) => value switch
    {
        "Disconnected" => WindowsConnectivityLevel.Disconnected,
        "NoTraffic" => WindowsConnectivityLevel.NoTraffic,
        "Subnet" => WindowsConnectivityLevel.Subnet,
        "LocalNetwork" => WindowsConnectivityLevel.LocalNetwork,
        "Internet" => WindowsConnectivityLevel.Internet,
        _ => null,
    };
}
