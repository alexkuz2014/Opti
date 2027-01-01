using System.Text.Json.Serialization;

namespace Opti.Core.Profile;

/// <summary>Моментальный замер Windows. Доступная ОЗУ включает резервный (standby) кэш;
/// отдельно он не измерялся. Выделенная память (commit) не равна занятой ОЗУ.</summary>
public sealed record MemoryPressureSnapshot(DateTimeOffset CapturedAt, long? PhysicalTotalBytes,
    long? PhysicalAvailableBytes, long? CommitTotalBytes, long? CommitLimitBytes)
{
    public long? CommitPeakBytes { get; init; }
    public long? SystemCacheBytes { get; init; }
    public long? KernelPagedBytes { get; init; }
    public long? KernelNonpagedBytes { get; init; }

    /// <summary>Bounded optional facts from the same read. Legacy, invalid and absent values stay unknown.
    /// No sum, freeable estimate, leak diagnosis, or inference about the game.</summary>
    public MemoryPressureSnapshot? Supplement()
    {
        const long max = 16L * 1024 * 1024 * 1024 * 1024;
        static long? Valid(long? value, long limit = max) => value is >= 0 && value <= limit ? value : null;
        long? peak = CommitUsedPercent.HasValue && CommitTotalBytes <= max && CommitLimitBytes <= max &&
            CommitPeakBytes >= CommitTotalBytes ? Valid(CommitPeakBytes) : null;
        var physical = PhysicalTotalBytes is > 0 and <= max ? PhysicalTotalBytes : null;
        long? cache = physical is long total ? Valid(SystemCacheBytes, total) : null;
        long? nonpaged = physical is long total2 ? Valid(KernelNonpagedBytes, total2) : null;
        long? paged = Valid(KernelPagedBytes);
        return peak.HasValue || cache.HasValue || nonpaged.HasValue || paged.HasValue
            ? this with { CommitPeakBytes = peak, SystemCacheBytes = cache,
                KernelNonpagedBytes = nonpaged, KernelPagedBytes = paged }
            : null;
    }

    [JsonIgnore] public double? PhysicalAvailablePercent => Share(PhysicalAvailableBytes, PhysicalTotalBytes);
    [JsonIgnore] public double? CommitUsedPercent => Share(CommitTotalBytes, CommitLimitBytes);

    private static double? Share(long? amount, long? total) =>
        total is > 0 && amount is >= 0 && amount <= total ? 100.0 * amount.Value / total.Value : null;
}
