#if !OPTI_BLOCK_UNSAFE_LEGACY_ETW
#error Opti legacy ETW capture must remain blocked for every version and configuration.
#endif

namespace Opti.Measure.Capture;

/// <summary>Permanent protection for legacy acquisition in all distributions. Not a native capture availability claim.</summary>
public static class LegacyEtwPolicy
{
    public static bool IsBlocked => true;

    public static string? DpcUnavailableReason => IsBlocked
        ? "В Opti старая запись DPC/ISR отключена до проверки безопасного владения сессией Windows."
        : null;

    public static string? PresentUnavailableReason => IsBlocked
        ? "В Opti старый ETW-замер игры отключён до проверки безопасного владения сессией Windows."
        : null;

    public static string? PresentMonUnavailableReason => IsBlocked
        ? "В Opti запуск PresentMon отключён до проверки безопасного владения сессией Windows. Можно открыть готовый CSV-отчёт."
        : null;

    public static void RequirePresentMonAllowed()
    {
        if (PresentMonUnavailableReason is { } reason) throw new InvalidOperationException(reason);
    }

    public static void RequireDpcAllowed()
    {
        if (DpcUnavailableReason is { } reason) throw new InvalidOperationException(reason);
    }

    public static void RequirePresentAllowed()
    {
        if (PresentUnavailableReason is { } reason) throw new InvalidOperationException(reason);
    }
}
