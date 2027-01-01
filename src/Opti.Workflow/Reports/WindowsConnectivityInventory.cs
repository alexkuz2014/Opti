using Opti.Core.Profile;

namespace Opti.Workflow.Reports;

/// <summary>Detached bounded counts of Windows connection-profile NCSI classifications in one
/// accepted physical-adapter snapshot. No endpoint, adapter identity, network name or route remains.
/// A null/unknown classification is not the absence of Internet.</summary>
internal sealed class WindowsConnectivityInventory
{
    internal sealed record Family(int Disconnected, int NoTraffic, int Subnet, int LocalNetwork, int Internet, int Unknown)
    {
        internal int Known => Disconnected + NoTraffic + Subnet + LocalNetwork + Internet;
    }

    private const int MaximumPhysicalAdapters = 64;
    internal int ActivePhysicalAdapters { get; }
    internal Family Ipv4 { get; }
    internal Family Ipv6 { get; }

    private WindowsConnectivityInventory(int activePhysicalAdapters, Family ipv4, Family ipv6) =>
        (ActivePhysicalAdapters, Ipv4, Ipv6) = (activePhysicalAdapters, ipv4, ipv6);

    internal static WindowsConnectivityInventory? Capture(SystemProfile profile, bool anonymousMonitoringSource)
    {
        // Both admitted collectors use Get-NetAdapter -Physical. The dedicated monitoring
        // collector emits anonymous rows only after its exact local GUID/index bracket;
        // never reconstruct IDs or names for that deliberately identity-free source.
        if (profile.Network is not { Count: > 0 and <= MaximumPhysicalAdapters } rows || rows.Any(row => row is null) ||
            rows.Distinct(ReferenceEqualityComparer.Instance).Count() != rows.Count) return null;
        var active = rows.Where(row => row.IsUp).ToArray();
        if (active.Length == 0) return null; // No positive presence or offline inference from an empty set.
        var qualified = new HashSet<NetAdapterInfo>(ReferenceEqualityComparer.Instance);
        if (anonymousMonitoringSource)
        {
            if (rows.Any(row => !row.IsUp || !string.IsNullOrEmpty(row.InterfaceGuid) || !string.IsNullOrEmpty(row.Name))) return null;
            qualified.UnionWith(active);
        }
        else
        {
            // Full inventory retains local physical GUIDs. Refuse ambiguous/missing identity
            // even if the public DTO happens to contain a concrete classification.
            var identities = rows.Select(row => Guid.TryParse(row.InterfaceGuid, out Guid id) && id != Guid.Empty ? (Guid?)id : null).ToArray();
            for (int i = 0; i < rows.Count; i++)
                if (rows[i].IsUp && identities[i] is { } id && identities.Count(other => other == id) == 1)
                    qualified.Add(rows[i]);
        }
        Family Count(Func<NetAdapterInfo, WindowsConnectivityLevel?> get)
        {
            var known = new int[5]; int unknown = 0;
            foreach (var row in active)
            {
                var value = qualified.Contains(row) ? get(row) : null;
                switch (value)
                {
                    case WindowsConnectivityLevel.Disconnected: known[0]++; break;
                    case WindowsConnectivityLevel.NoTraffic: known[1]++; break;
                    case WindowsConnectivityLevel.Subnet: known[2]++; break;
                    case WindowsConnectivityLevel.LocalNetwork: known[3]++; break;
                    case WindowsConnectivityLevel.Internet: known[4]++; break;
                    default: unknown++; break;
                }
            }
            return new(known[0], known[1], known[2], known[3], known[4], unknown);
        }
        return new(active.Length, Count(row => row.WindowsIpv4Connectivity), Count(row => row.WindowsIpv6Connectivity));
    }

    internal PracticalResolutionCard? CompactCard()
    {
        // The card is conditional advice from a local status, never an Internet test.
        // A single unknown classification or any Internet result suppresses this suggestion.
        if (Ipv4.Known != ActivePhysicalAdapters || Ipv6.Known != ActivePhysicalAdapters ||
            Ipv4.Internet != 0 || Ipv6.Internet != 0) return null;
        return new("Статус Интернета в Windows",
            "В принятом снимке Windows не сообщила статус Internet ни по IPv4, ни по IPv6 у проверенных активных физических адаптеров. Это состояние Windows, а не измерение доступности Интернета.",
            "Если действительно пропадает связь, откройте «Параметры → Сеть и Интернет» и проверьте состояние своего подключения. Не прерывайте работающую удалённую сессию или запись.",
            "При той же нагрузке сравните состояние подключения в новом наблюдении и фактическую доступность нужного приложения отдельно.",
            "Нет доказательства проблемы провайдера, DNS, игрового сервера, маршрута, пинга или потерь пакетов. Opti не отправляет пробный трафик и не меняет параметры сети по этому статусу.")
        { BriefObserved = "Не подтверждён Windows", CompactNextStep = "Если пропадает связь, проверьте состояние сети Windows." };
    }
}
