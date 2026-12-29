namespace Opti.Native;

/// <summary>Modes actually returned by the normal index-based EnumDisplaySettings sequence.
/// EndObserved means the API returned false before the defensive cap; the API does not expose a
/// distinct end-of-list versus other failure status. It is not a hardware capability certificate.</summary>
public sealed record DisplayModeEnumeration(IReadOnlyList<DisplayMode> Modes, bool EndObserved)
{
    public const int MaximumModes = 4096;

    public static DisplayModeEnumeration Read(Func<int, DisplayMode?> readAtIndex)
    {
        ArgumentNullException.ThrowIfNull(readAtIndex);
        var modes = new List<DisplayMode>();
        // Index zero initializes the Windows mode cache. Never continue indefinitely if the source
        // returns a mode for every index. Reaching the safety cap means the list is incomplete.
        for (int i = 0; i < MaximumModes; i++)
        {
            var mode = readAtIndex(i);
            if (mode is null) return new(modes.AsReadOnly(), true);
            modes.Add(mode);
        }
        return new(modes.AsReadOnly(), false);
    }
}
