namespace Opti.Measure.Capture;

/// <summary>Compile-only protective restriction for pre-release builds. Not a native capture availability claim.</summary>
public static class LegacyEtwPolicy
{
    public static bool IsBlocked =>
#if OPTI_BLOCK_UNSAFE_LEGACY_ETW
        true;
#else
        false;
#endif

    public static string? DpcUnavailableReason => IsBlocked
        ? "В этой проверочной сборке старая запись DPC/ISR отключена до проверки безопасного владения сессией Windows."
        : null;

    public static string? PresentUnavailableReason => IsBlocked
        ? "В этой проверочной сборке старый ETW-замер игры отключён до проверки безопасного владения сессией Windows."
        : null;

    public static string? PresentMonUnavailableReason => IsBlocked
        ? "В этой проверочной сборке запуск PresentMon отключён до проверки безопасного владения сессией Windows. Можно открыть готовый CSV-отчёт."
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
