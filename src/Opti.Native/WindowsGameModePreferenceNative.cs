using System.Runtime.Versioning;

namespace Opti.Native;

public enum GameModePreferenceKind { Unknown, ExactDword, ExactMissing }

/// <summary>Exact stored data for historical readback, not a permission or a runtime setting.</summary>
public readonly record struct GameModePreferenceObservation
{
    internal GameModePreferenceObservation(GameModePreferenceKind kind, uint? rawDword)
    { Kind = kind; RawDword = rawDword; }
    public GameModePreferenceKind Kind { get; }
    public uint? RawDword { get; }
    public bool? Enabled => Kind == GameModePreferenceKind.ExactDword
        ? RawDword switch { 0 => false, 1 => true, _ => null } : null;
}

/// <summary>One read-only observation of the exact HKCU Game Bar preference. This is not
/// effective runtime Game Mode, an approval, or an atomic compare/exchange.</summary>
public static class WindowsGameModePreferenceNative
{
    // https://learn.microsoft.com/windows/win32/api/winreg/nf-winreg-reggetvaluew
    // Fixed 4-byte read only. RRF_RT_REG_DWORD excludes REG_BINARY (RRF_RT_DWORD does not).
    private const uint RrfRtRegDword = 0x00000010;
    private const uint RrfZeroOnFailure = 0x20000000;
    private const uint RegDwordType = 4;
    [SupportedOSPlatform("windows")]
    public static GameModePreferenceObservation Read()
    {
        try
        {
            using var root = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.CurrentUser,
                Microsoft.Win32.RegistryView.Registry64);
            using var key = root.OpenSubKey(@"Software\Microsoft\GameBar", writable: false);
            if (key is null) return default;
            uint size = sizeof(uint);
            int status = RegGetValueW(key.Handle, null, "AutoGameModeEnabled",
                RrfRtRegDword | RrfZeroOnFailure, out uint type, out uint value, ref size);
            return Decode(status, type, size, value);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or PlatformNotSupportedException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return default;
        }
    }

    // Only the exact returned type, length, successful status and value are evidence.
    // Zero from a failed read (also RRF_ZEROONFAILURE) is never an explicit off setting.
    // Called only for a named read on the already opened exact parent. ERROR_FILE_NOT_FOUND
    // identifies missing value, not missing/unreadable parent; do not infer a Windows default.
    internal static GameModePreferenceObservation Decode(int status, uint type, uint size, uint value) =>
        status == 0 && type == RegDwordType && size == sizeof(uint)
            ? new(GameModePreferenceKind.ExactDword, value)
            : status == 2 ? new(GameModePreferenceKind.ExactMissing, null) : default;

    [System.Runtime.InteropServices.DllImport("advapi32.dll", EntryPoint = "RegGetValueW",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    private static extern int RegGetValueW(Microsoft.Win32.SafeHandles.SafeRegistryHandle key,
        string? subKey, string valueName, uint flags, out uint type, out uint data, ref uint size);

}
