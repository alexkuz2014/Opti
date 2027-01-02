using Opti.Core.Profile;

namespace Opti.ViewModels;

/// <summary>Текст для снимка или разового замера. Не собирает данные и не показывает «освобождённую» память.</summary>
public sealed record MemoryPressureDisplay(string Physical, string Commit, string Standby)
{
    public static MemoryPressureDisplay ForProfile(MemoryInfo? memory, DateTimeOffset? profileTime = null) =>
        Format(memory?.Pressure, memory, profileTime);

    public static MemoryPressureDisplay ForSnapshot(MemoryPressureSnapshot? reading) => Format(reading, null, null);

    private static MemoryPressureDisplay Format(MemoryPressureSnapshot? reading, MemoryInfo? legacy, DateTimeOffset? profileTime)
    {
        static string Number(double amount) => amount is > 0 and < 0.1 ? $"< {0.1:0.#}" : $"{amount:0.#}";
        static string Percent(double amount) => (amount is > 99.9 and < 100 ? $"> {99.9:0.#}" : Number(amount)) + " %";
        static string Gb(long bytes) => Number(bytes / (1024.0 * 1024 * 1024));
        static string When(DateTimeOffset? time, string label) =>
            time is { } stamp && stamp != default ? $" · {label} {stamp.LocalDateTime:dd.MM.yyyy HH:mm:ss}" : "";

        var exact = reading?.PhysicalAvailablePercent;
        var capacity = exact.HasValue || legacy?.TotalMb is not > 0
            ? reading?.PhysicalTotalBytes is > 0 and var total ? $"{Gb(total)} ГБ ОЗУ" : "объём ОЗУ неизвестен"
            : $"{Number(legacy.TotalMb / 1024.0)} ГБ ОЗУ";
        var available = exact ?? legacy?.AvailablePercent;
        string physical = $"{capacity}, доступно: " + (available is { } percent
            ? Percent(percent) + (exact.HasValue ? $" ({Gb(reading!.PhysicalAvailableBytes!.Value)} ГБ)" + When(reading.CapturedAt, "замер")
                : When(profileTime, "снимок анализа"))
            : "нет данных");
        string commit = reading?.CommitUsedPercent is { } committed
            ? $"{Gb(reading.CommitTotalBytes!.Value)} из {Gb(reading.CommitLimitBytes!.Value)} ГБ ({Percent(committed)})" + When(reading.CapturedAt, "замер")
            : "нет данных";
        var supplemental = reading?.Supplement();
        string standby = "Резервный кэш входит в доступную ОЗУ. Его объём отдельно не измерялся.";
        if (supplemental is { CapturedAt: var stamp } && stamp != default)
        {
            string Value(long? bytes) => bytes is long value ? Gb(value) + " ГБ" : "нет данных";
            standby += $" K32GetPerformanceInfo{When(stamp, "замер")}: пик commit с перезагрузки {Value(supplemental.CommitPeakBytes)}; " +
                $"системный кэш {Value(supplemental.SystemCacheBytes)}; выгружаемый пул ядра {Value(supplemental.KernelPagedBytes)}; " +
                $"невыгружаемый пул {Value(supplemental.KernelNonpagedBytes)}. Кэш пересекается с доступной ОЗУ; освобождаемая память не измерялась.";
        }
        return new(physical, commit, standby);
    }
}
