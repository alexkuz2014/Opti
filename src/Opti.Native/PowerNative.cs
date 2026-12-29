using System.Runtime.InteropServices;
using System.Runtime.Versioning;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Opti.Tests")]

namespace Opti.Native;

[SupportedOSPlatform("windows")]
public static class PowerNative
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);
    [DllImport("powrprof.dll")] private static extern uint PowerGetEffectiveOverlayScheme(out Guid overlay);
    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveOverlayScheme(Guid overlay);
    [DllImport("powrprof.dll")] private static extern uint CallNtPowerInformation(int level, IntPtr input, uint inputLen, byte[] output, uint outputLen);

    private const int SystemPowerCapabilities = 4;

    /// <summary>SYSTEM_POWER_CAPABILITIES: [2] LidPresent, [20] AoAc (Modern Standby).</summary>
    public static (bool? LidPresent, bool? ModernStandby) GetCapabilities()
    {
        var buf = new byte[128];
        if (CallNtPowerInformation(SystemPowerCapabilities, IntPtr.Zero, 0, buf, (uint)buf.Length) != 0) return (null, null);
        return (buf[2] != 0, buf[20] != 0);
    }

    public static readonly Guid OverlayBetterBattery = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
    public static readonly Guid OverlayBetterPerformance = new("3af9b8d9-7c97-431d-ad78-34a8bfea439f");
    public static readonly Guid OverlayBestPerformance = new("ded574b5-45a0-4f42-8737-46345c09c238");

    /// <summary>(от сети?, есть батарея?, заряд %)</summary>
    public static (bool? OnAc, bool HasBattery, int? Percent) GetStatus() => GetStatus(out _);

    /// <summary>Отсутствие батареи — явный ответ Windows, не неизвестный флаг и не сбой чтения.</summary>
    public static (bool? OnAc, bool HasBattery, int? Percent) GetStatus(out bool noBatteryConfirmed) =>
        GetStatus(out noBatteryConfirmed, out _);

    /// <summary>Дополнительно подтверждает батарею только по документированным битам BatteryFlag.
    /// Неизвестный флаг или зарезервированные биты не подтверждают ни наличие, ни отсутствие.</summary>
    public static (bool? OnAc, bool HasBattery, int? Percent) GetStatus(out bool noBatteryConfirmed, out bool batteryConfirmed) =>
        ReadStatus(static () =>
        {
            bool ok = GetSystemPowerStatus(out var s);
            return (ok, s.ACLineStatus, s.BatteryFlag, s.BatteryLifePercent);
        }, out noBatteryConfirmed, out batteryConfirmed);

    internal static (bool? OnAc, bool HasBattery, int? Percent) ReadStatus(
        Func<(bool Ok, byte ACLineStatus, byte BatteryFlag, byte BatteryLifePercent)> read, out bool noBatteryConfirmed) =>
        ReadStatus(read, out noBatteryConfirmed, out _);

    internal static (bool? OnAc, bool HasBattery, int? Percent) ReadStatus(
        Func<(bool Ok, byte ACLineStatus, byte BatteryFlag, byte BatteryLifePercent)> read,
        out bool noBatteryConfirmed, out bool batteryConfirmed)
    {
        var s = read();
        noBatteryConfirmed = s.Ok && s.BatteryFlag == 128;
        // SYSTEM_POWER_STATUS documents only high/low/critical/charging bits (0x01/02/04/08),
        // including zero for a medium, non-charging battery; 128 means no battery, 255 unknown.
        // Preserve the existing legacy HasBattery result for other callers, but qualify the new evidence.
        batteryConfirmed = s.Ok && (s.BatteryFlag & 0xF0) == 0;
        if (!s.Ok) return (null, false, null);
        bool? ac = s.ACLineStatus switch { 0 => false, 1 => true, _ => null };
        bool hasBattery = (s.BatteryFlag & 128) == 0 && s.BatteryFlag != 255;
        int? pct = s.BatteryLifePercent <= 100 ? s.BatteryLifePercent : null;
        return (ac, hasBattery, pct);
    }

    /// <summary>GUID текущего режима питания (ползунка). Guid.Empty — «Сбалансированный».</summary>
    public static Guid? GetOverlayGuid()
    {
        try { return PowerGetEffectiveOverlayScheme(out var g) == 0 ? g : null; }
        catch (EntryPointNotFoundException) { return null; }
    }

    /// <summary>Устанавливает режим питания для текущего источника питания (от сети / от батареи).</summary>
    public static void SetOverlay(Guid overlay)
    {
        uint rc = PowerSetActiveOverlayScheme(overlay);
        if (rc != 0) throw new InvalidOperationException($"PowerSetActiveOverlayScheme вернул {rc}");
    }

    /// <summary>Режим питания Windows (ползунок): BetterBattery / Balanced / BetterPerformance / BestPerformance.</summary>
    public static string? GetOverlayMode()
    {
        try
        {
            if (PowerGetEffectiveOverlayScheme(out var g) != 0) return null;
            if (g == OverlayBetterBattery) return "BetterBattery";
            if (g == OverlayBetterPerformance) return "BetterPerformance";
            if (g == OverlayBestPerformance) return "BestPerformance";
            if (g == Guid.Empty) return "Balanced";
            return g.ToString();
        }
        catch (EntryPointNotFoundException) { return null; }
    }
}
