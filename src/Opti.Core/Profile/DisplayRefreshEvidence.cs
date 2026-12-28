namespace Opti.Core.Profile;

/// <summary>Conservative numeric sanity bounds for a Windows display-mode snapshot, not panel or
/// scanout limits. A mode frequency of 0 or 1 represents a default, not an explicit Hz value.</summary>
public static class DisplayRefreshEvidence
{
    public static bool IsExplicitHz(int hz) => hz is >= 2 and <= 2000;
    public static bool IsKnownDimension(int pixels) => pixels is > 0 and <= 65536;
    public static bool IsKnownBitsPerPixel(int bits) => bits is > 0 and <= 128;
    public static string HzText(int? hz) => hz is int value && IsExplicitHz(value) ? $"{value} Гц" : "нет данных";
    public static string CompatibleMaximumText(DisplayInfo display) => display.CompatibleRefreshMaximumHz is int max
        ? $"{max} Гц ({display.CompatibleRefreshModeBitsPerPixel} бит/пиксель)" + (display.HasLocalCompatibleRefreshObservation ? "" : " (снимок; нужна новая проверка)")
        : "не подтверждено";
}
