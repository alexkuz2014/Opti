using System.Text.Json.Serialization;

namespace Opti.Core.Profile;

/// <summary>Моментальный замер Windows. Доступная ОЗУ включает резервный (standby) кэш;
/// отдельно он не измерялся. Выделенная память (commit) не равна занятой ОЗУ.</summary>
public sealed record MemoryPressureSnapshot(DateTimeOffset CapturedAt, long? PhysicalTotalBytes,
    long? PhysicalAvailableBytes, long? CommitTotalBytes, long? CommitLimitBytes)
{
    [JsonIgnore] public double? PhysicalAvailablePercent => Share(PhysicalAvailableBytes, PhysicalTotalBytes);
    [JsonIgnore] public double? CommitUsedPercent => Share(CommitTotalBytes, CommitLimitBytes);

    private static double? Share(long? amount, long? total) =>
        total is > 0 && amount is >= 0 && amount <= total ? 100.0 * amount.Value / total.Value : null;
}
