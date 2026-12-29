using Opti.Core.Profile;
using Opti.Native;

namespace Opti.Analysis.Collectors;

/// <summary>Pure projection used by the real GPU/display collector. The highest *enumerated*
/// explicit frequency is qualified only for the same reported dimensions and bits per pixel.
/// A second current-mode read and presence of the exact current mode reduce incoherent-cache
/// claims. This is not a proof of physical monitor identity, HDR, DRR or mode-change success.</summary>
public static class DisplayRefreshObservation
{
    public static DisplayInfo FromModes(string deviceName, DisplayMode current, DisplayModeEnumeration enumeration, DisplayMode? recheckedCurrent)
    {
        var display = new DisplayInfo
        {
            DeviceName = deviceName,
            Width = DisplayRefreshEvidence.IsKnownDimension(current.Width) ? current.Width : 0,
            Height = DisplayRefreshEvidence.IsKnownDimension(current.Height) ? current.Height : 0,
            CurrentHz = DisplayRefreshEvidence.IsExplicitHz(current.Hz) ? current.Hz : 0,
        };
        if (!IsExplicitMode(current) || recheckedCurrent != current || !enumeration.EndObserved ||
            enumeration.Modes is not { Count: > 0 and < DisplayModeEnumeration.MaximumModes } modes)
            return display;

        int max = 0;
        bool currentListed = false;
        foreach (var mode in modes)
        {
            if (mode is null || !IsExplicitMode(mode) || mode.Width != current.Width ||
                mode.Height != current.Height || mode.BitsPerPixel != current.BitsPerPixel) continue;
            if (mode == current) currentListed = true;
            max = Math.Max(max, mode.Hz);
        }
        // A nonempty enumeration of other modes, a default-frequency row or an observed current
        // value alone is not proof even of one compatible mode. Never synthesize a maximum.
        if (!currentListed || max < current.Hz) return display;
        display.MaxHzAtCurrentResolution = max;
        display.CompatibleRefreshModeBitsPerPixel = current.BitsPerPixel;
        display.CaptureLocalCompatibleRefreshObservation();
        return display;
    }

    private static bool IsExplicitMode(DisplayMode mode) =>
        DisplayRefreshEvidence.IsKnownDimension(mode.Width) && DisplayRefreshEvidence.IsKnownDimension(mode.Height) &&
        DisplayRefreshEvidence.IsKnownBitsPerPixel(mode.BitsPerPixel) && DisplayRefreshEvidence.IsExplicitHz(mode.Hz);
}
